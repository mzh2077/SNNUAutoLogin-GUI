using Android;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Dialog;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

public sealed partial class MainActivity
{
    private EditText _settingsAccount = null!;
    private EditText _settingsPassword = null!;
    private AutoCompleteTextView _settingsOperator = null!;
    private Button _btnSettingsSave = null!;
    private Android.Widget.CompoundButton _switchReconnect = null!;
    private Android.Widget.CompoundButton _switchUnattendedRecovery = null!;
    private Android.Widget.CompoundButton _switchMaintenancePause = null!;
    private Android.Widget.CompoundButton _switchAutoStart = null!;
    private Android.Widget.CompoundButton _switchLockKeep = null!;
    private Android.Widget.CompoundButton _switchAlerts = null!;
    private View _notificationDeniedRow = null!;
    private Button _btnNotificationSettings = null!;
    private View _backgroundRow = null!;
    private View _aboutRow = null!;
    private Operator _settingsOperatorValue = Operator.Mobile;

    private void BindSettings()
    {
        _settingsAccount = FindViewById<EditText>(Resource.Id.settings_account)!;
        _settingsPassword = FindViewById<EditText>(Resource.Id.settings_password)!;
        _settingsOperator = FindViewById<AutoCompleteTextView>(Resource.Id.settings_operator)!;
        _btnSettingsSave = FindViewById<Button>(Resource.Id.btn_settings_save)!;
        _switchReconnect = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_reconnect)!;
        _switchUnattendedRecovery = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_unattended_recovery)!;
        _switchMaintenancePause = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_maintenance_pause)!;
        _switchAutoStart = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_autostart)!;
        _switchLockKeep = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_lock_keep)!;
        _switchAlerts = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_alerts)!;
        _notificationDeniedRow = FindViewById<View>(Resource.Id.notification_denied_row)!;
        _btnNotificationSettings = FindViewById<Button>(Resource.Id.btn_notification_settings)!;
        _backgroundRow = FindViewById<View>(Resource.Id.background_row)!;
        _aboutRow = FindViewById<View>(Resource.Id.about_row)!;

        SetupOperatorDropdown(_settingsOperator, op => _settingsOperatorValue = op);

        _btnSettingsSave.Click += (_, _) => SaveAccountSettingsFromUi();

        _switchReconnect.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoReconnect = e.IsChecked;
            SaveSettings(Str(Resource.String.quick_reconnect));
            RenderState();
        };
        _switchUnattendedRecovery.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.UnattendedRecoveryEnabled = e.IsChecked;
            SaveSettings(Str(Resource.String.unattended_recovery));
            RenderState();
        };
        _switchMaintenancePause.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.RecoveryPauseUntilUnixSeconds = e.IsChecked ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : 0;
            SaveSettings(Str(Resource.String.maintenance_pause));
            RenderState();
        };
        _switchAutoStart.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoStart = e.IsChecked;
            SaveSettings(Str(Resource.String.quick_autostart));
        };
        _switchLockKeep.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.KeepAliveOnLock = e.IsChecked;
            SaveSettings(Str(Resource.String.switch_keep_alive));
        };
        _switchAlerts.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Prefs.ConnectionAlerts = e.IsChecked;
        };
        _btnNotificationSettings.Click += (_, _) => OpenNotificationSettings();
        _backgroundRow.Click += (_, _) => ShowBackgroundRunGuide();
        _aboutRow.Click += (_, _) => ShowPage(PageAbout);
    }

    private void LoadSettingsPage()
    {
        if (_settingsAccount is null) return;
        var s = _runtime.Store.Settings;
        bool previous = _uiReady;
        _uiReady = false;
        try
        {
            _settingsAccount.Text = s.Account ?? "";
            _settingsPassword.Text = _runtime.Store.LoadPassword();
            _settingsOperatorValue = s.Operator;
            SetDropdownText(_settingsOperator, Str(SnnuRuntime.OperatorNameRes(s.Operator)));
            _syncing = true;
            _switchReconnect.Checked = s.AutoReconnect;
            _switchUnattendedRecovery.Checked = s.UnattendedRecoveryEnabled;
            _switchMaintenancePause.Checked = s.IsRecoveryPaused(DateTimeOffset.UtcNow);
            _switchAutoStart.Checked = s.AutoStart;
            _switchLockKeep.Checked = s.KeepAliveOnLock;
            _switchAlerts.Checked = _runtime.Prefs.ConnectionAlerts;
            _syncing = false;
        }
        finally
        {
            _uiReady = previous;
        }
    }

    private void UpdateNotificationPermissionRow()
    {
        if (_notificationDeniedRow is null) return;
        bool denied = OperatingSystem.IsAndroidVersionAtLeast(33)
            && CheckSelfPermission(Manifest.Permission.PostNotifications) != Android.Content.PM.Permission.Granted;
        _notificationDeniedRow.Visibility = denied ? ViewStates.Visible : ViewStates.Gone;
    }

    private void OpenNotificationSettings()
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                StartActivity(AppDetailsIntent());
                return;
            }
            var intent = new Intent(Android.Provider.Settings.ActionAppNotificationSettings)
                .PutExtra(Android.Provider.Settings.ExtraAppPackage, PackageName);
            StartActivity(intent);
        }
        catch (Exception)
        {
            try { StartActivity(AppDetailsIntent()); }
            catch (Exception) { ShowMessage(Str(Resource.String.error_open_settings_failed)); }
        }
    }

    private Intent AppDetailsIntent() =>
        new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
            Android.Net.Uri.Parse("package:" + PackageName));

    private void ShowBackgroundRunGuide()
    {
        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Resource.String.background_guide_title);
        builder.SetMessage(Resource.String.background_guide_message);
        builder.SetPositiveButton(Resource.String.action_go_settings, (_, _) => OpenBackgroundSettings());
        builder.SetNeutralButton(Resource.String.action_app_details, (_, _) => OpenAppDetails());
        builder.SetNegativeButton(Resource.String.action_got_it, (_, _) => { });
        builder.Show();
    }

    private void OpenAppDetails()
    {
        try
        {
            StartActivity(AppDetailsIntent());
        }
        catch (Exception)
        {
            ShowMessage(Str(Resource.String.error_open_settings_failed));
        }
    }

    private void OpenBackgroundSettings()
    {
        try
        {
            if (TryOpenVendorAutoStart()) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                var power = (PowerManager?)GetSystemService(PowerService);
                if (power is not null && !power.IsIgnoringBatteryOptimizations(PackageName!))
                {
                    StartActivity(new Intent(
                        Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                        Android.Net.Uri.Parse("package:" + PackageName)));
                    return;
                }
                try
                {
                    StartActivity(new Intent(Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings));
                    return;
                }
                catch (Exception) { }
            }
            OpenAppDetails();
        }
        catch (Exception)
        {
            OpenAppDetails();
        }
    }

    private bool TryOpenVendorAutoStart()
    {
        string manufacturer = (Build.Manufacturer ?? "").ToLowerInvariant();
        var candidates = new List<(string Package, string Class)>();
        if (manufacturer.Contains("xiaomi") || manufacturer.Contains("redmi") || manufacturer.Contains("poco"))
        {
            candidates.Add(("com.miui.securitycenter", "com.miui.permcenter.autostart.AutoStartManagementActivity"));
            candidates.Add(("com.miui.powerkeeper", "com.miui.powerkeeper.ui.HiddenAppsConfigActivity"));
        }
        else if (manufacturer.Contains("huawei") || manufacturer.Contains("honor"))
        {
            candidates.Add(("com.huawei.systemmanager", "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"));
            candidates.Add(("com.huawei.systemmanager", "com.huawei.systemmanager.appcontrol.activity.StartupAppControlActivity"));
            candidates.Add(("com.huawei.systemmanager", "com.huawei.systemmanager.optimize.process.ProtectActivity"));
        }
        else if (manufacturer.Contains("oppo") || manufacturer.Contains("realme") || manufacturer.Contains("oneplus"))
        {
            candidates.Add(("com.coloros.safecenter", "com.coloros.safecenter.permission.startup.StartupAppListActivity"));
            candidates.Add(("com.oplus.safecenter", "com.oplus.safecenter.permission.startup.StartupAppListActivity"));
            candidates.Add(("com.coloros.safecenter", "com.coloros.safecenter.startupapp.StartupAppListActivity"));
            candidates.Add(("com.oplus.safecenter", "com.oplus.safecenter.startupapp.StartupAppListActivity"));
            candidates.Add(("com.oppo.safe", "com.oppo.safe.permission.startup.StartupAppListActivity"));
            candidates.Add(("com.oneplus.security", "com.oneplus.security.chainlaunch.view.ChainLaunchAppListActivity"));
        }
        else if (manufacturer.Contains("vivo") || manufacturer.Contains("iqoo"))
        {
            candidates.Add(("com.iqoo.secure", "com.iqoo.secure.ui.phoneoptimize.BgStartUpManager"));
            candidates.Add(("com.vivo.permissionmanager", "com.vivo.permissionmanager.activity.BgStartUpManagerActivity"));
        }

        foreach (var (package, cls) in candidates)
        {
            try
            {
                var intent = new Intent().SetComponent(new ComponentName(package, cls));
                StartActivity(intent);
                return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    private void SaveAccountSettingsFromUi()
    {
        string account = _settingsAccount.Text?.Trim() ?? "";
        string password = _settingsPassword.Text ?? "";

        _runtime.Store.Settings.Account = account;
        _runtime.Store.Settings.Operator = _settingsOperatorValue;

        if (!_runtime.Store.SavePassword(password))
            _runtime.AddEvent(Str(Resource.String.event_password_save_failed));
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_settings_save_failed, error));
            ShowMessage(Str(Resource.String.error_save_settings_detail, error));
            return;
        }

        LoadHomeToUi();
        LoadSettingsPage();
        HideKeyboard();
        _runtime.AddEvent(Str(Resource.String.event_saved_account));
        ShowMessage(Str(Resource.String.message_saved));
    }

    private void SaveSettings(string what)
    {
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_setting_save_failed, what, error));
            ShowMessage(Str(Resource.String.error_save_settings));
        }
    }

    private void OnRuntimeSettingsChanged()
    {
        if (!_uiReady || _syncing) return;
        _syncing = true;
        try
        {
            LoadHomeToUi();
        }
        finally
        {
            _syncing = false;
        }
    }
}
