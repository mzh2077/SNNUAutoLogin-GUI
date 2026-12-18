using Android.Content;

namespace SnnuAndroid;

/// <summary>Android 平台专属开关，不写入共享设置文件。</summary>
public sealed class AndroidPreferences
{
    private const string FileName = "snnu_android_prefs";
    private const string KeyAlerts = "connection_alerts";
    private const string KeyNotificationAsked = "notification_asked";
    private const string KeyWifiAsked = "wifi_permission_asked";

    private readonly ISharedPreferences _prefs;

    public AndroidPreferences(Context context)
    {
        _prefs = context.GetSharedPreferences(FileName, FileCreationMode.Private)!;
    }

    public bool ConnectionAlerts
    {
        get => _prefs.GetBoolean(KeyAlerts, true);
        set => _prefs.Edit()!.PutBoolean(KeyAlerts, value)!.Apply();
    }

    public bool NotificationAsked
    {
        get => _prefs.GetBoolean(KeyNotificationAsked, false);
        set => _prefs.Edit()!.PutBoolean(KeyNotificationAsked, value)!.Apply();
    }

    public bool WifiPermissionAsked
    {
        get => _prefs.GetBoolean(KeyWifiAsked, false);
        set => _prefs.Edit()!.PutBoolean(KeyWifiAsked, value)!.Apply();
    }
}
