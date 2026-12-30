using System;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

public enum ConnState
{
    Idle,
    Checking,
    Online,
    Offline,
    Connecting,
    Failed,

    /// <summary>Portal 要求图形验证码，等用户在界面上输入。</summary>
    CaptchaRequired
}

/// <summary>连接状态机：定时巡检出口认证状态，掉线自动重新登录，开机网络未就绪时指数退避。</summary>
public enum PortalHealthState { Unknown, Authenticated, Unauthenticated, Unreachable }

public sealed class LoginCoordinator : IDisposable, IAsyncDisposable
{
    private const int IdleDelaySeconds = 30;      // 没配账号 / 关了自动重连时的慢速巡检
    private const int PortalDownDelayMax = 60;    // Portal 不可达（多半不在校园网）
    private const int FailureDelayMax = 120;      // 登录一直失败时的封顶间隔

    private readonly PortalClient _client;
    private readonly bool _ownsClient;
    private readonly ICredentialSource _store;
    private readonly IEventDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly ExternalConnectivityMonitor? _externalMonitor;
    private readonly RecoveryJournal? _journal;
    private readonly Func<bool>? _canRecoverExternal;
    private readonly Func<IDisposable?>? _beginRecovery;
    private readonly Action? _authenticationAttempted;
    private readonly Func<bool>? _autoRecoveryBusy;
    private Task? _externalLoop;
    private int _healthEpoch;
    private int _externalPending;
    private TaskCompletionSource<object?>? _externalWake;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly OperationLifetime _operations = new();
    private Task? _loop;
    private bool _disposed;
    private bool _suppressAuto;
    private int _failures;
    private volatile bool _portalDown;
    private string? _idleReason;
    private int _pendingCheck;
    private TaskCompletionSource<object?>? _wake;
    private bool _startupLoginPending;
    private int _networkVersion;
    private int _captchaNetworkVersion;
    private EffectiveProfile? _captchaProfile;
    private sealed record OutletOverride(EffectiveProfile Profile, EffectiveProfile Source, int Network);
    private OutletOverride? _outletOverride;

    /// <summary>有守卫要求强制重新认证：下一轮不能走「已在线」的快捷路径。</summary>
    private int _forceRelogin;
    private int _forcedRecoveryActive;
    public bool RecoveryAuthenticationPending => Volatile.Read(ref _forceRelogin) != 0 || Volatile.Read(ref _forcedRecoveryActive) != 0;
    private DateTimeOffset _periodicAnchor;
    private int _periodicHours;

    private bool PeriodicReauthenticationDue()
    {
        int hours = Math.Clamp(_store.Settings.ReauthenticateIntervalHours, 0, 8760);
        var now = _time.GetUtcNow();
        if (hours != _periodicHours)
        {
            _periodicHours = hours;
            _periodicAnchor = now;
        }
        if (hours == 0 || _suppressAuto || RecoveryPaused || _awaitingCaptcha || (_autoRecoveryBusy?.Invoke() ?? false) || !HasEffectiveCredentials()
            || now - _periodicAnchor < TimeSpan.FromHours(hours)) return false;
        // Advance before attempting: failures use normal reconnect backoff, not repeated forced logins.
        _periodicAnchor = now;
        return true;
    }

    /// <summary>解析当前生效的账号 / 密码 / 端口。没有它就只会用全局默认账号。</summary>
    private readonly IConnectionProfileResolver? _resolver;

    /// <summary>门户端口发现者：接入端口是服务端分配的，程序自己问门户要。</summary>
    private readonly IPortalPortDiscovery? _ports;

    public ConnState State { get; private set; } = ConnState.Idle;
    private volatile PortalHealthState _portalHealth;
    public PortalHealthState PortalHealth
    {
        get => _portalHealth;
        private set
        {
            if (_portalHealth == value) return;
            _portalHealth = value;
            _journal?.ObservePortal(_time.GetUtcNow(), value);
        }
    }
    public bool RecoveryPaused => _store.Settings.IsRecoveryPaused(_time.GetUtcNow());
    public ExternalHealthSnapshot ExternalHealth => _externalMonitor is null || !_store.Settings.UnattendedRecoveryEnabled
        ? new(ExternalHealthState.Disabled, Volatile.Read(ref _healthEpoch), null)
        : _externalMonitor.Snapshot(Volatile.Read(ref _healthEpoch));
    public string? UnattendedHealthText
    {
        get
        {
            var health = ExternalHealth.State;
            if (health == ExternalHealthState.Disabled) return RecoveryPaused ? "维护暂停：暂时不执行自动恢复" : null;
            string portal = PortalHealth switch
            {
                PortalHealthState.Authenticated => "已认证",
                PortalHealthState.Unauthenticated => "未认证",
                PortalHealthState.Unreachable => "不可达",
                _ => "待确认"
            };
            string external = health switch
            {
                ExternalHealthState.Reachable => "可达",
                ExternalHealthState.Unreachable => "持续不可达",
                ExternalHealthState.SuspectedOutage => "异常待确认",
                ExternalHealthState.Misconfigured => "探测目标不足",
                _ => "待验证"
            };
            return $"门户：{portal} · 外网：{external}" + (RecoveryPaused ? " · 维护暂停" : "")
                + (_journal?.Snapshot(0).PersistenceHealthy == false ? " · 恢复记录不可写" : "");
        }
    }

    public Operator ActiveOperator
    {
        get
        {
            var profile = CurrentProfile();
            return PortalAccount.ParseConfigured(profile.Account, profile.Operator).Operator;
        }
    }

