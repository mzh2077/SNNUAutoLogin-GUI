using Android.Content;

namespace SnnuAndroid;

/// <summary>Android 平台专属开关，不写入共享设置文件。</summary>
public sealed class AndroidPreferences
{
    private const string FileName = "snnu_android_prefs";
    private const string KeyAlerts = "connection_alerts";
    private const string KeyNotificationAsked = "notification_asked";
    private const string KeyWifiAsked = "wifi_permission_asked";

    private readonly ISharedPreferences? _prefs;
    private readonly bool _persist;
    private bool _alerts = true;
    private bool _notificationAsked;
    private bool _wifiAsked;

    public AndroidPreferences(Context context, bool persist = true)
    {
        _persist = persist;
        if (persist)
            _prefs = context.GetSharedPreferences(FileName, FileCreationMode.Private)!;
    }

    public bool ConnectionAlerts
    {
        get => _persist ? _prefs!.GetBoolean(KeyAlerts, true) : _alerts;
        set
        {
            if (_persist) _prefs!.Edit()!.PutBoolean(KeyAlerts, value)!.Apply();
            else _alerts = value;
        }
    }

    public bool NotificationAsked
    {
        get => _persist ? _prefs!.GetBoolean(KeyNotificationAsked, false) : _notificationAsked;
        set
        {
            if (_persist) _prefs!.Edit()!.PutBoolean(KeyNotificationAsked, value)!.Apply();
            else _notificationAsked = value;
        }
    }

    public bool WifiPermissionAsked
    {
        get => _persist ? _prefs!.GetBoolean(KeyWifiAsked, false) : _wifiAsked;
        set
        {
            if (_persist) _prefs!.Edit()!.PutBoolean(KeyWifiAsked, value)!.Apply();
            else _wifiAsked = value;
        }
    }
}
