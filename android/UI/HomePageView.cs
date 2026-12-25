using System;
using System.Collections.Generic;
using System.Text;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using SNNUAutoLogin.Services;
using SnnuAndroid.Services;

namespace SnnuAndroid.UI;

/// <summary>
/// 主页（对应 Windows MainWindow HomePage）：
/// 首次引导卡片、实时状态卡（含内联验证码与操作菜单）、在线设备列表、快捷设置与最近事件。
/// </summary>
public sealed class HomePageView
{
    private static readonly string[] OperatorLabels = { "校园网直连", "中国移动", "中国联通", "中国电信" };

    private readonly Activity _activity;
    private readonly WinUiTheme _t;
    private readonly AndroidAppRuntime _rt;
    private readonly Action _navigateToSettings;

    private readonly LinearLayout _noticeCard;
    private readonly TextView _noticeText;

    private readonly LinearLayout _guideCard;
    private readonly EditText _guideAccount;
    private readonly EditText _guidePassword;
    private readonly Spinner _guideOperator;
    private readonly Button _guideSaveBtn;
    private readonly TextView _guideError;

    private readonly StatusHaloView _halo;
    private readonly TextView _stateTitle;
    private readonly TextView _stateSubtitle;
    private readonly TextView _accountValue;
    private readonly TextView _operatorValue;
    private readonly TextView _ipValue;
    private readonly LinearLayout _durationCell;
    private readonly TextView _durationValue;
    private readonly LinearLayout _countdownCell;
    private readonly TextView _countdownValue;

    private readonly LinearLayout _captchaPanel;
    private readonly TextView _captchaHint;
    private readonly ImageView _captchaImage;
    private readonly EditText _captchaInput;
    private readonly Button _captchaRefreshBtn;
    private readonly Button _captchaSubmitBtn;

    private readonly Button _connectBtn;
    private readonly Button _moreBtn;
    private readonly TextView _updateLink;

    private readonly TextView _deviceSummary;
    private readonly Button _deviceRefreshBtn;
    private readonly TextView _deviceEmpty;
    private readonly LinearLayout _deviceListHost;
    private readonly LinearLayout _deviceErrorRow;
    private readonly TextView _deviceErrorText;

    private readonly TextView _quickAccountText;
    private readonly Spinner _quickOperatorSpinner;
    private readonly FluentSwitch _quickAutoStart;
    private readonly FluentSwitch _quickReconnect;

    private readonly TextView _logBadge;
    private readonly LinearLayout _logListHost;
    private readonly TextView _logEmpty;

    private bool _syncingUi;
    private bool _busyAction;
    private CaptchaImage? _renderedCaptcha;

    public View Root { get; }

    public HomePageView(Activity activity, WinUiTheme theme, AndroidAppRuntime runtime, Action navigateToSettings)
    {
        _activity = activity;
        _t = theme;
        _rt = runtime;
        _navigateToSettings = navigateToSettings;

        var (scroll, col) = WinUiControls.CreateScrollPage(activity, theme);
        Root = scroll;

        // ── 操作提示条 ──
        _noticeCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 10);
        _noticeCard.Background = WinUiControls.CreateCardDrawable(theme, theme.AccentSoftFill, theme.Accent);
        _noticeCard.Visibility = ViewStates.Gone;
        _noticeText = WinUiControls.CreateRowDesc(activity, theme, "");
        _noticeText.SetTextColor(theme.TextPrimary);
        _noticeCard.AddView(_noticeText);
        col.AddView(_noticeCard);

