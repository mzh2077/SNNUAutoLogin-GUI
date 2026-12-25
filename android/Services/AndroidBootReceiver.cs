using Android.App;
using Android.Content;

namespace SnnuAndroid.Services;

/// <summary>开机自启与更新后自动恢复守护广播接收器。</summary>
[BroadcastReceiver(Enabled = true, Exported = true)]
[IntentFilter(new[] { Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced })]
public sealed class AndroidBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null) return;
        string? action = intent?.Action;
        if (action != Intent.ActionBootCompleted && action != Intent.ActionMyPackageReplaced)
            return;

        var rt = AndroidAppRuntime.Current;
        if (rt is null || !rt.Store.Settings.AutoStart) return;

        rt.AddLog("收到系统启动广播，准备自动连接校园网");
        rt.Coordinator.SetStartupLogin(true);
        rt.Start();
        rt.SyncKeepAliveService(context, allowWithoutNotificationPermission: true);
    }
}
