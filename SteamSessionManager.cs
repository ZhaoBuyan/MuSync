using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using MuSync.Utils;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;
using SteamKit2.Discovery;
namespace MuSync;
/// <summary>Steam 会话管理：连接、登录（令牌 / Guard 验证码）、断线重连与服务器切换。</summary>
internal class SteamSessionManager : IDisposable, ISteamQrLoginSession
{
    // 断线自动重连：初始退避 5 秒，翻倍至上限 60 秒
    private const int ReconnectInitialDelaySeconds = 5;
    private const int ReconnectMaxDelaySeconds = 60;
    // 服务器要求更换节点（TryAnotherCM）时的自动重试上限
    private const int MaxCmRetries = 4;
    private int _cmRetryCount;
    // 启动后若长时间未连上 Steam（如开机时网络未就绪），进入自动重连的等待时间
    private const int FirstConnectWatchdogDelaySeconds = 20;

    private SteamClient? _steamClient;
    private volatile CallbackManager? _callbackManager;
    private ProtocolTypes _currentProtocol = ProtocolTypes.Tcp;
    private SteamUser? _steamUser;
    private SteamFriends? _steamFriends;
    private readonly CancellationTokenSource _cts = new();
    private Task? _callbackTask;
    private CancellationTokenSource? _callbackCancellation;
    private readonly object _clientLock = new();
    private Task? _connectTask;
    private TaskCompletionSource<bool>? _connectionAttempt;
    private SteamClient? _connectingClient;
    private int _connectionVersion;
    private DateTime _connectedSinceUtc = DateTime.MinValue;
    private int _rapidDisconnects;
    private int _cmRetryScheduled;
    private SteamUser.LogOnDetails? _cmRetryDetails;
    private bool _isRunning;
    private string _currentGameName = string.Empty;
    private SteamID? _selfSteamId;
    private readonly ManualResetEventSlim _connectedEvent = new(false);
    private volatile bool _reconnectLoopRunning;
    private volatile bool _reconnectPending;

    /// <summary>重连代际：监督者重建时递增，旧循环据此自行退出（避免两轮循环互相干扰）。</summary>
    private int _reconnectGeneration;

    /// <summary>重连循环最近一次活动（每轮开始连接前刷新）；监督者据此判断"卡死"。</summary>
    private DateTime _reconnectActivityUtc = DateTime.MinValue;

    /// <summary>CM 可达性探测（跨客户端实例共用：结果缓存 10 分钟）。</summary>
    private static readonly MuSync.Utils.CmReachabilityProbe _cmProbe = new();

    /// <summary>每次 Connect 调用的等待上限：WebSocket 回退后它可能长时间不返回。</summary>
    private const int ConnectTimeoutSeconds = 12;

    /// <summary>
    /// 令牌登录等待结果的轮询次数（每次 500ms）：60 次 = 30 秒。
    /// <para>
    /// 以前是 360 次 = 180 秒。实测（2026-11-09）：直连 CM 能连上、但认证包回不来时，
    /// 一次尝试会干等整整 3 分钟，三轮下来就是 9 分钟"毫无反应"；而正常登录 1~2 秒就返回。
    /// 30 秒足够区分"网络慢"和"这条线路不通"，把等待时间还给用户。
    /// </para>
    /// </summary>
    internal const int TokenLogonWaitPollsFirst = 20;    // 首次 10 秒：覆盖 96% 的登录（历史中位 0.82 秒）
    internal const int TokenLogonWaitPollsRetry = 60;    // 重试 30 秒：慢但能通的线路还有机会自己成功

    /// <summary>令牌登录超时的连续次数：达到 2 次才换线路，避免一次抖动就拆连接。</summary>
    private int _authTimeouts;

    /// <summary>监督者检查间隔。</summary>
    private const int SupervisorIntervalSeconds = 30;

    public bool IsConnected => _steamClient?.IsConnected ?? false;

    /// <summary>当前连接协议（TCP / WebSocket），供诊断信息展示。</summary>
    public string ConnectionProtocolText => _currentProtocol switch
    {
        ProtocolTypes.WebSocket => "WebSocket",
        ProtocolTypes.Tcp => "TCP",
        _ => _currentProtocol.ToString()
    };
    public bool IsLoggedOn { get; private set; }
    public bool IsRealGameActive { get; private set; }
    /// <summary>手动登录成功后是否保存 refresh token（用于下次自动登录）；不保存则每次启动需手动登录。</summary>
    public bool RememberSession { get; set; } = true;
    public string? Username { get; private set; }
    public string? LoginError { get; private set; }
    /// <summary>最近一次 LogOn 结果的原始错误码（用于 TryAnotherCM 等分支判定）。</summary>
    private EResult? _lastLogOnResult;
    // 随机会话 ID：避免快速重启时新旧实例使用同一 LoginID 导致会话互踩
    private readonly uint _loginId = (uint)Random.Shared.Next(1000, 900000);
    private SteamUser.LogOnDetails? _lastLogOnDetails;
    public event Action<bool>? OnSteamGuardRequired;

    /// <summary>登录成功（含断线重连后的令牌重登）。用于触发状态重推。</summary>
    public event Action? OnLoginSucceeded;

    /// <summary>
    /// 令牌登录互斥：同一时刻只允许一个登录流程在跑。
    /// 登录有多个调用方（启动流程、断线重连后的自动重登、登录窗口的自动登录），
    /// 并发发起会让同一账号的多个 LogOn 互相顶替（服务器回 <c>LogonSessionReplaced</c>），
    /// 表现为「刚登录成功又立刻断开」。
    /// </summary>
    private readonly SemaphoreSlim _loginGate = new(1, 1);

    /// <summary>是否已经有一条"临时失败后的认证重试链"在跑（0/1，防止叠加）。</summary>
    private int _authRetryScheduled;

    /// <summary>
    /// **只在本次运行内**有效的刷新令牌（不写磁盘）。
    /// <para>
    /// 用来把两件事分开：「是否记住到下次启动」与「本次运行期间断线后能不能自动重登」。
    /// 以前不勾「记住我」时会把令牌直接清空，连当前进程内的断线恢复也一起没了 ——
    /// 用户的理解是"不保存到下次启动"，不是"这次断了也别自动连回去"。
    /// 显式注销、凭据被明确拒绝或程序退出时清空。
    /// </para>
    /// </summary>
    private string _inMemoryRefreshToken = "";