    /// <summary>待输入的验证码图片；为空表示当前不需要验证码。</summary>
    public CaptchaImage? PendingCaptcha { get; private set; }
    public bool HasPendingCaptcha => _awaitingCaptcha && _captchaNetworkVersion == Volatile.Read(ref _networkVersion);

    private bool _awaitingCaptcha;
    public LoginResult? LastResult { get; private set; }
    public DateTime? LastCheckAt { get; private set; }

    /// <summary>
    /// 最近一轮巡检时认证门户是否不可达。界面据此区分「未连接」与「不在校园网」——
    /// 这两种在 <see cref="ConnState"/> 里都可能是 Failed/Offline，只有这个标记能分开。
    /// </summary>
    public bool PortalDown => _portalDown;

    /// <summary>当前巡检节奏（秒），供界面显示。</summary>
    public int CurrentDelaySeconds { get; private set; } = 8;

    /// <summary>暂停周期巡检时的占位等待（秒）；网络变化会提前唤醒，不会真等这么久。</summary>
    private const int PausedDelaySeconds = 3600;

    /// <summary>
    /// 暂停周期巡检。锁屏且用户关掉「锁屏保持」时打开：期间不发起任何主动网络请求，
    /// 免得把 S0 低电量待机反复打断（表现为合盖后风扇一阵一阵响）。
    /// 网络变化 / 系统唤醒仍走 RequestImmediateCheck，随时能叫醒。
    /// </summary>
    private volatile bool _periodicPaused;
    public bool PeriodicPaused
    {
        get => _periodicPaused;
        set
        {
            if (_periodicPaused == value) return;
            _periodicPaused = value;
            WakeExternalMonitor();
        }
    }

    public event Action<ConnState, LoginResult?>? StateChanged;
    public event Action<string>? Log;
    public event Action<string>? DiagnosticLog;

    /// <summary>验证码图片变化（到达 / 刷新 / 清除）。</summary>
    public event Action? CaptchaChanged;

    public LoginCoordinator(ICredentialSource store, IEventDispatcher dispatcher, bool launchedAtStartup = false)
        : this(store, dispatcher, null, null, launchedAtStartup)
    {
    }

    public LoginCoordinator(
        ICredentialSource store,
        IEventDispatcher dispatcher,
        IConnectionProfileResolver? resolver,
        bool launchedAtStartup = false)
        : this(store, dispatcher, resolver, null, launchedAtStartup)
    {
    }

    public LoginCoordinator(
        ICredentialSource store,
        IEventDispatcher dispatcher,
        IConnectionProfileResolver? resolver,
        IPortalPortDiscovery? ports,
        bool launchedAtStartup = false, PortalClient? client = null,
        TimeProvider? timeProvider = null, INetworkProbe? externalProbe = null,
        Func<bool>? canRecoverExternal = null, Func<IDisposable?>? beginRecovery = null,
        Action? authenticationAttempted = null, Func<bool>? autoRecoveryBusy = null,
        RecoveryJournal? recoveryJournal = null)
    {
        _client = client ?? new PortalClient();
        _client.Diagnostics += ForwardDiagnostic;
        _ownsClient = client is null;
        _store = store;
        _dispatcher = dispatcher;
        _time = timeProvider ?? TimeProvider.System;
        _journal = recoveryJournal;
        _externalMonitor = externalProbe is null ? null : new ExternalConnectivityMonitor(externalProbe, recoveryJournal);
        _canRecoverExternal = canRecoverExternal;
        _beginRecovery = beginRecovery;
        _authenticationAttempted = authenticationAttempted;
        _autoRecoveryBusy = autoRecoveryBusy;
        _periodicHours = Math.Clamp(store.Settings.ReauthenticateIntervalHours, 0, 8760);
        _periodicAnchor = _time.GetUtcNow();
        _resolver = resolver;
        _ports = ports;
        _startupLoginPending = launchedAtStartup && store.Settings.AutoStart;
    }

    private bool AutoLoginAllowed => !RecoveryPaused && (_store.Settings.AutoReconnect
        || (_startupLoginPending && _store.Settings.AutoStart));

    /// <summary>开机认证成功前持续重试；成功后的掉线认证由自动重连开关控制。</summary>
    private bool AutoReady =>
        AutoLoginAllowed
        && HasEffectiveCredentials();

    private bool HasEffectiveCredentials()
    {
        var profile = CurrentProfile();
        return !string.IsNullOrWhiteSpace(profile.Account) && !string.IsNullOrEmpty(profile.Password);
    }

    public void Start()
    {
        if (_disposed || _loop is not null) return;
        _failures = 0;
        _loop = RunUntilShutdownAsync();
        if (_externalMonitor is not null) _externalLoop = RunExternalUntilShutdownAsync();
    }

    private async Task RunUntilShutdownAsync()
    {
        using var operation = _operations.TryEnter();
        if (operation is not null)
            await RunAsync(operation.Token).ConfigureAwait(false);
    }

    public void SuppressAuto(bool suppress) => _suppressAuto = suppress;

    public void SetStartupLogin(bool pending) => _startupLoginPending = pending;

    public void InvalidateNetwork()
    {
        Interlocked.Increment(ref _networkVersion);
        PortalHealth = PortalHealthState.Unknown;
        InvalidateExternalHealth();
        RequestImmediateCheck();
    }

    /// <summary>
    /// 请求立刻巡检一次（网络恢复、用户手动刷新时用）。
    /// 正在睡的那一轮会被提前叫醒，不用等到下一轮。
    /// </summary>
    public void RequestImmediateCheck()
    {
        Interlocked.Exchange(ref _pendingCheck, 1);
        Volatile.Read(ref _wake)?.TrySetResult(null);
    }

