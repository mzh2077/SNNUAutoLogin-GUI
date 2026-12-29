using System.Text;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Linux;

/// <summary>Linux 平台 Wi-Fi 扫描与切换适配器，基于 NetworkManager 的 nmcli。</summary>
internal sealed class LinuxWifiSwitcher : IWifiSwitcher
{
    private readonly LinuxNetworkAccess _network;

    public LinuxWifiSwitcher(LinuxNetworkAccess network)
    {
        _network = network;
    }

    public bool Supported => true;
    public bool InvalidateAccessOnSwitch => false;

    public async Task<IReadOnlyList<AvailableWifiNetwork>> ScanAsync(CancellationToken ct)
    {
        var profiles = await LoadSavedWifiProfilesAsync(ct).ConfigureAwait(false);
        var output = await LinuxProcess.RunAsync(
            "nmcli",
            ["-t", "-e", "yes", "-f", "IN-USE,SIGNAL,SECURITY,SSID", "device", "wifi", "list", "--rescan", "yes"],
            ct,
            seconds: 15).ConfigureAwait(false);

        if (string.IsNullOrEmpty(output))
            return Array.Empty<AvailableWifiNetwork>();

        var results = new List<AvailableWifiNetwork>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            var fields = SplitEscapedFields(line, 4);
            if (fields.Count < 4) continue;

            bool isConnected = string.Equals(fields[0].Trim(), "*", StringComparison.Ordinal);
            if (!uint.TryParse(fields[1].Trim(), out uint signal)) signal = 0;
            string security = fields[2].Trim();
            string ssid = fields[3];
            if (string.IsNullOrWhiteSpace(ssid)) continue;

            bool isOpen = security.Length == 0 || string.Equals(security, "--", StringComparison.Ordinal);
            bool hasProfile = profiles.TryGetValue(ssid, out var profileName);

            results.Add(new AvailableWifiNetwork(
                Guid.Empty,
                ssid,
                hasProfile ? profileName! : "",
                hasProfile,
                isConnected,
                Connectable: hasProfile || isOpen,
                IsOpenNetwork: isOpen,
                SignalQuality: signal));
        }

        return results;
    }

    public async Task<bool> ConnectAsync(AvailableWifiNetwork network, CancellationToken ct)
    {
        if (network is null || string.IsNullOrWhiteSpace(network.Ssid))
            return false;

        if (network.HasProfile && !string.IsNullOrWhiteSpace(network.ProfileName))
        {
            var result = await LinuxProcess.RunWithExitCodeAsync(
                "nmcli",
                ["connection", "up", "id", network.ProfileName],
                ct,
                seconds: 20).ConfigureAwait(false);
            if (result is not { ExitCode: 0 }) return false;
            await _network.InitializeAsync(ct).ConfigureAwait(false);
            return true;
        }

        if (network.IsOpenNetwork)
        {
            var result = await LinuxProcess.RunWithExitCodeAsync(
                "nmcli",
                ["device", "wifi", "connect", network.Ssid],
                ct,
                seconds: 20).ConfigureAwait(false);
            if (result is not { ExitCode: 0 }) return false;
            await _network.InitializeAsync(ct).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public NetworkAccessInfo CurrentAccess() => _network.GetCurrent();

    private static async Task<Dictionary<string, string>> LoadSavedWifiProfilesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var output = await LinuxProcess.RunAsync(
            "nmcli",
            ["-t", "-e", "yes", "-f", "NAME,TYPE", "connection", "show"],
            ct,
            seconds: 10).ConfigureAwait(false);

        if (string.IsNullOrEmpty(output)) return map;

        foreach (var rawLine in output.Split('\n'))
        {
            var fields = SplitEscapedFields(rawLine.TrimEnd('\r'), 2);
            if (fields.Count < 2) continue;
            string name = fields[0].Trim();
            string type = fields[1].Trim();
            if (name.Length == 0) continue;
            if (!string.Equals(type, "802-11-wireless", StringComparison.OrdinalIgnoreCase)) continue;

            // NetworkManager 的配置名可能与实际 SSID 不同（如 "Auto SNNU-WiFi" 或 "SNNU-WiFi 1"），
            // 优先按 802-11-wireless.ssid 建立映射，查询失败时退回配置名。
            var ssidOutput = await LinuxProcess.RunAsync(
                "nmcli",
                ["-g", "802-11-wireless.ssid", "connection", "show", "id", name],
                ct,
                seconds: 5).ConfigureAwait(false);
            string ssid = (ssidOutput ?? "").Trim();
            if (ssid.Length > 0)
                map.TryAdd(ssid, name);
            map.TryAdd(name, name);
        }
        return map;
    }

    private static List<string> SplitEscapedFields(string line, int maxFields)
    {
        var fields = new List<string>(maxFields);
        var current = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length && line[i + 1] is '\\' or ':')
            {
                current.Append(line[i + 1]);
                i++;
            }
            else if (c == ':' && fields.Count < maxFields - 1)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        fields.Add(current.ToString());
        return fields;
    }
}
