using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>断网自动换 Wi-Fi 的状态。</summary>
public enum WifiFailoverState
{
    /// <summary>已关闭或条件不足（平台不支持 / 规则少于 2 条）。</summary>
    Disabled = 0,

    /// <summary>监视中，按周期探测外网连通性。</summary>
    Watching = 1,

    /// <summary>正在扫描并切换到下一个规则 Wi-Fi。</summary>
    Switching = 2,

    /// <summary>已发起切换，等待链路建立、认证及外网探测。</summary>
    Settling = 3,

    /// <summary>本圈可用规则 Wi-Fi 均已尝试失败，冷却中。</summary>
    Cooldown = 4,

    /// <summary>已成功切换并恢复外网连通，停留在当前 Wi-Fi。</summary>
    Recovered = 5
}

/// <summary>界面与代理展示用的故障转移状态快照。</summary>
public sealed record WifiFailoverStatus
{
    public WifiFailoverState State { get; init; } = WifiFailoverState.Disabled;
    public int FailedRounds { get; init; }
    public int RequiredRounds { get; init; } = WifiFailoverService.DefaultRounds;
    public string CurrentTargetSsid { get; init; } = "";
    public string LastMessage { get; init; } = "";
    public DateTime? NextAllowedAt { get; init; }
    public bool Busy { get; init; }
    public bool Supported { get; init; }
    public int EligibleRuleCount { get; init; }
}

/// <summary>平台 Wi-Fi 扫描与切换抽象。</summary>
public interface IWifiSwitcher
{
    /// <summary>当前平台是否支持自动切换已保存的 Wi-Fi。</summary>
    bool Supported => true;

    /// <summary>切换到目标 Wi-Fi 后是否应清空宿主接入缓存；异步路由监听平台（Linux/macOS）应返回 false。</summary>
    bool InvalidateAccessOnSwitch => true;

    /// <summary>扫描当前可用的 Wi-Fi 列表。</summary>
    Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct);

    /// <summary>尝试连接到目标 Wi-Fi。</summary>
    Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct);

    /// <summary>读取当前接入方式与 SSID。</summary>
    NetworkAccessInfo CurrentAccess();
}

/// <summary>
/// 断网自动换 Wi-Fi 服务：
/// 当开关开启且存在至少 2 条启用的「无线（指定 SSID）」规则时，
/// 每轮独立探测外网目标；连续 N 轮外网不可达时，按连接规则的先后顺序依次尝试其他可用 Wi-Fi，
/// 切换后通知引擎按目标 SSID 对应规则重新认证，直至恢复上线。
/// 恢复后将本轮判定故障的 SSID 抑制一段时间，避免自动重连立刻切回。
/// </summary>
public sealed class WifiFailoverService : IDisposable, IAsyncDisposable
{
    public const int EvaluationIntervalSeconds = DeviceGuardService.GuardIntervalSeconds;
    public const int MinRounds = 2;
    public const int MaxRounds = 10;
    public const int DefaultRounds = 3;
    public const int MinCooldownMinutes = 1;
    public const int MaxCooldownMinutes = 60;
    public const int DefaultCooldownMinutes = 10;
    public const int AssociateTimeoutSeconds = 15;
    public const int MinSettleTimeoutSeconds = 15;
    public const int MaxSettleTimeoutSeconds = 120;
    public const int SettleTimeoutSeconds = 45;
    public const int SettlePollSeconds = 2;

    public static int NormalizeRounds(int rounds)
        => rounds is < MinRounds or > MaxRounds ? DefaultRounds : rounds;

    public static int NormalizeCooldownMinutes(int minutes)
        => minutes is < MinCooldownMinutes or > MaxCooldownMinutes ? DefaultCooldownMinutes : minutes;

    public static int NormalizeSettleTimeoutSeconds(int seconds)
        => seconds is < MinSettleTimeoutSeconds or > MaxSettleTimeoutSeconds ? SettleTimeoutSeconds : seconds;