    /// <summary>
    /// 最近一次令牌登录是否**被服务器明确拒绝**（令牌失效这类，重试没有意义，必须让用户重新登录）。
    /// <para>
    /// ⚠️ 这是「要不要弹登录窗」的判据，不能只看 <see cref="LoginWithTokenAsync"/> 的返回值：
    /// 断网 / 超时（NetworkLost、Timeout）它也返回 false，但那属于程序内可自愈的失败，
    /// 自带的重连循环几秒后就会自己登录成功 —— 此时弹窗会「抢跑」。
    /// （实际表现：弹窗弹出后 2 秒，后台往往就自己登录成功了，窗口却还杵在屏幕上）
    /// </para>
    /// </summary>
    public bool TokenLoginRejected { get; private set; }
    private TaskCompletionSource<string>? _guardCodeTcs;

    public void Start()
    {
        if (_isRunning) return;
        _isRunning = true;
        InitializeClient(ProtocolTypes.Tcp);
        _ = ConnectWithTimeoutAsync();
        Debug.WriteLine("[SteamSession] 正在连接到 Steam...");
        StartFirstConnectWatchdog();
        StartReconnectSupervisor();
    }

    /// <summary>初始化连接客户端（TCP 或 WebSocket 协议）。切换协议时重建客户端与回调订阅。</summary>
    private void InitializeClient(ProtocolTypes protocol)
    {
        lock (_clientLock)
        {
            if (_cts.IsCancellationRequested) return;
            // 每个客户端有独立的等待队列。只替换字段无法唤醒正在旧队列上等待的循环。
            var oldCancellation = _callbackCancellation;
            var oldPump = _callbackTask;
            oldCancellation?.Cancel();
            if (oldCancellation != null && oldPump != null)
                _ = oldPump.ContinueWith(_ => oldCancellation.Dispose(), TaskScheduler.Default);
            var oldClient = _steamClient;
            _steamClient = null;
            _connectionAttempt?.TrySetCanceled();
            try
            {
                oldClient?.Disconnect();
            }
            catch
            {
                // 旧客户端可能处于任意状态，忽略清理异常
            }
            _currentProtocol = protocol;
            var configuration = SteamConfiguration.Create(builder =>
            {
                builder.WithProtocolTypes(protocol);
                // 持久化服务器列表：api.steampowered.com 不可达时仍可用缓存列表直连 CM
                var serverListCachePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MuSync", "cm-serverlist.json");
                // 包一层：读到非空缓存时报告"刚刷新过"，避免每次 Connect 都去撞不可达的 Steam Directory
                builder.WithServerListProvider(new MuSync.Utils.CachedServerListProvider(
                    new FileStorageServerListProvider(serverListCachePath), _cmProbe,
                    // 缓存文件非空 → 首次 Fetch 之前也报"刚刷新"，别让 7 天过期的文件时间戳把连接拖去等 Steam Directory
                    () => { try { var info = new FileInfo(serverListCachePath); return info.Exists && info.Length > 0; } catch { return false; } }));
            });
            _steamClient = new SteamClient(configuration);
            var client = _steamClient;
            var callbackManager = new CallbackManager(client);
            _callbackManager = callbackManager;
            _steamUser = _steamClient.GetHandler<SteamUser>()!;
            _steamFriends = _steamClient.GetHandler<SteamFriends>()!;
            SubscribeCurrent<SteamClient.ConnectedCallback>(OnConnected);
            SubscribeCurrent<SteamClient.DisconnectedCallback>(OnDisconnected);
            SubscribeCurrent<SteamUser.LoggedOnCallback>(OnLoggedOn);
            SubscribeCurrent<SteamUser.LoggedOffCallback>(OnLoggedOff);
            SubscribeCurrent<SteamFriends.PersonaStateCallback>(OnPersonaState);
            void SubscribeCurrent<T>(Action<T> action) where T : CallbackMsg =>
                callbackManager.Subscribe<T>(callback =>
                {
                    // 检查与状态更新在同一锁内，旧客户端的迟到回调不能注销新会话。
                    lock (_clientLock)
                        if (ReferenceEquals(client, _steamClient) && !_cts.IsCancellationRequested) action(callback);
                });
            IsLoggedOn = false;
            _selfSteamId = null;
            _lastLogOnDetails = null;
            _lastLogOnResult = null;
            _currentGameName = string.Empty;
            _connectedSinceUtc = DateTime.MinValue;
            Interlocked.Increment(ref _connectionVersion);
            _connectedEvent.Reset();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _callbackCancellation = cancellation;
            _callbackTask = Task.Run(() => CallbackLoopAsync(callbackManager, cancellation.Token));
            Logger.Info($"[SteamSession] 连接客户端已就绪（协议：{protocol}）");
        }
    }

    /// <summary>连续连接失败时在两个协议之间来回切换（TCP ⇄ WebSocket），避免单向回退把用户锁死在一侧。</summary>
    private bool TrySwitchProtocolIfNeeded()
    {
        lock (_clientLock)
        {
            var next = MuSync.Utils.ReconnectPolicy.NextProtocolFallback(
                _currentProtocol.ToString(), Configurations.Instance.Settings.AllowWebSocketFallback);
            if (next == null) return false;
            var target = string.Equals(next, "WebSocket", StringComparison.OrdinalIgnoreCase)
                ? ProtocolTypes.WebSocket
                : ProtocolTypes.Tcp;
            Logger.Warn($"[SteamSession] 连接持续失败，切换协议重试：{_currentProtocol} → {next}");
            _reconnectPending = true;
            InitializeClient(target);
            return true;
        }
    }

