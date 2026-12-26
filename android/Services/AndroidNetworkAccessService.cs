using System;
using System.Collections.Generic;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using SNNUAutoLogin.Services;

namespace SnnuAndroid.Services;

/// <summary>
/// Android 接入方式探测与网络变化监听：
/// 识别有线 / Wi-Fi 接入类型，在授予位置权限时读取当前 Wi-Fi SSID，并监听默认网络切换。
/// </summary>
public sealed class AndroidNetworkAccessService : INetworkAccessService, IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly Context _context;
    private readonly Handler _debounceHandler = new(Looper.MainLooper!);
    private readonly object _gate = new();
    private NetworkAccessInfo? _cached;
    private bool _cachedWithSsid;
    private ConnectivityManager.NetworkCallback? _callback;
    private BroadcastReceiver? _legacyReceiver;
    private Java.Lang.IRunnable? _pendingNotify;
    private bool _watching;
    private bool _disposed;

    public event Action? NetworkChanged;

    public AndroidNetworkAccessService(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public bool HasLocationPermission =>
        _context.CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted;

    public NetworkAccessInfo GetCurrent() => ReadAccess(includeSsid: false);

    public NetworkAccessInfo GetCurrentWithSsid() => ReadAccess(includeSsid: true);

    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
            _cachedWithSsid = false;
        }
    }

    private DefaultNetCallback? _wifiCallback;
    private Network? _wifiNetwork;

    public void StartWatching()
    {
        if (_disposed || _watching) return;
        _watching = true;

        var cm = _context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        if (cm is null) return;

        if (OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            _callback = new DefaultNetCallback(ScheduleNetworkChanged);
            try
            {
                cm.RegisterDefaultNetworkCallback(_callback);
            }
            catch
            {
                _callback.Dispose();
                _callback = null;
            }

            if (_callback is not null)
            {
                // 额外监听 Wi-Fi 网络：未认证的校园网 Wi-Fi 在移动数据开启时不是 ActiveNetwork，
                // 只靠 RegisterDefaultNetworkCallback 感知不到接入校园网 Wi-Fi。
                // 单独捕获异常，避免可选 Wi-Fi 回调失败拖垮已注册的默认网络回调。
                try
                {
                    _wifiCallback = new DefaultNetCallback(
                        ScheduleNetworkChanged,
                        onWifiAvailable: net => { lock (_gate) _wifiNetwork = net; },
                        onWifiLost: net => { lock (_gate) { if (ReferenceEquals(_wifiNetwork, net) || _wifiNetwork?.Equals(net) == true) _wifiNetwork = null; } });
                    using var wifiReq = new NetworkRequest.Builder()
                        .AddTransportType(TransportType.Wifi)?
                        .Build();
                    if (wifiReq is not null)
                        cm.RegisterNetworkCallback(wifiReq, _wifiCallback);
                }
                catch
                {
                    if (_wifiCallback is not null)
                    {
                        try { cm.UnregisterNetworkCallback(_wifiCallback); } catch { }
                        _wifiCallback.Dispose();
                        _wifiCallback = null;
                    }
                }
                return;
            }
        }

        _legacyReceiver = new LegacyNetReceiver(ScheduleNetworkChanged);
#pragma warning disable CS0618, CA1422
        var filter = new IntentFilter(ConnectivityManager.ConnectivityAction);
#pragma warning restore CS0618, CA1422
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _context.RegisterReceiver(_legacyReceiver, filter, ReceiverFlags.NotExported);
        else
            _context.RegisterReceiver(_legacyReceiver, filter);
    }

    private void ScheduleNetworkChanged()
    {
        if (_disposed) return;
        Invalidate();
        _debounceHandler.Post(() =>
        {
            if (_disposed) return;
            if (_pendingNotify is not null)
            {
                _debounceHandler.RemoveCallbacks(_pendingNotify);
                _pendingNotify.Dispose();
                _pendingNotify = null;
            }
            _pendingNotify = new Java.Lang.Runnable(() =>
            {
                if (_disposed) return;
                try { NetworkChanged?.Invoke(); } catch { }
            });
            _debounceHandler.PostDelayed(_pendingNotify, 800);
        });
    }

    private NetworkAccessInfo ReadAccess(bool includeSsid)
    {
        lock (_gate)
        {
            if (_cached is not null
                && (!includeSsid || _cachedWithSsid)
                && (DateTime.UtcNow - _cached.At) < CacheTtl)
            {
                return _cached;
            }
        }

        var info = ProbeAccess(includeSsid);
        lock (_gate)
        {
            _cached = info;
            _cachedWithSsid = includeSsid;
        }
        return info;
    }

    private NetworkAccessInfo ProbeAccess(bool includeSsid)
    {
        try
        {
            var cm = _context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
            var active = cm?.ActiveNetwork;
            var caps = active is not null ? cm?.GetNetworkCapabilities(active) : null;

            // 若当前默认网络是移动数据（或为空），但同时挂着未认证的 Wi-Fi，优先按 Wi-Fi 识别
            if (caps is null || (!caps.HasTransport(TransportType.Ethernet) && !caps.HasTransport(TransportType.Wifi)))
            {
                Network? wifiNet;
                lock (_gate) wifiNet = _wifiNetwork;
                var wifiCaps = wifiNet is not null ? cm?.GetNetworkCapabilities(wifiNet) : null;
                if (wifiCaps is not null && wifiCaps.HasTransport(TransportType.Wifi))
                    caps = wifiCaps;
            }

            if (caps is null)
            {
                return new NetworkAccessInfo { Kind = NetworkAccessKind.Unknown, At = DateTime.UtcNow };
            }

            if (caps.HasTransport(TransportType.Ethernet))
            {
                return new NetworkAccessInfo
                {
                    Kind = NetworkAccessKind.Wired,
                    InterfaceDescription = "以太网 / 有线网络",
                    At = DateTime.UtcNow
                };
            }

            if (caps.HasTransport(TransportType.Wifi))
            {
                string ssid = "";
                bool reliable = false;
                bool denied = false;

                if (includeSsid)
                {
                    if (!HasLocationPermission)
                    {
                        denied = true;
                    }
                    else
                    {
                        ssid = TryReadWifiSsid();
                        reliable = ssid.Length > 0;
                    }
                }

                return new NetworkAccessInfo
                {
                    Kind = NetworkAccessKind.Wireless,
                    Ssid = ssid,
                    SsidReliable = reliable,
                    SsidAccessDenied = denied,
                    InterfaceDescription = reliable ? $"Wi-Fi ({ssid})" : "Wi-Fi",
                    At = DateTime.UtcNow
                };
            }

            return new NetworkAccessInfo
            {
                Kind = NetworkAccessKind.Unknown,
                InterfaceDescription = caps.HasTransport(TransportType.Cellular) ? "移动数据" : "其他网络",
                At = DateTime.UtcNow
            };
        }
        catch
        {
            return new NetworkAccessInfo { Kind = NetworkAccessKind.Unknown, At = DateTime.UtcNow };
        }
    }

    private string TryReadWifiSsid()
    {
        try
        {
            var wifi = _context.GetSystemService(Context.WifiService) as WifiManager;
            if (wifi is null) return "";
#pragma warning disable CS0618, CA1422
            string? raw = wifi.ConnectionInfo?.SSID;
#pragma warning restore CS0618, CA1422
            if (string.IsNullOrWhiteSpace(raw)) return "";
            raw = raw.Trim().Trim('"');
            if (string.Equals(raw, "<unknown ssid>", StringComparison.OrdinalIgnoreCase)) return "";
            return raw;
        }
        catch
        {
            return "";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_pendingNotify is not null)
        {
            _debounceHandler.RemoveCallbacks(_pendingNotify);
            _pendingNotify.Dispose();
            _pendingNotify = null;
        }
        lock (_gate) _wifiNetwork = null;
        if (_wifiCallback is not null)
        {
            try
            {
                var cm = _context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
                cm?.UnregisterNetworkCallback(_wifiCallback);
            }
            catch { }
            _wifiCallback.Dispose();
            _wifiCallback = null;
        }
        if (_callback is not null)
        {
            try
            {
                var cm = _context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
                cm?.UnregisterNetworkCallback(_callback);
            }
            catch { }
            _callback.Dispose();
            _callback = null;
        }
        if (_legacyReceiver is not null)
        {
            try { _context.UnregisterReceiver(_legacyReceiver); } catch { }
            _legacyReceiver.Dispose();
            _legacyReceiver = null;
        }
    }

    private sealed class DefaultNetCallback(
        Action onChanged,
        Action<Network>? onWifiAvailable = null,
        Action<Network>? onWifiLost = null) : ConnectivityManager.NetworkCallback
    {
        private readonly object _sigGate = new();
        private readonly Dictionary<long, int> _lastSignatures = new();

        public override void OnAvailable(Network network)
        {
            onWifiAvailable?.Invoke(network);
            lock (_sigGate) _lastSignatures.Remove(network.NetworkHandle);
            onChanged();
        }

        public override void OnLost(Network network)
        {
            onWifiLost?.Invoke(network);
            lock (_sigGate) _lastSignatures.Remove(network.NetworkHandle);
            onChanged();
        }

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities)
        {
            // 仅在传输类型或连通性验证状态变化时触发，忽略纯粹的 Wi-Fi 信号强度（RSSI）/ 带宽抖动
            int sig = (networkCapabilities.HasTransport(TransportType.Wifi) ? 1 : 0)
                | (networkCapabilities.HasTransport(TransportType.Ethernet) ? 2 : 0)
                | (networkCapabilities.HasTransport(TransportType.Cellular) ? 4 : 0)
                | (networkCapabilities.HasCapability(NetCapability.Validated) ? 8 : 0)
                | (networkCapabilities.HasCapability(NetCapability.CaptivePortal) ? 16 : 0);
            long handle = network.NetworkHandle;
            lock (_sigGate)
            {
                if (_lastSignatures.TryGetValue(handle, out int prev) && prev == sig) return;
                _lastSignatures[handle] = sig;
            }
            onChanged();
        }
    }

    private sealed class LegacyNetReceiver(Action onChanged) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => onChanged();
    }
}
