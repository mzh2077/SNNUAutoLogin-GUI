using Android.Views;
using Android.Widget;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

public sealed partial class MainActivity
{
    private EditText _settingsAccount = null!;
    private EditText _settingsPassword = null!;
    private AutoCompleteTextView _settingsOperator = null!;
    private Button _btnSettingsSave = null!;
    private Android.Widget.CompoundButton _switchReconnect = null!;
    private Android.Widget.CompoundButton _switchAutoStart = null!;
    private Android.Widget.CompoundButton _switchLockKeep = null!;
    private Operator _settingsOperatorValue = Operator.Mobile;

    private void BindSettings()
    {
        _settingsAccount = FindViewById<EditText>(Resource.Id.settings_account)!;
        _settingsPassword = FindViewById<EditText>(Resource.Id.settings_password)!;
        _settingsOperator = FindViewById<AutoCompleteTextView>(Resource.Id.settings_operator)!;
        _btnSettingsSave = FindViewById<Button>(Resource.Id.btn_settings_save)!;
        _switchReconnect = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_reconnect)!;
        _switchAutoStart = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_autostart)!;
        _switchLockKeep = FindViewById<Android.Widget.CompoundButton>(Resource.Id.switch_lock_keep)!;

        SetupOperatorDropdown(_settingsOperator, op => _settingsOperatorValue = op);

        _btnSettingsSave.Click += (_, _) => SaveAccountSettingsFromUi();

        _switchReconnect.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoReconnect = e.IsChecked;
            SaveSettings("掉线自动重连");
            RenderState();
        };
        _switchAutoStart.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoStart = e.IsChecked;
            SaveSettings("开机自动启动");
        };
        _switchLockKeep.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.KeepAliveOnLock = e.IsChecked;
            SaveSettings("锁屏时保持在线");
        };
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
            SetDropdownText(_settingsOperator, SnnuRuntime.OperatorName(s.Operator));
            _syncing = true;
            _switchReconnect.Checked = s.AutoReconnect;
            _switchAutoStart.Checked = s.AutoStart;
            _switchLockKeep.Checked = s.KeepAliveOnLock;
            _syncing = false;
        }
        finally
        {
            _uiReady = previous;
        }
    }

    private void SaveAccountSettingsFromUi()
    {
        string account = _settingsAccount.Text?.Trim() ?? "";
        string password = _settingsPassword.Text ?? "";

        _runtime.Store.Settings.Account = account;
        _runtime.Store.Settings.Operator = _settingsOperatorValue;

        if (!_runtime.Store.SavePassword(password))
            _runtime.AddEvent("密码保存失败，请检查本地存储");
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent("设置保存失败：" + error);
            Toast.MakeText(this, "保存失败：" + error, ToastLength.Short)?.Show();
            return;
        }

        LoadHomeToUi();
        LoadSettingsPage();
        HideKeyboard();
        _runtime.AddEvent("已保存账号与出口");
        Toast.MakeText(this, "已保存", ToastLength.Short)?.Show();
    }

    private void SaveSettings(string what)
    {
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent($"{what}保存失败：{error}");
            Toast.MakeText(this, "设置保存失败", ToastLength.Short)?.Show();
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
