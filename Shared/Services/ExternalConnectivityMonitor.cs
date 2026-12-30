using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

public enum ExternalHealthState
{
    Disabled, Unknown, Misconfigured, Reachable, SuspectedOutage, Unreachable
}

public sealed record ExternalHealthSnapshot(ExternalHealthState State, int Epoch, DateTimeOffset? ObservedAt);

/// <summary>独立外网观察结果；仅在同一网络/认证版本内连续失败才允许恢复。</summary>
internal sealed class ExternalConnectivityMonitor
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepairCooldown = TimeSpan.FromMinutes(5);
    private readonly INetworkProbe _probe;
    private readonly RecoveryJournal? _journal;
    private readonly object _gate = new();
    private DateTimeOffset? _lastProbe;
    private DateTimeOffset? _lastRepair;
    private int _epoch = -1;
    private int _failedRounds;
    private ExternalHealthState _state = ExternalHealthState.Unknown;

    public ExternalConnectivityMonitor(INetworkProbe probe, RecoveryJournal? journal = null)
    {
        _probe = probe;
        _journal = journal;
    }

    public ExternalHealthSnapshot Snapshot(int epoch)
    {
        lock (_gate)
            return _epoch == epoch
                ? new(_state, epoch, _lastProbe)
                : new(ExternalHealthState.Unknown, epoch, null);
    }

    public void ResetObservation()
    {
        lock (_gate) ResetLocked();
    }

    private void ResetLocked()
    {
        _lastProbe = null;
        _failedRounds = 0;
        _state = ExternalHealthState.Unknown;
    }

    public async Task<bool?> ObserveAsync(AppSettings settings, int epoch, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_epoch != epoch)
            {
                _epoch = epoch;
                ResetLocked();
            }

            if (_lastProbe is { } previous && now >= previous && now - previous < ProbeInterval)
                return ResultOf(_state);
        }

        var targets = new List<string>();
        if (NetworkProbeService.IsValidTarget(settings.DeviceGuardExternalProbeTarget))
            targets.Add(settings.DeviceGuardExternalProbeTarget.Trim());
        targets.AddRange(NetworkProbeService.ParseTargetList(settings.DeviceGuardFallbackExternalProbeTargets));

        // 同一域名不同路径、同一 IP 的不同写法不能充当独立探测目标。
        var distinct = targets.Select(target => (Target: target, Key: TargetKey(target)))
            .Where(item => item.Key is not null)
            .Select(item => (item.Target, Key: item.Key!))
            .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Target).ToArray();
        if (distinct.Length < 2)
        {
            lock (_gate)
            {
                if (_epoch == epoch)
                {
                    _lastProbe = now;
                    _failedRounds = 0;
                    _state = ExternalHealthState.Misconfigured;
                }
            }
            return null;
        }

        var timeout = TimeSpan.FromSeconds(NetworkProbeService.NormalizeTimeoutSeconds(
            settings.DeviceGuardProbeTimeoutSeconds));
        bool allowProxy = settings.DeviceGuardProbeUseProxyFallback;
        // 正常时只探测主目标，主目标失败后才并发探测备用目标。
        bool reachable = (await _probe.ProbeAsync(distinct[0], timeout, allowProxy, ct)
            .ConfigureAwait(false)).Success;
        ct.ThrowIfCancellationRequested();
        if (!reachable)
        {
            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = distinct.Skip(1).Select(target =>
                _probe.ProbeAsync(target, timeout, allowProxy, round.Token)).ToList();
            while (pending.Count != 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                if ((await completed.ConfigureAwait(false)).Success)
                {
                    reachable = true;
                    await round.CancelAsync().ConfigureAwait(false);
                    foreach (var task in pending)
                        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    break;
                }
                ct.ThrowIfCancellationRequested();
            }
        }

        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_epoch != epoch) return null;
            _lastProbe = now;
            _failedRounds = reachable ? 0 : Math.Min(3, _failedRounds + 1);
            _state = reachable ? ExternalHealthState.Reachable
                : _failedRounds >= 3 ? ExternalHealthState.Unreachable : ExternalHealthState.SuspectedOutage;
        }
        return reachable;
    }

    private static string? TargetKey(string target)
    {
        string text = target.Trim();
        if (IPAddress.TryParse(text, out var address)) return address.ToString();
        if (!Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length != 0 || uri.IdnHost.Length == 0) return null;
        return uri.IdnHost.TrimEnd('.');
    }

    private static bool? ResultOf(ExternalHealthState state) => state switch
    {
        ExternalHealthState.Reachable => true,
        ExternalHealthState.SuspectedOutage or ExternalHealthState.Unreachable => false,
        _ => null
    };

    public bool ConfirmedOutage
    {
        get { lock (_gate) return _state == ExternalHealthState.Unreachable; }
    }

    public bool TryClaimRepair(DateTimeOffset now)
    {
        lock (_gate) return TryClaimRepairLocked(_epoch, now);
    }

    public bool TryClaimRepair(int epoch, DateTimeOffset now)
    {
        lock (_gate) return TryClaimRepairLocked(epoch, now);
    }

    private bool TryClaimRepairLocked(int epoch, DateTimeOffset now)
    {
        if (_epoch != epoch || _state != ExternalHealthState.Unreachable) return false;
        // 网络变化不重置修复冷却，避免抖动绕过限频。
        if (_lastRepair is { } last && (now < last || now - last < RepairCooldown))
            return false;
        if (_journal is not null && !_journal.TryClaimExternalRepair(now, RepairCooldown)) return false;
        _lastRepair = now;
        return true;
    }
}
