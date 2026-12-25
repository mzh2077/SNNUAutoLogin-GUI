using System;
using Android.App;
using Android.Views;
using Android.Widget;
using SNNUAutoLogin.Services;
using SnnuAndroid.Services;

namespace SnnuAndroid.UI;

/// <summary>
/// 设置页（对应 Windows MainWindow SettingsPage）：
/// 账号与出口配置（本地 Keystore 加密存储）、掉线自动重连、开机自启、息屏保持与前台常驻通知。
/// </summary>
public sealed class SettingsPageView
{
    private static readonly string[] OperatorLabels = { "校园网直连", "中国移动", "中国联通", "中国电信" };

    private readonly Activity _activity;
    private readonly WinUiTheme _t;
    private readonly AndroidAppRuntime _rt;
    private readonly Action _requestNotificationPermission;
    private readonly Action<string> _showMessage;

    private readonly EditText _accountInput;
    private readonly EditText _passwordInput;
    private readonly Spinner _operatorSpinner;
    private readonly FluentSwitch _autoReconnectSwitch;
    private readonly FluentSwitch _autoStartSwitch;
    private readonly FluentSwitch _keepAliveSwitch;
    private readonly FluentSwitch _traySwitch;

    private bool _syncingUi;

    public View Root { get; }

    public SettingsPageView(
        Activity activity,
        WinUiTheme theme,
        AndroidAppRuntime runtime,
        Action requestNotificationPermission,
        Action<string> showMessage)
    {
        _activity = activity;
        _t = theme;
        _rt = runtime;
        _requestNotificationPermission = requestNotificationPermission;
        _showMessage = showMessage;

        var (scroll, col) = WinUiControls.CreateScrollPage(activity, theme);
        Root = scroll;

        col.AddView(WinUiControls.CreatePageTitle(activity, theme, "设置"));
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "账号与出口", isFirst: true));

        // ── 学号 ──
        var accCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4);
        var accHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        accHeader.SetGravity(GravityFlags.CenterVertical);
        var accIcon = WinUiControls.CreateIconView(activity, theme, FluentIconKind.User, theme.TextSecondary, 20);
        ((LinearLayout.LayoutParams)accIcon.LayoutParameters!).RightMargin = theme.Dp(12);
        accHeader.AddView(accIcon);
        accHeader.AddView(WinUiControls.CreateRowTitle(activity, theme, "学号"));
        accCard.AddView(accHeader);
        _accountInput = WinUiControls.CreateTextInput(activity, theme, "请输入学号");
        accCard.AddView(_accountInput, MarginTop(8));
        col.AddView(accCard);

        // ── 密码 ──
        var pwdCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4);
        var pwdHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        pwdHeader.SetGravity(GravityFlags.CenterVertical);
        var pwdIcon = WinUiControls.CreateIconView(activity, theme, FluentIconKind.Key, theme.TextSecondary, 20);
        ((LinearLayout.LayoutParams)pwdIcon.LayoutParameters!).RightMargin = theme.Dp(12);
        pwdHeader.AddView(pwdIcon);
        var pwdTitleCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        pwdTitleCol.AddView(WinUiControls.CreateRowTitle(activity, theme, "密码"));
        pwdTitleCol.AddView(WinUiControls.CreateRowDesc(activity, theme, "使用 Android Keystore 加密保存在本机，不会上传"));
        pwdHeader.AddView(pwdTitleCol);
        pwdCard.AddView(pwdHeader);
        var (pwdHost, pwdEdit) = WinUiControls.CreatePasswordInput(activity, theme, "留空则保留当前已存密码");
        _passwordInput = pwdEdit;
        pwdCard.AddView(pwdHost, MarginTop(8));
        col.AddView(pwdCard);

        // ── 出口运营商 ──
        var opCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4);
        var opHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        opHeader.SetGravity(GravityFlags.CenterVertical);
        var opIcon = WinUiControls.CreateIconView(activity, theme, FluentIconKind.Globe, theme.TextSecondary, 20);
        ((LinearLayout.LayoutParams)opIcon.LayoutParameters!).RightMargin = theme.Dp(12);
        opHeader.AddView(opIcon);
        opHeader.AddView(WinUiControls.CreateRowTitle(activity, theme, "默认出口运营商"));
        opCard.AddView(opHeader);
        var (opBox, opSpinner) = WinUiControls.CreateComboBox(activity, theme, OperatorLabels);
        _operatorSpinner = opSpinner;
        opCard.AddView(opBox, MarginTop(8));

        var saveBtn = WinUiControls.CreateAccentButton(activity, theme, "保存账号与出口");
        saveBtn.Click += (_, _) => SaveAccountSettings();
        opCard.AddView(saveBtn, MarginTop(12));
        col.AddView(opCard);

        // ── 自动连接与重连 ──
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "自动连接与重连"));

        var (reconnCard, reconnSw, _) = WinUiControls.CreateToggleCard(
            activity, theme, "掉线自动重连", "巡检或切换 Wi-Fi 时自动补认证");
        _autoReconnectSwitch = reconnSw;
        _autoReconnectSwitch.CheckedChanged += v => SaveBehavior(s => s.AutoReconnect = v);
        col.AddView(reconnCard);

        var (bootCard, bootSw, _) = WinUiControls.CreateToggleCard(
            activity, theme, "开机自动启动", "开机或应用更新后自动在后台检查连接");
        _autoStartSwitch = bootSw;
        _autoStartSwitch.CheckedChanged += v => SaveBehavior(s => s.AutoStart = v);
        col.AddView(bootCard);

        var (lockCard, lockSw, _) = WinUiControls.CreateToggleCard(
            activity, theme, "息屏时保持在线", "息屏后保持唤醒与周期巡检；关闭后息屏暂停巡检以省电");
        _keepAliveSwitch = lockSw;
        _keepAliveSwitch.CheckedChanged += v => SaveBehavior(s => s.KeepAliveOnLock = v);
        col.AddView(lockCard);

        var (trayCard, traySw, _) = WinUiControls.CreateToggleCard(
            activity, theme, "后台常驻通知", "开启前台守护服务，类似桌面托盘常驻以防系统杀后台");
        _traySwitch = traySw;
        _traySwitch.CheckedChanged += v =>
        {
            if (v) _requestNotificationPermission();
            SaveBehavior(s => s.MinimizeToTray = v);
        };
        col.AddView(trayCard);

        Refresh();
    }

    private bool _skipAccountRefreshOnce;

    public void Refresh()
    {
        _syncingUi = true;
        try
        {
            var s = _rt.Store.Settings;
            bool skipAccount = _skipAccountRefreshOnce;
            _skipAccountRefreshOnce = false;

            if (!skipAccount)
            {
                if (!string.Equals(_accountInput.Text, s.Account, StringComparison.Ordinal))
                    _accountInput.Text = s.Account;

                int opIdx = Math.Clamp((int)s.Operator, 0, OperatorLabels.Length - 1);
                if (_operatorSpinner.SelectedItemPosition != opIdx)
                    _operatorSpinner.SetSelection(opIdx);
            }

            _passwordInput.Hint = _rt.Store.HasPassword
                ? "已保存密码（留空不修改）"
                : "请输入校园网密码";

            _autoReconnectSwitch.SetChecked(s.AutoReconnect, notify: false);
            _autoStartSwitch.SetChecked(s.AutoStart, notify: false);
            _keepAliveSwitch.SetChecked(s.KeepAliveOnLock, notify: false);
            _traySwitch.SetChecked(s.MinimizeToTray, notify: false);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void SaveAccountSettings()
    {
        string account = _accountInput.Text?.Trim() ?? "";
        string pwd = _passwordInput.Text ?? "";
        var op = (Operator)Math.Clamp(_operatorSpinner.SelectedItemPosition, 0, OperatorLabels.Length - 1);

        if (account.Length == 0)
        {
            _showMessage("请输入学号");
            return;
        }
        if (pwd.Length == 0 && !_rt.Store.HasPassword)
        {
            _showMessage("首次保存请填写密码");
            return;
        }

        if (pwd.Length > 0)
        {
            if (!_rt.Store.SavePassword(pwd))
            {
                _showMessage(_rt.Store.LastNotice.Length > 0 ? _rt.Store.LastNotice : "密码保存失败，请重试");
                return;
            }
            _passwordInput.Text = "";
        }

        var s = _rt.Store.Settings;
        bool opChanged = s.Operator != op;
        s.Account = account;
        s.Operator = op;

        _rt.ApplySettings(s, invalidateDevices: true);
        _rt.AddLog("已保存账号与出口设置");
        _showMessage("账号与出口设置已保存");

        if (_rt.State == ConnState.Online && opChanged)
            _ = _rt.Coordinator.ManualConnectAsync(switchOutlet: op);
        else if (_rt.State != ConnState.Online)
            _rt.Coordinator.RequestImmediateCheck();

        Refresh();
    }

    private void SaveBehavior(Action<AppSettings> mutate)
    {
        if (_syncingUi) return;
        _skipAccountRefreshOnce = true;
        var s = _rt.Store.Settings;
        mutate(s);
        _rt.ApplySettings(s);
    }

    private LinearLayout.LayoutParams MarginTop(int dp) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = _t.Dp(dp)
        };
}
