using System;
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
                return;
            }
            catch
            {
                _callback.Dispose();
                _callback = null;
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
                _debounceHandler.RemoveCallbacks(_pendingNotify);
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

    private sealed class DefaultNetCallback(Action onChanged) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => onChanged();
        public override void OnLost(Network network) => onChanged();
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) => onChanged();
    }

    private sealed class LegacyNetReceiver(Action onChanged) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => onChanged();
    }
}
