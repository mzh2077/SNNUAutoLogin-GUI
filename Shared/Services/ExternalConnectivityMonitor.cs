using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>真实外网连通性确认，与门户认证状态分开。连续失败才允许破坏性恢复。</summary>
internal sealed class ExternalConnectivityMonitor
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepairCooldown = TimeSpan.FromMinutes(5);
    private readonly INetworkProbe _probe;
    private DateTimeOffset? _lastProbe;
    private DateTimeOffset? _lastRepair;
    private int _epoch = -1;
    private int _failedRounds;
    private bool? _reachable;

    public ExternalConnectivityMonitor(INetworkProbe probe) => _probe = probe;

    public void ResetObservation()
    {
        _lastProbe = null;
        _failedRounds = 0;
        _reachable = null;
    }

    public async Task<bool?> ObserveAsync(AppSettings settings, int epoch, DateTimeOffset now, CancellationToken ct)
    {
        if (_epoch != epoch)
        {
            _epoch = epoch;
            ResetObservation();
        }

        if (_lastProbe is { } previous && now >= previous && now - previous < ProbeInterval)
            return _reachable;

        var targets = new List<string>();
        if (NetworkProbeService.IsValidTarget(settings.DeviceGuardExternalProbeTarget))
            targets.Add(settings.DeviceGuardExternalProbeTarget.Trim());
        targets.AddRange(NetworkProbeService.ParseTargetList(settings.DeviceGuardFallbackExternalProbeTargets));
        var distinct = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // 单一目标异常不足以判断整机没有出口，不能仅凭它断开认证会话。
        if (distinct.Length < 2)
        {
            ResetObservation();
            return null;
        }

        var timeout = TimeSpan.FromSeconds(NetworkProbeService.NormalizeTimeoutSeconds(
            settings.DeviceGuardProbeTimeoutSeconds));
        var results = await Task.WhenAll(distinct.Select(target =>
            _probe.ProbeAsync(target, timeout, settings.DeviceGuardProbeUseProxyFallback, ct)))
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _lastProbe = now;
        _reachable = results.Any(r => r.Success);
        _failedRounds = _reachable.Value ? 0 : Math.Min(3, _failedRounds + 1);
        return _reachable;
    }

    public bool ConfirmedOutage => _reachable == false && _failedRounds >= 3;

    public bool TryClaimRepair(DateTimeOffset now)
    {
        if (!ConfirmedOutage) return false;
        // 即使发生网络变化，也保留修复冷却，避免网络抖动绕过限频。
        if (_lastRepair is { } last && (now < last || now - last < RepairCooldown))
            return false;
        _lastRepair = now;
        return true;
    }
}
