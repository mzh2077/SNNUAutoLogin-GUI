using System;
using System.Threading;
using System.Threading.Tasks;
using SNNUAutoLogin.Services;
using Xunit;

namespace GuardTests;

public sealed class ExternalConnectivityMonitorTests
{
    [Fact]
    public async Task RequiresThreeSpacedFailuresAndCannotBypassRepairCooldownOnNetworkChange()
    {
        var probe = new FakeProbe();
        var monitor = new ExternalConnectivityMonitor(probe);
        var settings = new AppSettings();
        var start = DateTimeOffset.UnixEpoch;

        Assert.False(await monitor.ObserveAsync(settings, 1, start, CancellationToken.None));
        Assert.False(monitor.ConfirmedOutage);
        await monitor.ObserveAsync(settings, 1, start.AddSeconds(1), CancellationToken.None);
        Assert.False(monitor.ConfirmedOutage);
        await monitor.ObserveAsync(settings, 1, start.AddSeconds(30), CancellationToken.None);
        Assert.False(monitor.ConfirmedOutage);
        await monitor.ObserveAsync(settings, 1, start.AddSeconds(60), CancellationToken.None);
        Assert.True(monitor.ConfirmedOutage);
        Assert.True(monitor.TryClaimRepair(start.AddSeconds(60)));
        Assert.False(monitor.TryClaimRepair(start.AddSeconds(61)));

        await monitor.ObserveAsync(settings, 2, start.AddSeconds(90), CancellationToken.None);
        await monitor.ObserveAsync(settings, 2, start.AddSeconds(120), CancellationToken.None);
        await monitor.ObserveAsync(settings, 2, start.AddSeconds(150), CancellationToken.None);
        Assert.True(monitor.ConfirmedOutage);
        Assert.False(monitor.TryClaimRepair(start.AddSeconds(150)));

        probe.Healthy = true;
        Assert.True(await monitor.ObserveAsync(settings, 2, start.AddSeconds(180), CancellationToken.None));
        Assert.False(monitor.ConfirmedOutage);
        Assert.False(monitor.TryClaimRepair(start.AddSeconds(400)));
    }

    [Fact]
    public async Task SingleTargetCannotTriggerRecovery()
    {
        var monitor = new ExternalConnectivityMonitor(new FakeProbe());
        var settings = new AppSettings
        {
            DeviceGuardExternalProbeTarget = "example.test",
            DeviceGuardFallbackExternalProbeTargets = ""
        };
        Assert.Null(await monitor.ObserveAsync(settings, 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        Assert.False(monitor.ConfirmedOutage);
    }

    [Fact]
    public async Task AHealthyTargetPreventsFalseOutage()
    {
        var monitor = new ExternalConnectivityMonitor(new FakeProbe { Healthy = true });
        Assert.True(await monitor.ObserveAsync(new AppSettings(), 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        Assert.False(monitor.ConfirmedOutage);
    }

    [Fact]
    public async Task EquivalentHostTargetsAreNotIndependent()
    {
        var monitor = new ExternalConnectivityMonitor(new FakeProbe());
        var settings = new AppSettings
        {
            DeviceGuardExternalProbeTarget = "https://example.test/primary",
            DeviceGuardFallbackExternalProbeTargets = "example.test, https://EXAMPLE.test/other"
        };
        Assert.Null(await monitor.ObserveAsync(settings, 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        Assert.Equal(ExternalHealthState.Misconfigured, monitor.Snapshot(1).State);
    }

    [Fact]
    public async Task HealthyPrimaryDoesNotProbeFallbacks()
    {
        var probe = new FakeProbe { Healthy = true };
        var monitor = new ExternalConnectivityMonitor(probe);
        Assert.True(await monitor.ObserveAsync(new AppSettings(), 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        Assert.Equal(1, probe.Calls);
    }

    private sealed class FakeProbe : INetworkProbe
    {
        public bool Healthy { get; set; }
        public int Calls { get; private set; }
        public Task<ProbeResult> ProbeAsync(string target, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ProbeResult { Success = Healthy && target == NetworkProbeService.DefaultExternalTarget });
        }
    }
}
