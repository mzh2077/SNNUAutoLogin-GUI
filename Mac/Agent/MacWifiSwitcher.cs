using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// macOS 平台 Wi-Fi 切换适配器：使用系统自带的 networksetup 命令。
/// macOS 新版移除了公开的命令行扫描接口，因此以系统保存的「首选网络列表」作为候选，
/// 连接时由钥匙串自动提供密码，以连接结果为准。
/// </summary>
internal sealed class MacWifiSwitcher : IWifiSwitcher
{
    private readonly MacNetworkAccess _network;

    public MacWifiSwitcher(MacNetworkAccess network)
    {
        _network = network;
    }

    public bool Supported => true;
    public bool InvalidateAccessOnSwitch => false;

    public async Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct)
    {
        string? device = await FindWifiDeviceAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(device))
            return Array.Empty<AvailableWifiNetwork>();

        var output = await MacProcess.RunAsync(
            "/usr/sbin/networksetup",
            ["-listpreferredwirelessnetworks", device],
            ct,
            seconds: 5).ConfigureAwait(false);

        if (string.IsNullOrEmpty(output))
            return Array.Empty<AvailableWifiNetwork>();

        var current = _network.GetCurrentWithSsid();
        string? currentSsid = current.Kind == NetworkAccessKind.Wireless && current.SsidReliable
            ? current.Ssid.Trim()
            : null;

        var results = new List<AvailableWifiNetwork>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("Preferred networks on ", StringComparison.OrdinalIgnoreCase)) continue;

            bool isConnected = currentSsid is not null
                && string.Equals(line, currentSsid, StringComparison.OrdinalIgnoreCase);

            results.Add(new AvailableWifiNetwork(
                Guid.Empty,
                line,
                line,
                HasProfile: true,
                IsConnected: isConnected,
                Connectable: true,
                IsOpenNetwork: false,
                SignalQuality: 50));
        }

        return results;
    }

    public async Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct)
    {
        if (network is null || string.IsNullOrWhiteSpace(network.Ssid))
            return false;

        string? device = await FindWifiDeviceAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(device))
            return false;

        var output = await MacProcess.RunAsync(
            "/usr/sbin/networksetup",
            ["-setairportnetwork", device, network.Ssid.Trim()],
            ct,
            seconds: 15).ConfigureAwait(false);

        if (output is null) return false;
        // networksetup 失败时有时退出码仍为 0，需要检查错误提示
        return !output.Contains("Failed to join", StringComparison.OrdinalIgnoreCase)
               && !output.Contains("Could not find network", StringComparison.OrdinalIgnoreCase)
               && !output.Contains("Error:", StringComparison.OrdinalIgnoreCase)
               && !output.Contains("is not a Wi-Fi interface", StringComparison.OrdinalIgnoreCase);
    }

    public NetworkAccessInfo CurrentAccess() => _network.GetCurrentWithSsid();

    private static async Task<string?> FindWifiDeviceAsync(CancellationToken ct)
    {
        var output = await MacProcess.RunAsync(
            "/usr/sbin/networksetup",
            ["-listallhardwareports"],
            ct,
            seconds: 4).ConfigureAwait(false);

        if (string.IsNullOrEmpty(output)) return null;

        bool isWifiPort = false;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Hardware Port:", StringComparison.Ordinal))
            {
                string port = line["Hardware Port:".Length..].Trim().ToLowerInvariant();
                isWifiPort = port.Contains("wi-fi", StringComparison.Ordinal)
                             || port.Contains("airport", StringComparison.Ordinal);
            }
            else if (isWifiPort && line.StartsWith("Device:", StringComparison.Ordinal))
            {
                return line["Device:".Length..].Trim();
            }
        }

        return null;
    }
}
