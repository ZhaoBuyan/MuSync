using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
namespace MuSync.Utils;

/// <summary>
/// 更新检查：请求 GitHub 最新 Release（版本号、更新日志、下载资产列表）。
/// 离线/限流/解析失败时静默返回 null——绝不打扰用户。
/// </summary>
internal static class UpdateChecker
{
    /// <summary>Release 中的一个可下载资产。</summary>
    public sealed class UpdateAsset
    {
        public string Name { get; init; } = "";
        public long Size { get; init; }
        public string DownloadUrl { get; init; } = "";
        /// <summary>GitHub 提供的完整性摘要（如 "sha256:..."），可能为空。</summary>
        public string Digest { get; init; } = "";
    }

    /// <summary>一次更新检查的结果：版本 / 更新日志 / 发布页与资产列表。</summary>
    public sealed class UpdateInfo
    {
        public string Tag { get; init; } = "";
        public string Version { get; init; } = "";
        public string Body { get; init; } = "";
        public string Url { get; init; } = "";
        public IReadOnlyList<UpdateAsset> Assets { get; init; } = [];
    }

    /// <summary>复用的 HTTP 客户端（避免每次检查新建连接池）。</summary>
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            // 让连接定期重建，避免长生命周期客户端缓存 DNS 的问题
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MuSync-UpdateCheck");
        return client;
    }

    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            var json = await Http
                .GetStringAsync("https://api.github.com/repos/ZhaoBuyan/MuSync/releases/latest")
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? "" : "";
            var body = root.TryGetProperty("body", out var bodyElement) ? bodyElement.GetString() ?? "" : "";
            var url = root.TryGetProperty("html_url", out var urlElement) ? urlElement.GetString() ?? "" : "";
            var versionText = tag.TrimStart('v', 'V');
            if (!Version.TryParse(versionText, out var remote)) return null;
            if (NormalizeVersion(remote) <= GetCurrentVersion()) return null;
            return new UpdateInfo
            {
                Tag = tag,
                Version = versionText,
                Body = body,
                Url = url,
                Assets = ParseAssets(root)
            };
        }
        catch (Exception ex)
        {
            // 失败原因写日志（如网络不可达 / GitHub 限流），每 6 小时最多一条，不打扰用户
            Logger.Warn($"[Update] 检查更新失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>解析 Release 资产列表中的可下载文件（名称/大小/下载直链）。</summary>
    private static List<UpdateAsset> ParseAssets(JsonElement root)
    {
        var assets = new List<UpdateAsset>();
        if (!root.TryGetProperty("assets", out var assetsElement) ||
            assetsElement.ValueKind != JsonValueKind.Array)
        {
            return assets;
        }
        foreach (var item in assetsElement.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "" : "";
            var url = item.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() ?? "" : "";
            var size = item.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsed)
                ? parsed
                : 0;
            var digest = item.TryGetProperty("digest", out var digestElement)
                ? digestElement.GetString() ?? ""
                : "";
            if (name.Length == 0 || url.Length == 0) continue;
            assets.Add(new UpdateAsset { Name = name, Size = size, DownloadUrl = url, Digest = digest });
        }
        return assets;
    }

    /// <summary>
    /// 挑选与当前程序形态一致的更新包：完整版 / lite / 安装器 / Windows 兼容版各取同类包。
    /// 形态取自编译期标记（与 exe 文件名无关，改名后也能选对）；
    /// lite 缺包时可退回自包含完整版；完整包不降级为依赖运行时的 lite，安装器也不与绿色包互换。
    /// 兼容版不与普通版互换，避免更新恢复 CET 后再次闪退，或普通版在缺包时静默失去 CET 保护。
    /// </summary>
    public static UpdateAsset? SelectAsset(
        IReadOnlyList<UpdateAsset> assets,
        string? edition = null,
        string? currentExeName = null)
    {
        var exeAssets = assets
            .Where(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exeAssets.Count == 0) return null;

        var current = NormalizeEdition(edition ?? GetCurrentEdition());
        var byEdition = exeAssets.FirstOrDefault(
            a => string.Equals(GetAssetEdition(a.Name), current, StringComparison.Ordinal));
        if (byEdition != null) return byEdition;

        if (current is "setup" or "full" or "compat") return null;
        exeAssets.RemoveAll(a => GetAssetEdition(a.Name) is "setup" or "compat");

        var exeName = currentExeName ?? Path.GetFileName(Environment.ProcessPath ?? "");
        return exeAssets.FirstOrDefault(
                   a => string.Equals(a.Name, exeName, StringComparison.OrdinalIgnoreCase))
               ?? exeAssets.FirstOrDefault();
    }

    /// <summary>
    /// 当前发行形态：full=自包含完整版、lite=框架依赖版、setup=安装器版、compat=Windows 兼容版。
    /// 由 csproj 在编译期写入程序集 metadata（MuSyncEdition）；读取失败按完整版处理。
    /// </summary>
    public static string GetCurrentEdition()
    {
        try
        {
            var value = typeof(UpdateChecker).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => string.Equals(a.Key, "MuSyncEdition", StringComparison.Ordinal))
                ?.Value;
            return string.IsNullOrWhiteSpace(value) ? "full" : value.Trim().ToLowerInvariant();
        }
        catch
        {
            return "full";
        }
    }

    /// <summary>发行形态展示名（诊断信息用）。</summary>
    public static string GetCurrentEditionText() => NormalizeEdition(GetCurrentEdition()) switch
    {
        "lite" => Loc.L("lite 版", "Lite"),
        "setup" => Loc.L("安装器版", "Installer"),
        "compat" => Loc.L("Windows 兼容版（CET 关闭）", "Windows compatibility (CET off)"),
        _ => Loc.L("完整版", "Full")
    };

    /// <summary>把任意形态文本规整为 full / lite / setup / compat 之一（未识别按完整版）。</summary>
    internal static string NormalizeEdition(string edition)
    {
        if (string.Equals(edition, "compat", StringComparison.OrdinalIgnoreCase)) return "compat";
        if (edition.Contains("lite", StringComparison.OrdinalIgnoreCase)) return "lite";
        if (IsSetupEdition(edition)) return "setup";
        return "full";
    }

    /// <summary>按资产名判断所属形态：安装器包 &gt; 兼容包 &gt; lite 包 &gt; 完整包。</summary>
    internal static string GetAssetEdition(string assetName)
    {
        if (IsSetupEdition(assetName)) return "setup";
        if (assetName.Contains("-compat", StringComparison.OrdinalIgnoreCase)) return "compat";
        if (assetName.Contains("lite", StringComparison.OrdinalIgnoreCase)) return "lite";
        return "full";
    }

    private static bool IsSetupEdition(string text) =>
        text.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("installer", StringComparison.OrdinalIgnoreCase);

    public static Version GetCurrentVersion() =>
        NormalizeVersion(typeof(UpdateChecker).Assembly.GetName().Version);

    public static string GetCurrentVersionText() => GetCurrentVersion().ToString(3);

    /// <summary>把缺位的 Build/Revision 归零，保证版本比较语义一致。</summary>
    internal static Version NormalizeVersion(Version? version)
    {
        if (version == null) return new Version(0, 0, 0, 0);
        return new Version(
            version.Major,
            version.Minor,
            Math.Max(version.Build, 0),
            Math.Max(version.Revision, 0));
    }
}
