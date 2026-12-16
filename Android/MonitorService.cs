using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Runtime;

namespace SnnuAndroid;

/// <summary>常驻前台服务：承载巡检与同时在线设备监测，并在通知栏显示当前状态。</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class MonitorService : Service
{
    public const string ActionStop = "org.snnuautologin.action.STOP";
    private const string ChannelId = "monitor";
    private const int NotificationId = 1001;

    private SnnuRuntime? _runtime;
    private Handler? _handler;
    private NotificationManager? _notifications;
    private ConnectivityManager? _connectivity;
    private ConnectivityManager.NetworkCallback? _networkCallback;
    private PowerManager.WakeLock? _wakeLock;
    private bool? _wasInteractive;
    private bool _paused;

    public override void OnCreate()
    {
        base.OnCreate();
        _runtime = SnnuRuntime.Get(this);
        _notifications = (NotificationManager?)GetSystemService(NotificationService);
        _handler = new Handler(Looper.MainLooper!);

        CreateChannel();
        StartForeground(NotificationId, BuildNotification(_runtime.NotificationText()));

        _runtime.StateChanged += OnStateChanged;
        _runtime.SettingsChanged += OnStateChanged;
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
            _runtime.SettingsChanged -= OnStateChanged;
        }
        _handler?.RemoveCallbacksAndMessages(null);
        base.OnDestroy();
    }

    private void CreateChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || _notifications is null) return;
        CreateChannelCore(_notifications);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    private void CreateChannelCore(NotificationManager notifications)
    {
        var channel = new NotificationChannel(
            ChannelId,
            GetString(Resource.String.channel_monitor)!,
            NotificationImportance.Low)
        {
            Description = GetString(Resource.String.channel_monitor_desc)
        };
        channel.SetShowBadge(false);
        notifications.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(string text)
    {
        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var openPending = PendingIntent.GetActivity(this, 0, openIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;

        Notification.Builder builder;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            builder = new Notification.Builder(this, ChannelId);
        else
            builder = new Notification.Builder(this);
        builder.SetContentTitle("SNNU 校园网助手")
            .SetContentText(text)
            .SetSmallIcon(Resource.Drawable.ic_stat_notify)
            .SetOngoing(true)
            .SetShowWhen(false)
            .SetContentIntent(openPending);

        var stopIntent = new Intent(this, typeof(MonitorService));
        stopIntent.SetAction(ActionStop);
        var stopPending = PendingIntent.GetService(this, 1, stopIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        var actionIcon = Icon.CreateWithResource(this, Resource.Drawable.ic_stat_notify);
        builder.AddAction(new Notification.Action.Builder(actionIcon, "退出后台", stopPending).Build());

        return builder.Build()!;
    }

    private void OnStateChanged()
    {
        if (_runtime is null) return;
        try { _notifications?.Notify(NotificationId, BuildNotification(_runtime.NotificationText())); }
        catch (Exception) { }
    }

    private void RegisterNetworkWatcher()
    {
        try
        {
            _connectivity = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (_connectivity is null) return;
            _networkCallback = new NetworkWatcher(() => _runtime?.NetworkChanged());
            var request = new NetworkRequest.Builder()
                .AddCapability(NetCapability.Internet)!
                .Build()!;
            _connectivity.RegisterNetworkCallback(request, _networkCallback);
        }
        catch (Exception)
        {
            // 注册失败不影响手动登录与前台巡检
        }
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
        private long _lastAt;

        public NetworkWatcher(Action changed) => _changed = changed;

        public override void OnAvailable(Network network) => Schedule();

        public override void OnLost(Network network) => Schedule();

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) => Schedule();

        private void Schedule()
        {
            long now = System.Environment.TickCount64;
            if (now - _lastAt < 1000) return;
            _lastAt = now;
            _changed();
        }
    }
}
