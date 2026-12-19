using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MuSync.Utils;

namespace MuSync;

/// <summary>
/// 发现新版本提示窗：展示版本对比与更新日志，可下载更新包（下载后手动替换）或前往发布页。
/// 下载采用「临时文件 + 校验转正」策略，任何失败都不会破坏已有文件。
/// </summary>
internal sealed class UpdateForm : Form
{
    /// <summary>更新包下载状态（空闲 / 下载中 / 完成）。</summary>
    private enum DownloadState
    {
        Idle,
        Downloading,
        Done
    }

    private readonly UpdateChecker.UpdateInfo _info;
    private readonly UpdateChecker.UpdateAsset? _asset;
    private readonly bool _canAutoUpdate;
    private readonly Button _actionButton;
    private readonly Button _browserButton;
    private readonly ProgressBar _progressBar;
    private readonly Label _statusLabel;
    private string _packagePath = "";
    /// <summary>下载后的签名提示（为空表示无需提醒）；只在"没有数字签名"时非空。</summary>
    private string _signatureWarning = "";
    private CancellationTokenSource? _cts;
    private DownloadState _state = DownloadState.Idle;

    public UpdateForm(string currentVersion, UpdateChecker.UpdateInfo info)
    {
        Theme.BeginForm(this);
        _info = info;
        _asset = UpdateChecker.SelectAsset(info.Assets);
        // 一键更新仅限「安装器版 + 选中的包确为安装器包」；
        // 包缺失兜底可能选到其他形态，此时退回手动替换流程，避免把绿色包当安装器跑
        _canAutoUpdate = _asset != null &&
                         UpdateChecker.GetAssetEdition(_asset.Name) == "setup" &&
                         UpdateChecker.NormalizeEdition(UpdateChecker.GetCurrentEdition()) == "setup";

        Text = Loc.L("发现新版本", "Update available");
            // 用我们自己画的图标：否则标题栏会显示 WinForms 默认图标
            Icon = AppResource.Icon;
        Size = new Size(560, 490);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Font = new Font("Microsoft YaHei", 9);
        BackColor = Color.White;

        var title = new Label
        {
            AutoSize = true,
            Location = new Point(20, 18),
            Font = new Font("Microsoft YaHei", 12, FontStyle.Bold),
            Text = Loc.L($"MuSync {info.Tag} 已发布", $"MuSync {info.Tag} has been released")
        };
        var subtitle = new Label
        {
            AutoSize = true,
            Location = new Point(22, 54),
            ForeColor = Theme.Muted,
            Text = Loc.L($"当前版本 v{currentVersion} → 最新版本 {info.Version}", $"Current version v{currentVersion} → Latest version {info.Version}")
        };
        var logsBox = new TextBox
        {
            Location = new Point(20, 84),
            Size = new Size(505, 246),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(248, 248, 248),
            Text = string.IsNullOrWhiteSpace(info.Body)
                ? Loc.L("(本次更新暂无说明)", "(No release notes for this version)")
                : ReleaseNotes.ToPlainText(info.Body)
        };
        _progressBar = new CueProgressBar
        {
            Location = new Point(20, 340),
            Size = new Size(505, 16),
            Style = ProgressBarStyle.Continuous,
            Visible = false
        };
        _statusLabel = new Label
        {
            Location = new Point(20, 360),
            Size = new Size(505, 36),
            ForeColor = Theme.Muted
        };
        _actionButton = new CueButton
        {
            Text = Loc.L("下载更新", "Download update"),
            Location = new Point(385, 402),
            Size = new Size(140, 32),
            BackColor = Color.White
        };
        _actionButton.Click += ActionButton_Click;
        _browserButton = new CueButton
        {
            Text = Loc.L("在浏览器中打开", "Open in browser"),
            Location = new Point(217, 402),
            Size = new Size(160, 32),
            BackColor = Color.White
        };
        _browserButton.Click += (_, _) => OpenInBrowser();
        var closeButton = new CueButton
        {
            Text = Loc.L("稍后", "Later"),
            Location = new Point(109, 402),
            Size = new Size(100, 32),
            BackColor = Color.White
        };
        closeButton.Click += (_, _) => Close();

        // 更新说明是纯文本（TextBox 不能点链接）—— 在这里单独放一个可点击的赞助入口，
        // 指向 README 的「支持作者」一节（里面有赞赏码）。
        var supportLink = new LinkLabel
        {
            Name = "SupportLink",
            AutoSize = true,
            Text = Loc.L("❤ 喜欢 MuSync？欢迎赞助", "❤ Enjoying MuSync? Sponsor the author"),
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
        };
        supportLink.LinkClicked += (_, _) =>
        {
            if (!SafeUrl.TryOpenInBrowser(FeedbackLink.SupportUrl, out var error))
                Logger.Warn($"[Update] 无法打开赞助链接: {error?.Message}");
        };
        supportLink.Location = new Point(ClientSize.Width - 20 - supportLink.PreferredWidth, 22);

        Controls.AddRange(
            [title, subtitle, supportLink, logsBox, _progressBar, _statusLabel, _actionButton, _browserButton, closeButton]);
        AcceptButton = _actionButton;
        CancelButton = closeButton;
        ActiveControl = closeButton;
        Font = Theme.Body;
        Theme.Apply(this);
        Theme.PolishFields(this);
        logsBox.Font = Theme.Body;
        title.Font = Theme.Section;
        logsBox.Font = Theme.Body;
        Theme.Primary(_actionButton);
        Theme.EndForm(this);
        FormClosing += (_, _) => _cts?.Cancel();

        if (_asset == null)
        {
            _actionButton.Enabled = false;
            SetStatus(Loc.L("该版本未提供可直接下载的文件，请点「在浏览器中打开」手动下载。", "No direct download is available for this release. Use \"Open in browser\" to download it manually."), Theme.Warn);
        }
        else
        {
            // 磁盘上已有这个包：**必须重新校验**（大小 + 摘要 + 签名）。
            // 以前这里只比较大小就直接进入"可安装"，重新打开窗口会绕过签名拒绝与未签名警告。
            var verdict = UpdateDownloader.EvaluateCachedPackage(
                _asset, info.Version, out var existingPath, out var cachedWarning, out _);
            if (verdict == UpdateDownloader.CachedPackageVerdict.Usable)
            {
                _packagePath = existingPath;
                _signatureWarning = cachedWarning;
                SetDoneState(alreadyExisted: true);
            }
        }
    }

