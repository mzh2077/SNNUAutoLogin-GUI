using Android;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

/// <summary>按当前联网方式判断接入类型，并在有定位权限时读取 Wi-Fi 名称。</summary>
public sealed class AndroidNetworkAccess : INetworkAccessService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(1);

    private readonly Context _context;
    private readonly object _gate = new();
    private NetworkAccessInfo? _cached;

    public AndroidNetworkAccess(Context context)
    {
        _context = context.ApplicationContext!;
    }

    public NetworkAccessInfo GetCurrent()
    {
        lock (_gate)
        {
            if (_cached is { } cached && DateTime.Now - cached.At < CacheTtl)
                return cached;
            var detected = Detect();
            _cached = detected;
            return detected;
        }
    }

    public NetworkAccessInfo GetCurrentWithSsid() => GetCurrent();

    public void Invalidate()
    {
        lock (_gate) _cached = null;
    }

    private NetworkAccessInfo Detect()
    {
        NetworkAccessKind kind = NetworkAccessKind.Unknown;
        string description = "";
        string ssid = "";
        bool reliable = false;
        bool denied = false;
        WifiInfo? wifiInfo = null;

        try
        {
            var connectivity = (ConnectivityManager?)_context.GetSystemService(Context.ConnectivityService);
            var network = connectivity?.ActiveNetwork;
            var capabilities = network is null ? null : connectivity?.GetNetworkCapabilities(network);
            if (capabilities is not null)
            {
                if (capabilities.HasTransport(TransportType.Vpn))
                {
                    kind = NetworkAccessKind.Unknown;
                    description = "VPN";
                }
                else if (capabilities.HasTransport(TransportType.Wifi))
                {
                    kind = NetworkAccessKind.Wireless;
                    description = "Wi-Fi";
                    if (OperatingSystem.IsAndroidVersionAtLeast(29))
                        wifiInfo = capabilities.TransportInfo as WifiInfo;
                }
                else if (capabilities.HasTransport(TransportType.Ethernet))
                {
                    kind = NetworkAccessKind.Wired;
                    description = "以太网";
                }
                else if (capabilities.HasTransport(TransportType.Cellular))
                {
                    kind = NetworkAccessKind.Unknown;
                    description = "移动网络";
                }
            }
        }
        catch (Exception)
        {
            // 读取失败按未知处理
        }

        if (kind == NetworkAccessKind.Wireless)
        {
            if (_context.CheckSelfPermission(Manifest.Permission.AccessFineLocation) != Permission.Granted)
            {
                denied = true;
            }
            else
            {
                try
                {
                    WifiInfo? info = wifiInfo;
                    if (info is null)
                    {
                        var wifi = (WifiManager?)_context.GetSystemService(Context.WifiService);
#pragma warning disable CA1422 // Android 11 起建议从 NetworkCapabilities.TransportInfo 读取，旧系统只能回退到 ConnectionInfo
                        info = wifi?.ConnectionInfo;
#pragma warning restore CA1422
                    }
                    string? raw = info?.SSID;
                    if (!string.IsNullOrEmpty(raw))
                    {
                        ssid = raw.Trim('"');
                        if (ssid == "<unknown ssid>") ssid = "";
                    }
                    reliable = ssid.Length > 0;
                }
                catch (Java.Lang.SecurityException)
                {
                    denied = true;
                    ssid = "";
                    reliable = false;
                }
                catch (Exception)
                {
                    ssid = "";
                    reliable = false;
                }
            }
        }

        return new NetworkAccessInfo
        {
            Kind = kind,
            Ssid = ssid,
            SsidReliable = reliable,
            SsidAccessDenied = denied,
            InterfaceDescription = description,
            At = DateTime.Now
        };
    }
}