    private void OnConnected(SteamClient.ConnectedCallback cb)
    {
        Debug.WriteLine("[SteamSession] 已连接到 Steam");
        Logger.Info("[SteamSession] 已连接到 Steam");
        _connectionAttempt?.TrySetResult(true);
        _connectedSinceUtc = DateTime.UtcNow;
        _connectedEvent.Set();
        // 仅自动重连场景需要在此补登录；首次启动由启动流程负责登录
        if (!_reconnectPending || IsLoggedOn) return;
        _reconnectPending = false;
        var settings = Configurations.Instance.Settings;
        var effectiveToken = EffectiveRefreshToken();
        var client = _steamClient;
        if (string.IsNullOrEmpty(settings.SteamUsername) || string.IsNullOrEmpty(effectiveToken))
        {
            return;
        }
        Debug.WriteLine("[SteamSession] 连接已恢复，尝试用保存的令牌自动重新登录...");
        Logger.Info("[SteamSession] 连接已恢复，尝试用保存的令牌自动重新登录...");
        _ = Task.Run(async () =>
        {
            try
            {
                // 新连接可能在旧登录任务释放锁前就到达；不能直接跳过这唯一一次重登机会。
                await _loginGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                _loginGate.Release();
                if (!ReferenceEquals(client, _steamClient) || !IsConnected || IsLoggedOn) return;
                await LoginWithTokenAsync(settings.SteamUsername, effectiveToken);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SteamSession] 自动重登异常: {ex.Message}");
                Logger.Error($"[SteamSession] 自动重登异常: {ex.Message}");
            }
        });
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback cb)
    {
        IsLoggedOn = false;
        Interlocked.Increment(ref _connectionVersion);
        _connectionAttempt?.TrySetResult(false);
        _connectedEvent.Reset();
        Debug.WriteLine($"[SteamSession] 已断开连接 (UserInitiated={cb.UserInitiated})");
        Logger.Info($"[SteamSession] 已断开连接 (UserInitiated={cb.UserInitiated})");
        if (cb.UserInitiated || !_isRunning) return;
        _cmProbe.InvalidateCache();
        _rapidDisconnects = ReconnectPolicy.NextRapidDisconnectCount(_rapidDisconnects, _connectedSinceUtc, DateTime.UtcNow);
        _connectedSinceUtc = DateTime.MinValue;
        if (_rapidDisconnects >= 3)
        {
            _rapidDisconnects = 0;
            Logger.Warn("[SteamSession] 连续短连接中断，尝试其他协议");
            TrySwitchProtocolIfNeeded();
        }
        StartReconnectLoop();
    }

    /// <summary>启动 watchdog：首次连接长时间不成功（网络未就绪/服务器不可达）时自动进入退避重连。</summary>
    private void StartFirstConnectWatchdog()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(FirstConnectWatchdogDelaySeconds), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!_isRunning || _steamClient?.IsConnected == true || _reconnectLoopRunning) return;
            Logger.Warn("[SteamSession] 首次连接超时，转入自动重连");
            TrySwitchProtocolIfNeeded();
            StartReconnectLoop();
        }, _cts.Token);
    }

    /// <summary>
    /// 指数退避重连：反复 Connect 直到连上 Steam（无论是否已登录）。
    /// <para>
    /// 三重保护（2026-11-04 修复静默死亡）：
    /// 1. 循环体整体 try/catch —— 任何异常都只记一条日志并继续，绝不带着 <c>_reconnectLoopRunning</c> 一起死掉；
    /// 2. <c>Connect()</c> 带超时（它可能在 WebSocket 回退后阻塞）——超时只记日志并进入下一轮退避；
    /// 3. 代际号 —— 监督者判定卡死时会递增代际，旧循环自己退出，不会与新循环抢。
    /// </para>
    /// </summary>
    private async Task AutoReconnectLoopAsync(int generation, CancellationToken token)
    {
        var delaySeconds = ReconnectInitialDelaySeconds;
        var failedAttempts = 0;
        try
        {
            while (_isRunning && !token.IsCancellationRequested && generation == _reconnectGeneration
                   && _steamClient?.IsConnected != true)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (!_isRunning || token.IsCancellationRequested || generation != _reconnectGeneration
                    || _steamClient?.IsConnected == true) return;
                _reconnectActivityUtc = DateTime.UtcNow;
                try
                {
                    _reconnectPending = true;
                    Logger.Info($"[SteamSession] 尝试自动重连 (下次失败退避 {delaySeconds}s，协议 {_currentProtocol})...");
                    await ConnectWithTimeoutAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error($"[SteamSession] 自动重连异常: {ex.Message}");
                }
                // 等待连接结果（最多约 15 秒）；连上即退出循环，令牌重登由 ConnectedCallback 触发
                for (var i = 0; i < 30 && !token.IsCancellationRequested && generation == _reconnectGeneration
                     && _steamClient?.IsConnected != true; i++)
                {
                    try
                    {
                        await Task.Delay(500, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
                if (_steamClient?.IsConnected == true) return;
                failedAttempts++;
                // 连续多次失败：可能是当前网络对 TCP 27017 端口不友好，尝试切换到 WebSocket (443)
                if (failedAttempts >= 3 && TrySwitchProtocolIfNeeded())
                {
                    failedAttempts = 0;
                    delaySeconds = ReconnectInitialDelaySeconds;
                    continue;
                }
                delaySeconds = Math.Min(delaySeconds * 2, ReconnectMaxDelaySeconds);
            }
        }
        catch (Exception ex)
        {
            // 兜底：循环自身不允许"无声消失"，否则界面会永远停在连接中
            Logger.Error($"[SteamSession] 重连循环异常退出: {ex.Message}");
        }
    }

    /// <summary>
    /// 带超时的 Connect：WebSocket 回退后 <c>Connect()</c> 可能长时间不返回，
    /// 卡住的循环会让整个会话永久停在"正在连接"（实测 10 分钟无任何网络连接）。
    /// </summary>
    private async Task ConnectWithTimeoutAsync()
    {
        SteamClient client;
        Task connectTask;
        lock (_clientLock)
        {
            if (!_isRunning || _cts.IsCancellationRequested || _steamClient == null || _steamClient.IsConnected) return;
            client = _steamClient;
            if (!ReferenceEquals(_connectingClient, client) || _connectTask == null || _connectTask.IsCompleted)
            {
                _connectingClient = client;
                var attempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _connectionAttempt = attempt;
                _connectTask = Task.Run(async () =>
                {
                    try
                    {
                        client.Connect();
                        await attempt.Task.ConfigureAwait(false);
                    }
                    finally
                    {
                        // 超时后旧 Connect 仍可能返回；不能让退役客户端悄悄建立第二条连接。
                        lock (_clientLock)
                            if (!ReferenceEquals(client, _steamClient)) client.Disconnect();
                    }
                });
            }
            connectTask = _connectTask;
        }
        try
        {
            await connectTask.WaitAsync(TimeSpan.FromSeconds(ConnectTimeoutSeconds), _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_clientLock)
            {
                if (!ReferenceEquals(client, _steamClient)) return;
                Logger.Warn($"[SteamSession] 连接调用失败（{ex.GetType().Name}），重建客户端后重试");
                InitializeClient(_currentProtocol);
            }
        }
    }

    /// <summary>拉起一轮重连（代际 +1，保证旧循环退出）。</summary>
    private void StartReconnectLoop()
    {
        lock (_clientLock)
        {
            if (!_isRunning || _cts.IsCancellationRequested) return;
            if (_steamClient?.IsConnected == true) return;
            if (_reconnectLoopRunning) return;
            var generation = System.Threading.Interlocked.Increment(ref _reconnectGeneration);
            _reconnectLoopRunning = true;
            _reconnectActivityUtc = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    await AutoReconnectLoopAsync(generation, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // 程序退出中，静默忽略
                }
                catch (Exception ex)
                {
                    Logger.Error($"[SteamSession] 重连循环异常: {ex.Message}");
                }
                finally
                {
                    lock (_clientLock)
                    {
                        if (generation == _reconnectGeneration)
                        {
                            _reconnectLoopRunning = false;
                            // 连接刚成功又断开时，断线回调可能落在旧循环退出前，必须补起下一轮。
                            if (_isRunning && !_cts.IsCancellationRequested && !IsConnected) StartReconnectLoop();
                        }
                    }
                }
            }, _cts.Token);
        }
    }

    /// <summary>
    /// 重连监督者：每 30 秒判断一次"是否该拉起/重建重连"。
    /// 它是重连链路的最后一道保险——即使循环被某次阻塞调用拖住或异常退出，也会在这里被发现。
    /// </summary>
    private void StartReconnectSupervisor()
    {
        _ = Task.Run(async () =>
        {
            while (_isRunning && !_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(SupervisorIntervalSeconds), _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                try
                {
                    lock (_clientLock)
                    {
                        var now = DateTime.UtcNow;
                        var connected = _steamClient?.IsConnected == true;
                        if (!MuSync.Utils.ReconnectPolicy.ShouldSupervise(now, _reconnectActivityUtc, _isRunning,
                                connected, _reconnectLoopRunning, _cts.IsCancellationRequested)) continue;
                        var stalled = MuSync.Utils.ReconnectPolicy.IsStalled(now, _reconnectActivityUtc, _reconnectLoopRunning);
                        Logger.Warn($"[SteamSession] 监督者接管：{(stalled ? "重连循环疑似卡死，重建客户端与循环" : "没有重连循环在跑，拉起一轮")}");
                        if (stalled)
                        {
                            // 递增代际让卡住的循环自行退出，并用当前协议重建客户端（连接对象可能已损坏）
                            System.Threading.Interlocked.Increment(ref _reconnectGeneration);
                            _reconnectLoopRunning = false;
                            InitializeClient(_currentProtocol);
                        }
                        StartReconnectLoop();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error($"[SteamSession] 重连监督者异常（将继续）: {ex.Message}");
                }
            }
        }, _cts.Token);
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback cb)
    {
        if (cb.Result == EResult.OK)
        {
            IsLoggedOn = true;
            _selfSteamId = cb.ClientSteamID;
            IsRealGameActive = false;
            // 新会话：上一次会话的“已发送”缓存作废（断线重连后必须允许重推，否则状态不会恢复）
            _currentGameName = string.Empty;
            LoginError = null;
            Debug.WriteLine($"[SteamSession] 登录成功! SteamID: {MaskSteamId(cb.ClientSteamID)}");
            Logger.Info($"[SteamSession] 登录成功! SteamID: {MaskSteamId(cb.ClientSteamID)}");
            _steamFriends?.SetPersonaState(EPersonaState.Online);
            Debug.WriteLine("[SteamSession] 已设置在线状态");
            try
            {
                OnLoginSucceeded?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SteamSession] 登录成功回调异常: {ex.Message}");
            }
        }
        else
        {
            IsLoggedOn = false;
            _lastLogOnResult = cb.Result;
            LoginError = DescribeAuthResult(cb.Result);
            Debug.WriteLine($"[SteamSession] 登录失败: {cb.Result} / {cb.ExtendedResult}");
            Logger.Error($"[SteamSession] 登录失败: {cb.Result} / {cb.ExtendedResult}");
            // TryAnotherCM：不依赖任何等待者，回调里直接自动换节点重登
            if (cb.Result == EResult.TryAnotherCM && _lastLogOnDetails is { } retryDetails)
            {
                if (Interlocked.CompareExchange(ref _cmRetryScheduled, 1, 0) != 0) return;
                _cmRetryDetails = retryDetails;
                var retryClient = _steamClient;
                var attempt = Interlocked.Increment(ref _cmRetryCount);
                if (attempt <= MaxCmRetries)
                {
                    Logger.Info($"[SteamSession] 服务器要求更换节点 (TryAnotherCM)，自动重试 {attempt}/{MaxCmRetries}");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (ReferenceEquals(_lastLogOnDetails, retryDetails)
                                && ReferenceEquals(_steamClient, retryClient)
                                && await ReconnectToAnotherCmAsync()
                                && ReferenceEquals(_lastLogOnDetails, retryDetails)
                                && ReferenceEquals(_steamClient, retryClient))
                            {
                                LoginError = null;
                                _steamUser?.LogOn(retryDetails);
                            }
                        }
                        catch (Exception retryEx)
                        {
                            Logger.Error($"[SteamSession] 换节点重试异常: {retryEx.Message}");
                        }
                        finally { Interlocked.Exchange(ref _cmRetryScheduled, 0); }
                    });
                }
                else Interlocked.Exchange(ref _cmRetryScheduled, 0);
            }
        }
    }

    private void OnLoggedOff(SteamUser.LoggedOffCallback cb)
    {
        IsLoggedOn = false;
        Debug.WriteLine($"[SteamSession] 已登出: {cb.Result}");
        Logger.Info($"[SteamSession] 已登出: {cb.Result}");
    }

    public bool WaitForConnection(int timeoutMs = 8000)
    {
        return _connectedEvent.Wait(timeoutMs);
    }

    /// <summary>扫码批准后使用 Steam 返回的账号与令牌登录；挑战与令牌不写日志。</summary>
    public async Task<bool> LoginWithQrAsync(Action<string> challengeChanged, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(challengeChanged);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsLoggedOn && IsConnected) return true;
        if (!await _loginGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            LoginError = Loc.L("已有登录流程在进行，请稍候重试", "A sign-in is already in progress. Please wait.");
            return false;
        }

        QrAuthSession? qrSession = null;
        SteamUser.LogOnDetails? qrLogOn = null;
        var succeeded = false;
        var remember = RememberSession;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        var token = lifetime.Token;
        try
        {
            LoginError = null;
            if (_steamClient == null)
            {
                LoginError = Loc.L("Steam 连接尚未初始化", "The Steam connection is not initialized");
                return false;
            }
            if (!IsConnected && !await Task.Run(() => _connectedEvent.Wait(8000, token), token).ConfigureAwait(false))
            {
                LoginError = Loc.L("无法连接到 Steam 服务器，请稍后刷新二维码。", "Could not connect to Steam. Refresh the QR code shortly.");
                return false;
            }
            var client = _steamClient;
            var qr = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                DeviceFriendlyName = "MuSync",
                IsPersistentSession = true
            }).WaitAsync(token).ConfigureAwait(false);
            qrSession = qr;
            void PublishChallenge()
            {
                if (token.IsCancellationRequested) return;
                if (!SteamQrCode.IsSteamChallenge(qr.ChallengeURL))
                    throw new InvalidOperationException("Invalid Steam QR challenge.");
                challengeChanged(qr.ChallengeURL);
            }
            qr.ChallengeURLChanged = PublishChallenge;
            PublishChallenge();
            var result = await qr.PollingWaitForResultAsync(token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 扫码期间可能已切换 CM 客户端，旧客户端收到的结果不能交给另一个登录流程。
            if (!ReferenceEquals(client, _steamClient) || !client.IsConnected)
            {
                LoginError = Loc.L("连接已变化，请刷新二维码后重试。", "The connection changed. Refresh the QR code to try again.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(result.AccountName) || string.IsNullOrWhiteSpace(result.RefreshToken))
                throw new InvalidOperationException("Incomplete QR authentication result.");
            qrLogOn = new SteamUser.LogOnDetails
            {
                Username = result.AccountName,
                AccessToken = result.RefreshToken,
                LoginID = _loginId,
                ShouldRememberPassword = true,
                MachineName = "MuSync"
            };
            _cmRetryCount = 0;
            _lastLogOnResult = null;
            _lastLogOnDetails = qrLogOn;
            _steamUser!.LogOn(qrLogOn);
            var wait = await WaitForLogOnResultAsync(qrLogOn, TokenLogonWaitPollsRetry, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (wait != LogOnWaitResult.Success)
            {
                LoginError ??= Loc.L("扫码已结束，但 Steam 登录未完成，请重试。", "QR approval finished, but Steam sign-in did not. Please retry.");
                return false;
            }
            Username = result.AccountName;
            TokenLoginRejected = false;
            Interlocked.Exchange(ref _authTimeouts, 0);
            _inMemoryRefreshToken = result.RefreshToken;
            var settings = Configurations.Instance.Settings;
            ApplyQrCredentials(settings, result.AccountName, result.RefreshToken, result.NewGuardData, remember);
            Configurations.Instance.Save();
            succeeded = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            LoginError = cancellationToken.IsCancellationRequested || _cts.IsCancellationRequested
                ? Loc.L("已取消扫码登录。", "QR sign-in canceled.")
                : Loc.L("二维码已过期，请刷新后重试。", "The QR code expired. Refresh to try again.");
            return false;
        }
        catch (AuthenticationException ex)
        {
            LoginError = ex.Result == EResult.Expired
                ? Loc.L("二维码已过期，请刷新后重试。", "The QR code expired. Refresh to try again.")
                : DescribeAuthResult(ex.Result);
            Logger.Warn($"[Steam QR] 认证失败（{ex.Result}）");
            return false;
        }
        catch (Exception ex)
        {
            LoginError = Loc.L("扫码登录被中断，请刷新后重试。", "QR sign-in was interrupted. Refresh to try again.");
            Logger.Warn($"[Steam QR] 认证流程失败（{ex.GetType().Name}）");
            return false;
        }
        finally
        {
            if (qrSession != null) qrSession.ChallengeURLChanged = null;
            if (!succeeded && qrLogOn != null && ReferenceEquals(_lastLogOnDetails, qrLogOn))
            {
                _lastLogOnDetails = null;
                try { _steamUser?.LogOff(); } catch (Exception) { }
            }
            try { _loginGate.Release(); }
            catch (ObjectDisposedException) when (!_isRunning) { }
        }
    }

    /// <summary>只在登录成功后更新持久化字段；不记住时清除旧账号的令牌和 Guard 数据。</summary>
    internal static void ApplyQrCredentials(ConfigData settings, string username, string refreshToken, string? guardData, bool remember)
    {
        settings.SteamUsername = username;
        settings.SteamRefreshToken = remember ? refreshToken : "";
        settings.SteamGuardData = remember ? guardData ?? "" : "";
    }

    public async Task<bool> LoginAsync(string username, string password)
    {
        if (_steamClient == null)
        {
            LoginError = Loc.L("Steam 连接尚未初始化", "The Steam connection is not initialized");
            return false;
        }
        if (!IsConnected)
        {
            if (!WaitForConnection())
            {
                LoginError = Loc.L("无法连接到 Steam 服务器", "Could not connect to the Steam servers");
                return false;
            }
        }
        Username = username;
        LoginError = null;
        // ⚠️ 与 LoginWithTokenAsync 共用同一把登录锁：断线重连时 OnConnected 会自动走令牌登录，
        // 用户此刻若在登录窗输密码，两条路径会并发 LogOn 同一 LoginID ——
        // 服务器回 LogonSessionReplaced，表现为"刚登录成功又立刻断开"（本类注释早已写明该机理，
        // 但此前只有令牌路径拿了锁）。
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false))
        {
            LoginError = Loc.L("已有登录流程在进行，请稍候重试", "A sign-in is already in progress. Please wait.");
            Logger.Info("[SteamSession] 已有登录流程在跑，本次账号密码登录未发起");
            return false;
        }
        try
        {
            var authSession = await _steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(
                new AuthSessionDetails
                {
                    Username = username,
                    Password = password,
                    IsPersistentSession = true,
                    Authenticator = new SteamGuardAuthenticator(this),
                    GuardData = Configurations.Instance.Settings.SteamGuardData,
                    DeviceFriendlyName = "MuSync"
                }
            ).ConfigureAwait(false);
            var pollResult = await authSession.PollingWaitForResultAsync().ConfigureAwait(false);
            if (!string.IsNullOrEmpty(pollResult.NewGuardData) && RememberSession)
            {
                Configurations.Instance.Settings.SteamGuardData = pollResult.NewGuardData;
                Configurations.Instance.Save();
            }
            var logOnDetails = new SteamUser.LogOnDetails
            {
                Username = username,
                AccessToken = pollResult.RefreshToken,
                LoginID = _loginId,
                ShouldRememberPassword = true,
                MachineName = "MuSync"
            };
            _cmRetryCount = 0;
            LoginError = null;
            _lastLogOnDetails = logOnDetails;
            _steamUser!.LogOn(logOnDetails);
            var waitResult = await WaitForLogOnResultAsync(logOnDetails, 360);
            if (waitResult == LogOnWaitResult.Success)
            {
                var settings = Configurations.Instance.Settings;
                settings.SteamUsername = username;
                if (RememberSession)
                {
                    settings.SteamRefreshToken = pollResult.RefreshToken;
                    _inMemoryRefreshToken = pollResult.RefreshToken;
                }
                else
                {
                    // 未勾选“记住我”：不保存令牌与 Guard 数据，下次启动需手动登录
                    _inMemoryRefreshToken = pollResult.RefreshToken;   // 内存留一份，供本次运行内断线重登
                    settings.SteamRefreshToken = "";
                    settings.SteamGuardData = "";
                }
                Configurations.Instance.Save();
                return true;
            }
            if (waitResult == LogOnWaitResult.Timeout)
            {
                LoginError = Loc.L("登录超时", "Sign-in timed out");
            }
            return false;
        }
        catch (AuthenticationException ex)
        {
            LoginError = DescribeAuthResult(ex.Result);
            Debug.WriteLine($"[SteamSession] 认证失败: {ex.Result} - {ex.Message}");
            Logger.Error($"[SteamSession] 认证失败: {ex.Result} - {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            LoginError = ex is AsyncJobFailedException
                ? Loc.L("登录流程被中断，请重试", "Sign-in was interrupted. Please try again.")
                : Loc.L($"登录异常: {ex.Message}", $"Sign-in error: {ex.Message}");
            Debug.WriteLine($"[SteamSession] {LoginError}");
            Logger.Error($"[SteamSession] {LoginError}");
            return false;
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>
    /// 认证因为**临时原因**失败（服务不可用 / 限流 / 超时）后，安排一条带退避的重试链。
    /// <para>
    /// 为什么必须有它：现有的自动重连只处理"CM 传输层没连上"；如果传输一直连着、只是登录被临时拒绝，
    /// 就再没有任何东西会发起认证 —— 应用会一直停在"连接着但没登录"，服务恢复也不会自愈。
    /// </para>
    /// <para>
    /// 退避 30 秒起，每次翻倍，上限 5 分钟，最多 8 次；连接断开、已登录、令牌被清或程序退出时立刻退出
    /// （断开的情况交回原来的重连循环，两条链不会互相叠加：本方法有 _authRetryScheduled 门闩）。
    /// </para>
    /// </summary>
    /// <summary>本次运行真正可用的刷新令牌：磁盘上保存的优先，其次本次登录拿到的内存令牌。</summary>
    private string EffectiveRefreshToken()
    {
        var saved = Configurations.Instance.Settings.SteamRefreshToken;
        return string.IsNullOrEmpty(saved) ? _inMemoryRefreshToken : saved;
    }

    private void ScheduleAuthRetry()
    {
        if (Interlocked.CompareExchange(ref _authRetryScheduled, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var delay = TimeSpan.FromSeconds(30);
                for (var attempt = 1; attempt <= 8; attempt++)
                {
                    await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
                    if (!_isRunning || IsLoggedOn) return;
                    if (_steamClient?.IsConnected != true) return;   // 断开就交给重连循环

                    var settings = Configurations.Instance.Settings;
                    var token = EffectiveRefreshToken();
                    if (string.IsNullOrEmpty(token)) return;   // 令牌已被清（磁盘与内存都没有），需用户重新登录

                    Logger.Info($"[SteamSession] 认证临时失败，第 {attempt} 次自动重试（{delay.TotalSeconds:F0} 秒退避后）");
                    var ok = await LoginWithTokenAsync(settings.SteamUsername, token).ConfigureAwait(false);
                    if (ok || TokenLoginRejected) return;

                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 300));
                }
                Logger.Warn("[SteamSession] 认证临时失败已自动重试 8 次仍未成功，等待下次连接变化或手动登录");
            }
            catch (OperationCanceledException)
            {
                // 程序退出：正常结束
            }
            catch (Exception ex)
            {
                Logger.Warn($"[SteamSession] 认证自动重试链异常结束: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _authRetryScheduled, 0);
            }
        }, _cts.Token);
    }

    /// <summary>
    /// 认证超时的恢复：换一条线路重建连接。
    /// <para>
    /// 超时意味着"CM 连上了、但认证包回不来"（实测：直连 CM 成功、登录静默 3 分钟）。
    /// 在同一条线路上重试几乎必然再次超时，所以连续 2 次超时后切到另一条线路
    /// （TCP ⇄ WebSocket），并主动发起连接，让后续的认证重试在新线路上进行。
    /// </para>
    /// </summary>
    private void RecoverFromAuthTimeout()
    {
        // 一次抖动不算：连续两次超时才认为这条线路真的不通
        if (Interlocked.Increment(ref _authTimeouts) < 2) return;
        Interlocked.Exchange(ref _authTimeouts, 0);
        if (!TrySwitchProtocolIfNeeded()) return;
        Logger.Warn($"[SteamSession] 认证在旧线路上连续超时，已切到 {_currentProtocol}，重建连接后重试");
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectWithTimeoutAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error($"[SteamSession] 换线路后连接异常: {ex.Message}");
            }
        }, _cts.Token);
    }


    /// <summary>
    /// 用保存的令牌登录。
    /// <para>
    /// 本方法**可被多个调用方并发调用**（启动流程 / 断线重连后的自动重登 / 登录窗口的自动登录），
    /// 内部已做互斥与短路：
    /// ① 已登录且连接正常 → 直接返回 true，不再发 LogOn（重复登录会把已有会话顶掉）；
    /// ② 已有登录流程在跑 → 不再重复发起，记一行日志说明。
    /// </para>
    /// </summary>

    /// <summary>
    /// 退出登录（不退出程序）：忘掉内存里的凭据并让 Steam 会话下线。
    /// 磁盘上的凭据由调用方清掉（设置页 → 退出登录）。
    /// <para>
    /// 以前设置页确认后直接 Application.Exit()：用户只是想换个账号，却得把程序关掉重开。
    /// </para>
    /// </summary>
    public void SignOut()
    {
        _inMemoryRefreshToken = "";
        Username = null;
        IsLoggedOn = false;
        TokenLoginRejected = false;
        _reconnectPending = false;   // 别再拿旧的内存令牌自动重登
        _lastLogOnDetails = null;
        _lastLogOnResult = null;
        try { _steamUser?.LogOff(); } catch (Exception) { }
        Logger.Info("[SteamSession] 已退出登录（会话已下线，程序继续运行）");
    }

    public async Task<bool> LoginWithTokenAsync(string username, string refreshToken)
    {
        // ① 已经是登录态：没必要再登一次（再登一次服务器会回 LogonSessionReplaced，把现有会话顶掉）
        if (IsLoggedOn && IsConnected) return true;

        // ② 同刻只允许一个登录流程；拿不到锁就直接返回，由持有者决定结果
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false))
        {
            Logger.Info("[SteamSession] 已有登录流程在处理，本次令牌登录跳过（避免重复登录顶掉会话）");
            return false;
        }
        try
        {
            if (IsLoggedOn && IsConnected) return true;
            return await LoginWithTokenCoreAsync(username, refreshToken).ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<bool> LoginWithTokenCoreAsync(string username, string refreshToken)
    {
        if (_steamClient == null)
        {
            LoginError = Loc.L("Steam 连接尚未初始化", "The Steam connection is not initialized");
            return false;
        }
        if (!IsConnected)
        {
            if (!WaitForConnection())
            {
                LoginError = Loc.L("无法连接到 Steam 服务器", "Could not connect to the Steam servers");
                return false;
            }
        }
        SteamClient? loginClient;
        int connectionVersion;
        var logOnDetails = new SteamUser.LogOnDetails
        {
            Username = username,
            AccessToken = refreshToken,
            LoginID = _loginId,
            ShouldRememberPassword = true,
            MachineName = "MuSync"
        };
        lock (_clientLock)
        {
            if (_steamClient == null || !_steamClient.IsConnected) return false;
            loginClient = _steamClient;
            connectionVersion = Volatile.Read(ref _connectionVersion);
            Username = username;
            _cmRetryCount = 0;
            LoginError = null;
            TokenLoginRejected = false;   // 每次令牌尝试都重新判定，避免上一轮的结论影响本轮
            _lastLogOnDetails = logOnDetails;
            _steamUser!.LogOn(logOnDetails);
        }
        // 首次快速反馈，重试给慢线路留余地（实测有 15.8 秒才登录成功的案例）
        var polls = Volatile.Read(ref _authTimeouts) == 0 ? TokenLogonWaitPollsFirst : TokenLogonWaitPollsRetry;
        var waitResult = await WaitForLogOnResultAsync(logOnDetails, polls);
        lock (_clientLock)
        {
            if (!ReferenceEquals(loginClient, _steamClient) || !ReferenceEquals(logOnDetails, _lastLogOnDetails)
                || (connectionVersion != Volatile.Read(ref _connectionVersion) && waitResult != LogOnWaitResult.Success))
            {
                Logger.Info("[SteamSession] 登录等待期间连接已更换，由新连接继续认证（保留令牌）");
                return false;
            }
            if (waitResult == LogOnWaitResult.Success)
            {
                Interlocked.Exchange(ref _authTimeouts, 0);   // 登录成功：清零超时计数
                return true;
            }
            if (waitResult == LogOnWaitResult.Rejected && _lastLogOnResult == EResult.TryAnotherCM)
            {
                // 多次换节点仍未成功：保留令牌，等待下一轮自动重连
                Logger.Warn("[SteamSession] 多次更换节点仍未登录成功，保留令牌待下次重试");
                return false;
            }
            if (waitResult != LogOnWaitResult.Rejected)
            {
                // 网络断开/超时/服务器暂时不可用：保留令牌。
                // ⚠️ 但"等自动重连"有个漏洞：重连循环只处理"CM 没连上"的情况，连接一直好着就永远
                // 不会再发起认证 —— 表现为连接正常、却一直没登录，服务恢复后也不会自愈。
                // 所以这里自己安排一条带退避的认证重试链（连接断开时它会提前退出，交回重连循环）。
                ScheduleAuthRetry();
                // 超时说明"连接在、认证回不来"：同一条线路再试通常还是超时，连续两次就换条线路
                if (waitResult == LogOnWaitResult.Timeout) RecoverFromAuthTimeout();
                Logger.Warn($"[SteamSession] 令牌登录未完成 ({waitResult})，保留令牌稍后自动重试");
                return false;
            }
            // 仅当服务器明确拒绝（如令牌已失效）时才清除
            TokenLoginRejected = true;   // 交给调用方判定「必须让用户重新登录」（网络类失败不算）
            Debug.WriteLine("[SteamSession] Token 登录失败，清除已保存令牌");
            Logger.Warn("[SteamSession] Token 登录失败，已清除保存的令牌，需要重新登录");
            Configurations.Instance.Settings.SteamRefreshToken = "";
            _inMemoryRefreshToken = "";   // 凭据已被明确拒绝：内存副本也一并清掉
            Configurations.Instance.Save();
            return false;
        }
    }

    /// <summary>把 Steam 错误码翻译成用户可见的友好提示。</summary>
    /// <summary>日志脱敏：SteamID 只保留末 4 位。</summary>
    private static string MaskSteamId(SteamID? steamId)
    {
        if (steamId is not { } id) return "****";
        var text = id.ToString();
        return text.Length <= 4 ? "****" : $"****{text[^4..]}";
    }

    private static string DescribeAuthResult(EResult result) => result switch
    {
        EResult.InvalidPassword => Loc.L("账号或密码错误", "Incorrect username or password"),
        EResult.InvalidLoginAuthCode => Loc.L("邮箱验证码错误", "Incorrect email code"),
        EResult.TwoFactorCodeMismatch => Loc.L("手机令牌验证码错误", "Incorrect mobile authenticator code"),
        EResult.AccountLoginDeniedNeedTwoFactor => Loc.L("该账号需要手机令牌（请先在 Steam 绑定令牌）", "This account requires a mobile authenticator (set it up in Steam first)"),
        EResult.AccountLogonDenied => Loc.L("需要邮箱验证码验证", "Email verification required"),
        EResult.RateLimitExceeded => Loc.L("操作过于频繁，请稍后再试", "Too many attempts — please try again later"),
        EResult.Expired => Loc.L("验证码已过期，请重新登录", "The code has expired — please sign in again"),
        EResult.AccessDenied => Loc.L("访问被拒绝（可能受 IP / 地区限制）", "Access denied (possibly IP / region restrictions)"),
        EResult.Timeout => Loc.L("服务器响应超时，请重试", "The server timed out — please try again"),
        EResult.ServiceUnavailable => Loc.L("Steam 服务暂不可用，请稍后再试", "Steam is temporarily unavailable — please try again later"),
        EResult.TryAnotherCM => Loc.L("服务器繁忙，正在自动重试…", "Server busy — retrying automatically..."),
        _ => Loc.L($"登录失败（{result}）", $"Sign-in failed ({result})")
    };

    /// <summary>登录等待结果（成功 / 被拒 / 断网 / 超时）。</summary>
    private enum LogOnWaitResult
    {
        Success,
        Rejected,
          /// <summary>服务器/网络暂时不可用（服务不可用、限流、超时）：令牌应保留，等下一轮。</summary>
          Transient,
        NetworkLost,
        Timeout
    }

    /// <summary>等待登录结果；服务器返回 TryAnotherCM 时自动更换节点重试（最多 MaxCmRetries 次）。</summary>
    private async Task<LogOnWaitResult> WaitForLogOnResultAsync(SteamUser.LogOnDetails details, int maxPolls,
        CancellationToken cancellationToken = default)
    {
        var client = _steamClient;
        var connectionVersion = Volatile.Read(ref _connectionVersion);
        for (var i = 0; i < maxPolls; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (_cts.IsCancellationRequested) return LogOnWaitResult.NetworkLost;
            if (!ReferenceEquals(client, _steamClient) || !ReferenceEquals(details, _lastLogOnDetails))
                return LogOnWaitResult.NetworkLost;
            // TryAnotherCM 的主动换节点仍属于当前认证；意外断线则交给新连接重新认证。
            if (Volatile.Read(ref _cmRetryScheduled) != 0 && ReferenceEquals(details, _cmRetryDetails))
            {
                connectionVersion = Volatile.Read(ref _connectionVersion);
                continue;
            }
            if (connectionVersion != Volatile.Read(ref _connectionVersion)) return LogOnWaitResult.NetworkLost;
            if (IsLoggedOn) return LogOnWaitResult.Success;
            if (LoginError != null)
            {
                if (_lastLogOnResult == EResult.TryAnotherCM)
                {
                    // retry is handled by the OnLoggedOn callback; keep waiting for its result
                    LoginError = null;
                    continue;
                }
                  // 只有"凭据本身无效"才判 Rejected；服务暂时不可用 / 限流 / 超时算 Transient，
                  // 让调用方保留令牌等下一轮重连（以前一律 Rejected，会误删用户的登录状态）。
                  return IsCredentialFailure(_lastLogOnResult) ? LogOnWaitResult.Rejected : LogOnWaitResult.Transient;
            }
            if (!IsConnected) return LogOnWaitResult.NetworkLost;
        }
        return LogOnWaitResult.Timeout;
    }

    /// <summary>
    /// 这个登录结果是否**明确说明凭据无效**（令牌失效 / 密码错 / 账号被封这类，重试没有意义）。
    /// <para>
    /// 反过来，服务暂时不可用、限流、服务器超时、连接被顶替都属于"过一会儿就好"，
    /// 不能被当成令牌失效 —— 否则用户会因为一次 Steam 抖动而丢掉保存的登录状态，被迫重新登录。
    /// 默认返回 false（宁可多留一次令牌，也不要误删）。
    /// </para>
    /// </summary>
    internal static bool IsCredentialFailure(EResult? result) => result switch
    {
        EResult.InvalidPassword => true,
        EResult.InvalidLoginAuthCode => true,
        EResult.AccountLoginDeniedNeedTwoFactor => true,
        EResult.AccessDenied => true,
        EResult.Expired => true,
        EResult.Revoked => true,
        EResult.AccountDisabled => true,
        EResult.Banned => true,
        EResult.InvalidSignature => true,
        _ => false
    };

    private async Task<bool> ReconnectToAnotherCmAsync()
    {
        var client = _steamClient;
        try
        {
            _steamClient?.Disconnect();
            _connectedEvent.Reset();
            await Task.Delay(1500).ConfigureAwait(false);
            if (!_isRunning || !ReferenceEquals(client, _steamClient)) return false;
            await ConnectWithTimeoutAsync().ConfigureAwait(false);
            if (!ReferenceEquals(client, _steamClient)) return false;
            return await Task.Run(() => _connectedEvent.Wait(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error($"[SteamSession] 更换节点失败: {ex.Message}");
            return false;
        }
    }

    public Task SetGameNameAsync(string gameName)
    {
        if (!IsLoggedOn || _steamClient == null) return Task.CompletedTask;
        if (gameName == _currentGameName) return Task.CompletedTask;
        Debug.WriteLine($"[SteamSession] 正在设置游戏名称: '{gameName}'");
        if (!string.IsNullOrEmpty(gameName))
        {
            var request = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayedWithDataBlob)
            {
                Body =
                {
                    client_os_type = unchecked((uint)EOSType.Windows10)
                }
            };
            request.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed
            {
                game_extra_info = gameName,
                game_id = new GameID
                {
                    AppType = GameID.GameType.Shortcut,
                    ModID = uint.MaxValue
                }
            });
            _steamClient.Send(request);
            Debug.WriteLine($"[SteamSession] CMsgClientGamesPlayed 已发送: '{gameName}'");
        }
        _currentGameName = gameName;
        return Task.CompletedTask;
    }

    public void ClearGameName()
    {
        if (!IsLoggedOn || _steamClient == null) return;
        var request = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayedWithDataBlob)
        {
            Body =
            {
                client_os_type = unchecked((uint)EOSType.Windows10)
            }
        };
        _steamClient.Send(request);
        _currentGameName = string.Empty;
        Debug.WriteLine("[SteamSession] 游戏名称已清除");
    }

    public void SubmitSteamGuardCode(string code)
    {
        _guardCodeTcs?.TrySetResult(code);
    }

    private void OnPersonaState(SteamFriends.PersonaStateCallback cb)
    {
        if (_selfSteamId is not { } self || cb.FriendID != self) return;
        var realGame = IsRealGameState(cb);
        if (realGame == IsRealGameActive) return;
        IsRealGameActive = realGame;
        Debug.WriteLine(realGame
            ? "[SteamSession] 检测到本账号正在玩真实 Steam 游戏，将暂停音乐同步"
            : "[SteamSession] 真实游戏已结束，恢复音乐同步");
    }

    private static bool IsRealGameState(SteamFriends.PersonaStateCallback cb)
    {
        if (cb.GameID is not { } gameId || gameId.AppID == 0) return false;
        return gameId.AppType is GameID.GameType.App or GameID.GameType.GameMod;
    }

    private async Task CallbackLoopAsync(CallbackManager manager, CancellationToken token)
    {
        // ⚠️ 这里必须用**无超时**的异步等待。
        // 以前用 `RunWaitCallbacks(TimeSpan.FromSeconds(1))`：队列里没有回调时，SK2 内部的
        // `DataflowBlock.Receive(block, timeout)` 会**抛 TimeoutException**（由 Dataflow 的
        // Common.InitializeStackTrace 创建），SK2 自己 catch 掉当作"这一秒没回调"。
        // 后果：每秒白抛一次异常（实测异常率因此稳定在 3 次/秒，含内部重抛），
        // 而且回调最多晚 1 秒才被处理。改成带取消令牌的无限等待：没回调就睡着，有回调立刻醒。
        while (!token.IsCancellationRequested)
        {
            try
            {
                await manager.RunWaitCallbackAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;   // 正常退出：取消令牌触发了
            }
            catch (Exception ex)
            {
                // 单次等待失败不应终止整个泵：记一条，稍后继续
                Logger.Warn($"[SteamSession] 回调循环异常（将继续）: {ex.Message}");
                try { await Task.Delay(200, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>Steam Guard 验证器：把令牌 / 邮箱验证码需求转为界面回调，等待用户输入。</summary>
    private class SteamGuardAuthenticator(SteamSessionManager manager) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        {
            manager._guardCodeTcs = new TaskCompletionSource<string>();
            manager.OnSteamGuardRequired?.Invoke(true);
            return manager._guardCodeTcs.Task;
        }

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        {
            manager._guardCodeTcs = new TaskCompletionSource<string>();
            manager.OnSteamGuardRequired?.Invoke(false);
            return manager._guardCodeTcs.Task;
        }

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            manager.OnSteamGuardRequired?.Invoke(true);
            return Task.FromResult(true);
        }
    }

    public void Dispose()
    {
        _isRunning = false;
        _cts.Cancel();
        _connectionAttempt?.TrySetCanceled();
        if (IsLoggedOn)
        {
            ClearGameName();
            _steamUser?.LogOff();
        }
        _steamClient?.Disconnect();
        _callbackTask?.Wait(3000);
        _callbackCancellation?.Dispose();
        _cts.Dispose();
        _connectedEvent.Dispose();
        _loginGate.Dispose();
    }
}
