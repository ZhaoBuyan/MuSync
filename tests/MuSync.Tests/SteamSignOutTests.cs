using System;
using System.Reflection;
using MuSync;
using Xunit;

namespace MuSync.Tests;

/// <summary>
/// 退出登录不应退出程序（2026-12-20 用户反馈）。
/// <para>
/// 以前设置页里确认「退出登录」后直接 Application.Exit()：只想换账号也得重开程序。
/// 现在清凭据 + 让会话下线（SignOut），程序继续运行，可以立刻重新登录。
/// </para>
/// </summary>
public class SteamSignOutTests
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void SignOut_ClearsLoggedOnState_AndDoesNotThrowWithoutAClient()
    {
        using var session = new SteamSessionManager();
        typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, true);

        session.SignOut();

        Assert.False(session.IsLoggedOn);
        Assert.Null(session.Username);
    }

    [Fact]
    public void SignOut_ClearsInMemoryToken_SoReconnectCannotLogBackIn()
    {
        using var session = new SteamSessionManager();
        typeof(SteamSessionManager).GetField("_inMemoryRefreshToken", Private)!.SetValue(session, "memory-token");
        typeof(SteamSessionManager).GetField("_reconnectPending", Private)!.SetValue(session, true);

        session.SignOut();

        Assert.Equal("", typeof(SteamSessionManager).GetField("_inMemoryRefreshToken", Private)!.GetValue(session));
        Assert.False((bool)typeof(SteamSessionManager).GetField("_reconnectPending", Private)!.GetValue(session)!);
    }
}
