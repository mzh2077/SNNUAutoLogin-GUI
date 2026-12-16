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

    private TextView _deviceSummary = null!;
    private TextView _deviceEmpty = null!;
    private TextView _deviceErrorText = null!;
    private View _deviceErrorRow = null!;
    private LinearLayout _deviceList = null!;
    private Button _btnDeviceRefresh = null!;
    private Button _btnDeviceRetry = null!;

    private LinearLayout _logList = null!;
    private TextView _logCount = null!;
    private TextView _logEmpty = null!;
    private Button _btnLogCopy = null!;
    private Button _btnLogClear = null!;

    private void BindHome()
    {
        _guideCard = FindViewById<View>(Resource.Id.guide_card)!;
        _guideAccount = FindViewById<EditText>(Resource.Id.guide_account)!;
        _guidePassword = FindViewById<EditText>(Resource.Id.guide_password)!;
        _guideOperator = FindViewById<AutoCompleteTextView>(Resource.Id.guide_operator)!;
        _guideError = FindViewById<TextView>(Resource.Id.guide_error)!;
        _guideSaveBtn = FindViewById<Button>(Resource.Id.guide_save_btn)!;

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

        _deviceSummary = FindViewById<TextView>(Resource.Id.device_summary)!;
        _deviceEmpty = FindViewById<TextView>(Resource.Id.device_empty)!;
        _deviceErrorText = FindViewById<TextView>(Resource.Id.device_error_text)!;
        _deviceErrorRow = FindViewById<View>(Resource.Id.device_error_row)!;
        _deviceList = FindViewById<LinearLayout>(Resource.Id.device_list)!;
        _btnDeviceRefresh = FindViewById<Button>(Resource.Id.btn_device_refresh)!;
        _btnDeviceRetry = FindViewById<Button>(Resource.Id.btn_device_retry)!;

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
        _btnLogClear.Click += (_, _) => _runtime.ClearEvents();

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
            SaveSettings("开机自动启动");
        };
        _quickReconnect.CheckedChange += (_, e) =>
        {
            if (_syncing || !_uiReady) return;
            _runtime.Store.Settings.AutoReconnect = e.IsChecked;
            SaveSettings("掉线自动重连");
            RenderState();
        };
    }

    private void SetupOperatorDropdown(AutoCompleteTextView view, Action<Operator> onSelected)
    {
        var labels = SnnuRuntime.Operators.Select(SnnuRuntime.OperatorName).ToArray();
        view.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleDropDownItem1Line, labels);
        view.Click += (_, _) =>
        {
            try { view.ShowDropDown(); } catch (Exception) { }
        };
        view.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= SnnuRuntime.Operators.Length) return;
            var op = SnnuRuntime.Operators[e.Position];
            SetDropdownText(view, SnnuRuntime.OperatorName(op));
            onSelected(op);
        };
    }

    private static void SetDropdownText(AutoCompleteTextView view, string text)
    {
        try { view.SetText(text, false); } catch (Exception) { view.Text = text; }
    }

    private void LoadHomeToUi()
    {
        var s = _runtime.Store.Settings;
        _quickAccount.Text = string.IsNullOrWhiteSpace(s.Account) ? "还没填学号" : ShortAccount(s.Account);
        _quickOperatorValue = s.Operator;
        SetDropdownText(_quickOperator, SnnuRuntime.OperatorName(s.Operator));
        _guideOperatorValue = s.Operator;
        SetDropdownText(_guideOperator, SnnuRuntime.OperatorName(s.Operator));
        _syncing = true;
        _quickAutoStart.Checked = s.AutoStart;
        _quickReconnect.Checked = s.AutoReconnect;
        _syncing = false;
        UpdateGuideCard();
    }

    private void UpdateGuideCard()
    {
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
        string account = _guideAccount.Text?.Trim() ?? "";
        if (account.Length == 0)
        {
            ShowGuideError("先填一下学号。");
            return;
        }
        string password = _guidePassword.Text ?? "";
        if (password.Length == 0)
        {
            ShowGuideError("再填一下密码。");
            return;
        }

        _runtime.Store.Settings.Account = account;
        _runtime.Store.Settings.Operator = _guideOperatorValue;
        if (!_runtime.Store.SavePassword(password))
            _runtime.AddEvent("密码保存失败，请检查本地存储");
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent("设置保存失败：" + error);
            ShowGuideError("保存失败，请重试。");
            return;
        }

        _runtime.AddEvent("已保存账号设置");
        _guideError.Visibility = ViewStates.Gone;
        _guidePassword.Text = "";
        HideKeyboard();
        LoadHomeToUi();
        LoadSettingsPage();
        await OnConnectClickedAsync(null);
    }

    private (string Title, string Subtitle, int ColorRes, bool Busy) DescribeState(
        ConnState state, LoginResult? result, bool portalDown)
    {
        switch (state)
        {
            case ConnState.Online:
                string rhythm = _runtime.Store.Settings.AutoReconnect
                    ? "校园网正常，正在自动保持在线"
                    : "校园网正常";
                return ("已连接", rhythm, Resource.Color.md_primary, false);
            case ConnState.Connecting:
                return ("正在认证", "正在向认证服务器提交账号信息…", Resource.Color.md_primary, true);
            case ConnState.Checking:
                return ("正在检测", "正在确认当前网络是否已经认证", Resource.Color.md_primary, true);
            case ConnState.CaptchaRequired:
                return ("正在认证", "需要输入图片验证码才能继续", Resource.Color.md_tertiary, false);
            case ConnState.Offline when portalDown:
                return ("未接入校园网", "请先连接校园 Wi-Fi 或网线", Resource.Color.md_on_surface_variant, false);
            case ConnState.Offline:
                return ("未连接", "点下面的按钮登录校园网", Resource.Color.md_tertiary, false);
            case ConnState.Failed when portalDown:
                return ("未接入校园网", "请先连接校园 Wi-Fi 或网线", Resource.Color.md_on_surface_variant, false);
            case ConnState.Failed:
                string why = result?.Message is { Length: > 0 } m && m != "未认证"
                    ? m
                    : "账号或密码可能不对";
                return ("认证失败", why, Resource.Color.md_error, false);
            default:
                return ("准备就绪", "正在读取本机状态…", Resource.Color.md_on_surface_variant, false);
        }
    }

    private Color ResColor(int id) => Resources!.GetColor(id, Theme);

    private static string ShortAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return "—";
        int at = account.IndexOf('@');
        return at > 0 ? account[..at] : account;
    }

    private static string FormatDuration(string? loginTime)
    {
        if (string.IsNullOrWhiteSpace(loginTime)) return "—";
        if (!DateTime.TryParse(loginTime, out var at)) return "—";
        var span = DateTime.Now - at;
        if (span < TimeSpan.Zero) return "刚刚";
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时 {(int)span.Minutes} 分";
        return $"{(int)span.TotalDays} 天 {(int)span.Hours} 小时";
    }

    private void RenderState()
    {
        var coordinator = _runtime.Coordinator;
        var state = coordinator.State;
        var result = coordinator.LastResult;
        bool portalDown = _runtime.PortalDown;
        var view = DescribeState(state, result, portalDown);

        _stateTitle.Text = view.Title;
        _stateTitle.SetTextColor(ResColor(view.ColorRes));
        _stateSubtitle.Text = view.Subtitle;

        string account = result?.Account ?? _runtime.Profiles.Resolve(_runtime.Access.GetCurrent()).Account;
        if (string.IsNullOrWhiteSpace(account)) account = _runtime.Store.Settings.Account;
        _valueAccount.Text = string.IsNullOrWhiteSpace(account) ? "未设置" : ShortAccount(account);

        var op = state == ConnState.Online
            ? PortalClient.ResolveOperatorFromPortalAccount(result?.Account, coordinator.ActiveOperator)
            : coordinator.ActiveOperator;
        _valueOperator.Text = SnnuRuntime.OperatorName(op);

        string ip = state == ConnState.Online ? result?.Ip ?? "" : "";
        _valueIp.Text = ip;
        _rowIp.Visibility = ip.Length > 0 ? ViewStates.Visible : ViewStates.Gone;

        _connectBtn.Text = SnnuRuntime.LoginActionLabelFor(state, portalDown);
        _connectBtn.Enabled = !view.Busy;
        _btnDisconnect.Enabled = state == ConnState.Online;

        _quickAccount.Text = string.IsNullOrWhiteSpace(_runtime.Store.Settings.Account)
            ? "还没填学号"
            : ShortAccount(_runtime.Store.Settings.Account);

        _captchaPanel.Visibility = coordinator.PendingCaptcha is not null ? ViewStates.Visible : ViewStates.Gone;

        UpdateClockTexts();
        UpdateGuideCard();
    }

    private void UpdateClockTexts()
    {
        if (_pages is null) return;
        var state = _runtime.Coordinator.State;
        bool online = state == ConnState.Online;

        string duration = online ? FormatDuration(_runtime.Coordinator.LastResult?.LoginTime) : "";
        bool hasDuration = duration.Length > 0 && duration != "—";
        _valueDuration.Text = hasDuration ? duration : "";
        _rowDuration.Visibility = hasDuration ? ViewStates.Visible : ViewStates.Gone;

        _rowCountdown.Visibility = online ? ViewStates.Visible : ViewStates.Gone;
        string countdown = _runtime.ChecksPaused
            ? "已暂停"
            : $"{Math.Max(1, _runtime.SecondsUntilNextCheck)} 秒后";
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
        _captchaHint.Text = string.IsNullOrWhiteSpace(captcha.Hint) ? "按图输入后按回车" : captcha.Hint;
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
        string code = _captchaInput.Text?.Trim() ?? "";
        if (code.Length == 0)
        {
            _captchaHint.Text = "还没填验证码";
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
            _runtime.AddEvent("验证码提交失败：" + ex.Message);
        }
        finally
        {
            _captchaSubmitBtn.Enabled = true;
            RenderState();
        }
    }

    private async Task RefreshCaptchaAsync()
    {
        try { await _runtime.Coordinator.RefreshCaptchaAsync(); }
        catch (Exception ex) { _runtime.AddEvent("刷新验证码失败：" + ex.Message); }
    }

    private async Task OnConnectClickedAsync(Operator? outlet)
    {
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
            _runtime.AddEvent("请先填写学号");
            ShowStatusNotice("请先填写学号后再连接");
            ShowPage(PageSettings);
            return;
        }
        if (string.IsNullOrEmpty(profile.Password))
        {
            _runtime.AddEvent("请先填写密码");
            ShowStatusNotice("请先填写密码后再连接");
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
            _runtime.AddEvent("登录操作失败：" + ex.Message);
        }
        finally
        {
            RenderState();
        }
    }

    private async Task RefreshStatusAsync()
    {
        _btnRefreshStatus.Enabled = false;
        _statusNotice.Visibility = ViewStates.Gone;
        try
        {
            string? message = await _runtime.Coordinator.RefreshStatusAsync();
            if (message is not null) ShowStatusNotice(message);
        }
        catch (Exception ex)
        {
            ShowStatusNotice("刷新失败：" + ex.Message);
        }
        finally
        {
            _btnRefreshStatus.Enabled = true;
        }
    }

    private void ConfirmDisconnect()
    {
        if (_runtime.Coordinator.State != ConnState.Online) return;
        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle("断开本机连接？");
        builder.SetMessage("断开后校园网会马上掉线。开了「掉线自动重连」的话，稍后会自动连回来。");
        builder.SetPositiveButton("断开", async (_, _) => await DisconnectSelfAsync());
        builder.SetNegativeButton("取消", (_, _) => { });
        builder.Show();
    }

    private async Task DisconnectSelfAsync()
    {
        _runtime.AddEvent("正在断开本机连接…");
        try
        {
            bool ok = await _runtime.Devices.DisconnectSelfAsync();
            _runtime.AddEvent(ok ? "本机连接已断开" : "操作未完成，请刷新设备列表后重试");
            if (ok) _runtime.Coordinator.RequestImmediateCheck();
        }
        catch (Exception ex)
        {
            _runtime.AddEvent("断开本机失败：" + ex.Message);
        }
    }

    private void OnQuickOperatorSelected(Operator op)
    {
        if (_syncing || !_uiReady) return;
        _quickOperatorValue = op;
        _runtime.Store.Settings.Operator = op;
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent("设置保存失败：" + error);
            LoadHomeToUi();
            return;
        }
        if (_runtime.Coordinator.State != ConnState.Online)
        {
            LoadHomeToUi();
            return;
        }

        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle("换到「" + SnnuRuntime.OperatorName(op) + "」？");
        builder.SetMessage("现在这条连接还挂在原来的出口上。要立刻重新登录吗？不重连的话，下一次掉线后才会用新出口。");
        builder.SetPositiveButton("立刻重连", async (_, _) => await OnConnectClickedAsync(op));
        builder.SetNegativeButton("以后再说", (_, _) => { });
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
        _btnDeviceRefresh.Enabled = false;
        try
        {
            if (await _runtime.Ports.DiscoverAsync() is { } assigned)
                _runtime.Profiles.SetDiscoveredPort(assigned);
            await _runtime.Devices.RefreshAsync(_runtime.Profiles.Resolve().Port);
        }
        catch (Exception ex)
        {
            _runtime.AddEvent("设备读取失败：" + ex.Message);
        }
        finally
        {
            _btnDeviceRefresh.Enabled = true;
            RenderDevices();
        }
    }

    private static string DescribeDevices(DeviceListState state, int count, bool enabled, int threshold)
    {
        if (state == DeviceListState.Idle) return "在线设备：尚未读取";
        if (count == 0)
        {
            return state switch
            {
                DeviceListState.Loading => "在线设备：正在读取…",
                DeviceListState.Failed => "在线设备暂时读不到",
                _ => "在线设备：当前没有设备"
            };
        }
        return enabled ? $"当前 {count} 台设备在线 · 上限 {threshold} 台" : $"当前 {count} 台设备在线";
    }

    private void RenderDevices()
    {
        if (_deviceList is null) return;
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
                offlineBtn.Text = device.IsCurrent ? "本机" : "下线";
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
            DeviceListState.Loading => "正在从认证门户读取在线设备…",
            DeviceListState.Ready => "认证门户当前没有返回在线设备。",
            _ => "尚未读取，点击刷新查看在线设备。"
        };

        bool failed = dm.State == DeviceListState.Failed || !string.IsNullOrEmpty(dm.Error);
        _deviceErrorRow.Visibility = failed ? ViewStates.Visible : ViewStates.Gone;
        if (failed) _deviceErrorText.Text = "设备读取失败：" + dm.Error;
    }

    private async Task TakeDeviceOfflineAsync(OnlineDevice device, Button button)
    {
        if (device.IsCurrent || !device.CanForceOffline)
        {
            _runtime.AddEvent("这是本机的连接，请用「断开本机」");
            return;
        }
        button.Enabled = false;
        _runtime.AddEvent($"正在下线 {device.DisplayName}（{device.Ip}）…");
        try
        {
            bool ok = await _runtime.Devices.TakeOfflineAsync(device);
            _runtime.AddEvent(ok ? $"{device.DisplayName} 已下线" : "下线未完成，请刷新设备列表后重试");
        }
        catch (Exception ex)
        {
            _runtime.AddEvent("下线失败：" + ex.Message);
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
        var events = _runtime.EventsSnapshot;
        _logCount.Text = $"{events.Count} 条";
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

    private void CopyLogs()
    {
        string text = _runtime.BuildEventLogText();
        if (text.Length == 0) return;
        try
        {
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            if (clipboard is not null)
                clipboard.PrimaryClip = ClipData.NewPlainText("SNNUAutoLogin 日志", text);
            Toast.MakeText(this, "日志已复制到剪贴板", ToastLength.Short)?.Show();
        }
        catch (Exception) { }
    }
}
