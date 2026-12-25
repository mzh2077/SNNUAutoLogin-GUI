using System;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Net.Wifi;
using Android.OS;
using SNNUAutoLogin.Services;

namespace SnnuAndroid.Services;

/// <summary>
/// 前台守护服务（对应 Windows 托盘常驻 + 息屏保持唤醒）：
/// 显示实时连接状态常驻通知，提供「立即重连 / 断开连接」快捷按钮，并在开启息屏保活时持有局部唤醒锁。
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class AndroidKeepAliveService : Service
{
    public const string ChannelId = "snnu_keepalive";
    public const int NotificationId = 2077;
    public const string ActionReconnect = "org.snnuautologin.ACTION_RECONNECT";
    public const string ActionDisconnect = "org.snnuautologin.ACTION_DISCONNECT";
    public const string ActionSync = "org.snnuautologin.ACTION_SYNC";

    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;
    private bool _subscribed;

    public static bool IsRunning { get; private set; }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        IsRunning = true;
        try
        {
            EnsureChannel(this);
            var rt = AndroidAppRuntime.Current;
            if (rt is not null && !_subscribed)
            {
                rt.StateChanged += OnRuntimeChanged;
                rt.SettingsChanged += OnRuntimeChanged;
                _subscribed = true;
            }
        }
        catch (Exception ex)
        {
            AndroidAppRuntime.Current?.AddDiagnostic($"KeepAliveService.OnCreate failed: {ex}");
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            var rt = AndroidAppRuntime.Current;
            // Android 8+ 通过 StartForegroundService 拉起服务时，必须在退出前先调一次 StartForeground，
            // 否则即使立刻 StopSelf 也会触发 ForegroundServiceDidNotStartInTimeException 崩溃。
            EnsureForegroundStarted(rt);

            string? action = intent?.Action;

            if (action == ActionReconnect && rt is not null)
            {
                _ = rt.Coordinator.ManualConnectAsync(reconnect: true);
            }
            else if (action == ActionDisconnect && rt is not null)
            {
                _ = rt.DisconnectSelfAsync();
            }

            UpdateNotificationAndLocks();
        }
        catch (Exception ex)
        {
            AndroidAppRuntime.Current?.AddDiagnostic($"KeepAliveService.OnStartCommand failed: {ex}");
            StopSelf();
        }
        return StartCommandResult.Sticky;
    }

    private void EnsureForegroundStarted(AndroidAppRuntime? rt)
    {
        var notification = BuildNotification(this, rt);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
        else
            StartForeground(NotificationId, notification);
    }

    public override void OnDestroy()
    {
        IsRunning = false;
        var rt = AndroidAppRuntime.Current;
        if (rt is not null && _subscribed)
        {
            rt.StateChanged -= OnRuntimeChanged;
            rt.SettingsChanged -= OnRuntimeChanged;
            _subscribed = false;
        }
        ReleaseLocks();
        base.OnDestroy();
    }

    private void OnRuntimeChanged() => UpdateNotificationAndLocks();

    private void OnRuntimeChanged(ConnState _, LoginResult? __) => UpdateNotificationAndLocks();

    private void UpdateNotificationAndLocks()
    {
        try
        {
            var rt = AndroidAppRuntime.Current;
            if (rt is not null && !rt.Store.Settings.MinimizeToTray)
            {
                ReleaseLocks();
                if (OperatingSystem.IsAndroidVersionAtLeast(24))
                    StopForeground(StopForegroundFlags.Remove);
                else
                {
#pragma warning disable CS0618, CA1422
                    StopForeground(true);
#pragma warning restore CS0618, CA1422
                }
                StopSelf();
                return;
            }

            SyncLocks(rt?.Store.Settings.KeepAliveOnLock == true);
            var notification = BuildNotification(this, rt);
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Exception ex)
        {
            AndroidAppRuntime.Current?.AddDiagnostic($"KeepAliveService.UpdateNotification failed: {ex}");
            ReleaseLocks();
            StopSelf();
        }
    }

    private void SyncLocks(bool hold)
    {
        if (!hold)
        {
            ReleaseLocks();
            return;
        }

        try
        {
            if (_wakeLock is null)
            {
                var pm = GetSystemService(PowerService) as PowerManager;
                _wakeLock = pm?.NewWakeLock(WakeLockFlags.Partial, "snnu:keepalive");
                _wakeLock?.SetReferenceCounted(false);
            }
            if (_wakeLock is { IsHeld: false })
                _wakeLock.Acquire();

            if (_wifiLock is null)
            {
                var wm = ApplicationContext?.GetSystemService(WifiService) as WifiManager;
                if (OperatingSystem.IsAndroidVersionAtLeast(29))
                {
                    _wifiLock = wm?.CreateWifiLock(Android.Net.WifiMode.FullLowLatency, "snnu:wifilock");
                }
                else
                {
#pragma warning disable CS0618, CA1422
                    _wifiLock = wm?.CreateWifiLock(Android.Net.WifiMode.FullHighPerf, "snnu:wifilock");
#pragma warning restore CS0618, CA1422
                }
                _wifiLock?.SetReferenceCounted(false);
            }
            if (_wifiLock is { IsHeld: false })
                _wifiLock.Acquire();
        }
        catch
        {
        }
    }

    private void ReleaseLocks()
    {
        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
            _wakeLock?.Dispose();
        }
        catch { }
        finally { _wakeLock = null; }

        try
        {
            if (_wifiLock is { IsHeld: true }) _wifiLock.Release();
            _wifiLock?.Dispose();
        }
        catch { }
        finally { _wifiLock = null; }
    }

    public static void SyncServiceState(
        Context context, AndroidAppRuntime runtime, bool allowWithoutNotificationPermission = false)
    {
        try
        {
            var intent = new Intent(context, typeof(AndroidKeepAliveService));
            if (!runtime.Store.Settings.MinimizeToTray)
            {
                context.StopService(intent);
                return;
            }

            if (!allowWithoutNotificationPermission
                && OperatingSystem.IsAndroidVersionAtLeast(33)
                && context.CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                return;
            }

            intent.SetAction(ActionSync);
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                context.StartForegroundService(intent);
            else
                context.StartService(intent);
        }
        catch (Exception ex)
        {
            runtime.AddDiagnostic($"SyncServiceState failed: {ex}");
        }
    }

    private static void EnsureChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = context.GetSystemService(NotificationService) as NotificationManager;
        if (nm is null || nm.GetNotificationChannel(ChannelId) is not null) return;

        var channel = new NotificationChannel(ChannelId, "校园网状态守护", NotificationImportance.Low)
        {
            Description = "在后台持续维持校园网登录状态与断线重连",
            LockscreenVisibility = NotificationVisibility.Public
        };
        channel.SetShowBadge(false);
        nm.CreateNotificationChannel(channel);
    }

    private static Notification BuildNotification(Context context, AndroidAppRuntime? rt)
    {
        string title = rt is null
            ? "SNNU 校园网助手"
            : $"SNNU 校园网助手 · {rt.StateLabel}";

        string text;
        if (rt is null)
        {
            text = "正在初始化…";
        }
        else if (rt.State == ConnState.Online && rt.LastResult is { } r)
        {
            string acc = string.IsNullOrWhiteSpace(r.Account) ? rt.ActiveProfile.Account : r.Account;
            string ip = string.IsNullOrWhiteSpace(r.Ip) ? "" : $" · {r.Ip}";
            var outlet = PortalClient.ResolveOperatorFromPortalAccount(r.Account, rt.Coordinator.ActiveOperator);
            text = $"{acc}{ip} · {AndroidAppRuntime.OperatorName(outlet)}";
        }
        else if (rt.PortalDown)
        {
            text = "认证门户不可达（当前可能不在校园网）";
        }
        else
        {
            text = rt.LastResult?.Message is { Length: > 0 } msg ? msg : "等待连接校园网";
        }

        var openIntent = new Intent(context, typeof(MainActivity));
        openIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var openPending = PendingIntent.GetActivity(
            context, 0, openIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var reconnectIntent = new Intent(context, typeof(AndroidKeepAliveService));
        reconnectIntent.SetAction(ActionReconnect);
        var reconnectPending = PendingIntent.GetService(
            context, 1, reconnectIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var disconnectIntent = new Intent(context, typeof(AndroidKeepAliveService));
        disconnectIntent.SetAction(ActionDisconnect);
        var disconnectPending = PendingIntent.GetService(
            context, 2, disconnectIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        Notification.Builder builder;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            builder = new Notification.Builder(context, ChannelId);
        }
        else
        {
#pragma warning disable CS0618, CA1422
            builder = new Notification.Builder(context);
#pragma warning restore CS0618, CA1422
        }

        builder.SetSmallIcon(Resource.Drawable.ic_stat_snnu)
            .SetContentTitle(title)
            .SetContentText(text)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetContentIntent(openPending);

        var actionIcon = Icon.CreateWithResource(context, Resource.Drawable.ic_stat_snnu);
        builder.AddAction(new Notification.Action.Builder(actionIcon, "立即重连", reconnectPending).Build());
        builder.AddAction(new Notification.Action.Builder(actionIcon, "断开连接", disconnectPending).Build());

        return builder.Build();
    }
}
