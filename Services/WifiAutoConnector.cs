using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 后台按规则顺序自动检索并连接 Wi-Fi：
/// 当存在启用的「无线（指定 SSID）」规则且开启自动重连时，在后台周期或换网/改规则时扫描周边 SSID，
/// 按规则列表先后顺序自动连入优先级最高的可用校园 Wi-Fi。
/// </summary>
internal sealed class WifiAutoConnector : IDisposable
{
    private const long AttemptCooldownMs = 60_000;

    private readonly ICredentialSource _store;
    private readonly NetworkAccessService _access;
    private readonly IPortalPortDiscovery _ports;
    private readonly LoginCoordinator _coordinator;
    private readonly Func<bool> _isPaused;
    private readonly Action<string> _log;
    private readonly DispatcherQueueTimer _timer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;
    private int _inflight;

    public WifiAutoConnector(
        DispatcherQueue dispatcher,
        ICredentialSource store,
        NetworkAccessService access,
        IPortalPortDiscovery ports,
        LoginCoordinator coordinator,
        Func<bool> isPaused,
        Action<string> log)
    {
        _store = store;
        _access = access;
        _ports = ports;
        _coordinator = coordinator;
        _isPaused = isPaused;
        _log = log;

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(15);
        _timer.Tick += (_, _) => TriggerCheck(triggerScan: true);
    }

    public void Start()
    {
        if (_disposed) return;
        _timer.Start();
        TriggerCheck(triggerScan: true);
    }

    public void TriggerCheck(bool triggerScan = true)
    {
        if (_disposed || _isPaused()) return;
        var settings = _store.Settings;
        if (!settings.AutoReconnect || !ConnectionRuleSet.NeedsSsid(settings.ConnectionRules))
            return;

        _ = Task.Run(() => TryStepAsync(triggerScan));
    }

    private async Task TryStepAsync(bool triggerScan)
    {
        if (_disposed) return;

        bool acquired = false;
        try
        {
            acquired = await _gate.WaitAsync(0).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!acquired) return;

        Interlocked.Increment(ref _inflight);
        try
        {
            if (_disposed || _isPaused()) return;
            var settings = _store.Settings;
            if (!settings.AutoReconnect || !ConnectionRuleSet.NeedsSsid(settings.ConnectionRules))
                return;

            var current = _access.GetCurrentWithSsid();
            var available = _access.GetAvailableWifiNetworks(triggerScan);
            long now = Environment.TickCount64;

            var target = WifiAutoConnectPlanner.SelectTarget(
                current.Kind,
                current.Ssid,
                current.SsidReliable,
                settings.ConnectionRules,
                available,
                ssid => _cooldowns.TryGetValue(ssid, out long until) && now < until);

            if (target is null || _disposed) return;

            _cooldowns[target.Rule.Ssid.Trim()] = now + AttemptCooldownMs;
            if (_access.TryConnectWifi(target.Network) && !_disposed)
            {
                _log($"检测到可用 Wi-Fi「{target.Rule.Ssid}」，正在按规则顺序自动连接…");
                _access.Invalidate();
                _ports.Invalidate();
                _coordinator.RequestImmediateCheck();
            }
        }
        catch
        {
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
            if (Interlocked.Decrement(ref _inflight) == 0 && _disposed)
            {
                try { _gate.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timer.Stop(); } catch { }
        if (Volatile.Read(ref _inflight) == 0)
        {
            try { _gate.Dispose(); } catch { }
        }
    }
}