    private readonly ICredentialSource _store;
    private readonly INetworkProbe _probe;
    private readonly IWifiSwitcher? _switcher;
    private readonly Action _onTargetConnected;
    private readonly Func<CancellationToken, Task<bool>>? _recoverCurrentWifi;
    private readonly Func<bool> _recentlyReauthenticated;
    private readonly Func<bool> _shouldSkipRound;
    private readonly Func<bool> _isAuthenticating;
    private readonly Func<bool> _hasPendingCaptcha;
    private readonly Func<IDisposable?>? _beginRecovery;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly OperationLifetime _operations = new();
    private readonly ConcurrentDictionary<string, byte> _suppressed = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;
    private volatile bool _periodicPaused;

    private WifiFailoverState _state = WifiFailoverState.Disabled;
    private int _failedRounds;
    private string _currentTargetSsid = "";
    private string _recoveredSsid = "";
    private string _lastMessage = "";
    private DateTime? _nextAllowedAt;
    private int _eligibleRuleCount;
    private int _networkVersion;

    public event Action<WifiFailoverStatus>? Changed;

    public bool PeriodicPaused
    {
        get => _periodicPaused;
        set => _periodicPaused = value;
    }

    public bool Supported => _switcher?.Supported == true;

    public bool IsBusy
    {
        get
        {
            lock (_stateGate)
                return _state is WifiFailoverState.Switching or WifiFailoverState.Settling;
        }
    }

    public WifiFailoverStatus Status
    {
        get
        {
            lock (_stateGate)
            {
                return new WifiFailoverStatus
                {
                    State = _state,
                    FailedRounds = _failedRounds,
                    RequiredRounds = NormalizeRounds(_store.Settings.WifiFailoverRounds),
                    CurrentTargetSsid = _currentTargetSsid,
                    LastMessage = _lastMessage,
                    NextAllowedAt = _nextAllowedAt,
                    Busy = _state is WifiFailoverState.Switching or WifiFailoverState.Settling,
                    Supported = Supported,
                    EligibleRuleCount = _eligibleRuleCount
                };
            }
        }
    }

    public WifiFailoverService(
        ICredentialSource store,
        INetworkProbe probe,
        IWifiSwitcher? switcher,
        Action onTargetConnected,
        Func<CancellationToken, Task<bool>>? recoverCurrentWifi = null,
        Func<bool>? recentlyReauthenticated = null,
        Func<bool>? shouldSkipRound = null,
        Func<bool>? isAuthenticating = null,
        Func<bool>? hasPendingCaptcha = null,
        Action<string>? log = null,
        TimeProvider? timeProvider = null, Func<IDisposable?>? beginRecovery = null)
    {
        _store = store;
        _probe = probe;
        _switcher = switcher;
        _onTargetConnected = onTargetConnected;
        _recoverCurrentWifi = recoverCurrentWifi;
        _recentlyReauthenticated = recentlyReauthenticated ?? (() => false);
        _shouldSkipRound = shouldSkipRound ?? (() => false);
        _isAuthenticating = isAuthenticating ?? (() => false);
        _hasPendingCaptcha = hasPendingCaptcha ?? (() => false);
        _beginRecovery = beginRecovery;
        _log = log ?? (_ => { });
        _time = timeProvider ?? TimeProvider.System;
        _eligibleRuleCount = WifiFailoverPlanner.CountEligibleRules(_store.Settings.ConnectionRules);
    }