    /// <summary>
    /// 请求重新认证（同时在线设备监测处置完本机连接后调用）。
    ///
    /// 刻意做成无锁：只置一个标志位 + 唤醒等待中的循环。
    /// 守卫那边正拿着自己的锁，如果这里去取协调器的锁就会形成「守卫等协调器、协调器等守卫」的环，
    /// 无锁唤醒从根上避免了这种死锁。
    /// </summary>
    public void RequestReauthenticate() => QueueReauthentication(completeInFlight: false);

    // 已经执行断开/切网的恢复事务必须完成认证，即使此时用户开启维护暂停。
    internal void CompleteRecoveryAuthentication() => QueueReauthentication(completeInFlight: true);

    private void QueueReauthentication(bool completeInFlight)
    {
        Interlocked.Or(ref _forceRelogin, completeInFlight ? 2 : 1);
        Interlocked.Exchange(ref _pendingCheck, 1);
        Volatile.Read(ref _wake)?.TrySetResult(null);
    }

    /// <summary>
    /// 供同时在线设备监测在协调器锁内串行断开本机连接，避免与正在进行的手动登录、切出口或验证码输入撞车。
    /// 返回 true 表示已断开，false 表示断开请求失败，null 表示当前处于等待验证码或网络已切换等不宜断开的状态而安全跳过。
    /// 锁顺序严格单向（守卫 _gate → 协调器 _gate），不会与 RequestReauthenticate 形成死锁。
    /// </summary>
    public async Task<bool?> TryDisconnectForGuardAsync(int port, CancellationToken ct = default)
    {
        using var operation = _operations.TryEnter(ct);
        if (operation is null) return null;

        var token = operation.Token;
        if (!await WaitForGateAsync(token).ConfigureAwait(false)) return null;

        try
        {
            if (_disposed || HasPendingCaptcha) return null;
            int networkVersion = Volatile.Read(ref _networkVersion);
            var profile = CurrentProfile();
            if (string.IsNullOrWhiteSpace(profile.Account) || string.IsNullOrEmpty(profile.Password))
                return null;

            bool disconnected = await _client.DisconnectAsync(port, token).ConfigureAwait(false);
            if (networkVersion != Volatile.Read(ref _networkVersion))
                return null;

            return disconnected;
        }
        finally
        {
            _gate.Release();
        }
    }

