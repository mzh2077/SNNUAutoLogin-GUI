using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Service.QuickSettings;
using AndroidX.Core.Content;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

/// <summary>常驻前台服务：承载巡检与同时在线设备监测，并在通知栏显示当前状态。</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class MonitorService : Service
{
    public const string ActionStop = "org.snnuautologin.action.STOP";
    public const string ActionReconnect = "org.snnuautologin.action.RECONNECT";

    private const string ChannelId = "monitor";
    private const string ChannelAlertsId = "connection_alerts";
    private const int NotificationId = 1001;
    private const int AlertNotificationId = 1002;
    private const int NetworkDebounceMs = 2000;

    private SnnuRuntime? _runtime;
    private Handler? _handler;
    private NotificationManager? _notifications;
    private ConnectivityManager? _connectivity;
    private ConnectivityManager.NetworkCallback? _networkCallback;
    private PowerManager.WakeLock? _wakeLock;
    private Action? _networkDebounce;
    private ConnState _lastAlertState = ConnState.Idle;
    private bool? _wasInteractive;
    private bool _paused;

    public override void OnCreate()
    {
        base.OnCreate();
        _runtime = SnnuRuntime.Get(this);
        _notifications = (NotificationManager?)GetSystemService(NotificationService);
        _handler = new Handler(Looper.MainLooper!);
        _networkDebounce = () =>
        {
            _runtime?.Access.ApplyProcessNetworkBinding();
            _runtime?.NetworkChanged();
        };

        CreateChannels();
        StartForeground(NotificationId, BuildNotification(_runtime.NotificationText()));
        _runtime.Access.ApplyProcessNetworkBinding();

        _runtime.StateChanged += OnStateChanged;
        _runtime.SettingsChanged += OnSettingsChanged;
        _lastAlertState = _runtime.Coordinator.State;
        _runtime.Start();

        RegisterNetworkWatcher();
        ApplyPowerPolicy();
        _handler.PostDelayed(PollPowerState, 2000);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            _runtime?.StopBackground();
            if (OperatingSystem.IsAndroidVersionAtLeast(24))
                StopForeground(StopForegroundFlags.Remove);
            else
#pragma warning disable CA1422 // Android 24 以下没有带标志的 StopForeground
                StopForeground(true);
#pragma warning restore CA1422
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        // Android 8–11 每次 StartForegroundService() 都要求对应一次 StartForeground()，即使服务已在运行
        if (_runtime is not null)
        {
            StartForeground(NotificationId, BuildNotification(_runtime.NotificationText()));
            _runtime.ResumeBackground();
        }

        if (intent?.Action == ActionReconnect)
        {
            _runtime?.Access.ApplyProcessNetworkBinding();
            _runtime?.Coordinator.RequestReauthenticate();
            _runtime?.AddEvent(GetString(Resource.String.event_reconnect_from_notification)!);
        }
        return StartCommandResult.Sticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        try
        {
            if (_networkCallback is not null) _connectivity?.UnregisterNetworkCallback(_networkCallback);
        }
        catch (Exception) { }

        ReleaseWakeLock();
        if (_runtime is not null)
        {
            _runtime.StateChanged -= OnStateChanged;
            _runtime.SettingsChanged -= OnSettingsChanged;
        }
        _handler?.RemoveCallbacksAndMessages(null);
        base.OnDestroy();
    }

    private void CreateChannels()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || _notifications is null) return;
        CreateChannelsCore(_notifications);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    private void CreateChannelsCore(NotificationManager notifications)
    {
        var status = new NotificationChannel(
            ChannelId,
            GetString(Resource.String.channel_monitor)!,
            NotificationImportance.Low)
        {
            Description = GetString(Resource.String.channel_monitor_desc)
        };
        status.SetShowBadge(false);
        notifications.CreateNotificationChannel(status);

        var alerts = new NotificationChannel(
            ChannelAlertsId,
            GetString(Resource.String.channel_alerts)!,
            NotificationImportance.Default)
        {
            Description = GetString(Resource.String.channel_alerts_desc)
        };
        notifications.CreateNotificationChannel(alerts);
    }

    private Notification BuildNotification(string text)
    {
        Notification.Builder builder;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            builder = new Notification.Builder(this, ChannelId);
        else
            builder = new Notification.Builder(this);

        builder.SetContentTitle(GetString(Resource.String.notification_title))
            .SetContentText(text)
            .SetSmallIcon(Resource.Drawable.ic_stat_snnu)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetContentIntent(OpenAppPending());

        var actionIcon = Icon.CreateWithResource(this, Resource.Drawable.ic_stat_snnu);

        var reconnectIntent = new Intent(this, typeof(MonitorService));
        reconnectIntent.SetAction(ActionReconnect);
        var reconnectPending = PendingIntent.GetService(this, 2, reconnectIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        builder.AddAction(new Notification.Action.Builder(
            actionIcon, GetString(Resource.String.notification_action_reconnect), reconnectPending).Build());

        var stopIntent = new Intent(this, typeof(MonitorService));
        stopIntent.SetAction(ActionStop);
        var stopPending = PendingIntent.GetService(this, 1, stopIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        builder.AddAction(new Notification.Action.Builder(
            actionIcon, GetString(Resource.String.notification_action_exit), stopPending).Build());

        return builder.Build()!;
    }

    private PendingIntent OpenAppPending()
    {
        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(this, 0, openIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private void OnSettingsChanged()
    {
        if (_runtime is null) return;
        try { _notifications?.Notify(NotificationId, BuildNotification(_runtime.NotificationText())); }
        catch (Exception) { }
    }

    private void OnStateChanged()
    {
        if (_runtime is null) return;
        try { _notifications?.Notify(NotificationId, BuildNotification(_runtime.NotificationText())); }
        catch (Exception) { }
        RefreshTile();
        MaybeSendAlert();
    }

    private void MaybeSendAlert()
    {
        if (_runtime is null) return;
        var state = _runtime.Coordinator.State;
        var previous = _lastAlertState;
        _lastAlertState = state;
        if (!_runtime.Prefs.ConnectionAlerts) return;

        // 仅在「在线→掉线（门户可达）」或「进入认证失败」时提醒一次，后续巡检重复失败不连续打扰。
        bool dropped = previous == ConnState.Online && state == ConnState.Offline && !_runtime.PortalDown;
        bool failed = state == ConnState.Failed && previous != ConnState.Failed;
        if (!dropped && !failed) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            return;

        try
        {
            Notification.Builder builder;
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                builder = new Notification.Builder(this, ChannelAlertsId);
            else
                builder = new Notification.Builder(this);
            builder.SetContentTitle(GetString(Resource.String.notification_title))
                .SetContentText(_runtime.NotificationText())
                .SetSmallIcon(Resource.Drawable.ic_stat_snnu)
                .SetAutoCancel(true)
                .SetContentIntent(OpenAppPending());
            _notifications?.Notify(AlertNotificationId, builder.Build()!);
        }
        catch (Exception) { }
    }

    private void RefreshTile()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(24))
                TileService.RequestListeningState(this, new ComponentName(this, Java.Lang.Class.FromType(typeof(SnnuTileService))));
        }
        catch (Exception) { }
    }

    private void RegisterNetworkWatcher()
    {
        try
        {
            _connectivity = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (_connectivity is null) return;
            _networkCallback = OperatingSystem.IsAndroidVersionAtLeast(31)
                ? new NetworkWatcher(
                    ScheduleNetworkCheck,
                    (net, caps) => _runtime?.Access.UpdateTrackedWifi(net, caps),
                    net => _runtime?.Access.ClearTrackedWifi(net),
                    NetworkCallbackFlags.IncludeLocationInfo)
                : new NetworkWatcher(
                    ScheduleNetworkCheck,
                    (net, caps) => _runtime?.Access.UpdateTrackedWifi(net, caps),
                    net => _runtime?.Access.ClearTrackedWifi(net));
            var request = new NetworkRequest.Builder()
                .AddTransportType(TransportType.Wifi)!
                .Build()!;
            _connectivity.RegisterNetworkCallback(request, _networkCallback);
        }
        catch (Exception)
        {
            // 注册失败不影响手动登录与前台巡检
        }
    }

    private void ScheduleNetworkCheck()
    {
        if (_handler is null || _networkDebounce is null) return;
        _handler.RemoveCallbacks(_networkDebounce);
        _handler.PostDelayed(_networkDebounce, NetworkDebounceMs);
    }

    private void PollPowerState()
    {
        try
        {
            ApplyPowerPolicy();
        }
        catch (Exception) { }
        _handler?.PostDelayed(PollPowerState, 2000);
    }

    private void ApplyPowerPolicy()
    {
        if (_runtime is null) return;
        bool interactive = true;
        try
        {
            var power = (PowerManager?)GetSystemService(PowerService);
            if (power is not null) interactive = power.IsInteractive;
        }
        catch (Exception) { }

        bool changed = _wasInteractive != interactive;
        _wasInteractive = interactive;
        bool keep = _runtime.Store.Settings.KeepAliveOnLock;
        bool pause = !interactive && !keep;

        if (pause)
        {
            if (!_paused)
            {
                _paused = true;
                _runtime.Coordinator.PeriodicPaused = true;
                _runtime.Guard.PeriodicPaused = true;
            }
            ReleaseWakeLock();
        }
        else
        {
            if (_paused)
            {
                _paused = false;
                _runtime.Coordinator.PeriodicPaused = false;
                _runtime.Guard.PeriodicPaused = false;
            }
            if (!interactive && keep)
                AcquireWakeLock();
            else
                ReleaseWakeLock();

            if (changed && interactive)
            {
                _runtime.Coordinator.RequestImmediateCheck();
                _runtime.Guard.NotifyNetworkChanged();
            }
        }
    }

    private void AcquireWakeLock()
    {
        try
        {
            if (_wakeLock is null)
            {
                var power = (PowerManager?)GetSystemService(PowerService);
                if (power is null) return;
                var wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "SNNUAutoLogin:keepalive");
                if (wakeLock is null) return;
                wakeLock.SetReferenceCounted(false);
                _wakeLock = wakeLock;
            }
            if (!_wakeLock.IsHeld) _wakeLock.Acquire();
        }
        catch (Exception) { }
    }

    private void ReleaseWakeLock()
    {
        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
        }
        catch (Exception) { }
    }

    private sealed class NetworkWatcher : ConnectivityManager.NetworkCallback
    {
        private readonly Action _changed;
        private readonly Action<Network, NetworkCapabilities?> _onAvailable;
        private readonly Action<Network> _onLost;

        public NetworkWatcher(
            Action changed,
            Action<Network, NetworkCapabilities?> onAvailable,
            Action<Network> onLost)
        {
            _changed = changed;
            _onAvailable = onAvailable;
            _onLost = onLost;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("android31.0")]
        public NetworkWatcher(
            Action changed,
            Action<Network, NetworkCapabilities?> onAvailable,
            Action<Network> onLost,
            NetworkCallbackFlags flags) : base((int)flags)
        {
            _changed = changed;
            _onAvailable = onAvailable;
            _onLost = onLost;
        }

        public override void OnAvailable(Network network)
        {
            _onAvailable(network, null);
            _changed();
        }

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities)
        {
            _onAvailable(network, networkCapabilities);
        }

        public override void OnLost(Network network)
        {
            _onLost(network);
            _changed();
        }
    }
}
