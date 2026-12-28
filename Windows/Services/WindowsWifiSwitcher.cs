using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

/// <summary>Windows 平台的 Wi-Fi 扫描与切换适配器，复用 <see cref="NetworkAccessService"/> 的 WLAN 实现。</summary>
internal sealed class WindowsWifiSwitcher : IWifiSwitcher
{
    private readonly NetworkAccessService _access;

    public WindowsWifiSwitcher(NetworkAccessService access)
    {
        _access = access;
    }

    public bool Supported => true;

    public Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var networks = _access.GetAvailableWifiNetworks(triggerScan: true, forceScan: true);
        return Task.FromResult(networks);
    }

    public Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool ok = _access.TryConnectWifi(network);
        return Task.FromResult(ok);
    }

    public NetworkAccessInfo CurrentAccess()
    {
        _access.Invalidate();
        return _access.GetCurrentWithSsid();
    }
}
