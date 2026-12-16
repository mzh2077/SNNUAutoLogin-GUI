using Android.App;
using Android.Content;
using Android.OS;

namespace SnnuAndroid;

/// <summary>开机后按设置决定是否拉起后台巡检服务。</summary>
[BroadcastReceiver(Enabled = true, Exported = true)]
[IntentFilter(new[] { Intent.ActionBootCompleted })]
public sealed class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action != Intent.ActionBootCompleted) return;
        try
        {
            var credentials = new AndroidCredentials(context);
            credentials.Load();
            if (!credentials.Settings.AutoStart) return;

            var service = new Intent(context, typeof(MonitorService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                context.StartForegroundService(service);
            else
                context.StartService(service);
        }
        catch (Exception)
        {
            // 系统限制后台启动时只能等用户下次打开应用
        }
    }
}
