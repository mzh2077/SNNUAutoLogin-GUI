using System.Text;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Google.Android.Material.Dialog;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

public sealed partial class MainActivity
{
    private View _guideCard = null!;
    private EditText _guideAccount = null!;
    private EditText _guidePassword = null!;
    private AutoCompleteTextView _guideOperator = null!;
    private TextView _guideError = null!;
    private Button _guideSaveBtn = null!;
    private Operator _guideOperatorValue = Operator.Mobile;

    private ImageView _stateIcon = null!;
    private TextView _stateTitle = null!;
    private TextView _stateSubtitle = null!;
    private TextView _statusNotice = null!;
    private TextView _valueAccount = null!;
    private TextView _valueOperator = null!;
    private TextView _valueIp = null!;
    private TextView _valueDuration = null!;
    private TextView _valueCountdown = null!;
    private View _rowIp = null!;
    private View _rowDuration = null!;
    private View _rowCountdown = null!;

    private View _captchaPanel = null!;
    private TextView _captchaHint = null!;
    private ImageView _captchaImage = null!;
    private EditText _captchaInput = null!;
    private Button _captchaRefreshBtn = null!;
    private Button _captchaSubmitBtn = null!;

    private Button _connectBtn = null!;
    private Button _btnRefreshStatus = null!;
    private Button _btnDisconnect = null!;

    private TextView _quickAccount = null!;
    private AutoCompleteTextView _quickOperator = null!;
    private Button _btnEditAccount = null!;
    private Android.Widget.CompoundButton _quickAutoStart = null!;
    private Android.Widget.CompoundButton _quickReconnect = null!;
    private Operator _quickOperatorValue = Operator.Mobile;

    private View _deviceHeader = null!;
    private View _deviceBody = null!;
    private TextView _deviceToggle = null!;
    private TextView _deviceSummary = null!;
    private TextView _deviceEmpty = null!;
    private TextView _deviceErrorText = null!;
    private View _deviceErrorRow = null!;
    private LinearLayout _deviceList = null!;
    private Button _btnDeviceRefresh = null!;
    private Button _btnDeviceRetry = null!;

    private View _logHeader = null!;
    private View _logBody = null!;
    private TextView _logToggle = null!;
    private LinearLayout _logList = null!;
    private TextView _logCount = null!;
    private TextView _logEmpty = null!;
    private Button _btnLogCopy = null!;
    private Button _btnLogClear = null!;

    private bool _devicesExpanded;
    private bool _logsExpanded;
    private int _demoIndex;
    private readonly List<LogEntry> _demoLogs = new();
    private List<(string Name, string Ip, bool Current)>? _demoDevices;

    private readonly record struct StateView(string Title, string Subtitle, int ColorAttr, int IconRes, bool Busy);