    private async void ActionButton_Click(object? sender, EventArgs e)
    {
        switch (_state)
        {
            case DownloadState.Idle:
                await StartDownloadAsync();
                break;
            case DownloadState.Downloading:
                _cts?.Cancel();
                break;
            case DownloadState.Done:
                if (!ConfirmUnsignedPackage()) return;
                if (_canAutoUpdate) RunInstaller();
                else ExitAndOpenFolders();
                break;
        }
    }

    /// <summary>
    /// 运行更新包之前的最后一道确认：包没有数字签名时，把"哈希校验防不了伪造"这件事讲清楚。
    /// <para>
    /// 放在这里而不是下载完成时，是因为这才是用户真正要执行的时刻；
    /// 下载完成时只在状态栏留一个短标记，避免两行状态栏被说明文字挤爆。
    /// </para>
    /// </summary>
    private bool ConfirmUnsignedPackage()
    {
        if (_signatureWarning.Length == 0) return true;
        var result = MessageBox.Show(
            this,
            _signatureWarning,
            Loc.L("这个更新包没有数字签名", "This update package is not digitally signed"),
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        return result == DialogResult.OK;
    }

    private async Task StartDownloadAsync()
    {
        if (_asset == null) return;
        if (UpdateDownloader.EvaluateCachedPackage(
                _asset, _info.Version, out var existing, out var existingWarning, out _) ==
            UpdateDownloader.CachedPackageVerdict.Usable)
        {
            _packagePath = existing;
            _signatureWarning = existingWarning;
            SetDoneState(alreadyExisted: true);
            return;
        }

        _cts = new CancellationTokenSource();
        _state = DownloadState.Downloading;
        _actionButton.Text = Loc.L("取消下载", "Cancel download");
        _browserButton.Enabled = false;
        _progressBar.Visible = true;
        _progressBar.Value = 0;
        SetStatus(Loc.L("正在连接下载服务器…", "Connecting to the download server..."), Theme.Muted);

        var progress = new Progress<UpdateDownloader.DownloadProgress>(OnDownloadProgress);
        var result = await UpdateDownloader.DownloadAsync(_asset, _info.Version, progress, _cts.Token);

        _cts.Dispose();
        _cts = null;
        if (IsDisposed) return;

        switch (result.Status)
        {
            case UpdateDownloader.DownloadStatus.Completed:
                _packagePath = result.FilePath;
                _signatureWarning = result.WarningMessage;
                SetDoneState(alreadyExisted: false);
                break;
            case UpdateDownloader.DownloadStatus.Canceled:
                ResetToIdle(Loc.L("已取消下载。", "Download canceled."));
                break;
            default:
                ResetToIdle(
                    Loc.L($"下载失败：{result.ErrorMessage}\n可重试，或点「在浏览器中打开」手动下载。", $"Download failed: {result.ErrorMessage}\nYou can retry, or use \"Open in browser\" to download manually."),
                    Color.Firebrick);
                break;
        }
    }

    private void OnDownloadProgress(UpdateDownloader.DownloadProgress progress)
    {
        if (IsDisposed || Disposing || _state != DownloadState.Downloading) return;
        var percent = progress.Total > 0
            ? (int)Math.Clamp(progress.Received * 100 / progress.Total, 0, 100)
            : 0;
        _progressBar.Value = percent;
        var receivedMb = progress.Received / 1048576.0;
        var totalMb = progress.Total / 1048576.0;
        _statusLabel.Text = progress.Total > 0
            ? Loc.L($"正在下载… {percent}%（{receivedMb:F1} / {totalMb:F1} MB）", $"Downloading... {percent}% ({receivedMb:F1} / {totalMb:F1} MB)")
            : Loc.L($"正在下载… {receivedMb:F1} MB", $"Downloading... {receivedMb:F1} MB");
        _statusLabel.ForeColor = Theme.Muted;
    }

    private void ResetToIdle(string status, Color? color = null)
    {
        _state = DownloadState.Idle;
        _actionButton.Text = Loc.L("下载更新", "Download update");
        _actionButton.Enabled = true;
        _browserButton.Enabled = true;
        _progressBar.Visible = false;
        SetStatus(status, color ?? Theme.Muted);
    }

    private void SetDoneState(bool alreadyExisted)
    {
        _state = DownloadState.Done;
        _actionButton.Text = _canAutoUpdate ? Loc.L("立即更新", "Update now") : Loc.L("退出并打开文件夹", "Exit and open folder");
        _actionButton.Enabled = true;
        _browserButton.Enabled = true;
        _progressBar.Visible = false;
        var prefix = alreadyExisted ? Loc.L("更新包已在本地：", "Saved locally: ") : Loc.L("已下载：", "Downloaded: ");
        var actionHint = _canAutoUpdate
            ? Loc.L("点「立即更新」→ 自动安装新版本，完成后自动重启。", "Update now installs the new version, then restarts MuSync.")
            : Loc.L("点「退出并打开文件夹」→ 拖过去替换旧程序即可。", "Exit, then replace the old app with the downloaded file.");
        var text = $"{prefix}{Path.GetFileName(_packagePath)}\n{actionHint}";
        if (_signatureWarning.Length > 0)
        {
            // 状态栏只有两行，放不下完整说明：这里只标一个醒目的短标记，
            // 完整说明留到"真正要运行更新包之前"再弹一次确认（见 ConfirmUnsignedPackage）。
            text = $"{prefix}{Path.GetFileName(_packagePath)}{Loc.L("（未数字签名）", " (not digitally signed)")}\n{actionHint}";
            SetStatus(text, Theme.Warn);
            return;
        }
        SetStatus(text, Theme.Ink);
    }

    private void SetStatus(string text, Color color)
    {
        _statusLabel.Text = text;
        _statusLabel.ForeColor = color;
    }

    /// <summary>安装器版：静默运行已下载的新版安装器；本程序退出后由安装器完成升级并自动重启。</summary>
    private void RunInstaller()
    {
        if (_packagePath.Length == 0) return;
        var result = MessageBox.Show(
            this,
            Loc.L("MuSync 将退出，并静默安装新版本。\n安装完成后会自动重新启动，无需其他操作。", "MuSync will exit and install the new version silently.\nIt will restart automatically when finished — no further action needed."),
            Loc.L("立即更新", "Update now"),
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question);
        if (result != DialogResult.OK) return;
        try
        {
            using var installer = Process.Start(new ProcessStartInfo(
                // 不带 /SUPPRESSMSGBOXES：安装失败时弹出错误框，避免“程序退出后无任何提示”
                _packagePath, InstallerArguments)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_packagePath) ?? ""
            }) ?? throw new InvalidOperationException(Loc.L("安装器未启动", "The installer did not start"));
            Logger.Info("[Update] 已启动安装器，程序即将退出");
            Application.Exit();
        }
        catch (Exception ex)
        {
            Logger.Error($"[Update] 启动安装器失败: {ex.Message}");
            MessageBox.Show(
                this,
                Loc.L($"启动安装器失败：{ex.Message}\n\n也可以点「在浏览器中打开」手动下载安装。", $"Failed to launch the installer: {ex.Message}\n\nYou can also use \"Open in browser\" to download it manually."),
                Loc.L("更新失败", "Update failed"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    internal const string InstallerArguments = "/SP- /VERYSILENT /NORESTART /MUSYNCUPDATE=1 /LOG";

    /// <summary>二次确认后：打开新旧两个文件夹，然后退出程序，让用户直接做替换。</summary>
    private void ExitAndOpenFolders()
    {
        var result = MessageBox.Show(
            this,
            Loc.L("MuSync 将退出，并打开新包与程序所在的两个文件夹。\n替换完成后，双击新版程序即可继续使用。", "MuSync will exit and open two folders: the new package and the current app.\nAfter replacing the file, double-click the new version to continue."),
            Loc.L("退出并替换", "Exit & replace"),
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question);
        if (result != DialogResult.OK) return;
        OpenContainingFolder();
        Logger.Info("[Update] 用户选择退出并打开替换文件夹");
        Application.Exit();
    }

    /// <summary>同时打开「新包所在文件夹」和「当前程序所在文件夹」（各自选中文件），方便拖拽替换。</summary>
    private void OpenContainingFolder()
    {
        var packageDir = Path.GetDirectoryName(_packagePath) ?? "";
        OpenAndSelect(_packagePath);
        var currentExe = Environment.ProcessPath ?? "";
        var currentDir = Path.GetDirectoryName(currentExe) ?? "";
        // 新包与当前程序同目录时只开一个窗口
        if (currentExe.Length > 0 &&
            !string.Equals(currentDir, packageDir, StringComparison.OrdinalIgnoreCase))
        {
            OpenAndSelect(currentExe);
        }
    }

    /// <summary>在资源管理器中打开并选中指定文件；文件不存在时退回打开其所在目录。</summary>
    private static void OpenAndSelect(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Update] 打开文件夹失败: {ex.Message}");
        }
    }

    private void OpenInBrowser()
    {
        try
        {
            if (!SafeUrl.TryOpenInBrowser(_info.Url, out _))
            {
                Logger.Warn($"[Update] 拒绝打开非 http(s) 的更新地址: {_info.Url}");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Update] 打开发布页失败: {ex.Message}");
        }
    }
}