        // ── 首次引导卡片（GuideCard） ──
        _guideCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 12);
        var guideTitle = WinUiControls.CreateRowTitle(activity, theme, "先填一下校园网账号");
        guideTitle.SetTextSize(ComplexUnitType.Sp, 16);
        guideTitle.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        _guideCard.AddView(guideTitle);
        var guideDesc = WinUiControls.CreateRowDesc(activity, theme, "填好点下面的按钮，连上以后就不用管了。");
        _guideCard.AddView(guideDesc, MarginTop(4));

        _guideCard.AddView(WinUiControls.CreateMetaLabel(activity, theme, "学号"), MarginTop(12));
        _guideAccount = WinUiControls.CreateTextInput(activity, theme, "请输入学号");
        _guideCard.AddView(_guideAccount, MarginTop(4));

        _guideCard.AddView(WinUiControls.CreateMetaLabel(activity, theme, "密码"), MarginTop(10));
        var (pwdHost, pwdInput) = WinUiControls.CreatePasswordInput(activity, theme, "校园网密码");
        _guidePassword = pwdInput;
        _guideCard.AddView(pwdHost, MarginTop(4));

        _guideCard.AddView(WinUiControls.CreateMetaLabel(activity, theme, "出口运营商"), MarginTop(10));
        var (opBox, opSpinner) = WinUiControls.CreateComboBox(activity, theme, OperatorLabels);
        _guideOperator = opSpinner;
        _guideOperator.SetSelection((int)Operator.Mobile);
        _guideCard.AddView(opBox, MarginTop(4));

        _guideSaveBtn = WinUiControls.CreateAccentButton(activity, theme, "保存并连接");
        _guideSaveBtn.Click += async (_, _) => await SaveGuideAndConnectAsync();
        _guideCard.AddView(_guideSaveBtn, MarginTop(14));

        _guideError = WinUiControls.CreateRowDesc(activity, theme, "");
        _guideError.SetTextColor(theme.Critical);
        _guideError.Visibility = ViewStates.Gone;
        _guideCard.AddView(_guideError, MarginTop(6));
        col.AddView(_guideCard);

        // ── 状态主卡（StatusCard） ──
        var statusCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 10);

        var statusTop = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        statusTop.SetGravity(GravityFlags.CenterVertical);
        _halo = new StatusHaloView(activity, theme);
        statusTop.AddView(_halo);

        var titleCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _stateTitle = new TextView(activity) { Text = "正在初始化" };
        _stateTitle.SetTextSize(ComplexUnitType.Sp, 20);
        _stateTitle.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        _stateTitle.SetTextColor(theme.TextPrimary);
        _stateSubtitle = WinUiControls.CreateRowDesc(activity, theme, "正在读取本机状态…");
        titleCol.AddView(_stateTitle);
        titleCol.AddView(_stateSubtitle, MarginTop(2));
        statusTop.AddView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            LeftMargin = theme.Dp(14)
        });
        statusCard.AddView(statusTop);

        statusCard.AddView(WinUiControls.CreateDivider(activity, theme, 0, 12));

        // 2 列：当前账号 / 当前出口
        var row2 = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        var colAcc = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        colAcc.AddView(WinUiControls.CreateMetaLabel(activity, theme, "当前账号"));
        _accountValue = WinUiControls.CreateMetaValue(activity, theme, "—");
        colAcc.AddView(_accountValue, MarginTop(2));

        var colOp = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        colOp.AddView(WinUiControls.CreateMetaLabel(activity, theme, "当前出口"));
        _operatorValue = WinUiControls.CreateMetaValue(activity, theme, "—");
        colOp.AddView(_operatorValue, MarginTop(2));

        row2.AddView(colAcc, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        row2.AddView(colOp, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        statusCard.AddView(row2);

        // 3 列：本机 IP / 已连接时长 / 下次检查
        var row3 = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        var ipCell = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        ipCell.AddView(WinUiControls.CreateMetaLabel(activity, theme, "本机 IP"));
        _ipValue = WinUiControls.CreateMetaValue(activity, theme, "—");
        ipCell.AddView(_ipValue, MarginTop(2));

        _durationCell = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _durationCell.AddView(WinUiControls.CreateMetaLabel(activity, theme, "已连接时长"));
        _durationValue = WinUiControls.CreateMetaValue(activity, theme, "—");
        _durationCell.AddView(_durationValue, MarginTop(2));

        _countdownCell = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _countdownCell.AddView(WinUiControls.CreateMetaLabel(activity, theme, "下次检查"));
        _countdownValue = WinUiControls.CreateMetaValue(activity, theme, "—");
        _countdownCell.AddView(_countdownValue, MarginTop(2));

        row3.AddView(ipCell, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        row3.AddView(_durationCell, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        row3.AddView(_countdownCell, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        statusCard.AddView(row3, MarginTop(10));

        // ── 内联图形验证码面板（CaptchaPanel） ──
        _captchaPanel = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _captchaPanel.Background = WinUiControls.CreateCardDrawable(theme, theme.CardSecondary, theme.Caution, 6f);
        _captchaPanel.SetPadding(theme.Dp(12), theme.Dp(10), theme.Dp(12), theme.Dp(10));
        _captchaPanel.Visibility = ViewStates.Gone;

        var capHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        capHeader.SetGravity(GravityFlags.CenterVertical);
        var capTitleCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        capTitleCol.AddView(WinUiControls.CreateRowTitle(activity, theme, "需要验证码"));
        _captchaHint = WinUiControls.CreateRowDesc(activity, theme, "按图输入后提交");
        capTitleCol.AddView(_captchaHint);
        capHeader.AddView(capTitleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        _captchaRefreshBtn = WinUiControls.CreateStandardButton(activity, theme, "换一张", small: true);
        _captchaRefreshBtn.Click += async (_, _) => await RefreshCaptchaAsync();
        capHeader.AddView(_captchaRefreshBtn);
        _captchaPanel.AddView(capHeader);

        _captchaImage = new ImageView(activity)
        {
            ContentDescription = "图形验证码"
        };
        _captchaImage.SetAdjustViewBounds(true);
        _captchaImage.SetMaxHeight(theme.Dp(80));
        _captchaPanel.AddView(_captchaImage, MarginTop(8));

        var capInputRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        capInputRow.SetGravity(GravityFlags.CenterVertical);
        _captchaInput = WinUiControls.CreateTextInput(activity, theme, "输入图片中的字符");
        _captchaSubmitBtn = WinUiControls.CreateAccentButton(activity, theme, "验证并登录");
        _captchaSubmitBtn.Click += async (_, _) => await SubmitCaptchaAsync();

        capInputRow.AddView(_captchaInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = theme.Dp(8)
        });
        capInputRow.AddView(_captchaSubmitBtn);
        _captchaPanel.AddView(capInputRow, MarginTop(8));
        statusCard.AddView(_captchaPanel, MarginTop(12));

        // ── 操作按钮行 ──
        var btnRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        btnRow.SetGravity(GravityFlags.CenterVertical);
        _connectBtn = WinUiControls.CreateAccentButton(activity, theme, "立即连接");
        _connectBtn.Click += async (_, _) => await ConnectNowAsync();
        _moreBtn = WinUiControls.CreateStandardButton(activity, theme, "更多 ▾");
        _moreBtn.Click += (_, _) => ShowMoreMenu();

        btnRow.AddView(_connectBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = theme.Dp(8)
        });
        btnRow.AddView(_moreBtn);
        statusCard.AddView(btnRow, MarginTop(14));

        _updateLink = WinUiControls.CreateLinkButton(activity, theme, "", OpenLatestRelease);
        _updateLink.Visibility = ViewStates.Gone;
        statusCard.AddView(_updateLink, MarginTop(8));

        col.AddView(statusCard);

        // ── 在线设备卡（DeviceCard） ──
        var deviceCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 10);
        var devHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        devHeader.SetGravity(GravityFlags.CenterVertical);
        _deviceSummary = WinUiControls.CreateRowTitle(activity, theme, "在线设备：尚未读取");
        _deviceSummary.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        devHeader.AddView(_deviceSummary, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _deviceRefreshBtn = WinUiControls.CreateStandardButton(activity, theme, "刷新", small: true);
        _deviceRefreshBtn.Click += async (_, _) => await RefreshDevicesAsync();
        devHeader.AddView(_deviceRefreshBtn);
        deviceCard.AddView(devHeader);

        _deviceEmpty = WinUiControls.CreateRowDesc(activity, theme, "尚未读取，点击刷新查看在线设备。");
        deviceCard.AddView(_deviceEmpty, MarginTop(8));

        _deviceListHost = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        deviceCard.AddView(_deviceListHost, MarginTop(6));

        _deviceErrorRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        _deviceErrorRow.SetGravity(GravityFlags.CenterVertical);
        _deviceErrorRow.Visibility = ViewStates.Gone;
        _deviceErrorText = WinUiControls.CreateRowDesc(activity, theme, "暂时读取不到设备信息");
        _deviceErrorText.SetTextColor(theme.Critical);
        var retryBtn = WinUiControls.CreateStandardButton(activity, theme, "重试", small: true);
        retryBtn.Click += async (_, _) => await RefreshDevicesAsync();
        _deviceErrorRow.AddView(_deviceErrorText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = theme.Dp(8)
        });
        _deviceErrorRow.AddView(retryBtn);
        deviceCard.AddView(_deviceErrorRow, MarginTop(8));

        col.AddView(deviceCard);

        // ── 快捷设置分组 ──
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "快捷设置"));

        var accCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4, horizontal: true);
        accCard.SetGravity(GravityFlags.CenterVertical);
        var accCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        accCol.AddView(WinUiControls.CreateRowTitle(activity, theme, "账号"));
        _quickAccountText = WinUiControls.CreateRowDesc(activity, theme, "还没填学号");
        accCol.AddView(_quickAccountText, MarginTop(2));
        accCard.AddView(accCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var editAccBtn = WinUiControls.CreateStandardButton(activity, theme, "修改", small: true);
        editAccBtn.Click += (_, _) => _navigateToSettings();
        accCard.AddView(editAccBtn);
        col.AddView(accCard);

        var opCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4, horizontal: true);
        opCard.SetGravity(GravityFlags.CenterVertical);
        var opTitle = WinUiControls.CreateRowTitle(activity, theme, "出口运营商");
        opCard.AddView(opTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var (qOpBox, qOpSpinner) = WinUiControls.CreateComboBox(activity, theme, OperatorLabels);
        _quickOperatorSpinner = qOpSpinner;
        _quickOperatorSpinner.ItemSelected += (_, e) => OnQuickOperatorSelected(e.Position);
        opCard.AddView(qOpBox, new LinearLayout.LayoutParams(theme.Dp(156), ViewGroup.LayoutParams.WrapContent));
        col.AddView(opCard);

        var (autoStartCard, autoStartSwitch, _) = WinUiControls.CreateToggleCard(
            activity, theme, "开机自动启动", "系统重启后自动后台重连");
        _quickAutoStart = autoStartSwitch;
        _quickAutoStart.CheckedChanged += v =>
        {
            if (_syncingUi) return;
            var s = _rt.Store.Settings;
            s.AutoStart = v;
            _rt.ApplySettings(s);
        };
        col.AddView(autoStartCard);

        var (reconnectCard, reconnectSwitch, _) = WinUiControls.CreateToggleCard(
            activity, theme, "掉线自动重连", "巡检或换网检测到掉线时自动登录");
        _quickReconnect = reconnectSwitch;
        _quickReconnect.CheckedChanged += v =>
        {
            if (_syncingUi) return;
            var s = _rt.Store.Settings;
            s.AutoReconnect = v;
            _rt.ApplySettings(s);
        };
        col.AddView(reconnectCard);

        // ── 最近事件卡（LogCard） ──
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "最近事件"));

        var logCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 8);
        var logHeader = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        logHeader.SetGravity(GravityFlags.CenterVertical);
        var logTitle = WinUiControls.CreateRowTitle(activity, theme, "事件记录");
        logTitle.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        _logBadge = WinUiControls.CreateBadge(activity, theme, "0 条");
        var copyLogsBtn = WinUiControls.CreateStandardButton(activity, theme, "复制", small: true);
        copyLogsBtn.Click += (_, _) => CopyRecentLogs();
        var clearLogsBtn = WinUiControls.CreateStandardButton(activity, theme, "清空", small: true);
        clearLogsBtn.Click += (_, _) => _rt.ClearLogs();

        logHeader.AddView(logTitle);
        logHeader.AddView(_logBadge, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = theme.Dp(8)
        });
        logHeader.AddView(new View(activity), new LinearLayout.LayoutParams(0, 1, 1f));
        logHeader.AddView(copyLogsBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = theme.Dp(6)
        });
        logHeader.AddView(clearLogsBtn);
        logCard.AddView(logHeader);

        _logEmpty = WinUiControls.CreateRowDesc(activity, theme, "掉线、重连、失败会记录在这里");
        logCard.AddView(_logEmpty, MarginTop(8));

        _logListHost = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        logCard.AddView(_logListHost, MarginTop(6));
        col.AddView(logCard);

        RefreshAll();
    }

    public void RefreshAll()
    {
        RefreshGuideAndQuickSettings();
        RefreshStatus();
        RefreshDevices();
        RefreshLogs();
        RefreshUpdateBanner();
    }

    public void TickClock()
    {
        if (_rt.State != ConnState.Online) return;
        string duration = FormatDuration(_rt.LastResult?.LoginTime);
        bool hasDuration = duration.Length > 0 && duration != "—";
        _durationCell.Visibility = hasDuration ? ViewStates.Visible : ViewStates.Gone;
        if (hasDuration) _durationValue.Text = duration;

        _countdownCell.Visibility = ViewStates.Visible;
        _countdownValue.Text = _rt.ChecksPaused
            ? "已暂停"
            : $"{Math.Max(1, _rt.SecondsUntilNextCheck)} 秒后";
    }

    public void RefreshGuideAndQuickSettings()
    {
        _syncingUi = true;
        try
        {
            var s = _rt.Store.Settings;
            bool needGuide = !_rt.Store.HasPassword || string.IsNullOrWhiteSpace(s.Account);
            _guideCard.Visibility = needGuide ? ViewStates.Visible : ViewStates.Gone;

            _quickAccountText.Text = string.IsNullOrWhiteSpace(s.Account) ? "还没填学号" : s.Account;
            int opIdx = Math.Clamp((int)s.Operator, 0, OperatorLabels.Length - 1);
            if (_quickOperatorSpinner.SelectedItemPosition != opIdx)
                _quickOperatorSpinner.SetSelection(opIdx);

            _quickAutoStart.SetChecked(s.AutoStart, notify: false);
            _quickReconnect.SetChecked(s.AutoReconnect, notify: false);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    public void RefreshStatus()
    {
        var state = _rt.State;
        var result = _rt.LastResult;
        var profile = _rt.ActiveProfile;

        bool busy = state is ConnState.Checking or ConnState.Connecting;
        Color haloBg;
        Color iconColor;
        FluentIconKind icon;

        switch (state)
        {
            case ConnState.Online:
                haloBg = _t.SuccessSoftFill;
                iconColor = _t.Success;
                icon = FluentIconKind.Check;
                _stateTitle.Text = "校园网已连接";
                _stateSubtitle.Text = string.IsNullOrWhiteSpace(result?.Ip)
                    ? "认证在线"
                    : $"当前出口 IP {result!.Ip}";
                break;
            case ConnState.CaptchaRequired:
                haloBg = _t.CautionSoftFill;
                iconColor = _t.Caution;
                icon = FluentIconKind.Warning;
                _stateTitle.Text = "需要输入验证码";
                _stateSubtitle.Text = result?.Message ?? "请按下方图片输入验证码";
                break;
            case ConnState.Connecting:
                haloBg = _t.AccentSoftFill;
                iconColor = _t.Accent;
                icon = FluentIconKind.Wifi;
                _stateTitle.Text = "正在登录…";
                _stateSubtitle.Text = "正在向校园网门户提交认证";
                break;
            case ConnState.Checking:
                haloBg = _t.AccentSoftFill;
                iconColor = _t.Accent;
                icon = FluentIconKind.Refresh;
                _stateTitle.Text = "正在检测状态…";
                _stateSubtitle.Text = "正在询问校园网门户当前在线状态";
                break;
            case ConnState.Failed:
                haloBg = _t.CriticalSoftFill;
                iconColor = _t.Critical;
                icon = FluentIconKind.Error;
                _stateTitle.Text = _rt.PortalDown ? "未接入校园网" : "登录失败";
                _stateSubtitle.Text = result?.Message ?? "请检查学号、密码或 Wi-Fi 连接";
                break;
            case ConnState.Offline:
                haloBg = _t.BadgeFill;
                iconColor = _t.Neutral;
                icon = FluentIconKind.Wifi;
                _stateTitle.Text = _rt.PortalDown ? "不在校园网环境" : "尚未认证";
                _stateSubtitle.Text = _rt.PortalDown
                    ? "无法连接门户（202.117.144.205）"
                    : "点击下方「立即连接」完成登录";
                break;
            default:
                haloBg = _t.BadgeFill;
                iconColor = _t.Neutral;
                icon = FluentIconKind.Wifi;
                _stateTitle.Text = "待机中";
                _stateSubtitle.Text = "等待首次检测或手动连接";
                break;
        }

        _halo.SetState(haloBg, iconColor, icon, busy);

        string displayAcc = !string.IsNullOrWhiteSpace(result?.Account)
            ? ShortAccount(result!.Account!)
            : (!string.IsNullOrWhiteSpace(profile.Account) ? ShortAccount(profile.Account) : "—");
        _accountValue.Text = displayAcc;
        _operatorValue.Text = AndroidAppRuntime.OperatorName(ResolveDisplayedOperator(state, result));
        _ipValue.Text = !string.IsNullOrWhiteSpace(result?.Ip) ? result!.Ip! : "—";

        bool online = state == ConnState.Online;
        string duration = online ? FormatDuration(result?.LoginTime) : "";
        bool hasDuration = duration.Length > 0 && duration != "—";
        _durationCell.Visibility = hasDuration ? ViewStates.Visible : ViewStates.Gone;
        if (hasDuration) _durationValue.Text = duration;

        _countdownCell.Visibility = online ? ViewStates.Visible : ViewStates.Gone;
        if (online)
        {
            _countdownValue.Text = _rt.ChecksPaused
                ? "已暂停"
                : $"{Math.Max(1, _rt.SecondsUntilNextCheck)} 秒后";
        }

        _connectBtn.Enabled = !_busyAction && !busy;
        _connectBtn.Text = busy ? "检测中…" : (online ? "重新连接" : "立即连接");

        RefreshCaptcha();
    }

    private Bitmap? _captchaBitmap;

    private void ClearCaptchaBitmap()
    {
        _captchaImage.SetImageDrawable(null);
        if (_captchaBitmap is not null)
        {
            try { _captchaBitmap.Recycle(); } catch { }
            _captchaBitmap.Dispose();
            _captchaBitmap = null;
        }
    }

    public void Dispose()
    {
        if (_hideNoticeRunnable is not null)
        {
            _noticeCard.RemoveCallbacks(_hideNoticeRunnable);
            _hideNoticeRunnable.Dispose();
            _hideNoticeRunnable = null;
        }
        ClearCaptchaBitmap();
    }

    public void RefreshCaptcha()
    {
        bool show = _rt.State == ConnState.CaptchaRequired && _rt.Coordinator.HasPendingCaptcha;
        _captchaPanel.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        if (!show)
        {
            _renderedCaptcha = null;
            ClearCaptchaBitmap();
            _captchaInput.Text = "";
            return;
        }

        var cap = _rt.Coordinator.PendingCaptcha;
        if (cap is not null && !ReferenceEquals(cap, _renderedCaptcha))
        {
            _renderedCaptcha = cap;
            ClearCaptchaBitmap();
            _captchaBitmap = BitmapFactory.DecodeByteArray(cap.Bytes, 0, cap.Bytes.Length);
            _captchaImage.SetImageBitmap(_captchaBitmap);
            _captchaHint.Text = string.IsNullOrWhiteSpace(cap.Hint) ? "按图输入后提交" : cap.Hint;
            _captchaInput.Text = "";
        }
    }

    public void RefreshDevices()
    {
        var dm = _rt.Devices;
        _deviceListHost.RemoveAllViews();
        _deviceErrorRow.Visibility = ViewStates.Gone;

        switch (dm.State)
        {
            case DeviceListState.Loading:
                _deviceSummary.Text = "在线设备：正在读取…";
                _deviceEmpty.Text = "正在从门户获取当前账号下的在线设备…";
                _deviceEmpty.Visibility = ViewStates.Visible;
                _deviceRefreshBtn.Enabled = false;
                break;
            case DeviceListState.Failed:
                _deviceSummary.Text = "在线设备：读取失败";
                _deviceEmpty.Visibility = ViewStates.Gone;
                _deviceErrorText.Text = string.IsNullOrWhiteSpace(dm.Error) ? "暂时读取不到设备信息" : dm.Error;
                _deviceErrorRow.Visibility = ViewStates.Visible;
                _deviceRefreshBtn.Enabled = true;
                break;
            case DeviceListState.Ready:
                _deviceRefreshBtn.Enabled = true;
                int count = dm.Devices.Count;
                _deviceSummary.Text = $"在线设备：共 {count} 台";
                if (count == 0)
                {
                    _deviceEmpty.Text = "当前没有在线设备记录。";
                    _deviceEmpty.Visibility = ViewStates.Visible;
                }
                else
                {
                    _deviceEmpty.Visibility = ViewStates.Gone;
                    foreach (var dev in dm.Devices)
                        _deviceListHost.AddView(BuildDeviceRow(dev));
                }
                break;
            default:
                _deviceRefreshBtn.Enabled = true;
                _deviceSummary.Text = "在线设备：尚未读取";
                _deviceEmpty.Text = "尚未读取，点击刷新查看在线设备。";
                _deviceEmpty.Visibility = ViewStates.Visible;
                break;
        }
    }

    private View BuildDeviceRow(OnlineDevice dev)
    {
        var wrap = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        wrap.AddView(WinUiControls.CreateDivider(_activity, _t, 0, 4));

        var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, _t.Dp(6), 0, _t.Dp(6));

        var left = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        var topLine = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        topLine.SetGravity(GravityFlags.CenterVertical);
        var nameTv = WinUiControls.CreateRowTitle(_activity, _t, dev.DisplayName);
        nameTv.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        topLine.AddView(nameTv);
        if (!string.IsNullOrWhiteSpace(dev.Ip))
        {
            var ipTv = WinUiControls.CreateRowDesc(_activity, _t, $" · {dev.Ip}");
            topLine.AddView(ipTv);
        }
        left.AddView(topLine);

        if (!string.IsNullOrWhiteSpace(dev.Detail))
        {
            var detailTv = WinUiControls.CreateRowDesc(_activity, _t, dev.Detail);
            left.AddView(detailTv, MarginTop(2));
        }

        row.AddView(left, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = _t.Dp(8)
        });

        if (dev.IsCurrent)
        {
            row.AddView(WinUiControls.CreateBadge(_activity, _t, "本机", _t.AccentSoftFill, _t.Accent));
        }
        else if (dev.CanForceOffline)
        {
            var kickBtn = WinUiControls.CreateStandardButton(_activity, _t, "下线", small: true);
            kickBtn.Click += async (_, _) =>
            {
                kickBtn.Enabled = false;
                kickBtn.Text = "下线中";
                try
                {
                    bool ok = await _rt.Devices.TakeOfflineAsync(dev);
                    if (_activity.IsFinishing || _activity.IsDestroyed) return;
                    ShowNotice(ok ? $"已下线 {dev.DisplayName}" : "强制下线失败，请稍后重试");
                    if (ok) await _rt.Devices.RefreshAsync(_rt.ActiveProfile.Port);
                }
                catch
                {
                    if (!_activity.IsFinishing && !_activity.IsDestroyed)
                        ShowNotice("强制下线失败，请稍后重试");
                }
                finally
                {
                    if (!_activity.IsFinishing && !_activity.IsDestroyed)
                    {
                        kickBtn.Enabled = true;
                        kickBtn.Text = "下线";
                    }
                }
            };
            row.AddView(kickBtn);
        }
        else
        {
            row.AddView(WinUiControls.CreateBadge(_activity, _t, dev.Status));
        }

        wrap.AddView(row);
        return wrap;
    }

    public void RefreshLogs()
    {
        var logs = _rt.LogSnapshot;
        _logBadge.Text = $"{logs.Count} 条";
        _logListHost.RemoveAllViews();

        if (logs.Count == 0)
        {
            _logEmpty.Visibility = ViewStates.Visible;
            return;
        }
        _logEmpty.Visibility = ViewStates.Gone;

        for (int i = logs.Count - 1; i >= 0; i--)
        {
            var entry = logs[i];
            var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
            row.SetPadding(0, _t.Dp(3), 0, _t.Dp(3));

            var timeTv = WinUiControls.CreateMetaLabel(_activity, _t, entry.Time);
            timeTv.Typeface = Typeface.Monospace;
            row.AddView(timeTv, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = _t.Dp(8)
            });

            var textTv = WinUiControls.CreateRowDesc(_activity, _t, entry.Text);
            textTv.SetTextColor(_t.TextPrimary);
            row.AddView(textTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            if (entry.Count > 1)
            {
                var badge = WinUiControls.CreateBadge(_activity, _t, entry.CountText);
                row.AddView(badge, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = _t.Dp(6)
                });
            }

            _logListHost.AddView(row);
        }
    }

    public void RefreshUpdateBanner()
    {
        string? tag = _rt.NewReleaseTag;
        if (string.IsNullOrWhiteSpace(tag))
        {
            _updateLink.Visibility = ViewStates.Gone;
            return;
        }
        _updateLink.Text = $"发现新版本 {tag}，点此查看发布页";
        _updateLink.Visibility = ViewStates.Visible;
    }

    private Java.Lang.Runnable? _hideNoticeRunnable;

    public void ShowNotice(string text)
    {
        if (_activity.IsFinishing || _activity.IsDestroyed) return;
        _noticeText.Text = text;
        _noticeCard.Visibility = ViewStates.Visible;
        if (_hideNoticeRunnable is not null)
        {
            _noticeCard.RemoveCallbacks(_hideNoticeRunnable);
            _hideNoticeRunnable.Dispose();
        }
        _hideNoticeRunnable = new Java.Lang.Runnable(() =>
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _noticeCard.Visibility = ViewStates.Gone;
        });
        _noticeCard.PostDelayed(_hideNoticeRunnable, 4000);
    }

    private async System.Threading.Tasks.Task SaveGuideAndConnectAsync()
    {
        string account = _guideAccount.Text?.Trim() ?? "";
        string pwd = _guidePassword.Text ?? "";
        if (account.Length == 0 || pwd.Length == 0)
        {
            _guideError.Text = "请填写学号和密码。";
            _guideError.Visibility = ViewStates.Visible;
            return;
        }
        _guideError.Visibility = ViewStates.Gone;

        var op = (Operator)Math.Clamp(_guideOperator.SelectedItemPosition, 0, OperatorLabels.Length - 1);
        if (!_rt.Store.SavePassword(pwd))
        {
            _guideError.Text = _rt.Store.LastNotice.Length > 0 ? _rt.Store.LastNotice : "密码保存失败，请重试。";
            _guideError.Visibility = ViewStates.Visible;
            return;
        }
        var s = _rt.Store.Settings;
        s.Account = account;
        s.Operator = op;
        _rt.ApplySettings(s);
        _guidePassword.Text = "";

        await ConnectWithOperatorAsync(op, reconnect: false);
    }

    private async System.Threading.Tasks.Task ConnectNowAsync()
    {
        bool reconnect = _rt.State == ConnState.Online;
        await ConnectWithOperatorAsync(null, reconnect);
    }

    private async System.Threading.Tasks.Task ConnectWithOperatorAsync(Operator? outlet, bool reconnect)
    {
        _busyAction = true;
        _connectBtn.Enabled = false;
        try
        {
            await _rt.Coordinator.ManualConnectAsync(switchOutlet: outlet, reconnect: reconnect);
            if (_rt.State == ConnState.Online)
                await _rt.Devices.RefreshAsync(_rt.ActiveProfile.Port);
        }
        catch (Exception ex)
        {
            _rt.AddLog("登录操作失败：" + ex.Message);
        }
        finally
        {
            _busyAction = false;
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                RefreshStatus();
        }
    }

    private async System.Threading.Tasks.Task RefreshCaptchaAsync()
    {
        _captchaRefreshBtn.Enabled = false;
        try
        {
            await _rt.Coordinator.RefreshCaptchaAsync();
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                RefreshCaptcha();
        }
        catch (Exception ex)
        {
            _rt.AddLog("刷新验证码失败：" + ex.Message);
        }
        finally
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _captchaRefreshBtn.Enabled = true;
        }
    }

    private async System.Threading.Tasks.Task SubmitCaptchaAsync()
    {
        string code = _captchaInput.Text?.Trim() ?? "";
        if (code.Length == 0)
        {
            ShowNotice("请输入图片中的验证码");
            return;
        }
        _captchaSubmitBtn.Enabled = false;
        try
        {
            await _rt.Coordinator.SubmitCaptchaAsync(code);
            if (_rt.State == ConnState.Online)
                await _rt.Devices.RefreshAsync(_rt.ActiveProfile.Port);
        }
        catch (Exception ex)
        {
            _rt.AddLog("提交验证码失败：" + ex.Message);
        }
        finally
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _captchaSubmitBtn.Enabled = true;
        }
    }

    private async System.Threading.Tasks.Task RefreshDevicesAsync()
    {
        try
        {
            await _rt.Devices.RefreshAsync(_rt.ActiveProfile.Port);
        }
        catch (Exception ex)
        {
            _rt.AddLog("刷新设备列表失败：" + ex.Message);
        }
    }

    private void OnQuickOperatorSelected(int index)
    {
        if (_syncingUi) return;
        var chosen = (Operator)Math.Clamp(index, 0, OperatorLabels.Length - 1);
        var s = _rt.Store.Settings;
        if (s.Operator == chosen) return;

        s.Operator = chosen;
        _rt.ApplySettings(s);
        if (_rt.State == ConnState.Online)
            _ = ConnectWithOperatorAsync(chosen, reconnect: false);
    }

    private void ShowMoreMenu()
    {
        var popup = new PopupMenu(_activity, _moreBtn);
        if (popup.Menu is { } menu)
        {
            menu.Add(0, 1, 0, "刷新状态");
            menu.Add(0, 2, 1, "切换出口运营商");
            menu.Add(0, 3, 2, "断开本机连接");
        }
        popup.MenuItemClick += async (_, e) =>
        {
            try
            {
                switch (e.Item?.ItemId)
                {
                    case 1:
                        await _rt.Coordinator.RefreshAsync();
                        break;
                    case 2:
                        ShowSwitchOperatorDialog();
                        break;
                    case 3:
                        bool ok = await _rt.DisconnectSelfAsync();
                        if (!_activity.IsFinishing && !_activity.IsDestroyed)
                            ShowNotice(ok ? "本机连接已断开" : "断开本机连接失败");
                        break;
                }
            }
            catch (Exception ex)
            {
                _rt.AddLog("菜单操作失败：" + ex.Message);
            }
        };
        popup.Show();
    }

    private void ShowSwitchOperatorDialog()
    {
        int current = Math.Clamp((int)ResolveDisplayedOperator(_rt.State, _rt.LastResult), 0, OperatorLabels.Length - 1);
        new AlertDialog.Builder(_activity)
            .SetTitle("切换出口运营商")!
            .SetSingleChoiceItems(OperatorLabels, current, async (dlg, args) =>
            {
                var chosen = (Operator)Math.Clamp(args.Which, 0, OperatorLabels.Length - 1);
                (dlg as AlertDialog)?.Dismiss();
                var s = _rt.Store.Settings;
                s.Operator = chosen;
                _rt.ApplySettings(s);
                await ConnectWithOperatorAsync(chosen, reconnect: false);
            })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private void CopyRecentLogs()
    {
        var logs = _rt.LogSnapshot;
        if (logs.Count == 0)
        {
            ShowNotice("当前没有可复制的日志");
            return;
        }
        var sb = new StringBuilder();
        foreach (var entry in logs)
            sb.Append('[').Append(entry.Time).Append("] ").Append(entry.Text)
              .Append(entry.Count > 1 ? $" {entry.CountText}" : "").AppendLine();

        CopyToClipboard("SNNU 最近事件", sb.ToString());
        ShowNotice($"已复制 {logs.Count} 条事件记录");
    }

    private void CopyToClipboard(string label, string text)
    {
        var cm = _activity.GetSystemService(Context.ClipboardService) as Android.Content.ClipboardManager;
        if (cm is not null)
            cm.PrimaryClip = ClipData.NewPlainText(label, text);
    }

    private void OpenLatestRelease()
    {
        string? tag = _rt.NewReleaseTag;
        if (string.IsNullOrWhiteSpace(tag)) return;
        OpenUrl(ReleaseUpdateCheck.ReleaseUrl(tag));
    }

    private void OpenUrl(string url)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            _activity.StartActivity(intent);
        }
        catch { }
    }

    private Operator ResolveDisplayedOperator(ConnState state, LoginResult? result)
    {
        if (state == ConnState.Online)
            return PortalClient.ResolveOperatorFromPortalAccount(result?.Account, _rt.Coordinator.ActiveOperator);
        return _rt.Coordinator.ActiveOperator;
    }

    private static string ShortAccount(string account)
    {
        int at = account.IndexOf('@');
        return at > 0 ? account[..at] : account;
    }

    private LinearLayout.LayoutParams MarginTop(int dp) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = _t.Dp(dp)
        };

    private static string FormatDuration(string? loginTime)
    {
        if (string.IsNullOrWhiteSpace(loginTime)) return "—";
        if (!DateTime.TryParse(loginTime, out var at)) return "—";

        var span = DateTime.Now - at;
        if (span < TimeSpan.Zero || span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        return $"{(int)span.TotalDays} 天 {span.Hours} 小时";
    }
}