    private void BindHome()
    {
        _guideCard = FindViewById<View>(Resource.Id.guide_card)!;
        _guideAccount = FindViewById<EditText>(Resource.Id.guide_account)!;
        _guidePassword = FindViewById<EditText>(Resource.Id.guide_password)!;
        _guideOperator = FindViewById<AutoCompleteTextView>(Resource.Id.guide_operator)!;
        _guideError = FindViewById<TextView>(Resource.Id.guide_error)!;
        _guideSaveBtn = FindViewById<Button>(Resource.Id.guide_save_btn)!;

        _stateIcon = FindViewById<ImageView>(Resource.Id.state_icon)!;
        _stateTitle = FindViewById<TextView>(Resource.Id.state_title)!;
        _stateSubtitle = FindViewById<TextView>(Resource.Id.state_subtitle)!;
        _statusNotice = FindViewById<TextView>(Resource.Id.status_notice)!;
        _valueAccount = FindViewById<TextView>(Resource.Id.value_account)!;
        _valueOperator = FindViewById<TextView>(Resource.Id.value_operator)!;
        _valueIp = FindViewById<TextView>(Resource.Id.value_ip)!;
        _valueDuration = FindViewById<TextView>(Resource.Id.value_duration)!;
        _valueCountdown = FindViewById<TextView>(Resource.Id.value_countdown)!;
        _rowIp = FindViewById<View>(Resource.Id.row_ip)!;
        _rowDuration = FindViewById<View>(Resource.Id.row_duration)!;
        _rowCountdown = FindViewById<View>(Resource.Id.row_countdown)!;

        _captchaPanel = FindViewById<View>(Resource.Id.captcha_panel)!;
        _captchaHint = FindViewById<TextView>(Resource.Id.captcha_hint)!;
        _captchaImage = FindViewById<ImageView>(Resource.Id.captcha_image)!;
        _captchaInput = FindViewById<EditText>(Resource.Id.captcha_input)!;
        _captchaRefreshBtn = FindViewById<Button>(Resource.Id.captcha_refresh_btn)!;
        _captchaSubmitBtn = FindViewById<Button>(Resource.Id.captcha_submit_btn)!;

        _connectBtn = FindViewById<Button>(Resource.Id.connect_btn)!;
        _btnRefreshStatus = FindViewById<Button>(Resource.Id.btn_refresh_status)!;
        _btnDisconnect = FindViewById<Button>(Resource.Id.btn_disconnect)!;

        _quickAccount = FindViewById<TextView>(Resource.Id.quick_account)!;
        _quickOperator = FindViewById<AutoCompleteTextView>(Resource.Id.quick_operator)!;
        _btnEditAccount = FindViewById<Button>(Resource.Id.btn_edit_account)!;
        _quickAutoStart = FindViewById<Android.Widget.CompoundButton>(Resource.Id.quick_autostart_switch)!;
        _quickReconnect = FindViewById<Android.Widget.CompoundButton>(Resource.Id.quick_reconnect_switch)!;

        _deviceHeader = FindViewById<View>(Resource.Id.device_header)!;
        _deviceBody = FindViewById<View>(Resource.Id.device_body)!;
        _deviceToggle = FindViewById<TextView>(Resource.Id.device_toggle)!;
        _deviceSummary = FindViewById<TextView>(Resource.Id.device_summary)!;
        _deviceEmpty = FindViewById<TextView>(Resource.Id.device_empty)!;
        _deviceErrorText = FindViewById<TextView>(Resource.Id.device_error_text)!;
        _deviceErrorRow = FindViewById<View>(Resource.Id.device_error_row)!;
        _deviceList = FindViewById<LinearLayout>(Resource.Id.device_list)!;
        _btnDeviceRefresh = FindViewById<Button>(Resource.Id.btn_device_refresh)!;
        _btnDeviceRetry = FindViewById<Button>(Resource.Id.btn_device_retry)!;

        _logHeader = FindViewById<View>(Resource.Id.log_header)!;
        _logBody = FindViewById<View>(Resource.Id.log_body)!;
        _logToggle = FindViewById<TextView>(Resource.Id.log_toggle)!;
        _logList = FindViewById<LinearLayout>(Resource.Id.log_list)!;
        _logCount = FindViewById<TextView>(Resource.Id.log_count)!;
        _logEmpty = FindViewById<TextView>(Resource.Id.log_empty)!;
        _btnLogCopy = FindViewById<Button>(Resource.Id.btn_log_copy)!;
        _btnLogClear = FindViewById<Button>(Resource.Id.btn_log_clear)!;

        SetupOperatorDropdown(_guideOperator, op => _guideOperatorValue = op);
        SetupOperatorDropdown(_quickOperator, OnQuickOperatorSelected);

        _guideSaveBtn.Click += async (_, _) => await GuideSaveAsync();
        _connectBtn.Click += async (_, _) => await OnConnectClickedAsync(null);
        _btnRefreshStatus.Click += async (_, _) => await RefreshStatusAsync();
        _btnDisconnect.Click += (_, _) => ConfirmDisconnect();
        _btnEditAccount.Click += (_, _) => ShowPage(PageSettings);
        _btnDeviceRefresh.Click += async (_, _) => await RefreshDevicesAsync();
        _btnDeviceRetry.Click += async (_, _) => await RefreshDevicesAsync();
        _btnLogCopy.Click += (_, _) => CopyLogs();
        _btnLogClear.Click += (_, _) => ClearLogs();

        _deviceHeader.Click += (_, _) => ToggleDevices();
        _logHeader.Click += (_, _) => ToggleLogs();
        ApplySectionVisibility();

        _captchaRefreshBtn.Click += async (_, _) => await RefreshCaptchaAsync();
        _captchaSubmitBtn.Click += async (_, _) => await SubmitCaptchaAsync();
        _captchaInput.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Done) _ = SubmitCaptchaAsync();
        };

        _quickAutoStart.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoStart = e.IsChecked;
            SaveSettings(Str(Resource.String.quick_autostart));
        };
        _quickReconnect.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoReconnect = e.IsChecked;
            SaveSettings(Str(Resource.String.quick_reconnect));
            RenderState();
        };
        if (_runtime.DemoMode)
            InitDemoLogs();
    }

    private void ToggleDevices()
    {
        _devicesExpanded = !_devicesExpanded;
        ApplySectionVisibility();
        if (_devicesExpanded)
        {
            if (_runtime.DemoMode) RenderDevices();
            else _ = RefreshDevicesAsync();
        }
    }

    private void ToggleLogs()
    {
        _logsExpanded = !_logsExpanded;
        ApplySectionVisibility();
        if (_logsExpanded)
            RenderLogs();
    }

    private void ApplySectionVisibility()
    {
        if (_deviceBody is null || _logBody is null) return;
        _deviceBody.Visibility = _devicesExpanded ? ViewStates.Visible : ViewStates.Gone;
        _logBody.Visibility = _logsExpanded ? ViewStates.Visible : ViewStates.Gone;
        _deviceToggle.Text = Str(_devicesExpanded ? Resource.String.action_collapse : Resource.String.action_expand);
        _logToggle.Text = Str(_logsExpanded ? Resource.String.action_collapse : Resource.String.action_expand);
        _deviceHeader.ContentDescription = Str(_devicesExpanded
            ? Resource.String.device_toggle_desc_collapse
            : Resource.String.device_toggle_desc_expand);
        _logHeader.ContentDescription = Str(_logsExpanded
            ? Resource.String.log_toggle_desc_collapse
            : Resource.String.log_toggle_desc_expand);
    }

    private void SetupOperatorDropdown(AutoCompleteTextView view, Action<Operator> onSelected)
    {
        var labels = SnnuRuntime.Operators.Select(op => Str(SnnuRuntime.OperatorNameRes(op))).ToArray();
        view.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleDropDownItem1Line, labels);
        view.Click += (_, _) =>
        {
            try { view.ShowDropDown(); } catch (Exception) { }
        };
        view.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= SnnuRuntime.Operators.Length) return;
            var op = SnnuRuntime.Operators[e.Position];
            SetDropdownText(view, Str(SnnuRuntime.OperatorNameRes(op)));
            onSelected(op);
        };
    }

    private static void SetDropdownText(AutoCompleteTextView view, string text)
    {
        try { view.SetText(text, false); } catch (Exception) { view.Text = text; }
    }

    private void LoadHomeToUi()
    {
        if (_runtime.DemoMode)
        {
            var demo = _runtime.Store.Settings;
            _quickAccount.Text = Str(Resource.String.demo_mode_account);
            _quickOperatorValue = demo.Operator;
            SetDropdownText(_quickOperator, Str(SnnuRuntime.OperatorNameRes(demo.Operator)));
            _guideOperatorValue = demo.Operator;
            SetDropdownText(_guideOperator, Str(SnnuRuntime.OperatorNameRes(demo.Operator)));
            _syncing = true;
            _quickAutoStart.Checked = demo.AutoStart;
            _quickReconnect.Checked = demo.AutoReconnect;
            _syncing = false;
            UpdateGuideCard();
            return;
        }
        var s = _runtime.Store.Settings;
        _quickAccount.Text = string.IsNullOrWhiteSpace(s.Account)
            ? Str(Resource.String.value_account_missing)
            : ShortAccount(s.Account);
        _quickOperatorValue = s.Operator;
        SetDropdownText(_quickOperator, Str(SnnuRuntime.OperatorNameRes(s.Operator)));
        _guideOperatorValue = s.Operator;
        SetDropdownText(_guideOperator, Str(SnnuRuntime.OperatorNameRes(s.Operator)));
        _syncing = true;
        _quickAutoStart.Checked = s.AutoStart;
        _quickReconnect.Checked = s.AutoReconnect;
        _syncing = false;
        UpdateGuideCard();
    }

    private void UpdateGuideCard()
    {
        if (_runtime.DemoMode)
        {
            _guideCard.Visibility = ViewStates.Gone;
            return;
        }
        bool needSetup = string.IsNullOrWhiteSpace(_runtime.Store.Settings.Account);
        _guideCard.Visibility = needSetup ? ViewStates.Visible : ViewStates.Gone;
    }

    private void ShowGuideError(string message)
    {
        _guideError.Text = message;
        _guideError.Visibility = ViewStates.Visible;
    }

    private void HideKeyboard()
    {
        try
        {
            var imm = (InputMethodManager?)GetSystemService(InputMethodService);
            var token = CurrentFocus?.WindowToken;
            if (imm is not null && token is not null) imm.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
            CurrentFocus?.ClearFocus();
        }
        catch (Exception) { }
    }

    private async Task GuideSaveAsync()
    {
        if (_runtime.DemoMode)
        {
            RenderState();
            return;
        }
        string account = _guideAccount.Text?.Trim() ?? "";
        if (account.Length == 0)
        {
            ShowGuideError(Str(Resource.String.guide_error_account));
            return;
        }
        string password = _guidePassword.Text ?? "";
        if (password.Length == 0)
        {
            ShowGuideError(Str(Resource.String.guide_error_password));
            return;
        }

        _runtime.Store.Settings.Account = account;
        _runtime.Store.Settings.Operator = _guideOperatorValue;
        if (!_runtime.Store.SavePassword(password))
            _runtime.AddEvent(Str(Resource.String.event_password_save_failed));
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_settings_save_failed, error));
            ShowGuideError(Str(Resource.String.guide_error_save));
            return;
        }

        _runtime.AddEvent(Str(Resource.String.message_guide_saved));
        _guideError.Visibility = ViewStates.Gone;
        _guidePassword.Text = "";
        HideKeyboard();
        LoadHomeToUi();
        LoadSettingsPage();
        await OnConnectClickedAsync(null);
    }

    private Android.Graphics.Color ThemeColor(int attrRes)
    {
        try
        {
            var typed = new Android.Util.TypedValue();
            if (Theme?.ResolveAttribute(attrRes, typed, true) == true)
            {
                if (typed.ResourceId != 0)
                    return Resources!.GetColor(typed.ResourceId, Theme);
                return new Android.Graphics.Color(typed.Data);
            }
        }
        catch (Exception) { }
        return new Android.Graphics.Color(0x88, 0x88, 0x88);
    }

    private StateView DescribeState(ConnState state, LoginResult? result, bool portalDown)
    {
        switch (state)
        {
            case ConnState.Online:
                string rhythm = _runtime.Store.Settings.AutoReconnect
                    ? Str(Resource.String.state_connected_auto)
                    : Str(Resource.String.state_connected_normal);
                return new StateView(Str(Resource.String.state_connected), _runtime.Coordinator.UnattendedHealthText ?? rhythm,
                    Resource.Attribute.colorPrimary, Resource.Drawable.ic_status_connected, false);
            case ConnState.Connecting:
                return new StateView(Str(Resource.String.state_connecting),
                    Str(Resource.String.state_connecting_sub),
                    Resource.Attribute.colorPrimary, Resource.Drawable.ic_status_connecting, true);
            case ConnState.Checking:
                return new StateView(Str(Resource.String.state_checking),
                    _runtime.Coordinator.UnattendedHealthText ?? Str(Resource.String.state_checking_sub),
                    Resource.Attribute.colorPrimary, Resource.Drawable.ic_status_connecting, true);
            case ConnState.CaptchaRequired:
                return new StateView(Str(Resource.String.state_auth_captcha),
                    Str(Resource.String.state_auth_captcha_sub),
                    Resource.Attribute.colorTertiary, Resource.Drawable.ic_status_connecting, false);
            case ConnState.Offline when portalDown:
                return new StateView(Str(Resource.String.state_not_campus),
                    Str(Resource.String.state_not_campus_sub),
                    Resource.Attribute.colorOnSurfaceVariant, Resource.Drawable.ic_status_offline, false);
            case ConnState.Offline:
                return new StateView(Str(Resource.String.state_offline),
                    Str(Resource.String.state_offline_sub),
                    Resource.Attribute.colorTertiary, Resource.Drawable.ic_status_offline, false);
            case ConnState.Failed when portalDown:
                return new StateView(Str(Resource.String.state_not_campus),
                    Str(Resource.String.state_not_campus_sub),
                    Resource.Attribute.colorOnSurfaceVariant, Resource.Drawable.ic_status_offline, false);
            case ConnState.Failed:
                string why = result?.Message is { Length: > 0 } m && m != "未认证"
                    ? m
                    : Str(Resource.String.state_failed_reason_default);
                return new StateView(Str(Resource.String.state_failed), why,
                    Resource.Attribute.colorError, Resource.Drawable.ic_status_failed, false);
            default:
                return new StateView(Str(Resource.String.state_ready),
                    Str(Resource.String.state_ready_sub),
                    Resource.Attribute.colorOnSurfaceVariant, Resource.Drawable.ic_status_unknown, false);
        }
    }

    private StateView DemoStatusView()
    {
        return (_demoIndex % 5) switch
        {
            0 => new StateView(Str(Resource.String.state_connected),
                Str(Resource.String.state_connected_auto),
                Resource.Attribute.colorPrimary, Resource.Drawable.ic_status_connected, false),
            1 => new StateView(Str(Resource.String.state_connecting),
                Str(Resource.String.state_connecting_sub),
                Resource.Attribute.colorPrimary, Resource.Drawable.ic_status_connecting, true),
            2 => new StateView(Str(Resource.String.state_offline),
                Str(Resource.String.state_offline_sub),
                Resource.Attribute.colorTertiary, Resource.Drawable.ic_status_offline, false),
            3 => new StateView(Str(Resource.String.state_not_campus),
                Str(Resource.String.state_not_campus_sub),
                Resource.Attribute.colorOnSurfaceVariant, Resource.Drawable.ic_status_offline, false),
            _ => new StateView(Str(Resource.String.state_failed),
                Str(Resource.String.state_failed_reason_default),
                Resource.Attribute.colorError, Resource.Drawable.ic_status_failed, false)
        };
    }

    private static string ShortAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return "—";
        int at = account.IndexOf('@');
        return at > 0 ? account[..at] : account;
    }

    private string FormatDuration(string? loginTime)
    {
        if (string.IsNullOrWhiteSpace(loginTime)) return Str(Resource.String.value_empty_dash);
        if (!DateTime.TryParse(loginTime, out var at)) return Str(Resource.String.value_empty_dash);
        var span = DateTime.Now - at;
        if (span < TimeSpan.Zero) return Str(Resource.String.duration_just_now);
        if (span.TotalMinutes < 1) return Str(Resource.String.duration_just_now);
        if (span.TotalHours < 1) return Str(Resource.String.duration_minutes, (int)span.TotalMinutes);
        if (span.TotalDays < 1)
            return Str(Resource.String.duration_hours_minutes, (int)span.TotalHours, (int)span.Minutes);
        return Str(Resource.String.duration_days_hours, (int)span.TotalDays, (int)span.Hours);
    }

    private void RenderState()
    {
        var coordinator = _runtime.Coordinator;
        var state = coordinator.State;
        var result = coordinator.LastResult;
        bool portalDown = _runtime.PortalDown;
        bool demo = _runtime.DemoMode;
        var view = demo ? DemoStatusView() : DescribeState(state, result, portalDown);
        var color = ThemeColor(view.ColorAttr);

        _stateTitle.Text = view.Title;
        _stateTitle.SetTextColor(color);
        _stateIcon.SetImageResource(view.IconRes);
        _stateIcon.SetColorFilter(color);
        _stateSubtitle.Text = view.Subtitle;

        if (demo)
        {
            int demoState = _demoIndex % 5;
            _valueAccount.Text = Str(Resource.String.demo_mode_account);
            _valueOperator.Text = Str(SnnuRuntime.OperatorNameRes(_runtime.Store.Settings.Operator));
            string demoIp = Str(Resource.String.demo_mode_ip);
            _valueIp.Text = demoIp;
            _rowIp.Visibility = ViewStates.Visible;
            _valueDuration.Text = Str(Resource.String.duration_hours_minutes, 2, 15);
            _rowDuration.Visibility = ViewStates.Visible;
            _valueCountdown.Text = Str(Resource.String.countdown_format, 12);
            _rowCountdown.Visibility = ViewStates.Visible;
            _connectBtn.Text = Str(demoState switch
            {
                0 => Resource.String.action_reconnect,
                1 => Resource.String.action_connecting,
                _ => Resource.String.action_connect
            });
            _connectBtn.Enabled = true;
            _btnDisconnect.Enabled = demoState == 0;
            _quickAccount.Text = Str(Resource.String.demo_mode_account);
            _captchaPanel.Visibility = ViewStates.Gone;
            UpdateGuideCard();
            return;
        }

        string account = result?.Account ?? _runtime.Profiles.Resolve(_runtime.Access.GetCurrent()).Account;
        if (string.IsNullOrWhiteSpace(account)) account = _runtime.Store.Settings.Account;
        _valueAccount.Text = string.IsNullOrWhiteSpace(account)
            ? Str(Resource.String.value_unset)
            : ShortAccount(account);

        var op = state == ConnState.Online
            ? PortalClient.ResolveOperatorFromPortalAccount(result?.Account, coordinator.ActiveOperator)
            : coordinator.ActiveOperator;
        _valueOperator.Text = Str(SnnuRuntime.OperatorNameRes(op));

        string ip = state == ConnState.Online ? result?.Ip ?? "" : "";
        _valueIp.Text = ip;
        _rowIp.Visibility = ip.Length > 0 ? ViewStates.Visible : ViewStates.Gone;

        _connectBtn.Text = Str(SnnuRuntime.LoginActionLabelRes(state, portalDown));
        _connectBtn.Enabled = !view.Busy;
        _btnDisconnect.Enabled = state == ConnState.Online;

        _quickAccount.Text = string.IsNullOrWhiteSpace(_runtime.Store.Settings.Account)
            ? Str(Resource.String.value_account_missing)
            : ShortAccount(_runtime.Store.Settings.Account);

        _captchaPanel.Visibility = coordinator.PendingCaptcha is not null ? ViewStates.Visible : ViewStates.Gone;

        UpdateClockTexts();
        UpdateGuideCard();
    }

    private void UpdateClockTexts()
    {
        if (_pages is null || _runtime.DemoMode) return;
        var state = _runtime.Coordinator.State;
        bool online = state == ConnState.Online;

        string duration = online ? FormatDuration(_runtime.Coordinator.LastResult?.LoginTime) : "";
        bool hasDuration = duration.Length > 0 && duration != Str(Resource.String.value_empty_dash);
        _valueDuration.Text = hasDuration ? duration : "";
        _rowDuration.Visibility = hasDuration ? ViewStates.Visible : ViewStates.Gone;

        _rowCountdown.Visibility = online ? ViewStates.Visible : ViewStates.Gone;
        string countdown = _runtime.ChecksPaused
            ? Str(Resource.String.countdown_paused)
            : Str(Resource.String.countdown_format, Math.Max(1, _runtime.SecondsUntilNextCheck));
        _valueCountdown.Text = countdown;
    }

    private void ShowStatusNotice(string message)
    {
        _statusNotice.Text = message;
        _statusNotice.Visibility = ViewStates.Visible;
    }

    private void OnRuntimeStateChanged()
    {
        _statusNotice.Visibility = ViewStates.Gone;
        RenderState();
    }

    private void OnRuntimeCaptchaChanged() => ShowCaptcha();

    private void ShowCaptcha()
    {
        var captcha = _runtime.Coordinator.PendingCaptcha;
        if (captcha is null)
        {
            _captchaPanel.Visibility = ViewStates.Gone;
            _captchaImage.SetImageDrawable(null);
            return;
        }
        if (_currentPage != PageHome) ShowPage(PageHome);
        _captchaPanel.Visibility = ViewStates.Visible;
        _captchaHint.Text = string.IsNullOrWhiteSpace(captcha.Hint)
            ? Str(Resource.String.captcha_hint_default)
            : captcha.Hint;
        try
        {
            var bitmap = BitmapFactory.DecodeByteArray(captcha.Bytes, 0, captcha.Bytes.Length);
            _captchaImage.SetImageBitmap(bitmap);
        }
        catch (Exception)
        {
            _captchaImage.SetImageDrawable(null);
        }
        _captchaInput.Text = "";
    }

    private async Task SubmitCaptchaAsync()
    {
        if (_runtime.DemoMode) return;
        string code = _captchaInput.Text?.Trim() ?? "";
        if (code.Length == 0)
        {
            _captchaHint.Text = Str(Resource.String.captcha_error_empty);
            _captchaInput.RequestFocus();
            return;
        }
        _runtime.SaveSettings(out _);
        _captchaSubmitBtn.Enabled = false;
        try
        {
            await _runtime.Coordinator.SubmitCaptchaAsync(code);
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_captcha_submit_failed, ex.Message));
        }
        finally
        {
            _captchaSubmitBtn.Enabled = true;
            RenderState();
        }
    }

    private async Task RefreshCaptchaAsync()
    {
        if (_runtime.DemoMode) return;
        try { await _runtime.Coordinator.RefreshCaptchaAsync(); }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_captcha_refresh_failed, ex.Message));
        }
    }

    private async Task OnConnectClickedAsync(Operator? outlet)
    {
        if (_runtime.DemoMode)
        {
            _demoIndex++;
            RenderState();
            await Task.CompletedTask;
            return;
        }
        if (_runtime.PortalDown && outlet is null)
        {
            await RefreshStatusAsync();
            return;
        }

        bool reconnect = _runtime.Coordinator.State == ConnState.Online;
        _runtime.SaveSettings(out _);

        var profile = _runtime.Profiles.Resolve();
        if (string.IsNullOrWhiteSpace(profile.Account))
        {
            _runtime.AddEvent(Str(Resource.String.error_need_account));
            ShowStatusNotice(Str(Resource.String.error_need_account_connect));
            ShowPage(PageSettings);
            return;
        }
        if (string.IsNullOrEmpty(profile.Password))
        {
            _runtime.AddEvent(Str(Resource.String.error_need_password));
            ShowStatusNotice(Str(Resource.String.error_need_password_connect));
            ShowPage(PageSettings);
            return;
        }

        _connectBtn.Enabled = false;
        try
        {
            await _runtime.Coordinator.ManualConnectAsync(switchOutlet: outlet, reconnect: reconnect);
            if (reconnect || outlet is not null || _runtime.Coordinator.State == ConnState.Online)
                _runtime.Devices.Invalidate();
            if (_runtime.Coordinator.State == ConnState.Online)
                await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_login_failed, ex.Message));
        }
        finally
        {
            RenderState();
        }
    }

    private async Task RefreshStatusAsync()
    {
        if (_runtime.DemoMode)
        {
            _demoIndex++;
            RenderState();
            await Task.CompletedTask;
            return;
        }
        _btnRefreshStatus.Enabled = false;
        _statusNotice.Visibility = ViewStates.Gone;
        try
        {
            string? message = await _runtime.Coordinator.RefreshStatusAsync();
            if (message is not null) ShowStatusNotice(message);
        }
        catch (Exception ex)
        {
            ShowStatusNotice(Str(Resource.String.error_refresh_failed, ex.Message));
        }
        finally
        {
            _btnRefreshStatus.Enabled = true;
        }
    }

    private void ConfirmDisconnect()
    {
        if (!_runtime.DemoMode && _runtime.Coordinator.State != ConnState.Online) return;
        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Resource.String.dialog_disconnect_title);
        builder.SetMessage(Resource.String.dialog_disconnect_message);
        builder.SetPositiveButton(Resource.String.action_disconnect, async (_, _) =>
        {
            if (_runtime.DemoMode)
            {
                _demoIndex = 2;
                RenderState();
                return;
            }
            await DisconnectSelfAsync();
        });
        builder.SetNegativeButton(Resource.String.action_cancel, (_, _) => { });
        builder.Show();
    }

    private async Task DisconnectSelfAsync()
    {
        _runtime.AddEvent(Str(Resource.String.event_disconnect_start));
        try
        {
            bool ok = await _runtime.Devices.DisconnectSelfAsync();
            _runtime.AddEvent(Str(ok
                ? Resource.String.event_disconnect_ok
                : Resource.String.event_disconnect_retry));
            if (ok) _runtime.Coordinator.RequestImmediateCheck();
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_disconnect_failed, ex.Message));
        }
    }

    private void OnQuickOperatorSelected(Operator op)
    {
        if (_syncing || !_uiReady) return;
        if (_runtime.DemoMode)
        {
            _quickOperatorValue = op;
            _runtime.Store.Settings.Operator = op;
            SaveSettings(Str(Resource.String.hint_operator));
            RenderState();
            return;
        }
        _quickOperatorValue = op;
        _runtime.Store.Settings.Operator = op;
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_settings_save_failed, error));
            LoadHomeToUi();
            return;
        }
        if (_runtime.Coordinator.State != ConnState.Online)
        {
            LoadHomeToUi();
            return;
        }

        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Str(Resource.String.dialog_switch_operator_title,
            Str(SnnuRuntime.OperatorNameRes(op))));
        builder.SetMessage(Resource.String.dialog_switch_operator_message);
        builder.SetPositiveButton(Resource.String.action_reconnect_now,
            async (_, _) => await OnConnectClickedAsync(op));
        builder.SetNegativeButton(Resource.String.action_later, (_, _) => { });
        builder.Show();
    }

    private void OnRuntimeDevicesChanged() => RenderDevices();

    private async Task RefreshDevicesIfIdleAsync()
    {
        if (_currentPage == PageHome && _runtime.Devices.State == DeviceListState.Idle)
            await RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        if (_runtime.DemoMode)
        {
            RenderDevices();
            return;
        }
        _btnDeviceRefresh.Enabled = false;
        try
        {
            if (await _runtime.Ports.DiscoverAsync() is { } assigned)
                _runtime.Profiles.SetDiscoveredPort(assigned);
            await _runtime.Devices.RefreshAsync(_runtime.Profiles.Resolve().Port);
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_device_refresh_failed, ex.Message));
        }
        finally
        {
            _btnDeviceRefresh.Enabled = true;
            RenderDevices();
        }
    }

    private string DescribeDevices(DeviceListState state, int count, bool enabled, int threshold)
    {
        if (state == DeviceListState.Idle) return Str(Resource.String.device_summary_idle);
        if (count == 0)
        {
            return state switch
            {
                DeviceListState.Loading => Str(Resource.String.device_summary_loading),
                DeviceListState.Failed => Str(Resource.String.device_summary_failed),
                _ => Str(Resource.String.device_summary_none)
            };
        }
        return enabled
            ? Str(Resource.String.device_summary_limit_format, count, threshold)
            : Str(Resource.String.device_summary_format, count);
    }

    private void RenderDevices()
    {
        if (_deviceList is null) return;
        if (_runtime.DemoMode)
        {
            RenderDemoDevices();
            return;
        }
        var dm = _runtime.Devices;
        var settings = _runtime.Store.Settings;
        bool loading = dm.State == DeviceListState.Loading;

        _deviceSummary.Text = DescribeDevices(dm.State, dm.Devices.Count, settings.DeviceGuardEnabled, settings.DeviceGuardThreshold);
        _btnDeviceRefresh.Enabled = !loading;

        _deviceList.RemoveAllViews();
        var inflater = LayoutInflater.From(this)!;
        foreach (var device in dm.Devices)
        {
            var row = inflater.Inflate(Resource.Layout.item_device, _deviceList, false)!;
            row.FindViewById<TextView>(Resource.Id.device_name)!.Text = device.DisplayName;
            row.FindViewById<TextView>(Resource.Id.device_current_tag)!.Visibility =
                device.IsCurrent ? ViewStates.Visible : ViewStates.Gone;
            row.FindViewById<TextView>(Resource.Id.device_ip)!.Text = device.Ip;
            var detailView = row.FindViewById<TextView>(Resource.Id.device_detail)!;
            detailView.Text = device.Detail;
            detailView.Visibility = device.Detail.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
            row.FindViewById<TextView>(Resource.Id.device_status)!.Text = device.Status;

            var offlineBtn = row.FindViewById<Button>(Resource.Id.device_offline_btn)!;
            if (device.IsCurrent || !device.CanForceOffline)
            {
                offlineBtn.Enabled = false;
                offlineBtn.Text = device.IsCurrent
                    ? Str(Resource.String.device_self_tag)
                    : Str(Resource.String.action_offline);
            }
            else
            {
                offlineBtn.Click += async (_, _) => await TakeDeviceOfflineAsync(device, offlineBtn);
            }
            _deviceList.AddView(row);
        }

        _deviceEmpty.Visibility = !loading && dm.Devices.Count == 0 && dm.State != DeviceListState.Failed
            ? ViewStates.Visible : ViewStates.Gone;
        _deviceEmpty.Text = dm.State switch
        {
            DeviceListState.Loading => Str(Resource.String.device_empty_loading),
            DeviceListState.Ready => Str(Resource.String.device_empty_none),
            _ => Str(Resource.String.device_empty_idle)
        };

        bool failed = dm.State == DeviceListState.Failed || !string.IsNullOrEmpty(dm.Error);
        _deviceErrorRow.Visibility = failed ? ViewStates.Visible : ViewStates.Gone;
        if (failed) _deviceErrorText.Text = Str(Resource.String.device_error_format, dm.Error);
    }

    private void EnsureDemoDevices()
    {
        _demoDevices ??= new List<(string Name, string Ip, bool Current)>
        {
            (Str(Resource.String.demo_device_self), Str(Resource.String.demo_mode_ip), true),
            (Str(Resource.String.demo_device_laptop), "10.0.0.23", false)
        };
    }

    private void RenderDemoDevices()
    {
        EnsureDemoDevices();
        var devices = _demoDevices!;
        _deviceSummary.Text = Str(Resource.String.device_summary_format, devices.Count);
        _btnDeviceRefresh.Enabled = true;
        _deviceList.RemoveAllViews();
        var inflater = LayoutInflater.From(this)!;
        foreach (var target in devices.ToArray())
        {
            var (name, ip, current) = target;
            var row = inflater.Inflate(Resource.Layout.item_device, _deviceList, false)!;
            row.FindViewById<TextView>(Resource.Id.device_name)!.Text = name;
            row.FindViewById<TextView>(Resource.Id.device_current_tag)!.Visibility =
                current ? ViewStates.Visible : ViewStates.Gone;
            row.FindViewById<TextView>(Resource.Id.device_ip)!.Text = ip;
            row.FindViewById<TextView>(Resource.Id.device_detail)!.Visibility = ViewStates.Gone;
            row.FindViewById<TextView>(Resource.Id.device_status)!.Text = Str(Resource.String.device_status_online);
            var offlineBtn = row.FindViewById<Button>(Resource.Id.device_offline_btn)!;
            offlineBtn.Enabled = !current;
            offlineBtn.Text = current
                ? Str(Resource.String.device_self_tag)
                : Str(Resource.String.action_offline);
            if (!current)
            {
                offlineBtn.Click += (_, _) =>
                {
                    devices.Remove(target);
                    RenderDemoDevices();
                    ShowMessage(Str(Resource.String.event_device_offline_done, name));
                };
            }
            _deviceList.AddView(row);
        }
        _deviceEmpty.Visibility = devices.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        _deviceEmpty.Text = Str(Resource.String.device_empty_none);
        _deviceErrorRow.Visibility = ViewStates.Gone;
    }

    private async Task TakeDeviceOfflineAsync(OnlineDevice device, Button button)
    {
        if (_runtime.DemoMode) return;
        if (device.IsCurrent || !device.CanForceOffline)
        {
            _runtime.AddEvent(Str(Resource.String.event_device_take_offline_self));
            return;
        }
        button.Enabled = false;
        _runtime.AddEvent(Str(Resource.String.event_device_taking_offline, device.DisplayName, device.Ip));
        try
        {
            bool ok = await _runtime.Devices.TakeOfflineAsync(device);
            _runtime.AddEvent(Str(ok
                ? Resource.String.event_device_offline_done
                : Resource.String.event_device_offline_retry, device.DisplayName));
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_device_offline_failed, ex.Message));
        }
        finally
        {
            button.Enabled = true;
        }
    }

    private void OnRuntimeLogsChanged() => RenderLogs();

    private void RenderLogs()
    {
        if (_logList is null) return;
        IReadOnlyList<LogEntry> events = _runtime.DemoMode ? _demoLogs.ToArray() : _runtime.EventsSnapshot;
        _logCount.Text = Str(Resource.String.log_count_format, events.Count);
        _logCount.Visibility = ViewStates.Visible;
        _logList.RemoveAllViews();
        var inflater = LayoutInflater.From(this)!;
        for (int i = events.Count - 1; i >= 0; i--)
        {
            var entry = events[i];
            var row = inflater.Inflate(Resource.Layout.item_log, _logList, false)!;
            row.FindViewById<TextView>(Resource.Id.log_time)!.Text = entry.Time;
            row.FindViewById<TextView>(Resource.Id.log_text)!.Text = entry.Text;
            _logList.AddView(row);
        }
        _logEmpty.Visibility = events.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    private void ClearLogs()
    {
        if (_runtime.DemoMode)
        {
            _demoLogs.Clear();
            RenderLogs();
            return;
        }
        _runtime.ClearEvents();
    }

    private void CopyLogs()
    {
        var events = _runtime.DemoMode ? _demoLogs.ToArray() : _runtime.EventsSnapshot;
        if (events.Count == 0) return;
        string text;
        if (_runtime.DemoMode)
        {
            var sb = new StringBuilder();
            foreach (var entry in events)
                sb.Append(entry.Time).Append(' ').AppendLine(entry.Text);
            text = sb.ToString().TrimEnd();
        }
        else
        {
            text = _runtime.BuildEventLogText();
        }
        if (text.Length == 0) return;
        try
        {
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            if (clipboard is not null)
                clipboard.PrimaryClip = ClipData.NewPlainText("SNNUAutoLogin", text);
            ShowMessage(Str(Resource.String.message_log_copied));
        }
        catch (Exception) { }
    }

    private void InitDemoLogs()
    {
        _demoLogs.Clear();
        var now = DateTime.Now;
        _demoLogs.Add(new LogEntry(now.AddMinutes(-4).ToString("HH:mm:ss"), Str(Resource.String.event_app_start)));
        _demoLogs.Add(new LogEntry(now.AddMinutes(-3).ToString("HH:mm:ss"), Str(Resource.String.demo_log_connected)));
        _demoLogs.Add(new LogEntry(now.AddMinutes(-2).ToString("HH:mm:ss"), Str(Resource.String.demo_log_devices)));
        _demoLogs.Add(new LogEntry(now.AddMinutes(-1).ToString("HH:mm:ss"), Str(Resource.String.event_network_changed)));
    }
}
