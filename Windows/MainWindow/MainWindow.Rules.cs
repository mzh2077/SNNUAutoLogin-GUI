using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Dispatching;
using Windows.Storage.Streams;
using Windows.ApplicationModel.DataTransfer;
using SNNUAutoLogin.Services;
using Windows.Graphics;
using Windows.UI;

namespace SNNUAutoLogin;

public sealed partial class MainWindow
{
    // ────────────────────────── 连接规则 ──────────────────────────

    private string? _displayedRuleId;
    private int _rulesRefreshVersion;

    private void QueueRulesAccessRefresh(bool invalidate = false)
    {
        if (!_uiBuilt || _windowClosed || _rt.Exiting) return;
        bool needSsid = ConnectionRuleSet.NeedsSsid(_rt.Store.Settings.ConnectionRules);
        if (!invalidate && _rt.Access.IsCacheFresh(needSsid)) return;

        int version = ++_rulesRefreshVersion;
        var root = Root;
        _ = Task.Run(() =>
        {
            try
            {
                if (invalidate) _rt.Access.Invalidate();
                var info = needSsid ? _rt.Access.GetCurrentWithSsid() : _rt.Access.GetCurrent();
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (_uiBuilt && !_windowClosed && !_rt.Exiting
                            && ReferenceEquals(root, Root) && version == _rulesRefreshVersion)
                        {
                            RefreshRulesUi(onlyIfChanged: true, accessOverride: info);
                        }
                    }
                    catch (Exception ex)
                    {
                        _rt.AddDiagnostic("RULES-UI " + ex);
                    }
                });
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("RULES-ACCESS " + ex);
            }
        });
    }

    /// <summary>刷新规则列表与「当前接入 / 生效规则」两行。</summary>
    private void RefreshRulesUi(bool onlyIfChanged = false, NetworkAccessInfo? accessOverride = null)
    {
        if (!_uiBuilt) return;

        var rules = _rt.Store.Settings.ConnectionRules;
        var access = accessOverride ?? _rt.Access.GetCached();
        var profile = _rt.Profiles.Resolve(access);
        var currentLink = access.Kind switch
        {
            NetworkAccessKind.Wired => "有线",
            NetworkAccessKind.Wireless when access.SsidReliable => $"无线 · SSID『{access.Ssid}』",
            NetworkAccessKind.Wireless => "无线",
            _ => "未知"
        };

        var source = profile.Rule is { } rule ? DescribeRule(rule) : "默认账号";
        var activeRule = $"当前使用：{source} · {OperatorName(profile.Operator)}";
        if (access.Kind == NetworkAccessKind.Wireless && !access.SsidReliable && ConnectionRuleSet.NeedsSsid(rules))
        {
            var reason = access.SsidAccessDenied
                ? "Windows 拒绝读取 SSID，请检查位置访问权限"
                : "未能读取 SSID";
            activeRule += $"（{reason}）";
        }

        // 端口这类技术细节挪到探测设置里，规则卡上只说人话
        if (ProbePortText is { } port) port.Text = $"当前连接入口 {profile.Port}";

        var ruleId = profile.Rule?.Id;
        if (onlyIfChanged && _displayedRuleId == ruleId
            && RulesCurrentLinkText.Text == currentLink && RulesActiveText.Text == activeRule)
            return;

        _displayedRuleId = ruleId;
        RulesCurrentLinkText.Text = currentLink;
        RulesActiveText.Text = activeRule;

        var ordered = rules.Where(r => r is not null).ToList();
        var items = new List<RuleItem>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            bool active = string.Equals(ruleId, r.Id, StringComparison.Ordinal);
            items.Add(new RuleItem(
                r,
                active,
                _rt.Store.HasRulePassword(r.CredentialKey),
                canMoveUp: i > 0,
                canMoveDown: i < ordered.Count - 1));
        }

        RulesList.ItemsSource = items;
        bool hasRules = items.Count > 0;
        RulesEmptyPanel.Visibility = hasRules ? Visibility.Collapsed : Visibility.Visible;
        RulesListPanel.Visibility = hasRules ? Visibility.Visible : Visibility.Collapsed;
        RulesFallbackHint.Visibility = hasRules ? Visibility.Visible : Visibility.Collapsed;
        RulesCopyBtn.IsEnabled = hasRules;
        UpdateWifiFailoverUiState();
    }

    private void OnRulesCopyClicked(object sender, RoutedEventArgs e) => _ = CopyRulesAsync();

    private void OnRulesPasteClicked(object sender, RoutedEventArgs e) => _ = PasteRulesAsync();

    private async Task CopyRulesAsync()
    {
        try
        {
            if (!_uiBuilt || _rt.Exiting) return;
            var rules = _rt.Store.Settings.ConnectionRules;
            if (rules.Count == 0)
            {
                _rt.AddLog("还没有可复制的连接规则");
                return;
            }

            bool hasAnyPassword = rules.Any(r => r is not null && _rt.Store.HasRulePassword(r.CredentialKey));
            var includePwdBox = new CheckBox
            {
                Content = "同时包含各规则的独立密码",
                IsChecked = hasAnyPassword,
                IsEnabled = hasAnyPassword
            };

            var panel = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"将当前 {rules.Count} 条连接规则编码为文本，在另一台设备的「粘贴同步」里粘贴即可。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    includePwdBox,
                    new TextBlock
                    {
                        Text = hasAnyPassword
                            ? "提示：规则文本中密码为明文编码，请勿发到公开群聊或网络。"
                            : "当前所有规则都使用全局密码或未设独立密码。",
                        Style = (Style)Root.Resources["HintStyle"]
                    }
                }
            };

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "复制连接规则",
                Content = panel,
                PrimaryButtonText = "复制到剪贴板",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };

            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

            bool includePwd = includePwdBox.IsChecked == true && hasAnyPassword;
            string token = ConnectionRuleSync.Export(rules, _rt.Store.LoadRulePassword, includePwd);
            CopyToClipboard(token, $"已复制 {rules.Count} 条连接规则到剪贴板" + (includePwd ? "（含密码）" : "（不含密码）"));
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("RULES-COPY " + ex);
        }
    }

    private async Task PasteRulesAsync()
    {
        try
        {
            if (!_uiBuilt || _rt.Exiting) return;

            string initialText = "";
            try
            {
                var view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.Text))
                {
                    string clip = (await view.GetTextAsync())?.Trim() ?? "";
                    if (clip.StartsWith(ConnectionRuleSync.Prefix, StringComparison.OrdinalIgnoreCase)
                        || clip.StartsWith('{'))
                    {
                        initialText = clip;
                    }
                }
            }
            catch { }

            if (!_uiBuilt || _windowClosed || _rt.Exiting) return;

            var inputStyle = (Style)Root.Resources["RowInputStyle"];
            var inputBox = new TextBox
            {
                Style = inputStyle,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 96,
                PlaceholderText = $"粘贴 {ConnectionRuleSync.Prefix}... 规则文本",
                Text = initialText
            };

            var modeBox = new ComboBox
            {
                Style = inputStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            modeBox.Items.Add("合并更新（同网络覆盖，保留其余规则）");
            modeBox.Items.Add("覆盖替换（清空本机旧规则）");
            modeBox.SelectedIndex = 0;

            var previewText = new TextBlock { Style = (Style)Root.Resources["HintStyle"] };
            var errorText = new TextBlock
            {
                Style = (Style)Root.Resources["ErrorTextStyle"],
                Visibility = Visibility.Collapsed
            };

            void UpdatePreview()
            {
                if (string.IsNullOrWhiteSpace(inputBox.Text))
                {
                    previewText.Text = "请粘贴从另一台设备「复制规则」得到的文本。";
                    previewText.Visibility = Visibility.Visible;
                    errorText.Visibility = Visibility.Collapsed;
                    return;
                }

                var p = ConnectionRuleSync.Parse(inputBox.Text);
                if (p.Success)
                {
                    bool hasPwd = p.Entries.Any(e => e.Password is not null);
                    previewText.Text = $"识别到 {p.Entries.Count} 条规则"
                        + (hasPwd ? "（含独立密码）" : "（不含独立密码）")
                        + (p.Warnings.Count > 0 ? $"，已忽略 {p.Warnings.Count} 条无效项" : "");
                    previewText.Visibility = Visibility.Visible;
                    errorText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    previewText.Visibility = Visibility.Collapsed;
                    errorText.Text = p.Error ?? "格式无效";
                    errorText.Visibility = Visibility.Visible;
                }
            }

            inputBox.TextChanged += (_, _) => UpdatePreview();
            UpdatePreview();

            var titleStyle = (Style)Root.Resources["RowTitleStyle"];
            var panel = new StackPanel
            {
                Spacing = 10,
                Width = 340,
                Children =
                {
                    new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "规则文本", Style = titleStyle }, inputBox } },
                    new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "同步方式", Style = titleStyle }, modeBox } },
                    previewText,
                    errorText
                }
            };

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "粘贴同步连接规则",
                Content = panel,
                PrimaryButtonText = "同步",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };

            RuleSyncParseResult? confirmed = null;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                var parsed = ConnectionRuleSync.Parse(inputBox.Text);
                if (!parsed.Success)
                {
                    errorText.Text = parsed.Error ?? "格式无效";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }
                confirmed = parsed;
            };

            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || confirmed is null) return;

            var mode = modeBox.SelectedIndex == 1 ? RuleSyncMode.Replace : RuleSyncMode.Merge;
            var merged = ConnectionRuleSync.Merge(_rt.Store.Settings.ConnectionRules, confirmed.Entries, mode);

            var rollback = new List<(string Key, string? PreviousPassword)>();
            foreach (var (key, pwd) in merged.PasswordsToSave)
            {
                string prev = _rt.Store.LoadRulePassword(key);
                rollback.Add((key, string.IsNullOrEmpty(prev) ? null : prev));
                if (!_rt.Store.SaveRulePassword(key, pwd))
                {
                    foreach (var (rk, rpwd) in rollback)
                        _rt.Store.SaveRulePassword(rk, rpwd);
                    _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
                    return;
                }
            }

            if (!SaveRules(merged.Rules))
            {
                foreach (var (rk, rpwd) in rollback)
                    _rt.Store.SaveRulePassword(rk, rpwd);
                return;
            }

            foreach (var key in merged.CredentialKeysToDelete)
            {
                if (!_rt.Store.DeleteRulePassword(key))
                    _rt.AddLog("部分旧规则的密码清理失败，可忽略");
            }

            RefreshRulesUi();
            QueueRulesAccessRefresh(invalidate: true);
            _rt.TriggerWifiAutoConnect(triggerScan: true);

            string summary = mode == RuleSyncMode.Replace
                ? $"已覆盖同步 {merged.AddedCount} 条连接规则"
                : $"已同步连接规则：新增 {merged.AddedCount} 条，更新 {merged.UpdatedCount} 条";
            if (merged.SkippedCount > 0) summary += $"，跳过 {merged.SkippedCount} 条";
            _rt.AddLog(summary);
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("RULES-PASTE " + ex);
        }
    }

    /// <summary>添加一条规则。</summary>
    private void OnRuleAddClicked(object sender, RoutedEventArgs e) => _ = AddRuleAsync();

    private async Task AddRuleAsync()
    {
        var dialogResult = await ShowRuleDialogAsync(null);
        if (dialogResult is not { } added) return;

        var nextRules = new List<ConnectionRule>(_rt.Store.Settings.ConnectionRules) { added.Rule };
        if (!string.IsNullOrEmpty(added.NewPassword)
            && !_rt.Store.SaveRulePassword(added.Rule.CredentialKey, added.NewPassword))
        {
            _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
            return;
        }

        if (!SaveRules(nextRules))
        {
            _rt.Store.DeleteRulePassword(added.Rule.CredentialKey);
            return;
        }

        _rt.AddLog($"已添加连接规则：{DescribeRule(added.Rule)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: true);
    }

    /// <summary>编辑一条规则。</summary>
    private void OnRuleEditClicked(object sender, RoutedEventArgs e) => _ = EditRuleAsync(sender);

    private async Task EditRuleAsync(object sender)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var dialogResult = await ShowRuleDialogAsync(target);
        if (dialogResult is not { } edited) return;

        var current = _rt.Store.Settings.ConnectionRules;
        int index = current.FindIndex(r => string.Equals(r.Id, target.Id, StringComparison.Ordinal));
        if (index < 0) return;

        var nextRules = new List<ConnectionRule>(current);
        nextRules[index] = edited.Rule;

        string? previousPassword = null;
        bool passwordChanged = !string.IsNullOrEmpty(edited.NewPassword);
        if (passwordChanged)
        {
            previousPassword = _rt.Store.LoadRulePassword(edited.Rule.CredentialKey);
            if (!_rt.Store.SaveRulePassword(edited.Rule.CredentialKey, edited.NewPassword))
            {
                _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
                return;
            }
        }

        if (!SaveRules(nextRules))
        {
            if (passwordChanged) _rt.Store.SaveRulePassword(edited.Rule.CredentialKey, previousPassword);
            return;
        }

        _rt.AddLog($"已修改连接规则：{DescribeRule(edited.Rule)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: true);
    }

    private void OnRuleMoveUpClicked(object sender, RoutedEventArgs e) => MoveRule(sender, -1);

    private void OnRuleMoveDownClicked(object sender, RoutedEventArgs e) => MoveRule(sender, +1);

    private void MoveRule(object sender, int delta)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var nextRules = ConnectionRuleSet.Move(_rt.Store.Settings.ConnectionRules, target.Id, delta);
        if (!SaveRules(nextRules)) return;

        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: false);
    }

    /// <summary>删除一条规则（连带删掉它的密码）。</summary>
    private void OnRuleDeleteClicked(object sender, RoutedEventArgs e) => _ = DeleteRuleAsync(sender);

    private async Task DeleteRuleAsync(object sender)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "删除这条连接规则？",
            Content = $"「{DescribeRule(target)}」会被删除，这条规则保存的密码也会一并清除。",
            PrimaryButtonText = "删除",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Secondary
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        var nextRules = _rt.Store.Settings.ConnectionRules
            .Where(r => !string.Equals(r.Id, target.Id, StringComparison.Ordinal))
            .ToList();

        if (!SaveRules(nextRules)) return;

        // 凭据的删除失败只记日志，不阻断删除
        if (!_rt.Store.DeleteRulePassword(target.CredentialKey))
            _rt.AddLog("该规则的密码清理失败，请稍后重试");

        _rt.AddLog($"已删除连接规则：{DescribeRule(target)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
    }

    /// <summary>规则增删改之后统一落盘（不原地修改旧列表，避免后台线程枚举冲突）。</summary>
    private bool SaveRules(List<ConnectionRule> candidateRules)
    {
        var s = _rt.Store.Settings;
        var previous = s.ConnectionRules;
        var valid = ConnectionRuleSet.ValidateSet(candidateRules, out var dropped);

        foreach (var d in dropped) _rt.AddLog($"有一条连接规则未生效：{d}");

        s.ConnectionRules = valid;
        if (!_rt.Store.Save())
        {
            s.ConnectionRules = previous;
            _rt.AddLog("连接规则保存失败，请检查本地配置目录的写入权限");
            return false;
        }

        // 规则变了，生效档案也要跟着重算
        _rt.Access.Invalidate();
        return true;
    }

    private static string DescribeRule(ConnectionRule rule) => rule.MatchType switch
    {
        ConnectionMatchType.Wired => "有线",
        ConnectionMatchType.WirelessAny => "无线（任意 SSID）",
        _ => $"无线（指定 SSID『{rule.Ssid}』）"
    };

    /// <summary>规则编辑对话框。返回 null 表示用户取消。</summary>
    private async Task<(ConnectionRule Rule, string? NewPassword)?> ShowRuleDialogAsync(ConnectionRule? existing)
    {
        bool editing = existing is not null;

        ConnectionRule rule;
        string initialPassword = "";
        if (existing is null)
        {
            // 只在添加规则时读取 SSID，档案解析复用这次查询结果。
            var access = _rt.Access.GetCurrentWithSsid();
            var profile = _rt.Profiles.Resolve(access);
            rule = new ConnectionRule
            {
                Id = Guid.NewGuid().ToString("N"),
                MatchType = access.Kind == NetworkAccessKind.Wireless
                    ? ConnectionMatchType.WirelessSsid
                    : ConnectionMatchType.Wired,
                Ssid = access.SsidReliable ? access.Ssid : "",
                Account = profile.Account,
                Operator = profile.Operator,
                Enabled = true
            };
            initialPassword = profile.Password;
        }
        else
        {
            rule = new ConnectionRule
            {
                Id = existing.Id,
                MatchType = existing.MatchType,
                Ssid = existing.Ssid,
                Account = existing.Account,
                Operator = existing.Operator,
                Enabled = existing.Enabled,
                PasswordRef = existing.PasswordRef
            };
        }

        var inputStyle = (Style)Root.Resources["RowInputStyle"];
        var matchBox = new ComboBox { Style = inputStyle, HorizontalAlignment = HorizontalAlignment.Stretch };
        matchBox.Items.Add("有线");
        matchBox.Items.Add("无线（任意 SSID）");
        matchBox.Items.Add("无线（指定 SSID）");
        matchBox.SelectedIndex = (int)rule.MatchType;

        var ssidBox = new TextBox { Style = inputStyle, MaxLength = 32, PlaceholderText = "例如：校园网", Text = rule.Ssid };
        var accountBox = new TextBox { Style = inputStyle, PlaceholderText = "学号", Text = rule.Account };

        var pwdBox = new PasswordBox
        {
            Style = inputStyle,
            Password = initialPassword,
            PasswordRevealMode = PasswordRevealMode.Peek,
            PlaceholderText = editing ? "留空表示不修改" : "校园网密码"
        };

        var operators = Enum.GetValues<Operator>();
        var operatorBox = new ComboBox
        {
            Style = inputStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = operators.Select(OperatorName).ToArray(),
            SelectedIndex = Array.IndexOf(operators, rule.Operator)
        };

        var errorText = new TextBlock
        {
            Style = (Style)Root.Resources["ErrorTextStyle"],
            Visibility = Visibility.Collapsed
        };

        void UpdateSsidEnabled()
        {
            ssidBox.IsEnabled = matchBox.SelectedIndex == (int)ConnectionMatchType.WirelessSsid;
        }

        matchBox.SelectionChanged += (_, _) => UpdateSsidEnabled();
        UpdateSsidEnabled();

        var panel = new StackPanel { Spacing = 10, Width = 320 };

        var titleStyle = (Style)Root.Resources["RowTitleStyle"];
        var hintStyle = (Style)Root.Resources["HintStyle"];

        void AddRow(string label, string description, Control control)
        {
            panel.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = label, Style = titleStyle },
                    new TextBlock { Text = description, Style = hintStyle },
                    control
                }
            });
        }

        AddRow("匹配方式", "按当前接入方式决定这条规则何时生效", matchBox);
        AddRow("SSID", "无线网络的名称，只在「无线（指定 SSID）」时生效", ssidBox);
        AddRow("账号", "登录校园网用的学号", accountBox);
        AddRow("密码", "该学号对应的密码，编辑时留空表示不修改", pwdBox);
        AddRow("出口", "运营商出口，决定这段流量从哪条链路出去", operatorBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = editing ? "编辑连接规则" : "添加连接规则",
            Content = panel,
            PrimaryButtonText = "保存",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        string? confirmedPassword = null;

        dialog.PrimaryButtonClick += (_, args) =>
        {
            rule.MatchType = (ConnectionMatchType)Math.Max(0, matchBox.SelectedIndex);
            rule.Ssid = rule.MatchType == ConnectionMatchType.WirelessSsid ? ssidBox.Text.Trim() : "";
            rule.Account = accountBox.Text.Trim();
            rule.Operator = operatorBox.SelectedIndex >= 0
                ? operators[operatorBox.SelectedIndex] : Operator.Campus;

            if (!editing && _rt.Store.Settings.ConnectionRules.Count >= ConnectionRuleSet.MaxRules)
            {
                errorText.Text = $"最多只能配置 {ConnectionRuleSet.MaxRules} 条连接规则";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            // 唯一性校验：把别的规则都算上（自己除外）
            var others = new List<ConnectionRule>();
            foreach (var r in _rt.Store.Settings.ConnectionRules)
            {
                if (!string.Equals(r.Id, rule.Id, StringComparison.Ordinal)) others.Add(r);
            }

            var error = ConnectionRuleSet.Validate(rule, others);
            if (error is not null)
            {
                errorText.Text = error;
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;      // 别关掉对话框，让用户改
                return;
            }

            string password = pwdBox.Password;
            if (string.IsNullOrEmpty(password) && !editing)
            {
                // 新建时密码必填：编辑留空是「不改」，新建留空是「没填」
                errorText.Text = "请填写密码";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            confirmedPassword = password;
        };

        var result = await ShowDialogAsync(dialog);
        return result == ContentDialogResult.Primary ? (rule, confirmedPassword) : null;
    }

    /// <summary>规则列表的一行（供界面绑定）。</summary>
    private sealed class RuleItem
    {
        public RuleItem(ConnectionRule rule, bool isActive, bool hasPassword, bool canMoveUp, bool canMoveDown)
        {
            Rule = rule;
            IsActive = isActive;
            CanMoveUp = canMoveUp;
            CanMoveDown = canMoveDown;

            MatchText = rule.MatchType switch
            {
                ConnectionMatchType.Wired => "有线",
                ConnectionMatchType.WirelessAny => "无线（任意 SSID）",
                _ => $"无线（指定 SSID）· SSID：{rule.Ssid}"
            };

            DetailText = $"账号 {rule.Account} · 出口 {DescribeOperator(rule.Operator)} · 密码{(hasPassword ? "已设置" : "未设置")}";
        }

        public ConnectionRule Rule { get; }
        public bool IsActive { get; }
        public bool CanMoveUp { get; }
        public bool CanMoveDown { get; }
        public string MatchText { get; }
        public string DetailText { get; }
    }
}