    // 外网探测独立于登录临界区与认证退避。
    private async Task RunExternalUntilShutdownAsync()
    {
        using var operation = _operations.TryEnter();
        if (operation is null || _externalMonitor is null) return;
        var ct = operation.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ObserveExternalHealthAsync(ct).ConfigureAwait(false);
                if (!await WaitForExternalCheckAsync(ct).ConfigureAwait(false)) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                LogLine($"外网探测异常：{ex.Message}");
                if (!await WaitForExternalCheckAsync(ct).ConfigureAwait(false)) return;
            }
        }
    }

    internal async Task ObserveExternalHealthAsync(CancellationToken ct)
    {
        if (_periodicPaused || !_store.Settings.UnattendedRecoveryEnabled || _externalMonitor is null) return;
        int epoch = Volatile.Read(ref _healthEpoch);
        var previous = ExternalHealth.State;
        await _externalMonitor.ObserveAsync(_store.Settings, epoch, _time.GetUtcNow(), ct).ConfigureAwait(false);
        if (epoch == Volatile.Read(ref _healthEpoch))
        {
            _journal?.ObserveExternal(_time.GetUtcNow(), ExternalHealth.State);
            if (previous != ExternalHealth.State) RequestImmediateCheck();
        }
    }

    private async Task<bool> WaitForExternalCheckAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _externalPending, 0) == 1) return true;
        var wake = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _externalWake, wake);
        if (Interlocked.Exchange(ref _externalPending, 0) == 1)
        {
            Volatile.Write(ref _externalWake, null);
            return true;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(30), _time, delayCts.Token), wake.Task)
                .ConfigureAwait(false);
            return !ct.IsCancellationRequested;
        }
        finally
        {
            Volatile.Write(ref _externalWake, null);
            delayCts.Cancel();
        }
    }

    private void WakeExternalMonitor()
    {
        Interlocked.Exchange(ref _externalPending, 1);
        Volatile.Read(ref _externalWake)?.TrySetResult(null);
    }

    private void InvalidateExternalHealth()
    {
        Interlocked.Increment(ref _healthEpoch);
        WakeExternalMonitor();
    }

    private void ApplyPortalOnline(LoginResult result)
    {
        switch (ExternalHealth.State)
        {
            case ExternalHealthState.Disabled:
            case ExternalHealthState.Reachable:
                SetState(ConnState.Online, result);
                break;
            case ExternalHealthState.Misconfigured:
                SetState(ConnState.Failed, LoginResult.Fail("门户已认证，但外网检测需要至少两个独立有效目标"));
                break;
            case ExternalHealthState.Unreachable:
                SetState(ConnState.Failed, LoginResult.Fail("门户已认证，但外网持续不可达"));
                break;
            default:
                SetState(ConnState.Checking, result);
                break;
        }
    }

    private void ReportAuthenticationSucceeded(LoginResult result)
    {
        PortalHealth = PortalHealthState.Authenticated;
        _journal?.Record(_time.GetUtcNow(), RecoveryEventKind.AuthenticationSucceeded, "认证成功，外网状态需独立核验");
        // 新会话不能继承旧会话的健康观测结果。
        if (ExternalHealth.State != ExternalHealthState.Disabled)
            InvalidateExternalHealth();
        ApplyPortalOnline(result);
        if (ExternalHealth.State != ExternalHealthState.Disabled)
            RequestImmediateCheck();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        bool first = true;

        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (_periodicPaused)
                {
                    // 暂停期间一律不发请求 —— 连「被网络变化叫醒」的那一轮也跳过。
                    // 待机时网卡抖一下、宿舍 AP 掉一下都会触发 RequestImmediateCheck，
                    // 真去敲门户就是一次 8 秒超时，正好把 S0 待机拽起来，风扇跟着转。
                    delay = TimeSpan.FromSeconds(PausedDelaySeconds);
                    CurrentDelaySeconds = PausedDelaySeconds;
                }
                else
                {
                    var (ok, portalDown) = await TickAsync(ct).ConfigureAwait(false);
                    _portalDown = portalDown;
                    _failures = ok ? 0 : _failures + 1;

                    delay = NextDelay(first);
                    first = false;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogLine($"巡检异常：{ex.Message}");
                delay = TimeSpan.FromSeconds(15);
            }

            if (!(await SleepAsync(delay, ct).ConfigureAwait(false)).Continue) return;
        }
    }

    /// <summary>
    /// 下一轮间隔。原则：能用才快，不能用就慢 —— 避免无意义地反复请求 Portal。
    /// </summary>
    private TimeSpan NextDelay(bool first)
    {
        if (_periodicPaused)
        {
            // 只挂一个长等待，不发网络请求；Task.Delay 本身不会阻止 S0 待机。
            CurrentDelaySeconds = PausedDelaySeconds;
            return TimeSpan.FromSeconds(PausedDelaySeconds);
        }

        TimeSpan delay;

        if (State == ConnState.Online)
        {
            delay = TimeSpan.FromSeconds(_portalDown ? 30 : Math.Max(4, _store.Settings.CheckIntervalSeconds));
        }
        else if (!AutoReady)
        {
            // 账号/密码没填、或用户关掉了自动重连：没必要每 3 秒去敲一次 Portal
            delay = TimeSpan.FromSeconds(IdleDelaySeconds);
        }
        else if (_failures <= 0)
        {
            delay = TimeSpan.FromSeconds(first ? 2 : 10);
        }
        else if (_portalDown)
        {
            delay = TimeSpan.FromSeconds(Math.Min(PortalDownDelayMax, 10 * _failures));
        }
        else
        {
            // 登录失败（密码错、被锁、欠费…）：10 → 20 → 40 → 80 → 120 指数退避
            delay = TimeSpan.FromSeconds(Math.Min(FailureDelayMax,
                10 * Math.Pow(2, Math.Min(4, _failures - 1))));
        }

        CurrentDelaySeconds = (int)delay.TotalSeconds;
        return delay;
    }

    /// <summary>
    /// 睡到下一轮；期间若有人 RequestImmediateCheck 会被立刻唤醒。
    /// 返回 (是否继续, 是否被显式唤醒)。
    /// </summary>
    private async Task<(bool Continue, bool Woken)> SleepAsync(TimeSpan delay, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _pendingCheck, 0) == 1) return (true, true);
        if (delay <= TimeSpan.Zero) return (true, false);

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _wake, tcs);

        // 发布唤醒点之后再查一次：避免「刚检测完 pending、还没挂上 tcs」这一拍丢信号
        if (Interlocked.Exchange(ref _pendingCheck, 0) == 1)
        {
            Volatile.Write(ref _wake, null);
            return (true, true);
        }

        using var sleepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var delayTask = Task.Delay(delay, _time, sleepCts.Token);
            var done = await Task.WhenAny(delayTask, tcs.Task).ConfigureAwait(false);

            bool woken = done == tcs.Task;
            if (woken)
            {
                Interlocked.Exchange(ref _pendingCheck, 0);
                LogLine("网络状态变化，立即重新检测");
            }
            return (!ct.IsCancellationRequested, woken);
        }
        catch (OperationCanceledException)
        {
            return (false, false);
        }
        finally
        {
            Volatile.Write(ref _wake, null);
            try { sleepCts.Cancel(); } catch { }
        }
    }

    /// <summary>
    /// 取当前生效的登录档案：命中的连接规则优先，没命中就用全局默认。
    /// 没有注入解析器时（老构造）行为与从前完全一致。
    /// </summary>
    private EffectiveProfile CurrentProfile()
    {
        var profile = _resolver?.Resolve() ?? DefaultProfile();
        var active = Volatile.Read(ref _outletOverride);
        return active is not null && active.Network == Volatile.Read(ref _networkVersion)
            && active.Source.Account == profile.Account && active.Source.Rule?.Id == profile.Rule?.Id
            && active.Source.Operator.Equals(profile.Operator)
            ? profile with { Operator = active.Profile.Operator, Account = active.Profile.Account }
            : profile;
    }

    private EffectiveProfile DefaultProfile()
    {
        var s = _store.Settings;
        return new EffectiveProfile
        {
            Account = s.Account ?? "",
            Password = _store.LoadPassword(),
            Port = PortalClient.IsKnownPort(s.DefaultPort) ? s.DefaultPort : 8603,
            Operator = s.Operator,
            Rule = null,
            IsDefault = true
        };
    }

    /// <summary>
    /// 解析当前生效档案，并确保接入端口是最新的。
    ///
    /// 端口由门户分配，所以每轮巡检前都要问一次门户「我该走哪个端口」；
    /// 发现服务内部有 30 秒缓存，不会每次都真的发请求。
    /// </summary>
    private async Task<EffectiveProfile> ResolveProfileAsync(CancellationToken ct)
    {
        if (_ports is not null)
        {
            try
            {
                var discovered = await _ports.DiscoverAsync(ct).ConfigureAwait(false);
                if (discovered is > 0) _resolver?.SetDiscoveredPort(discovered.Value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // 读不到端口不是致命错误：继续用兜底端口
            }
        }

        return CurrentProfile();
    }

    /// <summary>一次完整巡检：查状态 → 必要时登录。返回 (是否正常, Portal 是否不可达)。</summary>
    private async Task<(bool ok, bool portalDown)> TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await TickCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _forcedRecoveryActive, 0);
            _gate.Release();
        }
    }

    private async Task<(bool ok, bool portalDown)> TickCoreAsync(CancellationToken ct)
    {
        int networkVersion = Volatile.Read(ref _networkVersion);
        if (_awaitingCaptcha && _captchaNetworkVersion != networkVersion) ClearCaptcha();
        var profile = await ResolveProfileAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (networkVersion != Volatile.Read(ref _networkVersion)) return (true, false);
        int port = profile.Port;

        bool periodic = PeriodicReauthenticationDue();
        int request = Interlocked.Exchange(ref _forceRelogin, 0);
        bool forced = request != 0;
        if (forced) Volatile.Write(ref _forcedRecoveryActive, 1);
        bool completeInFlight = (request & 2) != 0;
        bool force = forced || periodic;

        // 强制重登的意图还没被执行就提前返回时（网络切换、Portal 不可达、等验证码……），
        // 把标志放回去，否则「守卫要求重新认证」会在这一轮里悄悄丢掉。
        void RestoreForce()
        {
            if (forced) Interlocked.Or(ref _forceRelogin, request);
        }

        var status = await _client.GetStatusAsync(port, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (networkVersion != Volatile.Read(ref _networkVersion))
        {
            RestoreForce();
            return (true, false);
        }
        LastCheckAt = _time.GetLocalNow().DateTime;
        PortalHealth = status.Success ? PortalHealthState.Authenticated
            : IsPortalDownMessage(status.Message) ? PortalHealthState.Unreachable : PortalHealthState.Unauthenticated;

        _journal?.ObserveMaintenance(_time.GetUtcNow(), RecoveryPaused);
        // 维护期间继续观察状态，但丢弃自动恢复请求，不积攒过时的断网动作。
        if (RecoveryPaused && !completeInFlight)
        {
            _portalDown = PortalHealth == PortalHealthState.Unreachable;
            if (status.Success) ApplyPortalOnline(status);
            else if (_awaitingCaptcha) SetState(ConnState.CaptchaRequired, LastResult);
            else if (ExternalHealth.State == ExternalHealthState.Reachable) SetState(ConnState.Online, status);
            else SetState(_portalDown ? ConnState.Failed : ConnState.Offline, status);
            return (true, _portalDown);
        }

        using var recovery = status.Success && !force && ExternalHealth.State == ExternalHealthState.Unreachable
            && !_suppressAuto && AutoLoginAllowed && HasEffectiveCredentials() && !_awaitingCaptcha
            && (_canRecoverExternal?.Invoke() ?? true)
            ? _beginRecovery?.Invoke() : null;
        bool externalRepair = false;
        if (status.Success && !force)
        {
            _startupLoginPending = false;
            NoteIdleReason(null);
            if (_awaitingCaptcha) ClearCaptcha();
            _portalDown = false;
            int healthEpoch = Volatile.Read(ref _healthEpoch);
            if (_externalMonitor is not null && ExternalHealth.State == ExternalHealthState.Unreachable
                && !_suppressAuto && AutoLoginAllowed && HasEffectiveCredentials() && !_awaitingCaptcha
                && (_canRecoverExternal?.Invoke() ?? true)
                && (_beginRecovery is null || recovery is not null)
                && _externalMonitor.TryClaimRepair(healthEpoch, _time.GetUtcNow()))
            {
                SetState(ConnState.Connecting, status);
                LogLine("外网连续不可达，尝试恢复本机认证会话…");
                _authenticationAttempted?.Invoke();
                bool disconnected = await _client.DisconnectAsync(port, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (networkVersion != Volatile.Read(ref _networkVersion))
                {
                    AbortConnecting();
                    return (true, false);
                }
                if (!disconnected)
                {
                    _journal?.Record(_time.GetUtcNow(), RecoveryEventKind.ExternalDisconnectFailed, "断开本机认证失败");
                    SetState(ConnState.Failed, LoginResult.Fail("恢复失败：未能断开本机原认证会话"));
                    return (false, false);
                }
                externalRepair = true;
                force = true;
            }

            if (!externalRepair)
            {
                ApplyPortalOnline(status);
                // 外网监测使用独立节奏，不消耗认证失败退出后的退避次数。
                return (true, false);
            }
        }

        using var periodicRecovery = periodic && status.Success && !_awaitingCaptcha ? _beginRecovery?.Invoke() : null;
        if (periodic && status.Success && !_awaitingCaptcha)
        {
            if (_beginRecovery is not null && periodicRecovery is null)
            {
                _periodicAnchor = _time.GetUtcNow() - TimeSpan.FromHours(_periodicHours);
                RestoreForce();
                ApplyPortalOnline(status);
                return (true, false);
            }
            LogLine("定时重新认证到期，正在断开原连接…");
            bool disconnected = await _client.DisconnectAsync(port, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!disconnected)
            {
                RestoreForce();
                _portalDown = false;
                SetState(ConnState.Failed, LoginResult.Fail("断开原连接失败，未执行定时重新认证"));
                return (false, false);
            }
            if (networkVersion != Volatile.Read(ref _networkVersion))
            {
                RestoreForce();
                return (true, false);
            }
        }

        bool portalDown = status.Message.Contains("Portal", StringComparison.Ordinal)
                          || status.Message.Contains("超时", StringComparison.Ordinal);

        if (portalDown)
        {
            RestoreForce();
            NoteIdleReason("portal");
            _portalDown = true;
            if (ExternalHealth.State == ExternalHealthState.Reachable)
            {
                SetState(ConnState.Online, status);
                return (true, true);
            }
            SetState(ConnState.Failed, status);
            return (false, true);
        }

        _portalDown = false;

        // 已经在等用户填验证码：别再自动提交，否则会把用户手里的验证码刷掉。
        // 这轮没真正登录，强制重登标志留着，等验证码结束再执行。
        if (_awaitingCaptcha)
        {
            RestoreForce();
            SetState(ConnState.CaptchaRequired, LastResult);
            return (true, false);
        }

        // 离线：是否允许自动登录
        var account = profile.Account;
        var password = profile.Password;

        if (_suppressAuto || (!force && (_autoRecoveryBusy?.Invoke() ?? false)) || (!AutoLoginAllowed && !force)
            || string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
        {
            RestoreForce();
            NoteIdleReason("idle");
            SetState(ConnState.Offline, status);
            return (true, false);
        }

        // 普通及定时认证也需要协调权；守卫/故障转移发出的强制认证由其自身租约负责。
        bool needsOwnLease = !forced && !externalRepair && periodicRecovery is null;
        using var ordinaryRecovery = needsOwnLease ? _beginRecovery?.Invoke() : null;
        if (needsOwnLease && _beginRecovery is not null && ordinaryRecovery is null)
        {
            RestoreForce();
            return (true, false);
        }

        NoteIdleReason(null);
        if (force) LogLine("收到重新认证请求，正在重新登录…");
        SetState(ConnState.Connecting, status);
        LogLine("检测到未认证，正在自动登录…");

        _authenticationAttempted?.Invoke();
        var r = await _client
            .LoginAsync(port, account, password, profile.Operator, ct, force)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (networkVersion != Volatile.Read(ref _networkVersion))
        {
            AbortConnecting();
            return (true, false);
        }

        if (r.Success)
        {
            ClearCaptcha();
            _startupLoginPending = false;
            _periodicAnchor = _time.GetUtcNow();
            _portalDown = false;
            ReportAuthenticationSucceeded(r);
            LogLine($"认证成功 · {r.Account ?? account} · {r.Ip ?? "IP 未知"}");
            return (true, false);
        }

        if (r.NeedCaptcha)
        {
            _portalDown = false;
            await EnterCaptchaAsync(r, profile, networkVersion, ct).ConfigureAwait(false);
            return (true, false);
        }

        bool loginPortalDown = IsPortalDownMessage(r.Message);
        PortalHealth = loginPortalDown ? PortalHealthState.Unreachable : PortalHealthState.Unauthenticated;
        _portalDown = loginPortalDown;
        SetState(ConnState.Failed, r);
        LogLine($"登录失败：{r.Message}");
        return (false, loginPortalDown);
    }

    private static bool IsPortalDownMessage(string message) =>
        message.Contains("Portal", StringComparison.Ordinal)
        || message.Contains("超时", StringComparison.Ordinal);

    /// <summary>同一个原因只写一条日志，避免慢速巡检把日志刷满。</summary>
    private void NoteIdleReason(string? reason)
    {
        if (_idleReason == reason) return;
        _idleReason = reason;

        if (reason == "idle")
            LogLine($"未配置账号/密码或已关闭自动重连，巡检放慢到 {IdleDelaySeconds} 秒一次");
        else if (reason == "portal")
            LogLine("认证门户不可达（可能不在校园网），已放慢巡检");
    }

    /// <summary>用户手动点击登录/重连。</summary>
    public async Task ManualConnectAsync(Operator? switchOutlet = null, bool reconnect = false)
    {
        using var operation = _operations.TryEnter();
        if (operation is null || !await WaitForGateAsync(operation.Token).ConfigureAwait(false)) return;
        var ct = operation.Token;
        try
        {
            using var recovery = _beginRecovery?.Invoke();
            if (_beginRecovery is not null && recovery is null)
            {
                LogLine("其他自动恢复正在进行，请稍后重试手动连接");
                return;
            }
            int networkVersion = Volatile.Read(ref _networkVersion);
            var profile = await ResolveProfileAsync(ct).ConfigureAwait(false);
            if (networkVersion != Volatile.Read(ref _networkVersion)) return;
            var source = _resolver?.Resolve() ?? DefaultProfile();
            if (switchOutlet is { } selected)
            {
                profile = profile with
                {
                    Account = PortalAccount.StripKnownSuffix(profile.Account),
                    Operator = selected
                };
            }
            int port = profile.Port;

            var account = profile.Account;
            var password = profile.Password;

            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
            {
                Push(ConnState.Offline, LoginResult.Fail("请先填写账号与密码"));
                return;
            }

            SetState(ConnState.Connecting, null);
            if (reconnect || switchOutlet is not null)
            {
                bool disconnected = await _client.DisconnectAsync(port, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!disconnected)
                {
                    string message = switchOutlet is null ? "断开原连接失败，未重新登录" : "断开原连接失败，未切换出口";
                    SetState(ConnState.Failed, LoginResult.Fail(message));
                    LogLine(message);
                    return;
                }
                if (networkVersion != Volatile.Read(ref _networkVersion))
                {
                    AbortConnecting();
                    return;
                }
                ClearCaptcha();
                if (switchOutlet is not null)
                {
                    Volatile.Write(ref _outletOverride, new OutletOverride(profile, source, networkVersion));
                }
            }
            LogLine("正在登录…");

            _authenticationAttempted?.Invoke();
            var r = await _client.LoginAsync(port, account, password, profile.Operator, ct,
                force: reconnect || switchOutlet is not null).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (networkVersion != Volatile.Read(ref _networkVersion))
            {
                AbortConnecting();
                return;
            }
            if (r.Success)
            {
                _startupLoginPending = false;
                _failures = 0;
                _portalDown = false;
                ClearCaptcha();
                _periodicAnchor = _time.GetUtcNow();
                // 用户显式完成当前网络的认证后，无须再执行旧的排队重登。
                Interlocked.Exchange(ref _forceRelogin, 0);
                ReportAuthenticationSucceeded(r);
                LogLine(r.AlreadyOnline ? "当前已在线" : $"登录成功 · {r.Account ?? account} · {r.Ip ?? "IP 未知"}");
            }
            else if (r.NeedCaptcha)
            {
                _portalDown = false;
                await EnterCaptchaAsync(r, profile, networkVersion, ct).ConfigureAwait(false);
            }
            else
            {
                _portalDown = IsPortalDownMessage(r.Message);
                SetState(ConnState.Failed, r);
                LogLine($"登录失败：{r.Message}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 程序退出 / 取消：界面正在关闭，不必再改状态
        }
        catch (Exception ex)
        {
            // 任何意外异常都不能把界面留在「正在连接」上
            SetState(ConnState.Failed, LoginResult.Fail($"连接异常：{ex.Message}"));
            LogLine($"连接异常：{ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ────────────────────────── 图形验证码 ──────────────────────────

    /// <summary>取一张验证码并切到「等输入」状态。</summary>
    private async Task EnterCaptchaAsync(LoginResult r, EffectiveProfile profile, int networkVersion, CancellationToken ct)
    {
        if (networkVersion != Volatile.Read(ref _networkVersion)) return;
        _captchaProfile = profile;
        _captchaNetworkVersion = networkVersion;
        _awaitingCaptcha = true;
        LastResult = r;

        try
        {
            PendingCaptcha = await _client
                .FetchCaptchaAsync(profile.Port, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ClearCaptcha();
            throw;
        }
        catch
        {
            PendingCaptcha = null;
        }

        if (networkVersion != Volatile.Read(ref _networkVersion))
        {
            AbortConnecting();
            ClearCaptcha();
            return;
        }
        if (ct.IsCancellationRequested)
        {
            ClearCaptcha();
            return;
        }

        LogLine(PendingCaptcha is null
            ? "Portal 要求验证码，但没能取到图片"
            : "Portal 要求输入验证码，请在窗口里填写");

        SetState(ConnState.CaptchaRequired, r);
        PushCaptcha();
    }

    /// <summary>提交用户输入的验证码。</summary>
    public async Task<LoginResult> SubmitCaptchaAsync(string code)
    {
        using var operation = _operations.TryEnter();
        if (operation is null) return LoginResult.Fail("程序正在退出");
        var ct = operation.Token;
        if (string.IsNullOrWhiteSpace(code))
            return LoginResult.Captcha("请输入验证码");

        if (!await WaitForGateAsync(ct).ConfigureAwait(false)) return LoginResult.Fail("程序正在退出");
        try
        {
            if (_captchaProfile is not { } profile || _captchaNetworkVersion != Volatile.Read(ref _networkVersion))
            {
                ClearCaptcha();
                return LoginResult.Fail("验证码已过期，请重新登录");
            }
            var account = profile.Account;
            SetState(ConnState.Connecting, null);
            LogLine("正在提交验证码…");

            _authenticationAttempted?.Invoke();
            var r = await _client
                .LoginAsync(profile.Port, account, profile.Password, profile.Operator, code.Trim(), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_captchaNetworkVersion != Volatile.Read(ref _networkVersion))
            {
                AbortConnecting();
                ClearCaptcha();
                return LoginResult.Fail("网络已切换，请重新登录");
            }

            if (r.Success)
            {
                _startupLoginPending = false;
                _failures = 0;
                _portalDown = false;
                ClearCaptcha();
                _periodicAnchor = _time.GetUtcNow();
                ReportAuthenticationSucceeded(r);
                LogLine($"认证成功 · {r.Account ?? account} · {r.Ip ?? "IP 未知"}");
                return r;
            }

            if (r.NeedCaptcha)
            {
                // 码错/过期：换一张，继续等输入
                _awaitingCaptcha = true;
                try { PendingCaptcha = await _client.FetchCaptchaAsync(profile.Port, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { PendingCaptcha = null; }

                if (_captchaNetworkVersion != Volatile.Read(ref _networkVersion))
                {
                    AbortConnecting();
                    ClearCaptcha();
                    return LoginResult.Fail("网络已切换，请重新登录");
                }
                if (ct.IsCancellationRequested)
                {
                    ClearCaptcha();
                    return LoginResult.Fail("程序正在退出");
                }

                _portalDown = false;
                SetState(ConnState.CaptchaRequired, r);
                PushCaptcha();
                LogLine($"验证码未通过：{r.Message}");
                return r;
            }

            ClearCaptcha();
            _portalDown = IsPortalDownMessage(r.Message);
            SetState(ConnState.Failed, r);
            LogLine($"登录失败：{r.Message}");
            return r;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return LoginResult.Fail("程序正在退出");
        }
        catch (Exception ex)
        {
            // 提交验证码时出意外也不能把状态留在「正在连接」
            var failed = LoginResult.Fail($"验证码提交异常：{ex.Message}");
            ClearCaptcha();
            _portalDown = false;
            SetState(ConnState.Failed, failed);
            LogLine($"验证码提交异常：{ex.Message}");
            return failed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>开发自检用：直接塞一张验证码进来，看界面表现（不联网）。</summary>
    internal void InjectCaptchaForTest(byte[] png)
    {
        _awaitingCaptcha = true;
        PendingCaptcha = new CaptchaImage(png, "演示：按图输入后回车");
        SetState(ConnState.CaptchaRequired, LoginResult.Captcha("本次登录需要输入图片验证码"));
        PushCaptcha();
    }

    /// <summary>换一张验证码。</summary>
    public async Task RefreshCaptchaAsync()
    {
        using var operation = _operations.TryEnter();
        if (operation is null || !await WaitForGateAsync(operation.Token).ConfigureAwait(false)) return;
        try
        {
            if (!_awaitingCaptcha || _captchaProfile is not { } profile
                || _captchaNetworkVersion != Volatile.Read(ref _networkVersion)) return;

            try
            {
                PendingCaptcha = await _client.FetchCaptchaAsync(profile.Port, operation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                PendingCaptcha = null;
            }

            if (_captchaNetworkVersion != Volatile.Read(ref _networkVersion))
            {
                ClearCaptcha();
                SetState(ConnState.Idle, null);
                RequestImmediateCheck();
                return;
            }
            if (operation.Token.IsCancellationRequested)
            {
                ClearCaptcha();
                return;
            }

            PushCaptcha();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ClearCaptcha()
    {
        _captchaProfile = null;
        _awaitingCaptcha = false;
        PendingCaptcha = null;
        PushCaptcha();
    }

    /// <summary>执行一轮巡检，包括配置允许的自动登录。</summary>
    public async Task RefreshAsync()
    {
        using var operation = _operations.TryEnter();
        if (operation is null) return;
        // Wait(0) 是原子的：巡检正忙时不再插一脚，改为让下一轮提前跑
        if (!_gate.Wait(0))
        {
            RequestImmediateCheck();
            return;
        }

        try
        {
            var (ok, portalDown) = await TickCoreAsync(operation.Token).ConfigureAwait(false);
            _portalDown = portalDown;
            _failures = ok ? 0 : _failures + 1;
        }
        catch (OperationCanceledException) { }
        finally
        {
            Volatile.Write(ref _forcedRecoveryActive, 0);
            _gate.Release();
        }
    }

    public async Task<string?> RefreshStatusAsync()
    {
        using var operation = _operations.TryEnter();
        if (operation is null) return null;
        if (!_gate.Wait(0)) return "后台正在检查连接或认证，请稍后刷新";

        try
        {
            if (HasPendingCaptcha) return "认证进行中，请先完成验证码";
            int networkVersion = Volatile.Read(ref _networkVersion);
            int configuredPort = _store.Settings.DefaultPort;
            int port = _ports?.CurrentPort ?? (PortalClient.IsKnownPort(configuredPort) ? configuredPort : 8603);
            if (networkVersion != Volatile.Read(ref _networkVersion)) return null;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            LoginResult status;
            try
            {
                status = await _client.GetStatusAsync(port, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                status = LoginResult.Fail("连接超时");
            }
            if (operation.Token.IsCancellationRequested
                || networkVersion != Volatile.Read(ref _networkVersion)) return null;
            if (budget.IsCancellationRequested) return "刷新超时，请稍后重试";
            if (!status.Success && status.Message != "未认证")
                return $"刷新失败：{status.Message}";

            LastCheckAt = _time.GetLocalNow().DateTime;
            PortalHealth = status.Success ? PortalHealthState.Authenticated : PortalHealthState.Unauthenticated;
            _portalDown = false;
            if (status.Success) ApplyPortalOnline(status);
            else SetState(ConnState.Offline, status);
            return null;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 操作进行到一半网络切换了：把「正在连接」的占位状态收回来并叫醒下一轮巡检，
    /// 不要让界面一直停在连接中。
    /// </summary>
    private void AbortConnecting()
    {
        if (State == ConnState.Connecting) SetState(ConnState.Idle, null);
        RequestImmediateCheck();
    }

    private void SetState(ConnState state, LoginResult? result)
    {
        State = state;
        LastResult = result;
        Push(state, result);
    }

    private void Push(ConnState state, LoginResult? result)
    {
        _dispatcher.TryEnqueue(() => StateChanged?.Invoke(state, result));
    }

    private void LogLine(string text) => _dispatcher.TryEnqueue(() => Log?.Invoke(text));
    private void ForwardDiagnostic(string text) => DiagnosticLog?.Invoke(text);

    private void PushCaptcha() => _dispatcher.TryEnqueue(() =>
    {
        try { CaptchaChanged?.Invoke(); } catch { }
    });

    private async Task<bool> WaitForGateAsync(CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var stopping = _operations.StopAsync();
        Volatile.Read(ref _wake)?.TrySetResult(null);
        Volatile.Read(ref _externalWake)?.TrySetResult(null);
        await stopping.ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        if (_externalLoop is not null) await _externalLoop.ConfigureAwait(false);

        if (_ownsClient) _client.Dispose();
        _client.Diagnostics -= ForwardDiagnostic;
        _gate.Dispose();
    }
}

