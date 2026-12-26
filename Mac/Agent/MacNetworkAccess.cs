using System.Net.NetworkInformation;
using SNNUAutoLogin.AgentHost;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin.Mac;

/// <summary>
/// macOS 接入方式识别。用系统自带的 route / networksetup 命令，不引入原生库。
/// SSID 在 macOS 10.15 以后受定位权限限制，取不到时只当作「不可靠」，
/// 让规则匹配退回无线任意或默认账号。
/// </summary>
internal sealed class MacNetworkAccess : IAgentNetworkAccess
{
    private sealed record Route(string Interface = "", string Port = "", string Ssid = "",
        NetworkAccessKind Kind = NetworkAccessKind.Unknown, bool Reliable = false);

    private Route _route = new();

    public NetworkAccessInfo GetCurrent()
    {
        var current = Volatile.Read(ref _route);
        return new NetworkAccessInfo
        {
            InterfaceDescription = current.Interface,
            Ssid = current.Ssid,
            Kind = current.Kind,
            SsidReliable = current.Reliable,
            At = DateTime.Now
        };
    }

    public NetworkAccessInfo GetCurrentWithSsid() => GetCurrent();

    public void Invalidate() => Volatile.Write(ref _route, new Route());

    public async Task InitializeAsync(CancellationToken ct) =>
        Volatile.Write(ref _route, await DetectAsync(ct));

    public async Task WatchAsync(Action changed, CancellationToken ct)
    {
        using var signal = new SemaphoreSlim(0, 1);
        void Signal()
        {
            try { signal.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
        NetworkAddressChangedEventHandler addressChanged = (_, _) => Signal();
        NetworkChange.NetworkAddressChanged += addressChanged;
        try
        {
            Volatile.Write(ref _route, await DetectAsync(ct));
            while (!ct.IsCancellationRequested)
            {
                try { await signal.WaitAsync(TimeSpan.FromSeconds(10), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                var current = await DetectAsync(ct);
                if (current != Interlocked.Exchange(ref _route, current)) changed();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { NetworkChange.NetworkAddressChanged -= addressChanged; }
    }

    private static async Task<Route> DetectAsync(CancellationToken ct)
    {
        var route = await MacProcess.RunAsync("/sbin/route",
            ["-n", "get", "202.117.144.205"], ct, seconds: 4);
        if (string.IsNullOrEmpty(route)) return new();
        string device = "";
        foreach (var line in route.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("interface:", StringComparison.Ordinal)) continue;
            device = trimmed["interface:".Length..].Trim();
            break;
        }
        if (device.Length == 0) return new();

        var ports = await MacProcess.RunAsync("/usr/sbin/networksetup",
            ["-listallhardwareports"], ct, seconds: 4);
        string portName = ParseHardwarePort(ports ?? "", device);
        var kind = ClassifyPort(portName, device);

        string ssid = "";
        bool reliable = false;
        if (kind == NetworkAccessKind.Wireless)
        {
            var info = await MacProcess.RunAsync("/usr/sbin/networksetup",
                ["-getairportnetwork", device], ct, seconds: 4);
            ssid = ParseSsid(info ?? "");
            reliable = ssid.Length != 0;
        }

        string description = portName.Length != 0 ? $"{portName} ({device})" : device;
        return new(description, portName, ssid, kind, reliable);
    }

    private static string ParseHardwarePort(string output, string device)
    {
        string port = "";
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Hardware Port:", StringComparison.Ordinal))
            {
                port = line["Hardware Port:".Length..].Trim();
            }
            else if (line.StartsWith("Device:", StringComparison.Ordinal))
            {
                string value = line["Device:".Length..].Trim();
                if (value == device) return port;
            }
        }
        return "";
    }

    private static NetworkAccessKind ClassifyPort(string port, string device)
    {
        string value = port.ToLowerInvariant();
        if (value.Contains("wi-fi", StringComparison.Ordinal)
            || value.Contains("airport", StringComparison.Ordinal)
            || value.Contains("wlan", StringComparison.Ordinal))
            return NetworkAccessKind.Wireless;
        if (value.Contains("ethernet", StringComparison.Ordinal)
            || value.Contains("lan", StringComparison.Ordinal)
            || value.Contains("thunderbolt", StringComparison.Ordinal))
            return NetworkAccessKind.Wired;
        if (device.StartsWith("en", StringComparison.Ordinal)) return NetworkAccessKind.Unknown;
        return NetworkAccessKind.Unknown;
    }

    private static string ParseSsid(string output)
    {
        if (output.Contains("not associated", StringComparison.OrdinalIgnoreCase)
            || output.Contains("redacted", StringComparison.OrdinalIgnoreCase)
            || output.Contains("<redacted>", StringComparison.OrdinalIgnoreCase))
            return "";
        const string prefix = "Current Wi-Fi Network:";
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            return line[prefix.Length..].Trim();
        }
        return "";
    }
}
