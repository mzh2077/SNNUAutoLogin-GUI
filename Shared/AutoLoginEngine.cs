using System;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 跨平台核心运行时引擎：统一组装并协调门户客户端、端口发现、连接规则解析、
/// 外网探测、登录协调器、在线设备管理与同时在线设备监测。
/// 各平台宿主（Windows / Android / Linux / macOS）只需提供平台适配器，
/// 不再各自维护重复的服务连线与网络切换联动。
/// </summary>
public sealed class AutoLoginEngine : IAsyncDisposable
{
    private readonly ICredentialSource _store;
    private readonly INetworkAccessService _access;
    private readonly IWifiSwitcher? _wifiSwitcher;
    private readonly TimeProvider _time;
    private int _networkEpoch;
    private long _lastReauthUtcTicks;
    private bool _disposed;
    private readonly RecoveryLease _recovery = new();

    // 所有会改变连接的恢复动作都使用同一非阻塞租约，避免互相等待和重复断网。
    private sealed class RecoveryLease : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        public bool IsBusy => _gate.CurrentCount == 0;
        public IDisposable? TryBegin() => _gate.Wait(0) ? new Handle(this) : null;
        public async Task<IDisposable?> WaitAsync(CancellationToken ct)
        {
            try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            return new Handle(this);
        }
        public void Dispose() => _gate.Dispose();
        private sealed class Handle(RecoveryLease owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) owner._gate.Release();
            }
        }
    }

    public RecoveryJournal Journal { get; }
    public PortalClient Portal { get; }
    public PortalPortDiscovery Ports { get; }
    public ConnectionProfileResolver Profiles { get; }
    public NetworkProbeService Probe { get; }
    public LoginCoordinator Coordinator { get; }
    public DeviceManager Devices { get; }
    public DeviceGuardService Guard { get; }
    public WifiFailoverService Failover { get; }

    /// <summary>全局网络版本号：每次网络变化或守卫重认证时单调递增。</summary>
    public int NetworkEpoch => Volatile.Read(ref _networkEpoch);

    /// <summary>下一次巡检预计在第几秒后（0 表示正在巡检或已暂停）。</summary>
    public int SecondsUntilNextCheck
    {
        get
        {
            if (Coordinator.LastCheckAt is not { } at) return 0;
            var elapsed = (_time.GetLocalNow().DateTime - at).TotalSeconds;
            int left = (int)Math.Ceiling(Coordinator.CurrentDelaySeconds - elapsed);
            return Math.Clamp(left, 0, 999);
        }
    }

    public AutoLoginEngine(
        ICredentialSource store,
        INetworkAccessService access,
        IEventDispatcher dispatcher,
        bool allowDefaultRulePassword = true,
        bool launchedAtStartup = false,
        Action<string>? guardLog = null,
        PortalClient? portal = null,
        TimeProvider? timeProvider = null,
        IWifiSwitcher? wifiSwitcher = null, string? recoveryJournalPath = null)
    {
        _store = store;
        _access = access;
        _wifiSwitcher = wifiSwitcher;
        _time = timeProvider ?? TimeProvider.System;
        Journal = new RecoveryJournal(recoveryJournalPath);
        Portal = portal ?? new PortalClient();
        Ports = new PortalPortDiscovery(Portal);
        Profiles = new ConnectionProfileResolver(store, access, Ports, allowDefaultRulePassword);
        Probe = new NetworkProbeService();
        Coordinator = new LoginCoordinator(store, dispatcher, Profiles, Ports, launchedAtStartup, client: Portal, timeProvider: _time,
            externalProbe: Probe,
            canRecoverExternal: CanRecoverExternal, beginRecovery: _recovery.TryBegin,
            authenticationAttempted: RecordAuthenticationAttempt, autoRecoveryBusy: () => _recovery.IsBusy,
            recoveryJournal: Journal);
        Devices = new DeviceManager(dispatcher, Portal, ownsClient: false);
        Guard = new DeviceGuardService(
            store,
            Portal,
            Probe,
            () => Profiles.Resolve().Port,
            RequestGuardReauthentication,
            guardLog ?? (_ => { }),
            CanGuardReauthenticate,
            Coordinator.TryDisconnectForGuardAsync,
            timeProvider: _time, beginRecovery: _recovery.TryBegin, waitRecovery: _recovery.WaitAsync);
        Failover = new WifiFailoverService(
            store,
            Probe,
            wifiSwitcher,
            OnFailoverTargetConnected,
            recoverCurrentWifi: RecoverCurrentWifiForFailoverAsync,
            recentlyReauthenticated: WasRecentlyReauthenticated,
            shouldSkipRound: () => Coordinator.RecoveryPaused || Guard.Status.State is DeviceGuardState.Disposing or DeviceGuardState.Reauthenticating,
            isAuthenticating: () => Coordinator.State == ConnState.Connecting
                || (Coordinator.RecoveryAuthenticationPending && !Coordinator.PortalDown),
            hasPendingCaptcha: () => Coordinator.HasPendingCaptcha,
            log: guardLog,
            timeProvider: _time, beginRecovery: _recovery.TryBegin);
    }

    public void Start()
    {
        if (_disposed) return;
        Coordinator.Start();
        Guard.Start();
        Failover.Start();
    }

    /// <summary>当前是否具备守卫重新认证的前置条件（故障转移未在切网、无待输入验证码，且生效档案含账号与密码）。</summary>
    public bool CanGuardReauthenticate()
        => Failover is not { IsBusy: true } && !Coordinator.RecoveryPaused && !_recovery.IsBusy
            && Coordinator.State != ConnState.Connecting && !Coordinator.RecoveryAuthenticationPending && HasReauthenticateCredentials();

    /// <summary>旧版平台 Wi-Fi 自动连接入口也必须参与同一个自动恢复租约。</summary>
    internal IDisposable? TryBeginAutomaticNetworkChange()
    {
        bool Allowed() => !_disposed && !Coordinator.PeriodicPaused && !Coordinator.RecoveryPaused
            && Coordinator.State != ConnState.Connecting && !Coordinator.RecoveryAuthenticationPending
            && !Coordinator.HasPendingCaptcha && !Failover.IsBusy;
        if (!Allowed()) return null;
        var lease = _recovery.TryBegin();
        if (lease is null || Allowed()) return lease;
        lease.Dispose();
        return null;
    }

    private bool CanRecoverExternal()
        => Failover is not { IsBusy: true }
            && Guard.Status.State is not (DeviceGuardState.Disposing or DeviceGuardState.Reauthenticating)
            && !Coordinator.RecoveryAuthenticationPending && !WasRecentlyReauthenticated();

    private bool HasReauthenticateCredentials()
    {
        var profile = Profiles.Resolve();
        return !Coordinator.HasPendingCaptcha && profile.Account.Length != 0 && profile.Password.Length != 0;
    }

    /// <summary>
    /// 统一的网络变化入口：推进网络版本、按顺序失效缓存并唤醒巡检与守卫。
    /// 若宿主刚主动刷新过接入信息（例如 Linux/macOS 的路由监听），传 <paramref name="invalidateAccess"/>=false 避免清空刚采样的路由。
    /// </summary>
    public void NotifyNetworkChanged(bool invalidateAccess = true)
    {
        if (_disposed) return;
        Interlocked.Increment(ref _networkEpoch);
        if (invalidateAccess) _access.Invalidate();
        Ports.Invalidate();
        Devices.Invalidate();
        Coordinator.InvalidateNetwork();
        Guard.NotifyNetworkChanged();
        Failover.NotifyExternalNetworkChanged();
    }

    /// <summary>系统从睡眠恢复：与网络切换一致，作废睡前缓存与待处理验证码并立即重新认证。</summary>
    public void OnSystemResumed(bool invalidateAccess = true) => NotifyNetworkChanged(invalidateAccess);

    /// <summary>切换周期巡检与守卫的暂停状态；返回 true 表示刚从暂停恢复并已触发即时检测。</summary>
    public bool SetPeriodicPaused(bool paused)
    {
        if (_disposed) return false;
        bool wasPaused = Coordinator.PeriodicPaused;
        Coordinator.PeriodicPaused = paused;
        Guard.PeriodicPaused = paused;
        Failover.PeriodicPaused = paused;

        if (wasPaused && !paused)
        {
            Coordinator.RequestImmediateCheck();
            Guard.NotifyNetworkChanged();
            Failover.NotifyExternalNetworkChanged();
            return true;
        }

        return false;
    }

    /// <summary>设置保存后统一通知协调器与守卫重新生效。</summary>
    public void OnSettingsSaved()
    {
        if (_disposed) return;
        Coordinator.InvalidateNetwork();
        _ = Guard.EvaluateAsync();
        _ = Failover.EvaluateAsync();
    }

    private void OnFailoverTargetConnected()
    {
        Journal.Record(_time.GetUtcNow(), RecoveryEventKind.WifiRecoveryRequested, "无线网络切换后请求认证");
        Interlocked.Increment(ref _networkEpoch);
        if (_wifiSwitcher?.InvalidateAccessOnSwitch != false)
            _access.Invalidate();
        Ports.Invalidate();
        Devices.Invalidate();
        Coordinator.InvalidateNetwork();
        // 即使关闭「掉线自动重连」，切换到目标 Wi-Fi 后也必须按对应规则执行一次认证
        Coordinator.CompleteRecoveryAuthentication();
        Guard.NotifyNetworkChanged();
    }

    private bool WasRecentlyReauthenticated()
    {
        long last = Interlocked.Read(ref _lastReauthUtcTicks);
        if (last == 0) return false;
        long elapsed = _time.GetUtcNow().UtcTicks - last;
        return elapsed >= 0 && elapsed < TimeSpan.FromSeconds(90).Ticks;
    }

    private async Task<bool> RecoverCurrentWifiForFailoverAsync(CancellationToken ct)
    {
        if (!HasReauthenticateCredentials()) return false;

        int port = Profiles.Resolve().Port;
        int threshold = _store.Settings.DeviceGuardThreshold is < 1 or > 50 ? 2 : _store.Settings.DeviceGuardThreshold;

        try
        {
            var list = await Portal.GetOnlineDevicesAsync(port, ct).ConfigureAwait(false);
            if (list.Success && list.Devices.Count > threshold)
            {
                _ = await Coordinator.TryDisconnectForGuardAsync(port, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // 查设备失败仍继续触发一次重新认证，尽量给当前 Wi-Fi 自救机会
        }

        RequestGuardReauthentication();
        return true;
    }

    private void RecordAuthenticationAttempt()
    {
        var now = _time.GetUtcNow();
        Interlocked.Exchange(ref _lastReauthUtcTicks, now.UtcTicks);
        Journal.Record(now, RecoveryEventKind.AuthenticationAttempted, "开始认证恢复");
    }

    private void RequestGuardReauthentication()
    {
        var now = _time.GetUtcNow();
        Interlocked.Exchange(ref _lastReauthUtcTicks, now.UtcTicks);
        Journal.Record(now, RecoveryEventKind.GuardRecoveryRequested, "守卫或无线恢复请求认证");
        Devices.Invalidate();
        Interlocked.Increment(ref _networkEpoch);
        Coordinator.CompleteRecoveryAuthentication();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            await Task.WhenAll(
                Failover.DisposeAsync().AsTask(),
                Guard.DisposeAsync().AsTask(),
                Coordinator.DisposeAsync().AsTask(),
                Devices.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        finally
        {
            Ports.Dispose();
            Probe.Dispose();
            Portal.Dispose();
            _recovery.Dispose();
        }
    }
}
