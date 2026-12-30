using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace SNNUAutoLogin.Services;

public sealed record PhysicalEndpointCandidate(IPAddress Address, int InterfaceIndex, bool IsWired);

/// <summary>
/// 物理网卡选择与强制直连绑定：
/// 彻底绕过系统代理、环境变量代理以及 Clash / WireGuard / TUN / VMware / Hyper-V 等虚拟网卡，
/// 确保对校园网认证门户（外网不可达地址）的 TCP 连接直接从实体物理网卡发出。
/// </summary>
public static class PhysicalNetworkSelector
{
    private const SocketOptionName IpUnicastIf = (SocketOptionName)31;

    private static readonly string[] VirtualHints =
    {
        "wi-fi direct", "wireless direct", "bluetooth", "hyper-v", "vmware",
        "virtualbox", "vethernet", "loopback", "tunnel", "tap-windows", "npcap",
        "wintun", "wireguard", "clash", "mihomo", "flclash", "sing-box", "nekobox",
        "nekoray", "v2ray", "xray", "hiddify", "shadowsocks", "proxifier", "surge",
        "outline", "openvpn", "zerotier", "tailscale", "cloudflare", "warp",
        "mullvad", "proton", "softether", "hamachi", "radmin", "anyconnect",
        "fortinet", "sangfor", "easyconnect", "utun", "(tun)", " tun", "tun ",
        "vpn", "virtual", "docker", "wsl"
    };

    public static bool IsVirtualAdapterDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        string d = description.ToLowerInvariant();
        foreach (string hint in VirtualHints)
        {
            if (d.Contains(hint, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsPhysicalCandidate(
        NetworkInterfaceType type,
        OperationalStatus status,
        string? description,
        bool hasUsableIpv4,
        bool hasDefaultGateway) =>
        type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
        && status == OperationalStatus.Up
        && !IsVirtualAdapterDescription(description)
        && hasUsableIpv4
        && hasDefaultGateway;

    public static IReadOnlyList<PhysicalEndpointCandidate> GetPhysicalIpv4Candidates()
    {
        var list = new List<PhysicalEndpointCandidate>();

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return list;
        }

        foreach (var ni in interfaces)
        {
            try
            {
                if (ni.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
                    continue;
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (IsVirtualAdapterDescription(ni.Description))
                    continue;

                var ipProps = ni.GetIPProperties();
                var addr = FirstUsableIpv4(ipProps);
                if (addr is null || !HasDefaultGateway(ipProps))
                    continue;

                int ifIndex = 0;
                try { ifIndex = ipProps.GetIPv4Properties()?.Index ?? 0; } catch { }

                list.Add(new PhysicalEndpointCandidate(
                    addr,
                    ifIndex,
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet));
            }
            catch
            {
            }
        }

        list.Sort(static (a, b) =>
        {
            int wiredCmp = b.IsWired.CompareTo(a.IsWired);
            return wiredCmp != 0 ? wiredCmp : a.InterfaceIndex.CompareTo(b.InterfaceIndex);
        });
        return list;
    }

    public static SocketsHttpHandler ConfigureHandler(
        SocketsHttpHandler handler,
        Func<IReadOnlyList<PhysicalEndpointCandidate>>? candidateProvider = null)
    {
        handler.UseProxy = false;
        handler.Proxy = null;
        var provider = candidateProvider ?? GetPhysicalIpv4Candidates;
        handler.ConnectCallback = (context, ct) => ConnectAsync(context, provider, ct);
        return handler;
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        Func<IReadOnlyList<PhysicalEndpointCandidate>> candidateProvider,
        CancellationToken ct)
    {
        IPAddress? targetIp = await ResolveIpv4Async(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        if (targetIp is not null)
        {
            var candidates = candidateProvider();
            if (candidates.Count > 0)
            {
                Exception? lastError = null;
                foreach (var candidate in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        if (OperatingSystem.IsWindows() && candidate.InterfaceIndex > 0)
                        {
                            try
                            {
                                socket.SetSocketOption(
                                    SocketOptionLevel.IP,
                                    IpUnicastIf,
                                    IPAddress.HostToNetworkOrder(candidate.InterfaceIndex));
                            }
                            catch (SocketException)
                            {
                            }
                        }

                        socket.Bind(new IPEndPoint(candidate.Address, 0));
                        using var attemptCts = candidates.Count > 1
                            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                            : null;
                        attemptCts?.CancelAfter(TimeSpan.FromSeconds(2));
                        await socket.ConnectAsync(
                                new IPEndPoint(targetIp, context.DnsEndPoint.Port),
                                attemptCts?.Token ?? ct)
                            .ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        socket.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        socket.Dispose();
                    }
                }

                if (lastError is not null)
                    ExceptionDispatchInfo.Throw(lastError);
            }
        }

        var fallback = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await fallback.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
            return new NetworkStream(fallback, ownsSocket: true);
        }
        catch
        {
            fallback.Dispose();
            throw;
        }
    }

    private static async ValueTask<IPAddress?> ResolveIpv4Async(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var parsed))
            return parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;

        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            return addrs.Length > 0 ? addrs[0] : null;
        }
        catch
        {
            return null;
        }
    }

    private static IPAddress? FirstUsableIpv4(IPInterfaceProperties ipProps)
    {
        foreach (var ua in ipProps.UnicastAddresses)
        {
            if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
            if (IPAddress.IsLoopback(ua.Address)) continue;

            var b = ua.Address.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) continue;
            return ua.Address;
        }
        return null;
    }

    private static bool HasDefaultGateway(IPInterfaceProperties ipProps)
    {
        foreach (var gw in ipProps.GatewayAddresses)
        {
            if (gw.Address is null || gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
            var b = gw.Address.GetAddressBytes();
            if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) continue;
            return true;
        }
        return false;
    }
}
