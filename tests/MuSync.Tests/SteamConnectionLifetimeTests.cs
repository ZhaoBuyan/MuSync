using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using Xunit;

namespace MuSync.Tests;

public class SteamConnectionLifetimeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(SteamSessionManager session, string name) =>
        (T)typeof(SteamSessionManager).GetField(name, Private)!.GetValue(session)!;
    private static void Initialize(SteamSessionManager session, ProtocolTypes protocol) =>
        typeof(SteamSessionManager).GetMethod("InitializeClient", Private)!.Invoke(session, [protocol]);
    private sealed class Marker : CallbackMsg;

    [Fact]
    public async Task ReplacingAnIdleClientDoesNotStrandTheCallbackPump()
    {
        using var session = new SteamSessionManager();
        typeof(SteamSessionManager).GetField("_isRunning", Private)!.SetValue(session, true);
        Initialize(session, ProtocolTypes.Tcp);
        // 兼容旧实现的启动入口，确保反向验证真正运行旧回调循环，而非因未启动而失败。
        if (Field<Task?>(session, "_callbackTask") == null)
        {
            var token = Field<CancellationTokenSource>(session, "_cts").Token;
            var pump = Task.Run(() => typeof(SteamSessionManager).GetMethod("CallbackLoop", Private)!.Invoke(session, [token]));
            typeof(SteamSessionManager).GetField("_callbackTask", Private)!.SetValue(session, pump);
        }
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Field<CallbackManager>(session, "_callbackManager").Subscribe<Marker>(_ => firstSeen.TrySetResult());
        Field<SteamClient>(session, "_steamClient").PostCallback(new Marker());
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100); // 旧队列已空，循环正在无限等待；不创建任何网络连接。

        Initialize(session, ProtocolTypes.WebSocket);
        var secondSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Field<CallbackManager>(session, "_callbackManager").Subscribe<Marker>(_ => secondSeen.TrySetResult());
        Field<SteamClient>(session, "_steamClient").PostCallback(new Marker());
        await secondSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RetiredClientCannotClearTheNewSessionsLoginState()
    {
        using var session = new SteamSessionManager();
        Initialize(session, ProtocolTypes.Tcp);
        var oldClient = Field<SteamClient>(session, "_steamClient");
        var oldManager = Field<CallbackManager>(session, "_callbackManager");
        Initialize(session, ProtocolTypes.WebSocket);
        typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, true);
        var disconnected = (SteamClient.DisconnectedCallback)Activator.CreateInstance(
            typeof(SteamClient.DisconnectedCallback), Private | BindingFlags.Public, null, [true], null)!;
        oldClient.PostCallback(disconnected);
        while (oldManager.RunCallbacks()) { }
        Assert.True(session.IsLoggedOn);
        typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, false);
    }

    [Fact]
    public async Task ANewClientsSuccessCannotCompleteAnOldLoginWait()
    {
        using var session = new SteamSessionManager();
        Initialize(session, ProtocolTypes.Tcp);
        var method = typeof(SteamSessionManager).GetMethod("WaitForLogOnResultAsync", Private)!;
        var wait = (Task)method.Invoke(session, [new SteamUser.LogOnDetails(), 20, CancellationToken.None])!;
        Initialize(session, ProtocolTypes.WebSocket);
        typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, true);
        try
        {
            await wait.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("NetworkLost", wait.GetType().GetProperty("Result")!.GetValue(wait)!.ToString());
        }
        finally { typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, false); }
    }

    [Fact]
    public async Task ConcurrentReconnectRequestsStartOneLoop()
    {
        using var session = new SteamSessionManager();
        typeof(SteamSessionManager).GetField("_isRunning", Private)!.SetValue(session, true);
        Initialize(session, ProtocolTypes.Tcp);
        var start = typeof(SteamSessionManager).GetMethod("StartReconnectLoop", Private)!;
        var calls = new Task[20];
        for (var i = 0; i < calls.Length; i++) calls[i] = Task.Run(() => start.Invoke(session, null));
        await Task.WhenAll(calls);
        Assert.Equal(1, Field<int>(session, "_reconnectGeneration"));
    }

    [Fact]
    public async Task RequestedCmHopKeepsItsOwnLoginWaitAlive()
    {
        using var session = new SteamSessionManager();
        Initialize(session, ProtocolTypes.Tcp);
        var details = new SteamUser.LogOnDetails();
        typeof(SteamSessionManager).GetField("_lastLogOnDetails", Private)!.SetValue(session, details);
        typeof(SteamSessionManager).GetField("_cmRetryDetails", Private)!.SetValue(session, details);
        typeof(SteamSessionManager).GetField("_cmRetryScheduled", Private)!.SetValue(session, 1);
        var wait = (Task)typeof(SteamSessionManager).GetMethod("WaitForLogOnResultAsync", Private)!.Invoke(session, [details, 20, CancellationToken.None])!;
        var version = typeof(SteamSessionManager).GetField("_connectionVersion", Private)!;
        version.SetValue(session, (int)version.GetValue(session)! + 1);
        await Task.Delay(1100);
        Assert.False(wait.IsCompleted);
        typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, true);
        typeof(SteamSessionManager).GetField("_cmRetryScheduled", Private)!.SetValue(session, 0);
        try
        {
            await wait.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("Success", wait.GetType().GetProperty("Result")!.GetValue(wait)!.ToString());
        }
        finally { typeof(SteamSessionManager).GetProperty(nameof(SteamSessionManager.IsLoggedOn))!.SetValue(session, false); }
    }

    [Fact]
    public async Task RepeatedReplacementsRetireEveryOldPump()
    {
        using var session = new SteamSessionManager();
        Initialize(session, ProtocolTypes.Tcp);
        for (var i = 0; i < 20; i++)
        {
            var oldPump = Field<Task>(session, "_callbackTask");
            Initialize(session, i % 2 == 0 ? ProtocolTypes.WebSocket : ProtocolTypes.Tcp);
            await oldPump.WaitAsync(TimeSpan.FromSeconds(2));
        }
        var currentPump = Field<Task>(session, "_callbackTask");
        Assert.False(currentPump.IsCompleted);
    }
}
