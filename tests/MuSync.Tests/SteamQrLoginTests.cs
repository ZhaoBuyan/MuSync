using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MuSync.Utils;
using SteamKit2;
using Xunit;

namespace MuSync.Tests;

public class SteamQrAuthenticationTests
{
    [Theory]
    [InlineData("https://s.team/q/1/123456789", true)]
    [InlineData("https://S.TEAM/q/1/987654321", true)]
    [InlineData("http://s.team/q/1/123", false)]
    [InlineData("https://s.team.example.com/q/1/123", false)]
    [InlineData("https://attacker@s.team/q/1/123", false)]
    [InlineData("https://s.team:8443/q/1/123", false)]
    [InlineData("https://s.team/q/1/123#secret", false)]
    [InlineData("https://s.team/other", false)]
    [InlineData("file:///c:/example", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ChallengeMustBeAnOfficialHttpsQrLink(string? challenge, bool valid) =>
        Assert.Equal(valid, SteamQrCode.IsSteamChallenge(challenge));

    [Fact]
    public void QrImageRetainsQuietZoneAndFitsItsControl()
    {
        using var image = SteamQrCode.CreateBitmap("https://s.team/q/1/12345678901234567890");
        Assert.Equal(image.Width, image.Height);
        Assert.InRange(image.Width, 128, 224);
        var blackPixels = 0;
        for (var x = 0; x < image.Width; x++)
        {
            Assert.Equal(Color.White.ToArgb(), image.GetPixel(x, 0).ToArgb());
            Assert.Equal(Color.White.ToArgb(), image.GetPixel(0, x).ToArgb());
            Assert.Equal(Color.White.ToArgb(), image.GetPixel(x, image.Height - 1).ToArgb());
            Assert.Equal(Color.White.ToArgb(), image.GetPixel(image.Width - 1, x).ToArgb());
            for (var y = 0; y < image.Height; y++)
                if (image.GetPixel(x, y).ToArgb() == Color.Black.ToArgb()) blackPixels++;
        }
        Assert.True(blackPixels > 1000);
        Assert.Throws<ArgumentException>(() => SteamQrCode.CreateBitmap("https://example.com/login"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RememberChoiceControlsOnlyPersistedCredentials(bool remember)
    {
        var settings = new ConfigData { SteamUsername = "old", SteamRefreshToken = "old-token", SteamGuardData = "old-guard" };
        SteamSessionManager.ApplyQrCredentials(settings, "scanned-account", "new-token", null, remember);
        Assert.Equal("scanned-account", settings.SteamUsername);
        Assert.Equal(remember ? "new-token" : "", settings.SteamRefreshToken);
        Assert.Empty(settings.SteamGuardData);
    }

    [Fact]
    public async Task CancelledQrAttemptDoesNotStartAuthentication()
    {
        using var session = new SteamSessionManager();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.LoginWithQrAsync(_ => throw new Exception("Must not publish"), cancellation.Token));
    }

    [Fact]
    public async Task UninitializedQrAttemptReleasesTheSharedLoginGate()
    {
        using var session = new SteamSessionManager();
        Assert.False(await session.LoginWithQrAsync(_ => { }, CancellationToken.None));
        var gate = (SemaphoreSlim)typeof(SteamSessionManager).GetField("_loginGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        Assert.Equal(1, gate.CurrentCount);
        Assert.True(gate.Wait(0));
        try
        {
            Assert.False(await session.LoginWithQrAsync(_ => { }, CancellationToken.None));
            Assert.Equal(0, gate.CurrentCount);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task PostApprovalLogonWaitCanBeCancelled()
    {
        using var session = new SteamSessionManager();
        using var cancellation = new CancellationTokenSource();
        var method = typeof(SteamSessionManager).GetMethod("WaitForLogOnResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var wait = (Task)method.Invoke(session, [new SteamUser.LogOnDetails(), 60, cancellation.Token])!;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public void QrEncoderLicenseTravelsInsideTheSingleFileApplication()
    {
        using var stream = typeof(SteamQrCode).Assembly.GetManifestResourceStream("MuSync.Licenses.QRCoder-MIT");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var text = reader.ReadToEnd();
        Assert.Contains("MIT License", text);
        Assert.Contains("Raffael Herrmann", text);
        Assert.Contains("Shane Krueger", text);
    }
}

[Collection(LanguageSensitiveCollection.Name)]
public class SteamQrLoginFormTests
{
    private const string Challenge = "https://s.team/q/1/12345678901234567890";
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(SteamQrLoginForm form, string name) =>
        (T)typeof(SteamQrLoginForm).GetField(name, Fields)!.GetValue(form)!;

    private static void PumpUntil(Func<bool> condition)
    {
        var until = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Assert.True(condition(), "界面异步操作没有在限定时间内完成");
    }

    [Fact]
    public void RefreshCancelsOldPollAndIgnoresItsLateChallenge()
    {
        var session = new FakeSession();
        using var form = new SteamQrLoginForm(session, false);
        _ = form.Handle;
        var first = form.RefreshQrAsync();
        PumpUntil(() => session.Count == 1);
        Assert.False(session.RememberSession);
        session.Emit(0, Challenge);
        var picture = Field<PictureBox>(form, "_qrImage");
        PumpUntil(() => picture.Image != null);
        var oldImage = picture.Image!;
        var second = form.RefreshQrAsync();
        PumpUntil(() => session.Count == 2);
        Assert.True(session.Attempt(0).Token.IsCancellationRequested);
        Assert.Equal(1, session.MaxActive);
        Assert.Null(picture.Image);
        Assert.Throws<ArgumentException>(() => oldImage.Width);
        session.Emit(0, Challenge);
        Application.DoEvents();
        Assert.Null(picture.Image);
        session.Emit(1, Challenge);
        PumpUntil(() => picture.Image != null);
        form.Dispose();
        PumpUntil(() => first.IsCompleted && second.IsCompleted);
        Assert.True(session.Attempt(1).Token.IsCancellationRequested);
        Assert.False(form.LoginSucceeded);
    }

    [Fact]
    public void DisposeCancelsPollingAndReleasesTheQrImage()
    {
        var session = new FakeSession();
        var form = new SteamQrLoginForm(session, true);
        _ = form.Handle;
        var operation = form.RefreshQrAsync();
        PumpUntil(() => session.Count == 1);
        session.Emit(0, Challenge);
        var picture = Field<PictureBox>(form, "_qrImage");
        PumpUntil(() => picture.Image != null);
        var image = picture.Image!;
        form.Dispose();
        session.Emit(0, Challenge);
        PumpUntil(() => operation.IsCompleted);
        Assert.True(operation.IsCompletedSuccessfully);
        Assert.True(session.Attempt(0).Token.IsCancellationRequested);
        Assert.Throws<ArgumentException>(() => image.Width);
    }

    [Fact]
    public void FailedAttemptClearsTheChallengeAndAllowsRetry()
    {
        var session = new FakeSession { LoginError = "offline-test-failure" };
        using var form = new SteamQrLoginForm(session, true);
        _ = form.Handle;
        var operation = form.RefreshQrAsync();
        PumpUntil(() => session.Count == 1);
        session.Emit(0, Challenge);
        PumpUntil(() => Field<PictureBox>(form, "_qrImage").Image != null);
        session.Attempt(0).Result.SetResult(false);
        PumpUntil(() => operation.IsCompleted);
        Assert.Null(Field<PictureBox>(form, "_qrImage").Image);
        Assert.True(Field<Button>(form, "_refresh").Enabled);
        Assert.True(Field<CheckBox>(form, "_remember").Enabled);
        Assert.Equal("offline-test-failure", Field<Label>(form, "_status").Text);
        Assert.False(form.LoginSucceeded);
    }

    [Fact]
    public void ApprovalCompletesTheDialogSuccessfully()
    {
        var session = new FakeSession();
        using var form = new SteamQrLoginForm(session, true);
        _ = form.Handle;
        var operation = form.RefreshQrAsync();
        PumpUntil(() => session.Count == 1);
        session.Attempt(0).Result.SetResult(true);
        PumpUntil(() => operation.IsCompleted);
        Assert.True(form.LoginSucceeded);
        Assert.Equal(DialogResult.OK, form.DialogResult);
    }

    [Fact]
    public void BothLoginDialogsKeepTheirControlsWithinClientBounds()
    {
        using var qr = new SteamQrLoginForm(new FakeSession(), true);
        using var session = new SteamSessionManager();
        using var password = new SteamLoginForm(session);
        foreach (var form in new Form[] { qr, password })
        {
            _ = form.Handle;
            foreach (Control child in form.Controls)
            {
                Assert.True(child.Left >= 0 && child.Top >= 0);
                Assert.True(child.Right <= form.ClientSize.Width && child.Bottom <= form.ClientSize.Height,
                    $"{child.GetType().Name}: {child.Bounds} / {form.ClientSize}");
            }
        }
        var qrButton = (Button)typeof(SteamLoginForm).GetField("_btnQrLogin", Fields)!.GetValue(password)!;
        Assert.True(qrButton.Enabled);
    }

    private sealed class FakeSession : ISteamQrLoginSession
    {
        internal sealed record Pending(Action<string> Emit, CancellationToken Token, TaskCompletionSource<bool> Result);
        private readonly List<Pending> _attempts = [];
        private int _active;
        public int MaxActive { get; private set; }
        public bool IsLoggedOn => false;
        public bool RememberSession { get; set; }
        public string? LoginError { get; set; }
        public int Count { get { lock (_attempts) return _attempts.Count; } }
        public Pending Attempt(int index) { lock (_attempts) return _attempts[index]; }
        public void Emit(int index, string challenge) => Attempt(index).Emit(challenge);

        public async Task<bool> LoginWithQrAsync(Action<string> challengeChanged, CancellationToken cancellationToken)
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_attempts)
            {
                _active++;
                MaxActive = Math.Max(MaxActive, _active);
                _attempts.Add(new Pending(challengeChanged, cancellationToken, result));
            }
            try { return await result.Task.WaitAsync(cancellationToken); }
            finally { lock (_attempts) _active--; }
        }
    }
}