    public void Start()
    {
        if (_disposed || _loop is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
    }

    /// <summary>
    /// 外部网络变化（非故障转移自己触发）时重置连续失败计数。
    /// 仅当实际切换到其他网络（如用户手动换 Wi-Fi 或插网线）时才解除故障抑制；
    /// 同 Wi-Fi 内的 IPv6/DHCP/路由抖动不会清空抑制，避免立刻切回故障 Wi-Fi。
    /// </summary>
    public void NotifyExternalNetworkChanged()
    {
        if (IsBusy) return;
        Interlocked.Increment(ref _networkVersion);

        string activeTarget;
        bool inCooldown;
        lock (_stateGate)
        {
            _failedRounds = 0;
            activeTarget = _recoveredSsid;
            inCooldown = _nextAllowedAt is not null && _time.GetLocalNow().DateTime < _nextAllowedAt.Value;
        }

        if (!_suppressed.IsEmpty || inCooldown)
        {
            bool keepState = false;
            if (_switcher is { Supported: true })
            {
                try
                {
                    var access = _switcher.CurrentAccess();
                    if (access.Kind == NetworkAccessKind.Wireless
                        && access.SsidReliable
                        && !string.IsNullOrWhiteSpace(access.Ssid))
                    {
                        string cur = access.Ssid.Trim();
                        keepState = (!string.IsNullOrWhiteSpace(activeTarget)
                                     && string.Equals(cur, activeTarget, StringComparison.OrdinalIgnoreCase))
                                    || (inCooldown && _suppressed.ContainsKey(cur));
                    }
                }
                catch { }
            }

            if (!keepState)
            {
                _suppressed.Clear();
                lock (_stateGate)
                {
                    _recoveredSsid = "";
                    _nextAllowedAt = null;
                }
            }
        }
    }

    /// <summary>
    /// 判断某个 SSID 当前是否处于故障抑制状态（供自动重连避让）。
    /// 恢复上线后将持续抑制原故障 SSID，直到当前 Wi-Fi 也断网进入新一轮切换、用户手动换网或关闭功能。
    /// </summary>
    public bool IsSuppressed(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return false;
        if (!_store.Settings.WifiFailoverKeepFallback) return false;
        return _suppressed.ContainsKey(ssid.Trim());
    }

    private void SuppressSsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return;
        _suppressed[ssid.Trim()] = 0;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // 启动后先等一小会儿，避开启动初期登录与设备守卫请求
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), _time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            if (!_periodicPaused)
            {
                try
                {
                    await EvaluateAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Write($"断网换 Wi-Fi 评估异常：{ex.Message}");
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(EvaluationIntervalSeconds), _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>执行一轮评估（单飞）；供后台循环、设置保存与单元测试调用。</summary>
    public async Task EvaluateAsync()
    {
        if (_disposed || _periodicPaused || _store.Settings.IsRecoveryPaused(_time.GetUtcNow())) return;
        using var operation = _operations.TryEnter();
        if (operation is null) return;
        var ct = operation.Token;

        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        try
        {
            await EvaluateLockedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EvaluateLockedAsync(CancellationToken ct)
    {
        if (_disposed) return;

        var settings = _store.Settings;
        int eligibleCount = WifiFailoverPlanner.CountEligibleRules(settings.ConnectionRules);
        int requiredRounds = NormalizeRounds(settings.WifiFailoverRounds);

        if (_switcher is null || !_switcher.Supported)
        {
            SetState(WifiFailoverState.Disabled, 0, eligibleCount, "", "当前平台不支持自动切换 Wi-Fi", null);
            return;
        }

        if (!settings.WifiFailoverEnabled)
        {
            _suppressed.Clear();
            lock (_stateGate) _recoveredSsid = "";
            SetState(WifiFailoverState.Disabled, 0, eligibleCount, "", "断网自动换 Wi-Fi 已关闭", null);
            return;
        }

        if (eligibleCount < 2)
        {
            _suppressed.Clear();
            lock (_stateGate) _recoveredSsid = "";
            SetState(WifiFailoverState.Disabled, 0, eligibleCount, "", "需要至少 2 条启用的「无线（指定 SSID）」规则", null);
            return;
        }

        if (IsCoolingDown())
        {
            SetState(WifiFailoverState.Cooldown, 0, eligibleCount, "", DescribeCooldown(), CurrentNextAllowedAt());
            return;
        }

        if (_shouldSkipRound() || _isAuthenticating() || _hasPendingCaptcha())
        {
            SetState(WifiFailoverState.Watching, CurrentFailedRounds(), eligibleCount, "", "认证或守卫处置中，本轮跳过", null);
            return;
        }

        var access = _switcher.CurrentAccess();
        if (access.Kind == NetworkAccessKind.Wired)
        {
            SetState(WifiFailoverState.Watching, 0, eligibleCount, "", "当前为有线接入，跳过无线轮换", null);
            return;
        }

        string? currentSsid = access.Kind == NetworkAccessKind.Wireless && access.SsidReliable && !string.IsNullOrWhiteSpace(access.Ssid)
            ? access.Ssid.Trim()
            : null;

        if (currentSsid is not null && !WifiFailoverPlanner.HasRuleForSsid(settings.ConnectionRules, currentSsid))
        {
            SetState(WifiFailoverState.Watching, 0, eligibleCount, "", $"当前 Wi-Fi「{currentSsid}」不在连接规则内，不自动切换", null);
            return;
        }

        int networkVersion = Volatile.Read(ref _networkVersion);
        var targets = DeviceGuardService.ResolveProbeTargets(settings);
        var probe = await DeviceGuardService.ProbeExternalWithFallbackAsync(
            _probe,
            targets.External,
            TimeSpan.FromSeconds(targets.Timeout),
            ct,
            settings.DeviceGuardFallbackExternalProbeTargets,
            settings.DeviceGuardProbeUseProxyFallback).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (networkVersion != Volatile.Read(ref _networkVersion))
            return;

        if (probe.Success)
        {
            SetState(WifiFailoverState.Watching, 0, eligibleCount, "", $"外网正常（{probe.Detail}）", null);
            return;
        }

        int failed = CurrentFailedRounds() + 1;
        Write($"外网不可达（连续 {failed}/{requiredRounds} 轮）：{probe.Detail}");

        if (failed < requiredRounds)
        {
            SetState(WifiFailoverState.Watching, failed, eligibleCount, "", $"外网不可达（{failed}/{requiredRounds} 轮）", null);
            return;
        }

        // 探测结果可能已过时；只有拿到共享恢复租约后才改变网络。
        using var recovery = _beginRecovery?.Invoke();
        if ((_beginRecovery is not null && recovery is null) || networkVersion != Volatile.Read(ref _networkVersion)
            || _isAuthenticating() || _hasPendingCaptcha() || _periodicPaused || !_store.Settings.WifiFailoverEnabled
            || _store.Settings.IsRecoveryPaused(_time.GetUtcNow())) return;

        // 阶段一：先在当前 Wi-Fi 上尝试在线设备检测与重新登录；若近期刚由守卫重登过且仍不通则跳过重复重登
        if (_recoverCurrentWifi is not null && !_recentlyReauthenticated())
        {
            string label = string.IsNullOrWhiteSpace(currentSsid) ? "当前 Wi-Fi" : $"「{currentSsid}」";
            Write($"外网连续 {failed} 轮不可达，先对 {label} 检查在线设备并尝试重新登录");
            SetState(WifiFailoverState.Settling, 0, eligibleCount, currentSsid ?? "", $"正在尝试重新登录 {label}…", null);

            bool triggered = false;
            try
            {
                triggered = await _recoverCurrentWifi(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Write($"当前 Wi-Fi 重新登录异常：{ex.Message}");
            }

            if (triggered)
            {
                var currentOutcome = await PollExternalRecoveryAsync(targets, ct).ConfigureAwait(false);
                if (currentOutcome == SettleOutcome.Recovered)
                {
                    Write($"{label} 重新登录后已恢复外网，无需切换 Wi-Fi");
                    SetState(WifiFailoverState.Watching, 0, eligibleCount, currentSsid ?? "", "当前 Wi-Fi 重新登录后已恢复外网", null);
                    return;
                }
                if (currentOutcome == SettleOutcome.CaptchaRequired)
                {
                    Write($"{label} 重新登录需要输入验证码，已暂停切换等待处理");
                    SetState(WifiFailoverState.Watching, 0, eligibleCount, currentSsid ?? "", "需要输入验证码，已暂停切换", null);
                    return;
                }

                if (currentOutcome == SettleOutcome.Aborted)
                {
                    SetState(
                        _store.Settings.WifiFailoverEnabled ? WifiFailoverState.Watching : WifiFailoverState.Disabled,
                        0,
                        eligibleCount,
                        "",
                        "已中断自动切换",
                        null);
                    return;
                }

                Write($"{label} 重新登录未能恢复外网，开始按规则顺序切换其他 Wi-Fi");
            }
            else
            {
                Write($"{label} 当前不具备重新登录条件，直接按规则顺序切换其他 Wi-Fi");
            }
        }
        else if (_recoverCurrentWifi is not null)
        {
            Write("近期已尝试重新登录当前 Wi-Fi 且外网仍不可达，直接按规则顺序切换其他 Wi-Fi");
        }
        else
        {
            Write($"外网连续 {failed} 轮不可达，开始按规则顺序切换 Wi-Fi");
        }

        await RunFailoverCycleAsync(settings, currentSsid, targets, eligibleCount, ct).ConfigureAwait(false);
    }

    private async Task RunFailoverCycleAsync(
        AppSettings settings,
        string? startingSsid,
        (string Internal, string External, int Timeout) targets,
        int eligibleCount,
        CancellationToken ct)
    {
        // 进入新一圈切换时清理旧抑制集合，以便在当前 Wi-Fi 也失效时可重新尝试先前故障过的候选
        _suppressed.Clear();
        lock (_stateGate) _recoveredSsid = "";
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedSsids = new List<string>();
        string? currentSsid = startingSsid;

        if (!string.IsNullOrWhiteSpace(startingSsid))
        {
            tried.Add(startingSsid);
            failedSsids.Add(startingSsid);
        }

        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            // 若用户在中途关闭了开关或进入暂停，立刻收手
            if (!_store.Settings.WifiFailoverEnabled || _periodicPaused || _store.Settings.IsRecoveryPaused(_time.GetUtcNow()))
            {
                SetState(WifiFailoverState.Disabled, 0, eligibleCount, "", "已中断自动切换", null);
                return;
            }

            SetState(WifiFailoverState.Switching, 0, eligibleCount, "", "正在扫描可用 Wi-Fi…", null);
            IReadOnlyList<AvailableWifiNetwork> available;
            try
            {
                available = await _switcher!.ScanAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Write($"扫描可用 Wi-Fi 失败：{ex.Message}");
                available = Array.Empty<AvailableWifiNetwork>();
            }

            // 若当前 SSID 未知，尝试从扫描列表里的已连接项补齐
            if (currentSsid is null)
            {
                foreach (var net in available)
                {
                    if (net is { IsConnected: true } && !string.IsNullOrWhiteSpace(net.Ssid))
                    {
                        currentSsid = net.Ssid.Trim();
                        if (!WifiFailoverPlanner.HasRuleForSsid(settings.ConnectionRules, currentSsid))
                        {
                            Write($"当前 Wi-Fi「{currentSsid}」不在连接规则内，停止切换");
                            SetState(WifiFailoverState.Watching, 0, eligibleCount, "", $"当前 Wi-Fi「{currentSsid}」不在连接规则内，不自动切换", null);
                            return;
                        }
                        if (tried.Add(currentSsid))
                            failedSsids.Add(currentSsid);
                        break;
                    }
                }
            }

            var target = WifiFailoverPlanner.SelectNext(currentSsid, settings.ConnectionRules, available, tried);
            if (target is null)
            {
                foreach (var ssid in failedSsids)
                    SuppressSsid(ssid);

                int cooldownMinutes = NormalizeCooldownMinutes(settings.WifiFailoverCooldownMinutes);
                var until = _time.GetLocalNow().DateTime.AddMinutes(cooldownMinutes);
                Write($"本圈 Wi-Fi 均不可用，{cooldownMinutes} 分钟后重试");
                SetState(WifiFailoverState.Cooldown, 0, eligibleCount, "", DescribeCooldown(until), until);
                return;
            }

            // 扫描可能耗时；维护暂停/锁屏期间不能再开始新的切换。
            if (!_store.Settings.WifiFailoverEnabled || _periodicPaused || _store.Settings.IsRecoveryPaused(_time.GetUtcNow()))
            {
                SetState(WifiFailoverState.Watching, 0, eligibleCount, "", "已中断自动切换", null);
                return;
            }

            string targetSsid = target.Rule.Ssid.Trim();
            tried.Add(targetSsid);
            attempt++;

            int maxAttempts = Math.Max(1, eligibleCount - (string.IsNullOrWhiteSpace(startingSsid) ? 0 : 1));
            Write($"正在切换到「{targetSsid}」（第 {attempt}/{maxAttempts} 个候选）");
            SetState(WifiFailoverState.Switching, 0, eligibleCount, targetSsid, $"正在切换到「{targetSsid}」…", null);

            bool connected;
            try
            {
                connected = await _switcher!.ConnectAsync(target.Network, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Write($"发起连接到「{targetSsid}」失败：{ex.Message}");
                connected = false;
            }

            if (!connected)
            {
                Write($"连接到「{targetSsid}」失败，继续尝试下一个");
                failedSsids.Add(targetSsid);
                continue;
            }

            SetState(WifiFailoverState.Settling, 0, eligibleCount, targetSsid, $"已切换到「{targetSsid}」，正在认证并检测外网…", null);

            var (settleOutcome, associated) = await WaitForRecoveryAsync(targetSsid, targets, ct).ConfigureAwait(false);
            if (settleOutcome == SettleOutcome.Recovered)
            {
                foreach (var ssid in failedSsids)
                    SuppressSsid(ssid);
                lock (_stateGate) _recoveredSsid = targetSsid;

                Write($"已恢复上线，停留在「{targetSsid}」");
                SetState(WifiFailoverState.Recovered, 0, eligibleCount, targetSsid, $"已恢复上线，停留在「{targetSsid}」", null);
                return;
            }

            if (settleOutcome == SettleOutcome.CaptchaRequired)
            {
                foreach (var ssid in failedSsids)
                    SuppressSsid(ssid);
                lock (_stateGate) _recoveredSsid = targetSsid;

                Write($"「{targetSsid}」需要输入验证码，已暂停切换等待处理");
                SetState(WifiFailoverState.Watching, 0, eligibleCount, targetSsid, $"「{targetSsid}」需要验证码，等待处理", null);
                return;
            }

            if (settleOutcome == SettleOutcome.Aborted)
            {
                SetState(
                    _store.Settings.WifiFailoverEnabled ? WifiFailoverState.Watching : WifiFailoverState.Disabled,
                    0,
                    eligibleCount,
                    "",
                    "已中断自动切换",
                    null);
                return;
            }

            Write($"「{targetSsid}」未能恢复外网，继续尝试下一个");
            failedSsids.Add(targetSsid);
            if (associated)
                currentSsid = targetSsid;
        }
    }

    private enum SettleOutcome { Failed, Recovered, CaptchaRequired, Aborted }

    private async Task<(SettleOutcome Outcome, bool Associated)> WaitForRecoveryAsync(
        string targetSsid,
        (string Internal, string External, int Timeout) targets,
        CancellationToken ct)
    {
        var start = _time.GetUtcNow();
        int settleSeconds = NormalizeSettleTimeoutSeconds(_store.Settings.WifiFailoverSettleTimeoutSeconds);
        var associateDeadline = start.AddSeconds(Math.Min(AssociateTimeoutSeconds, settleSeconds));
        var settleDeadline = start.AddSeconds(settleSeconds);

        bool associated = false;
        while (_time.GetUtcNow() < associateDeadline)
        {
            // ConnectAsync 已发起系统切换。即使之后暂停，也先在有界关联窗口内
            // 确认目标并通知引擎，避免设备被留在已换网但未认证的状态。
            ct.ThrowIfCancellationRequested();
            var access = _switcher!.CurrentAccess();
            if (access.Kind == NetworkAccessKind.Wireless
                && access.SsidReliable
                && string.Equals(access.Ssid?.Trim(), targetSsid, StringComparison.OrdinalIgnoreCase))
            {
                associated = true;
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(SettlePollSeconds), _time, ct).ConfigureAwait(false);
        }

        if (!associated)
        {
            // 部分平台（如无权限读取 SSID）可能已连上，尝试通知一次引擎让认证有机会跑
            var fallback = _switcher!.CurrentAccess();
            if (fallback.Kind == NetworkAccessKind.Wireless && !fallback.SsidReliable)
                associated = true;
            else
                return (SettleOutcome.Failed, false);
        }

        // 通知引擎按目标 SSID 对应规则触发认证，先等一个轮询间隔让认证启动
        try { _onTargetConnected(); }
        catch (Exception ex) { Write($"触发目标 Wi-Fi 认证异常：{ex.Message}"); }

        var outcome = await PollExternalRecoveryAsync(targets, ct, settleDeadline).ConfigureAwait(false);
        return (outcome, true);
    }

    private async Task<SettleOutcome> PollExternalRecoveryAsync(
        (string Internal, string External, int Timeout) targets,
        CancellationToken ct,
        DateTimeOffset? deadlineOverride = null)
    {
        var settings = _store.Settings;
        int settleSeconds = NormalizeSettleTimeoutSeconds(settings.WifiFailoverSettleTimeoutSeconds);
        var settleDeadline = deadlineOverride ?? _time.GetUtcNow().AddSeconds(settleSeconds);

        await Task.Delay(TimeSpan.FromSeconds(SettlePollSeconds), _time, ct).ConfigureAwait(false);

        while (_time.GetUtcNow() < settleDeadline)
        {
            ct.ThrowIfCancellationRequested();

            if (!_store.Settings.WifiFailoverEnabled || _periodicPaused || _store.Settings.IsRecoveryPaused(_time.GetUtcNow()))
                return SettleOutcome.Aborted;

            if (_hasPendingCaptcha())
                return SettleOutcome.CaptchaRequired;

            if (!_isAuthenticating())
            {
                var probe = await DeviceGuardService.ProbeExternalWithFallbackAsync(
                    _probe,
                    targets.External,
                    TimeSpan.FromSeconds(targets.Timeout),
                    ct,
                    settings.DeviceGuardFallbackExternalProbeTargets,
                    settings.DeviceGuardProbeUseProxyFallback).ConfigureAwait(false);
                if (probe.Success)
                    return SettleOutcome.Recovered;
            }

            var remaining = settleDeadline - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero) break;
            var delay = remaining < TimeSpan.FromSeconds(SettlePollSeconds)
                ? remaining
                : TimeSpan.FromSeconds(SettlePollSeconds);
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
        }

        return SettleOutcome.Failed;
    }

    private bool IsCoolingDown()
    {
        lock (_stateGate)
            return _nextAllowedAt is not null && _time.GetLocalNow().DateTime < _nextAllowedAt.Value;
    }

    private DateTime? CurrentNextAllowedAt()
    {
        lock (_stateGate) return _nextAllowedAt;
    }

    private int CurrentFailedRounds()
    {
        lock (_stateGate) return _failedRounds;
    }

    private string DescribeCooldown(DateTime? overrideUntil = null)
    {
        DateTime? until = overrideUntil ?? CurrentNextAllowedAt();
        if (until is null) return "冷却中";
        int left = (int)Math.Ceiling((until.Value - _time.GetLocalNow().DateTime).TotalSeconds);
        if (left <= 0) return "冷却中";
        int mins = (left + 59) / 60;
        return left >= 60 ? $"冷却中，约 {mins} 分钟后重试" : $"冷却中，{left} 秒后重试";
    }

    private void SetState(
        WifiFailoverState state,
        int failedRounds,
        int eligibleRuleCount,
        string targetSsid,
        string message,
        DateTime? nextAllowedAt)
    {
        lock (_stateGate)
        {
            _state = state;
            _failedRounds = failedRounds;
            _eligibleRuleCount = eligibleRuleCount;
            _currentTargetSsid = targetSsid;
            _lastMessage = message;
            _nextAllowedAt = nextAllowedAt;
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(Status); } catch { }
    }

    private void Write(string text)
    {
        try { _log(text); } catch { }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _cts?.Cancel();
        await _operations.StopAsync().ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts?.Dispose();
        _gate.Dispose();
    }
}
