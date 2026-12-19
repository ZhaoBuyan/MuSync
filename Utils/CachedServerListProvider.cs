using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SteamKit2.Discovery;

namespace MuSync.Utils;

/// <summary>
/// 服务器列表提供者的包装：**报告"刚刷新过"，从而彻底绕开 Steam Directory（api.steampowered.com）**。
/// <para>
/// 为什么需要（2026-11-11 实测）：本机网络里 <c>api.steampowered.com:443</c> 不可达。
/// SteamKit 在每次 <c>Connect()</c> 前会检查 <see cref="IServerListProvider.LastServerListRefresh"/>，
/// 判定列表"过期"就去 Steam Directory 拉新列表 —— 那次 HTTP 请求在本机会一直等到超时，
/// 于是每次连接尝试都白白烧掉十几二十秒，还刷出一串 HttpRequestException 与"未观察任务异常"。
/// 日志表现就是"连接很慢"：单次尝试 15~25 秒、退避后重试，几分钟才连上。
/// </para>
/// <para>
/// 做法：缓存文件里的 CM 列表仍然照常读取（<see cref="FileStorageServerListProvider"/> 负责解析），
/// 但只要**读到非空列表**，就把刷新时间报告为"现在"，SteamKit 便不再去碰那个不可达的端点。
/// 列表需要更新时：删除 <c>%LocalAppData%\MuSync\cm-serverlist.json</c> 即可，
/// 下次启动会重新从目录服务拉取（网络可达时）。
/// </para>
/// </summary>
internal sealed class CachedServerListProvider : IServerListProvider
{
    private readonly IServerListProvider _inner;

    /// <summary>最近一次我们亲眼读到非空列表的时刻（仅在内存里，不写盘）。</summary>
    private DateTime _servedAt = DateTime.MinValue;

    private readonly CmReachabilityProbe? _probe;

    /// <summary>
    /// 本地缓存是否非空（由调用方检查文件，避免在 SteamKit 第一次 Fetch 之前就把它当成"过期"）。
    /// <para>
    /// 为什么需要（2026-12-20 实测）：SteamKit 在做第一次 Fetch 之前就会读 <see cref="LastServerListRefresh"/>，
    /// 若那份缓存的写入时间已超过 7 天（ServerListBeforeRefreshTimeSpan），它就去拉 Steam Directory ——
    /// 本机这次每次花了 88 秒。以前这个包装只在**Fetch 过之后**才报"刚刷新"，跨 7 天后就挡不住了。
    /// </para>
    /// </summary>
    private readonly Func<bool>? _hasCachedServers;

    public CachedServerListProvider(IServerListProvider inner, CmReachabilityProbe? probe = null,
        Func<bool>? hasCachedServers = null)
    {
        _inner = inner;
        _probe = probe;
        _hasCachedServers = hasCachedServers;
    }

    /// <summary>
    /// 列表非空时报告"刚刚刷新"，阻止 SteamKit 去连不可达的 Steam Directory；
    /// 列表为空（首次运行 / 缓存损坏）时如实返回，让它按原逻辑去拉取。
    /// </summary>
    public DateTime LastServerListRefresh
    {
        get
        {
            if (_servedAt != DateTime.MinValue) return _servedAt;
            // 还没 Fetch 过：只要本地缓存文件非空，就先当它"刚刷新"。
            // 否则 SteamKit 会在首次 Fetch 前先看到那份旧文件的写入时间（>7 天），转而去等 Steam Directory。
            if (_hasCachedServers != null)
            {
                bool hasCache;
                try { hasCache = _hasCachedServers(); }
                catch { hasCache = false; }   // SteamKit 在连接路径上直接读这个属性，不能让它抛
                if (hasCache)
                {
                    _servedAt = DateTime.UtcNow;
                    return _servedAt;
                }
            }
            return _inner.LastServerListRefresh;
        }
    }

    public async Task<IEnumerable<ServerRecord>> FetchServerListAsync()
    {
        var servers = await _inner.FetchServerListAsync().ConfigureAwait(false);
        var list = servers as IList<ServerRecord> ?? new List<ServerRecord>(servers);
        if (list.Count > 0) _servedAt = DateTime.UtcNow;
        // 有探测器时先挑"连得上"的排前面：SteamKit 每次只试一个，挑到被墙的要等满连接超时
        if (_probe != null && list.Count > 1)
        {
            try
            {
                return await _probe.OrderAsync(list).ConfigureAwait(false);
            }
            catch
            {
                // 探测失败不该影响连接：退回原顺序（探测结果只是优化，不是必需）
            }
        }
        return list;
    }

    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints) =>
        _inner.UpdateServerListAsync(endpoints);
}
