using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// 高级设置页（对应 Windows MainWindow AdvancedPage）：
/// 检查间隔、定时重新认证、同时在线设备监测与连通性探针、按网络选账号规则、最近 2000 条原始诊断日志。
/// </summary>
public sealed class AdvancedPageView
{
    private static readonly string[] OperatorLabels = { "校园网直连", "中国移动", "中国联通", "中国电信" };
    private static readonly string[] MatchTypeLabels = { "有线网络", "无线（任意 Wi-Fi）", "无线（指定 Wi-Fi 名称）" };
    private static readonly string[] ReauthUnits = { "小时", "天" };

    private readonly Activity _activity;
    private readonly WinUiTheme _t;
    private readonly AndroidAppRuntime _rt;
    private readonly Action _requestLocationPermission;
    private readonly Action<string> _showMessage;

    private readonly SeekBar _intervalSeek;
    private readonly TextView _intervalValueText;
    private readonly FluentSwitch _reauthSwitch;
    private readonly WinUiExpander _reauthExpander;
    private readonly EditText _reauthValueInput;
    private readonly Spinner _reauthUnitSpinner;

    private readonly FluentSwitch _guardSwitch;
    private readonly WinUiExpander _guardExpander;
    private readonly EditText _guardThresholdInput;
    private readonly TextView _guardStateText;
    private readonly TextView _guardLastText;
    private readonly Button _guardProbeBtn;
    private readonly EditText _probeInternalInput;
    private readonly EditText _probeExternalInput;
    private readonly EditText _probeTimeoutInput;
    private readonly TextView _probePortText;

    private readonly WinUiExpander _rulesExpander;
    private readonly TextView _rulesCurrentLinkText;
    private readonly Button _grantLocationBtn;
    private readonly TextView _rulesActiveText;
    private readonly TextView _rulesEmptyText;
    private readonly Button _copyRulesBtn;
    private readonly LinearLayout _rulesListHost;

    private readonly WinUiExpander _rawLogExpander;
    private readonly TextView _rawLogText;

    private bool _syncingUi;

    public View Root { get; }

