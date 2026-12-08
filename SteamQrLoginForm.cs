using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MuSync.Utils;

namespace MuSync;

/// <summary>手机扫码登录：刷新前取消旧轮询，窗口关闭后不再接收挑战或保存登录结果。</summary>
internal sealed class SteamQrLoginForm : Form
{
    private readonly ISteamQrLoginSession _session;
    private readonly PictureBox _qrImage;
    private readonly Label _status;
    private readonly CheckBox _remember;
    private readonly Button _refresh;
    private CancellationTokenSource? _attemptCancellation;
    private Task _attemptTask = Task.CompletedTask;
    private int _generation;

    public bool LoginSucceeded { get; private set; }
    internal bool RememberSession => _remember.Checked;

    internal SteamQrLoginForm(ISteamQrLoginSession session, bool rememberSession)
    {
        _session = session;
        Theme.BeginForm(this);
        Text = Loc.L("Steam 扫码登录", "Steam QR sign-in");
        Icon = AppResource.Icon;
        ClientSize = new Size(400, 464);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Font = Theme.Body;

        var title = new Label { Text = Loc.L("用 Steam 手机应用扫码", "Scan with the Steam mobile app"),
            Bounds = new Rectangle(24, 20, 352, 36), Font = Theme.Heading };
        _qrImage = new PictureBox { Bounds = new Rectangle(88, 64, 224, 224),
            SizeMode = PictureBoxSizeMode.CenterImage, BackColor = Color.White,
            AccessibleName = Loc.L("Steam 登录二维码", "Steam sign-in QR code") };
        _status = new Label { Bounds = new Rectangle(24, 300, 352, 56), ForeColor = Theme.Muted };
        _remember = new CheckBox { Text = Loc.L("记住我（下次自动登录）", "Remember me (auto sign-in next time)"),
            Location = new Point(24, 364), AutoSize = true, Checked = rememberSession };
        var cancel = new CueButton { Text = Loc.L("取消", "Cancel"), Bounds = new Rectangle(144, 408, 104, 32),
            DialogResult = DialogResult.Cancel };
        _refresh = new CueButton { Text = Loc.L("刷新二维码", "Refresh QR code"), Bounds = new Rectangle(256, 408, 120, 32) };
        _refresh.Click += async (_, _) => await RefreshQrAsync();
        Controls.AddRange([title, _qrImage, _status, _remember, cancel, _refresh]);
        CancelButton = cancel;
        Theme.Apply(this);
        Theme.Primary(_refresh);
        _qrImage.BackColor = Color.White;
        Theme.EndForm(this);

        Shown += async (_, _) => await RefreshQrAsync();
        FormClosing += (_, _) => CancelPendingAttempt();
    }

    internal async Task RefreshQrAsync()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        CancelPendingAttempt();
        var generation = _generation;
        _refresh.Enabled = false;
        _remember.Enabled = false;
        SetStatus(Loc.L("正在获取二维码…", "Getting a QR code..."), false);
        // 等旧会话释放登录锁后才申请新挑战，连续刷新也只允许最后一次请求继续。
        await _attemptTask;
        if (!IsCurrent(generation)) return;
        if (_session.IsLoggedOn) { CompleteWithSuccess(); return; }
        var cancellation = new CancellationTokenSource();
        _attemptCancellation = cancellation;
        _session.RememberSession = _remember.Checked;
        _attemptTask = RunAttemptAsync(generation, cancellation);
        await _attemptTask;
    }

    private async Task RunAttemptAsync(int generation, CancellationTokenSource cancellation)
    {
        try
        {
            var success = await Task.Run(() => _session.LoginWithQrAsync(
                challenge => QueueChallenge(challenge, generation), cancellation.Token), cancellation.Token);
            if (!IsCurrent(generation) || cancellation.IsCancellationRequested) return;
            if (success) CompleteWithSuccess();
            else
            {
                ClearQrImage();
                SetStatus(_session.LoginError ?? Loc.L("扫码登录未完成，请刷新重试。", "QR sign-in did not finish. Refresh to try again."), true);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // 挑战链接和令牌不能进入日志；只记录异常类型。
            Logger.Warn($"[Steam QR] 窗口登录流程失败（{ex.GetType().Name}）");
            if (IsCurrent(generation))
            {
                ClearQrImage();
                SetStatus(Loc.L("无法完成扫码登录，请刷新重试。", "Could not complete QR sign-in. Please refresh."), true);
            }
        }
        finally
        {
            if (ReferenceEquals(_attemptCancellation, cancellation)) _attemptCancellation = null;
            cancellation.Dispose();
            if (IsCurrent(generation))
            {
                _refresh.Enabled = true;
                _remember.Enabled = true;
            }
        }
    }

    private void QueueChallenge(string challenge, int generation)
    {
        if (!IsCurrent(generation)) return;
        try { BeginInvoke((Action)(() => ShowChallenge(challenge, generation))); }
        catch (InvalidOperationException) { }
    }

    private void ShowChallenge(string challenge, int generation)
    {
        if (!IsCurrent(generation) || _attemptCancellation?.IsCancellationRequested != false) return;
        try
        {
            var image = SteamQrCode.CreateBitmap(challenge, _qrImage.ClientSize.Width);
            ClearQrImage();
            _qrImage.Image = image;
            _refresh.Enabled = true;
            SetStatus(Loc.L("打开 Steam 手机应用 → Steam 令牌 → 扫描二维码，核对设备后确认登录。",
                "Open the Steam mobile app → Steam Guard → Scan QR code. Check the device, then approve sign-in."), false);
        }
        catch (Exception ex)
        {
            _attemptCancellation?.Cancel();
            ClearQrImage();
            SetStatus(Loc.L("无法显示二维码，请刷新重试。", "Could not display the QR code. Please refresh."), true);
            Logger.Warn($"[Steam QR] 二维码渲染失败（{ex.GetType().Name}）");
        }
    }

    private bool IsCurrent(int generation) =>
        generation == _generation && !IsDisposed && !Disposing && IsHandleCreated;

    private void SetStatus(string text, bool error)
    {
        _status.Text = text;
        _status.ForeColor = error ? Theme.OnAir : Theme.Muted;
    }

    private void CompleteWithSuccess()
    {
        LoginSucceeded = true;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelPendingAttempt()
    {
        _generation++;
        _attemptCancellation?.Cancel();
        ClearQrImage();
    }

    private void ClearQrImage()
    {
        var image = _qrImage.Image;
        _qrImage.Image = null;
        image?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelPendingAttempt();
        base.Dispose(disposing);
    }
}
