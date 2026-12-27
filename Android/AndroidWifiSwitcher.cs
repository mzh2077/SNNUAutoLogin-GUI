using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Android;

/// <summary>
/// Android 10+ 禁止第三方应用静默切换已保存的 Wi-Fi。
/// 保留此适配器以明确报告不支持，避免误触发不可靠的切网流程。
/// </summary>
internal sealed class AndroidWifiSwitcher : IWifiSwitcher
{
    private readonly AndroidNetworkAccess _access;

    public AndroidWifiSwitcher(AndroidNetworkAccess access)
    {
        _access = access;
    }

    public bool Supported => false;

    public Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<AvailableWifiNetwork>>(Array.Empty<AvailableWifiNetwork>());

    public Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct)
        => Task.FromResult(false);

    public NetworkAccessInfo CurrentAccess() => _access.GetCurrentWithSsid();
}
