using Android;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

/// <summary>按当前联网方式判断接入类型，并在权限允许时读取 Wi-Fi 名称。</summary>
public sealed class AndroidNetworkAccess : INetworkAccessService
{
    public const string NearbyWifiDevicesPermission = "android.permission.NEARBY_WIFI_DEVICES";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(1);

    private readonly Context _context;
    private readonly object _gate = new();
    private NetworkAccessInfo? _cached;
    private Network? _trackedWifi;
    private NetworkCapabilities? _trackedWifiCaps;

    public AndroidNetworkAccess(Context context)
    {
        _context = context.ApplicationContext!;
    }

    // Android 13+ 仅授 NEARBY_WIFI_DEVICES (neverForLocation) 会被系统隐藏 SSID 为 <unknown ssid>，
    // 读取真实 Wi-Fi 名称在各版本均需精确定位权限。
    public static string RequiredSsidPermission => Manifest.Permission.AccessFineLocation!;

    public static bool HasSsidPermission(Context context) =>
        context.CheckSelfPermission(RequiredSsidPermission) == Permission.Granted;

    public void UpdateTrackedWifi(Network? network, NetworkCapabilities? capabilities)
    {
        lock (_gate)
        {
            _trackedWifi = network;
            _trackedWifiCaps = capabilities;
            _cached = null;
        }
    }

    public void ClearTrackedWifi(Network network)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_trackedWifi, network) || _trackedWifi?.Equals(network) == true)
            {
                _trackedWifi = null;
                _trackedWifiCaps = null;
                _cached = null;
            }
        }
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

    /// <summary>认证请求绑定到当前 Wi-Fi 网络（含未认证的校园网 Wi-Fi）；无 Wi-Fi 或 VPN 激活时解除绑定。</summary>
    public void ApplyProcessNetworkBinding()
    {
        try
        {
            var connectivity = (ConnectivityManager?)_context.GetSystemService(Context.ConnectivityService);
            if (connectivity is null) return;
            var active = connectivity.ActiveNetwork;
            var activeCaps = active is null ? null : connectivity.GetNetworkCapabilities(active);
            if (activeCaps is not null && activeCaps.HasTransport(TransportType.Vpn))
            {
                connectivity.BindProcessToNetwork(null);
                return;
            }
            if (active is not null && activeCaps is not null && activeCaps.HasTransport(TransportType.Wifi))
            {
                connectivity.BindProcessToNetwork(active);
                return;
            }

            // 移动数据开启时，未通过互联网校验的校园网 Wi-Fi 不会成为 ActiveNetwork，
            // 需要从已跟踪的 Wi-Fi 回调网络进行进程绑定。
            Network? wifiNet;
            lock (_gate) wifiNet = _trackedWifi;
            var wifiCaps = wifiNet is null ? null : connectivity.GetNetworkCapabilities(wifiNet);
            bool useTrackedWifi = wifiNet is not null
                && wifiCaps is not null
                && wifiCaps.HasTransport(TransportType.Wifi)
                && !wifiCaps.HasTransport(TransportType.Vpn);
            connectivity.BindProcessToNetwork(useTrackedWifi ? wifiNet : null);
        }
        catch (Exception)
        {
            // 绑定失败时继续使用系统默认网络
        }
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

            // 若当前默认网络是移动数据或为空，但同时连着未认证的 Wi-Fi，优先按已跟踪的 Wi-Fi 识别
            if (capabilities is null
                || (!capabilities.HasTransport(TransportType.Vpn)
                    && !capabilities.HasTransport(TransportType.Wifi)
                    && !capabilities.HasTransport(TransportType.Ethernet)))
            {
                Network? trackedNet;
                NetworkCapabilities? trackedCaps;
                lock (_gate)
                {
                    trackedNet = _trackedWifi;
                    trackedCaps = _trackedWifiCaps;
                }
                var liveCaps = trackedNet is null ? null : connectivity?.GetNetworkCapabilities(trackedNet);
                var effectiveWifiCaps = trackedCaps ?? liveCaps;
                if (effectiveWifiCaps is not null && effectiveWifiCaps.HasTransport(TransportType.Wifi))
                {
                    capabilities = effectiveWifiCaps;
                }
            }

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
                    description = "Ethernet";
                }
                else if (capabilities.HasTransport(TransportType.Cellular))
                {
                    kind = NetworkAccessKind.Unknown;
                    description = "Cellular";
                }
            }
        }
        catch (Exception)
        {
            // 读取失败按未知处理
        }

        if (kind == NetworkAccessKind.Wireless)
        {
            if (!HasSsidPermission(_context))
            {
                denied = true;
            }
            else
            {
                try
                {
                    string raw = CleanSsid(wifiInfo?.SSID);
                    if (raw.Length == 0)
                    {
                        var wifi = (WifiManager?)_context.GetSystemService(Context.WifiService);
#pragma warning disable CA1422 // TransportInfo 缺失或被系统脱敏为 <unknown ssid> 时回退到 ConnectionInfo
                        raw = CleanSsid(wifi?.ConnectionInfo?.SSID);
#pragma warning restore CA1422
                    }
                    ssid = raw;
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

    private static string CleanSsid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim().Trim('"');
        return string.Equals(trimmed, "<unknown ssid>", StringComparison.OrdinalIgnoreCase) ? "" : trimmed;
    }
}