    public AdvancedPageView(
        Activity activity,
        WinUiTheme theme,
        AndroidAppRuntime runtime,
        Action requestLocationPermission,
        Action<string> showMessage)
    {
        _activity = activity;
        _t = theme;
        _rt = runtime;
        _requestLocationPermission = requestLocationPermission;
        _showMessage = showMessage;

        var (scroll, col) = WinUiControls.CreateScrollPage(activity, theme);
        Root = scroll;

        col.AddView(WinUiControls.CreatePageTitle(activity, theme, "高级设置"));

        // ══════════ 连接 ══════════
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "连接", isFirst: true));

        var intervalCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4);
        var intervalTop = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        intervalTop.SetGravity(GravityFlags.CenterVertical);
        intervalTop.AddView(WinUiControls.CreateRowTitle(activity, theme, "在线检查间隔"),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _intervalValueText = WinUiControls.CreateMetaValue(activity, theme, "8 秒");
        intervalTop.AddView(_intervalValueText);
        intervalCard.AddView(intervalTop);

        _intervalSeek = new SeekBar(activity) { Max = 116 };
        WinUiControls.StyleSeekBar(_intervalSeek, theme);
        _intervalSeek.ProgressChanged += (_, e) =>
        {
            int sec = Math.Clamp(e.Progress + 4, 4, 120);
            _intervalValueText.Text = $"{sec} 秒";
        };
        _intervalSeek.StopTrackingTouch += (_, _) =>
        {
            if (_syncingUi) return;
            var s = _rt.Store.Settings;
            s.CheckIntervalSeconds = Math.Clamp(_intervalSeek.Progress + 4, 4, 120);
            _rt.ApplySettings(s);
        };
        intervalCard.AddView(_intervalSeek, MarginTop(8));
        col.AddView(intervalCard);

        _reauthSwitch = new FluentSwitch(activity, theme);
        _reauthExpander = WinUiControls.CreateExpander(
            activity, theme,
            "定时重新认证",
            "按固定间隔重新登录，期间可能短暂断网",
            trailingControl: _reauthSwitch,
            expandedByDefault: false);

        var reauthRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        reauthRow.SetGravity(GravityFlags.CenterVertical);
        reauthRow.AddView(WinUiControls.CreateRowTitle(activity, theme, "重新认证间隔"),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _reauthValueInput = WinUiControls.CreateTextInput(activity, theme, "24", InputTypes.ClassNumber);
        var (unitBox, unitSpinner) = WinUiControls.CreateComboBox(activity, theme, ReauthUnits);
        _reauthUnitSpinner = unitSpinner;
        reauthRow.AddView(_reauthValueInput, new LinearLayout.LayoutParams(theme.Dp(74), ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = theme.Dp(8)
        });
        reauthRow.AddView(unitBox, new LinearLayout.LayoutParams(theme.Dp(94), ViewGroup.LayoutParams.WrapContent));
        _reauthExpander.Body.AddView(reauthRow);

        var saveReauthBtn = WinUiControls.CreateStandardButton(activity, theme, "应用重认证间隔", small: true);
        saveReauthBtn.Click += (_, _) => SaveReauthSettings();
        _reauthExpander.Body.AddView(saveReauthBtn, MarginTop(10));

        _reauthSwitch.CheckedChanged += v =>
        {
            if (_syncingUi) return;
            _reauthExpander.IsExpanded = v;
            var s = _rt.Store.Settings;
            if (!v)
            {
                s.ReauthenticateIntervalHours = 0;
            }
            else
            {
                int val = ParsePositiveInt(_reauthValueInput.Text, 24);
                int mul = _reauthUnitSpinner.SelectedItemPosition == 1 ? 24 : 1;
                s.ReauthenticateIntervalHours = Math.Max(1, val * mul);
            }
            _rt.ApplySettings(s);
            RefreshSettingsUi();
        };
        col.AddView(_reauthExpander);

        // ══════════ 同时在线设备 ══════════
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "同时在线设备"));

        _guardSwitch = new FluentSwitch(activity, theme);
        _guardExpander = WinUiControls.CreateExpander(
            activity, theme,
            "同时在线设备监测",
            "设备超限且连续三轮网络不通时重新登录",
            FluentIconKind.Shield,
            _guardSwitch,
            expandedByDefault: false);

        var limitRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        limitRow.SetGravity(GravityFlags.CenterVertical);
        var limitCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        limitCol.AddView(WinUiControls.CreateRowTitle(activity, theme, "设备数上限"));
        limitCol.AddView(WinUiControls.CreateRowDesc(activity, theme, "包含本机（1 - 50）"));
        limitRow.AddView(limitCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _guardThresholdInput = WinUiControls.CreateTextInput(activity, theme, "2", InputTypes.ClassNumber);
        limitRow.AddView(_guardThresholdInput, new LinearLayout.LayoutParams(theme.Dp(74), ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = theme.Dp(8)
        });
        var saveLimitBtn = WinUiControls.CreateStandardButton(activity, theme, "保存", small: true);
        saveLimitBtn.Click += (_, _) => SaveGuardConfig();
        limitRow.AddView(saveLimitBtn);
        _guardExpander.Body.AddView(limitRow);

        _guardExpander.Body.AddView(WinUiControls.CreateDivider(activity, theme, 0, 10));

        var probeRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        probeRow.SetGravity(GravityFlags.CenterVertical);
        var probeCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _guardStateText = WinUiControls.CreateRowTitle(activity, theme, "尚未检测");
        _guardLastText = WinUiControls.CreateRowDesc(activity, theme, "");
        probeCol.AddView(_guardStateText);
        probeCol.AddView(_guardLastText, MarginTop(2));
        probeRow.AddView(probeCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = theme.Dp(8)
        });
        _guardProbeBtn = WinUiControls.CreateStandardButton(activity, theme, "立即检测", small: true);
        _guardProbeBtn.Click += async (_, _) => await RunGuardProbeNowAsync();
        probeRow.AddView(_guardProbeBtn);
        _guardExpander.Body.AddView(probeRow);

        var nestedProbe = WinUiControls.CreateExpander(
            activity, theme,
            "网络连通性检测",
            "用于判断当前网络是否可用",
            expandedByDefault: false);
        ((LinearLayout.LayoutParams)nestedProbe.LayoutParameters!).TopMargin = theme.Dp(10);

        nestedProbe.Body.AddView(WinUiControls.CreateMetaLabel(activity, theme, "校内网址（留空用默认地址）"));
        _probeInternalInput = WinUiControls.CreateTextInput(activity, theme, NetworkProbeService.DefaultTarget);
        nestedProbe.Body.AddView(_probeInternalInput, MarginTop(4));

        nestedProbe.Body.AddView(WinUiControls.CreateMetaLabel(activity, theme, "外网网址（判断是否真的断网）"), MarginTop(10));
        _probeExternalInput = WinUiControls.CreateTextInput(activity, theme, NetworkProbeService.DefaultExternalTarget);
        nestedProbe.Body.AddView(_probeExternalInput, MarginTop(4));

        var timeoutRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        timeoutRow.SetGravity(GravityFlags.CenterVertical);
        timeoutRow.AddView(WinUiControls.CreateRowTitle(activity, theme, "超时（1 - 30 秒）"),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _probeTimeoutInput = WinUiControls.CreateTextInput(activity, theme, "3", InputTypes.ClassNumber);
        timeoutRow.AddView(_probeTimeoutInput, new LinearLayout.LayoutParams(theme.Dp(74), ViewGroup.LayoutParams.WrapContent));
        nestedProbe.Body.AddView(timeoutRow, MarginTop(10));

        _probePortText = WinUiControls.CreateRowDesc(activity, theme, "当前连接入口 —");
        nestedProbe.Body.AddView(_probePortText, MarginTop(8));

        var saveProbeBtn = WinUiControls.CreateStandardButton(activity, theme, "保存检测配置", small: true);
        saveProbeBtn.Click += (_, _) => SaveGuardConfig();
        nestedProbe.Body.AddView(saveProbeBtn, MarginTop(10));

        _guardExpander.Body.AddView(nestedProbe);

        _guardSwitch.CheckedChanged += v =>
        {
            if (_syncingUi) return;
            _guardExpander.IsExpanded = v;
            var s = _rt.Store.Settings;
            s.DeviceGuardEnabled = v;
            _rt.ApplySettings(s);
            RefreshGuardStatus(_rt.Guard.Status);
        };
        col.AddView(_guardExpander);

        // ══════════ 连接规则 ══════════
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "连接规则"));

        var addRuleBtn = WinUiControls.CreateStandardButton(activity, theme, "添加规则", small: true);
        addRuleBtn.Click += (_, _) => ShowRuleEditorDialog(existing: null);

        _rulesExpander = WinUiControls.CreateExpander(
            activity, theme,
            "按网络选账号",
            "不同 Wi-Fi 或有线网络自动切换学号与出口",
            FluentIconKind.Wifi,
            addRuleBtn,
            expandedByDefault: true);

        var linkRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        linkRow.SetGravity(GravityFlags.CenterVertical);
        var linkCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        linkCol.AddView(WinUiControls.CreateMetaLabel(activity, theme, "当前接入"));
        _rulesCurrentLinkText = WinUiControls.CreateRowTitle(activity, theme, "读取中…");
        _rulesActiveText = WinUiControls.CreateRowDesc(activity, theme, "");
        linkCol.AddView(_rulesCurrentLinkText, MarginTop(2));
        linkCol.AddView(_rulesActiveText, MarginTop(2));
        linkRow.AddView(linkCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        _grantLocationBtn = WinUiControls.CreateStandardButton(activity, theme, "授权读取 Wi-Fi 名", small: true);
        _grantLocationBtn.Visibility = ViewStates.Gone;
        _grantLocationBtn.Click += (_, _) => _requestLocationPermission();
        linkRow.AddView(_grantLocationBtn);
        _rulesExpander.Body.AddView(linkRow);

        var syncBtnRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        syncBtnRow.SetGravity(GravityFlags.CenterVertical);
        _copyRulesBtn = WinUiControls.CreateStandardButton(activity, theme, "复制规则", small: true);
        _copyRulesBtn.Click += (_, _) => ShowCopyRulesDialog();
        var pasteRulesBtn = WinUiControls.CreateStandardButton(activity, theme, "粘贴同步", small: true);
        pasteRulesBtn.Click += (_, _) => ShowPasteRulesDialog();
        syncBtnRow.AddView(_copyRulesBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = theme.Dp(8)
        });
        syncBtnRow.AddView(pasteRulesBtn);
        _rulesExpander.Body.AddView(syncBtnRow, MarginTop(10));

        _rulesEmptyText = WinUiControls.CreateRowDesc(activity, theme, "比如宿舍和教学楼用不同账号。");
        _rulesExpander.Body.AddView(_rulesEmptyText, MarginTop(10));

        _rulesListHost = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _rulesExpander.Body.AddView(_rulesListHost, MarginTop(6));

        var fallbackHint = WinUiControls.CreateRowDesc(activity, theme, "按从上到下的优先顺序匹配；没命中任何规则时，使用上面的默认账号。");
        _rulesExpander.Body.AddView(fallbackHint, MarginTop(8));
        col.AddView(_rulesExpander);

        // ══════════ 调试 ══════════
        col.AddView(WinUiControls.CreateGroupHeader(activity, theme, "调试"));

        _rawLogExpander = WinUiControls.CreateExpander(
            activity, theme,
            "原始日志",
            "最近 2000 条逐条记录，含请求、响应、耗时和异常详情",
            FluentIconKind.Terminal,
            expandedByDefault: false);

        var logScroll = new ScrollView(activity);
        logScroll.Background = WinUiControls.CreateCardDrawable(theme, theme.Backdrop, theme.CardStroke, 6f);
        logScroll.SetPadding(theme.Dp(10), theme.Dp(8), theme.Dp(10), theme.Dp(8));
        _rawLogText = new TextView(activity) { Text = "暂无诊断记录" };
        _rawLogText.Typeface = Typeface.Monospace;
        _rawLogText.SetTextSize(ComplexUnitType.Sp, 11);
        _rawLogText.SetTextColor(theme.TextSecondary);
        _rawLogText.SetTextIsSelectable(true);
        logScroll.AddView(_rawLogText);
        _rawLogExpander.Body.AddView(logScroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, theme.Dp(220)));

        var rawBtnRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        rawBtnRow.SetGravity(GravityFlags.CenterVertical);
        var copyAllBtn = WinUiControls.CreateStandardButton(activity, theme, "复制全部", small: true);
        copyAllBtn.Click += (_, _) => CopyAllRawLogs();
        var exportBtn = WinUiControls.CreateLinkButton(activity, theme, "分享 / 导出完整日志文件", ShareTraceFile);
        rawBtnRow.AddView(copyAllBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = theme.Dp(12)
        });
        rawBtnRow.AddView(exportBtn);
        _rawLogExpander.Body.AddView(rawBtnRow, MarginTop(10));
        col.AddView(_rawLogExpander);

        RefreshAll();
    }

    public void RefreshAll()
    {
        RefreshSettingsUi();
        RefreshGuardStatus(_rt.Guard.Status);
        RefreshRulesAndNetwork();
        RefreshRawLogs();
    }

    public void RefreshSettingsUi()
    {
        _syncingUi = true;
        try
        {
            var s = _rt.Store.Settings;
            _intervalSeek.Progress = Math.Clamp(s.CheckIntervalSeconds - 4, 0, 116);
            _intervalValueText.Text = $"{s.CheckIntervalSeconds} 秒";

            bool reauthOn = s.ReauthenticateIntervalHours > 0;
            _reauthSwitch.SetChecked(reauthOn, notify: false);
            if (reauthOn && s.ReauthenticateIntervalHours % 24 == 0)
            {
                _reauthValueInput.Text = (s.ReauthenticateIntervalHours / 24).ToString();
                _reauthUnitSpinner.SetSelection(1);
            }
            else
            {
                _reauthValueInput.Text = (reauthOn ? s.ReauthenticateIntervalHours : 24).ToString();
                _reauthUnitSpinner.SetSelection(0);
            }

            _guardSwitch.SetChecked(s.DeviceGuardEnabled, notify: false);
            _guardThresholdInput.Text = s.DeviceGuardThreshold.ToString();
            _probeInternalInput.Text = s.DeviceGuardProbeTarget;
            _probeExternalInput.Text = s.DeviceGuardExternalProbeTarget;
            _probeTimeoutInput.Text = s.DeviceGuardProbeTimeoutSeconds.ToString();
            _probePortText.Text = $"当前连接入口 端口 {_rt.ActiveProfile.Port}";
        }
        finally
        {
            _syncingUi = false;
        }
    }

    public void RefreshGuardStatus(DeviceGuardStatus status)
    {
        _guardStateText.Text = status.State switch
        {
            DeviceGuardState.Disabled => "守卫已关闭",
            DeviceGuardState.Probing => "正在探测连通性…",
            DeviceGuardState.Disposing => "正在断开本机连接…",
            DeviceGuardState.Reauthenticating => "正在触发重新认证…",
            DeviceGuardState.Cooldown => "冷却中（等待下次评估）",
            DeviceGuardState.Stopped => "连续处置失败达上限，已停止",
            _ => "等待下一轮评估"
        };

        var parts = new List<string>();
        if (status.LastProbeAt is { } at)
            parts.Add($"上次 {at:HH:mm:ss}");
        if (status.DeviceCount > 0)
            parts.Add($"设备 {status.DeviceCount}/{status.Threshold}");
        if (!string.IsNullOrWhiteSpace(status.LastMessage))
            parts.Add(status.LastMessage);
        _guardLastText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "暂无探测记录";
        _probePortText.Text = $"当前连接入口 端口 {_rt.ActiveProfile.Port}";
    }

    public void RefreshRulesAndNetwork()
    {
        var profile = _rt.Profiles.Resolve(out var access);
        _rulesCurrentLinkText.Text = access.Kind switch
        {
            NetworkAccessKind.Wired => "有线网络",
            NetworkAccessKind.Wireless when access.SsidReliable => $"无线 Wi-Fi · {access.Ssid}",
            NetworkAccessKind.Wireless when access.SsidAccessDenied => "无线 Wi-Fi（未授位置权限，无法读取 SSID）",
            NetworkAccessKind.Wireless => "无线 Wi-Fi（未能读取 SSID）",
            _ => string.IsNullOrWhiteSpace(access.InterfaceDescription) ? "未检测到校园网络" : access.InterfaceDescription
        };

        _grantLocationBtn.Visibility = access.Kind == NetworkAccessKind.Wireless && access.SsidAccessDenied
            ? ViewStates.Visible
            : ViewStates.Gone;

        _rulesActiveText.Text = profile.Rule is { } matched
            ? $"当前生效：规则「{DescribeRuleMatch(matched)}」({matched.Account})"
            : $"当前生效：默认账号（{(string.IsNullOrWhiteSpace(profile.Account) ? "未设置" : profile.Account)}）";

        _rulesListHost.RemoveAllViews();
        var ordered = _rt.Store.Settings.ConnectionRules.Where(r => r is not null).ToList();
        _rulesEmptyText.Visibility = ordered.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        _copyRulesBtn.Enabled = ordered.Count > 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            var rule = ordered[i];
            bool active = profile.Rule is not null && string.Equals(profile.Rule.Id, rule.Id, StringComparison.Ordinal);
            _rulesListHost.AddView(BuildRuleRow(rule, active, canMoveUp: i > 0, canMoveDown: i < ordered.Count - 1));
        }
    }

    private View BuildRuleRow(ConnectionRule rule, bool active, bool canMoveUp, bool canMoveDown)
    {
        var wrap = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        wrap.AddView(WinUiControls.CreateDivider(_activity, _t, 0, 4));

        var row = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        row.SetPadding(0, _t.Dp(6), 0, _t.Dp(6));

        var titleLine = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        titleLine.SetGravity(GravityFlags.CenterVertical);
        var matchTv = WinUiControls.CreateRowTitle(_activity, _t, DescribeRuleMatch(rule));
        matchTv.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        titleLine.AddView(matchTv);

        if (active)
        {
            var badge = WinUiControls.CreateBadge(_activity, _t, "使用中", _t.SuccessSoftFill, _t.Success);
            titleLine.AddView(badge, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = _t.Dp(6)
            });
        }
        else if (!rule.Enabled)
        {
            var badge = WinUiControls.CreateBadge(_activity, _t, "已停用");
            titleLine.AddView(badge, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = _t.Dp(6)
            });
        }
        row.AddView(titleLine);

        string pwdHint = _rt.Store.HasRulePassword(rule.CredentialKey) ? " · 独立密码" : "";
        string detail = $"{rule.Account} · {AndroidAppRuntime.OperatorName(rule.Operator)}{pwdHint}";
        row.AddView(WinUiControls.CreateRowDesc(_activity, _t, detail), MarginTop(2));

        var btnRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        btnRow.SetGravity(GravityFlags.CenterVertical);

        var upBtn = WinUiControls.CreateStandardButton(_activity, _t, "上移", small: true);
        upBtn.Enabled = canMoveUp;
        upBtn.Click += (_, _) => MoveRule(rule, -1);

        var downBtn = WinUiControls.CreateStandardButton(_activity, _t, "下移", small: true);
        downBtn.Enabled = canMoveDown;
        downBtn.Click += (_, _) => MoveRule(rule, +1);

        var editBtn = WinUiControls.CreateStandardButton(_activity, _t, "编辑", small: true);
        editBtn.Click += (_, _) => ShowRuleEditorDialog(rule);

        var delBtn = WinUiControls.CreateStandardButton(_activity, _t, "删除", small: true);
        delBtn.Click += (_, _) => DeleteRule(rule);

        var btnGap = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = _t.Dp(6)
        };
        btnRow.AddView(upBtn, btnGap);
        btnRow.AddView(downBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = _t.Dp(6)
        });
        btnRow.AddView(editBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = _t.Dp(6)
        });
        btnRow.AddView(delBtn);

        row.AddView(btnRow, MarginTop(6));
        wrap.AddView(row);
        return wrap;
    }

    public void RefreshRawLogs()
    {
        var raw = _rt.RawLogSnapshot;
        if (raw.Count == 0)
        {
            _rawLogText.Text = "暂无诊断记录";
            return;
        }
        int start = Math.Max(0, raw.Count - 200);
        var sb = new StringBuilder();
        for (int i = start; i < raw.Count; i++)
            sb.Append('[').Append(raw[i].Time).Append("] ").AppendLine(raw[i].Text);
        _rawLogText.Text = sb.ToString().TrimEnd();
    }

    private void SaveReauthSettings()
    {
        var s = _rt.Store.Settings;
        if (!_reauthSwitch.IsChecked)
        {
            s.ReauthenticateIntervalHours = 0;
        }
        else
        {
            int val = ParsePositiveInt(_reauthValueInput.Text, 24);
            int mul = _reauthUnitSpinner.SelectedItemPosition == 1 ? 24 : 1;
            s.ReauthenticateIntervalHours = Math.Max(1, val * mul);
        }
        _rt.ApplySettings(s);
        _showMessage("定时重新认证设置已保存");
    }

    private void SaveGuardConfig()
    {
        var s = _rt.Store.Settings;
        s.DeviceGuardThreshold = Math.Clamp(ParsePositiveInt(_guardThresholdInput.Text, 2), 1, 50);

        string internalTarget = _probeInternalInput.Text?.Trim() ?? "";
        if (internalTarget.Length > 0 && !NetworkProbeService.IsValidTarget(internalTarget))
        {
            _showMessage("校内网址格式无效");
            return;
        }
        s.DeviceGuardProbeTarget = NetworkProbeService.NormalizeTarget(internalTarget);

        string externalTarget = _probeExternalInput.Text?.Trim() ?? "";
        if (externalTarget.Length > 0 && !NetworkProbeService.IsValidTarget(externalTarget))
        {
            _showMessage("外网网址格式无效");
            return;
        }
        s.DeviceGuardExternalProbeTarget = string.IsNullOrWhiteSpace(externalTarget)
            ? NetworkProbeService.DefaultExternalTarget
            : externalTarget;

        s.DeviceGuardProbeTimeoutSeconds = NetworkProbeService.NormalizeTimeoutSeconds(
            ParsePositiveInt(_probeTimeoutInput.Text, NetworkProbeService.DefaultTimeoutSeconds));

        _rt.ApplySettings(s);
        RefreshSettingsUi();
        _showMessage("同时在线设备监测与探测配置已保存");
    }

    private async System.Threading.Tasks.Task RunGuardProbeNowAsync()
    {
        _guardProbeBtn.Enabled = false;
        _guardProbeBtn.Text = "检测中";
        try
        {
            var probe = await _rt.Guard.ProbeNowAsync();
            await _rt.Guard.EvaluateAsync();
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
            {
                _showMessage(probe.Success
                    ? $"外网探测成功（{probe.LatencyMs} ms）"
                    : $"外网探测异常：{probe.Detail}");
            }
        }
        catch (Exception ex)
        {
            _rt.AddLog("外网探测失败：" + ex.Message);
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _showMessage("外网探测失败，请稍后重试");
        }
        finally
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
            {
                _guardProbeBtn.Enabled = true;
                _guardProbeBtn.Text = "立即检测";
                RefreshGuardStatus(_rt.Guard.Status);
            }
        }
    }

    private void ShowRuleEditorDialog(ConnectionRule? existing)
    {
        var currentAccess = _rt.Access.GetCurrentWithSsid();
        var body = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        body.SetPadding(_t.Dp(18), _t.Dp(12), _t.Dp(18), _t.Dp(8));
        body.SetBackgroundColor(_t.Card);

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "匹配网络类型"));
        var (mtBox, mtSpinner) = WinUiControls.CreateComboBox(_activity, _t, MatchTypeLabels);
        int initialType = existing is not null ? (int)existing.MatchType : (int)ConnectionMatchType.WirelessSsid;
        mtSpinner.SetSelection(Math.Clamp(initialType, 0, MatchTypeLabels.Length - 1));
        body.AddView(mtBox, MarginTop(4));

        var ssidLabel = WinUiControls.CreateMetaLabel(_activity, _t, "Wi-Fi 名称（SSID）");
        var ssidInput = WinUiControls.CreateTextInput(_activity, _t, "例如 SNNU-WiFi");
        if (existing is not null)
            ssidInput.Text = existing.Ssid;
        else if (currentAccess.Kind == NetworkAccessKind.Wireless && currentAccess.SsidReliable)
            ssidInput.Text = currentAccess.Ssid;

        body.AddView(ssidLabel, MarginTop(10));
        body.AddView(ssidInput, MarginTop(4));

        void SyncSsidVisibility(int pos)
        {
            var vis = pos == (int)ConnectionMatchType.WirelessSsid ? ViewStates.Visible : ViewStates.Gone;
            ssidLabel.Visibility = vis;
            ssidInput.Visibility = vis;
        }
        SyncSsidVisibility(mtSpinner.SelectedItemPosition);
        mtSpinner.ItemSelected += (_, e) =>
        {
            SyncSsidVisibility(e.Position);
            if (e.Position == (int)ConnectionMatchType.WirelessSsid && currentAccess.SsidAccessDenied)
                _requestLocationPermission();
        };

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "规则专用学号"), MarginTop(10));
        var accInput = WinUiControls.CreateTextInput(_activity, _t, "输入学号");
        if (existing is not null) accInput.Text = existing.Account;
        body.AddView(accInput, MarginTop(4));

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "规则密码（留空则使用默认密码或保留原密码）"), MarginTop(10));
        var (pwdHost, pwdInput) = WinUiControls.CreatePasswordInput(
            _activity, _t, existing is not null && _rt.Store.HasRulePassword(existing.CredentialKey)
                ? "已存规则密码（留空不改）"
                : "留空则回退全局默认密码");
        body.AddView(pwdHost, MarginTop(4));

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "出口运营商"), MarginTop(10));
        var (opBox, opSpinner) = WinUiControls.CreateComboBox(_activity, _t, OperatorLabels);
        opSpinner.SetSelection(existing is not null
            ? Math.Clamp((int)existing.Operator, 0, OperatorLabels.Length - 1)
            : Math.Clamp((int)_rt.Store.Settings.Operator, 0, OperatorLabels.Length - 1));
        body.AddView(opBox, MarginTop(4));

        var enabledRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        enabledRow.SetGravity(GravityFlags.CenterVertical);
        enabledRow.AddView(WinUiControls.CreateRowTitle(_activity, _t, "启用此规则"),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var enabledSw = new FluentSwitch(_activity, _t);
        enabledSw.SetChecked(existing?.Enabled ?? true, notify: false);
        enabledRow.AddView(enabledSw);
        body.AddView(enabledRow, MarginTop(12));

        var scroll = new ScrollView(_activity);
        scroll.AddView(body);

        var dlg = new AlertDialog.Builder(_activity)
            .SetTitle(existing is null ? "添加连接规则" : "编辑连接规则")!
            .SetView(scroll)!
            .SetPositiveButton("保存", (_, _) => { })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Create()!;

        dlg.Show();
        dlg.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            var matchType = (ConnectionMatchType)Math.Clamp(mtSpinner.SelectedItemPosition, 0, 2);
            string id = existing?.Id ?? Guid.NewGuid().ToString("N");
            var candidate = new ConnectionRule
            {
                Id = id,
                MatchType = matchType,
                Ssid = matchType == ConnectionMatchType.WirelessSsid ? (ssidInput.Text?.Trim() ?? "") : "",
                Account = accInput.Text?.Trim() ?? "",
                Operator = (Operator)Math.Clamp(opSpinner.SelectedItemPosition, 0, 3),
                Enabled = enabledSw.IsChecked,
                PasswordRef = existing?.PasswordRef ?? id
            };

            var currentRules = _rt.Store.Settings.ConnectionRules;
            string? err = ConnectionRuleSet.Validate(candidate, currentRules);
            if (err is not null)
            {
                _showMessage(err);
                return;
            }
            if (existing is null && currentRules.Count >= ConnectionRuleSet.MaxRules)
            {
                _showMessage($"最多支持 {ConnectionRuleSet.MaxRules} 条规则");
                return;
            }

            string pwd = pwdInput.Text ?? "";
            if (pwd.Length > 0 && !_rt.Store.SaveRulePassword(candidate.CredentialKey, pwd))
            {
                _showMessage(_rt.Store.LastNotice.Length > 0 ? _rt.Store.LastNotice : "规则密码保存失败");
                return;
            }

            var updatedRules = currentRules.Where(r => r is not null).ToList();
            if (existing is null)
            {
                updatedRules.Add(candidate);
            }
            else
            {
                int idx = updatedRules.FindIndex(r => r is not null && string.Equals(r.Id, existing.Id, StringComparison.Ordinal));
                if (idx >= 0) updatedRules[idx] = candidate;
                else updatedRules.Add(candidate);
            }

            _rt.Store.Settings.ConnectionRules = updatedRules;
            _rt.ApplySettings(_rt.Store.Settings, invalidateDevices: true);
            _rt.Access.Invalidate();
            _rt.Coordinator.InvalidateNetwork();
            RefreshRulesAndNetwork();
            _showMessage("连接规则已保存");
            dlg.Dismiss();
        };
    }

    private void MoveRule(ConnectionRule target, int delta)
    {
        var s = _rt.Store.Settings;
        s.ConnectionRules = ConnectionRuleSet.Move(s.ConnectionRules, target.Id, delta);
        _rt.ApplySettings(s, invalidateDevices: true);
        _rt.Access.Invalidate();
        _rt.Coordinator.InvalidateNetwork();
        RefreshRulesAndNetwork();
    }

    private void ShowCopyRulesDialog()
    {
        var rules = _rt.Store.Settings.ConnectionRules;
        if (rules.Count == 0)
        {
            _showMessage("还没有可复制的连接规则");
            return;
        }

        bool hasAnyPassword = rules.Any(r => r is not null && _rt.Store.HasRulePassword(r.CredentialKey));

        var body = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        body.SetPadding(_t.Dp(18), _t.Dp(12), _t.Dp(18), _t.Dp(8));
        body.SetBackgroundColor(_t.Card);

        body.AddView(WinUiControls.CreateRowDesc(
            _activity, _t,
            $"将导出当前 {rules.Count} 条连接规则，可在另一台设备「粘贴同步」。"));

        var includeRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        includeRow.SetGravity(GravityFlags.CenterVertical);
        includeRow.AddView(WinUiControls.CreateRowTitle(_activity, _t, "同时包含各规则的独立密码"),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var includeSw = new FluentSwitch(_activity, _t);
        includeSw.SetChecked(false, notify: false);
        includeSw.Enabled = hasAnyPassword;
        includeRow.AddView(includeSw);
        body.AddView(includeRow, MarginTop(12));

        body.AddView(WinUiControls.CreateRowDesc(
            _activity, _t,
            hasAnyPassword
                ? "默认不包含密码；开启后导出的文本将含明文独立密码，请勿发给他人。"
                : "当前规则均未设置独立密码，将仅导出账号与出口策略。"), MarginTop(6));

        new AlertDialog.Builder(_activity)
            .SetTitle("复制连接规则")!
            .SetView(body)!
            .SetPositiveButton("复制到剪贴板", (_, _) =>
            {
                bool includePwd = includeSw.IsChecked && hasAnyPassword;
                string token = ConnectionRuleSync.Export(rules, _rt.Store.LoadRulePassword, includePwd);
                var cm = _activity.GetSystemService(Context.ClipboardService) as Android.Content.ClipboardManager;
                if (cm is not null)
                {
                    var clip = ClipData.NewPlainText("SNNU 连接规则", token);
                    if (includePwd && clip is not null && OperatingSystem.IsAndroidVersionAtLeast(33))
                    {
                        var extras = new global::Android.OS.PersistableBundle();
                        extras.PutBoolean(ClipDescription.ExtraIsSensitive, true);
                        clip.Description!.Extras = extras;
                    }
                    cm.PrimaryClip = clip;
                }
                _showMessage($"已复制 {rules.Count} 条连接规则到剪贴板" + (includePwd ? "（含密码）" : "（不含密码）"));
            })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private void ShowPasteRulesDialog()
    {
        string initialText = "";
        try
        {
            var cm = _activity.GetSystemService(Context.ClipboardService) as Android.Content.ClipboardManager;
            var item = cm?.PrimaryClip?.ItemCount > 0 ? cm.PrimaryClip.GetItemAt(0) : null;
            string clip = item?.CoerceToText(_activity)?.Trim() ?? "";
            if (clip.StartsWith(ConnectionRuleSync.Prefix, StringComparison.OrdinalIgnoreCase)
                || clip.StartsWith('{'))
            {
                initialText = clip;
            }
        }
        catch { }

        var body = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        body.SetPadding(_t.Dp(18), _t.Dp(12), _t.Dp(18), _t.Dp(8));
        body.SetBackgroundColor(_t.Card);

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "规则文本"));
        var inputBox = WinUiControls.CreateTextInput(_activity, _t, $"粘贴 {ConnectionRuleSync.Prefix}... 规则文本");
        inputBox.SetSingleLine(false);
        inputBox.SetLines(4);
        inputBox.Gravity = GravityFlags.Top | GravityFlags.Start;
        inputBox.Text = initialText;
        body.AddView(inputBox, MarginTop(4));

        body.AddView(WinUiControls.CreateMetaLabel(_activity, _t, "同步方式"), MarginTop(10));
        var (modeBox, modeSpinner) = WinUiControls.CreateComboBox(_activity, _t, new[]
        {
            "合并更新（同网络覆盖，保留其余规则）",
            "覆盖替换（清空本机旧规则）"
        });
        modeSpinner.SetSelection(0);
        body.AddView(modeBox, MarginTop(4));

        var previewText = WinUiControls.CreateRowDesc(_activity, _t, "");
        body.AddView(previewText, MarginTop(10));

        void UpdatePreview()
        {
            if (string.IsNullOrWhiteSpace(inputBox.Text))
            {
                previewText.SetTextColor(_t.TextSecondary);
                previewText.Text = "请粘贴从另一台设备「复制规则」得到的文本。";
                return;
            }

            var p = ConnectionRuleSync.Parse(inputBox.Text);
            if (p.Success)
            {
                bool hasPwd = p.Entries.Any(e => e.Password is not null);
                previewText.SetTextColor(_t.TextSecondary);
                previewText.Text = $"识别到 {p.Entries.Count} 条规则"
                    + (hasPwd ? "（含独立密码）" : "（不含独立密码）")
                    + (p.Warnings.Count > 0 ? $"，已忽略 {p.Warnings.Count} 条无效项" : "");
            }
            else
            {
                previewText.SetTextColor(_t.Critical);
                previewText.Text = p.Error ?? "格式无效";
            }
        }

        inputBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        var scroll = new ScrollView(_activity);
        scroll.AddView(body);

        var dlg = new AlertDialog.Builder(_activity)
            .SetTitle("粘贴同步连接规则")!
            .SetView(scroll)!
            .SetPositiveButton("同步", (_, _) => { })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Create()!;

        dlg.Show();
        dlg.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            var parsed = ConnectionRuleSync.Parse(inputBox.Text);
            if (!parsed.Success)
            {
                previewText.SetTextColor(_t.Critical);
                previewText.Text = parsed.Error ?? "格式无效";
                return;
            }

            var mode = modeSpinner.SelectedItemPosition == 1 ? RuleSyncMode.Replace : RuleSyncMode.Merge;
            var merged = ConnectionRuleSync.Merge(_rt.Store.Settings.ConnectionRules, parsed.Entries, mode);

            foreach (var (key, pwd) in merged.PasswordsToSave)
            {
                if (!_rt.Store.SaveRulePassword(key, pwd))
                {
                    previewText.SetTextColor(_t.Critical);
                    previewText.Text = _rt.Store.LastNotice.Length > 0 ? _rt.Store.LastNotice : "规则密码保存失败，已取消导入";
                    return;
                }
            }

            var s = _rt.Store.Settings;
            s.ConnectionRules = merged.Rules;
            _rt.ApplySettings(s, invalidateDevices: true);

            foreach (var key in merged.CredentialKeysToDelete)
                _rt.Store.DeleteRulePassword(key);

            _rt.Access.Invalidate();
            _rt.Coordinator.InvalidateNetwork();
            RefreshRulesAndNetwork();

            string summary = mode == RuleSyncMode.Replace
                ? $"已覆盖同步 {merged.AddedCount} 条连接规则"
                : $"已同步连接规则：新增 {merged.AddedCount} 条，更新 {merged.UpdatedCount} 条";
            if (merged.SkippedCount > 0) summary += $"，跳过 {merged.SkippedCount} 条";

            _rt.AddLog(summary);
            _showMessage(summary);
            dlg.Dismiss();
        };
    }

    private void DeleteRule(ConnectionRule rule)
    {
        var updatedRules = _rt.Store.Settings.ConnectionRules
            .Where(r => r is not null && !string.Equals(r.Id, rule.Id, StringComparison.Ordinal))
            .ToList();
        _rt.Store.Settings.ConnectionRules = updatedRules;
        _rt.Store.DeleteRulePassword(rule.CredentialKey);
        _rt.ApplySettings(_rt.Store.Settings, invalidateDevices: true);
        _rt.Access.Invalidate();
        _rt.Coordinator.InvalidateNetwork();
        RefreshRulesAndNetwork();
        _showMessage("已删除连接规则");
    }

    private void CopyAllRawLogs()
    {
        var raw = _rt.RawLogSnapshot;
        if (raw.Count == 0)
        {
            _showMessage("暂无原始诊断日志");
            return;
        }
        var sb = new StringBuilder();
        foreach (var entry in raw)
            sb.Append('[').Append(entry.Time).Append("] ").AppendLine(entry.Text);

        var cm = _activity.GetSystemService(Context.ClipboardService) as Android.Content.ClipboardManager;
        if (cm is not null)
            cm.PrimaryClip = ClipData.NewPlainText("SNNU 原始日志", sb.ToString());
        _showMessage($"已复制全部 {raw.Count} 条诊断日志");
    }

    private async void ShareTraceFile()
    {
        try
        {
            string fallback = _rawLogText.Text ?? "";
            string path = _rt.TraceFilePath;
            string text = await System.Threading.Tasks.Task.Run(() =>
            {
                if (!File.Exists(path)) return fallback;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                const long maxBytes = 256 * 1024;
                if (fs.Length > maxBytes)
                    fs.Seek(-maxBytes, SeekOrigin.End);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                return reader.ReadToEnd();
            });

            if (_activity.IsFinishing || _activity.IsDestroyed) return;

            if (string.IsNullOrWhiteSpace(text))
            {
                _showMessage("暂无可导出的诊断日志");
                return;
            }

            if (text.Length > 120_000)
                text = text[^120_000..];

            var send = new Intent(Intent.ActionSend);
            send.SetType("text/plain");
            send.PutExtra(Intent.ExtraSubject, "SNNU 校园网助手诊断日志");
            send.PutExtra(Intent.ExtraText, text);
            _activity.StartActivity(Intent.CreateChooser(send, $"导出日志（本地路径：{path}）"));
        }
        catch
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _showMessage($"日志保存在：{_rt.TraceFilePath}");
        }
    }

    private static string DescribeRuleMatch(ConnectionRule rule) => rule.MatchType switch
    {
        ConnectionMatchType.Wired => "有线网络",
        ConnectionMatchType.WirelessAny => "无线（任意 Wi-Fi）",
        ConnectionMatchType.WirelessSsid => $"Wi-Fi · {rule.Ssid}",
        _ => "连接规则"
    };

    private static int ParsePositiveInt(string? text, int fallback)
        => int.TryParse(text?.Trim(), out int v) && v > 0 ? v : fallback;

    private LinearLayout.LayoutParams MarginTop(int dp) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = _t.Dp(dp)
        };
}
