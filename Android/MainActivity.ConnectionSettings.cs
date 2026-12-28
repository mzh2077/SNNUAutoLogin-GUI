using Android.Content;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.TextField;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

public sealed partial class MainActivity
{
    private const int MinIntervalSeconds = 4;
    private const int MaxIntervalSeconds = 120;

    private string[] ReauthUnitLabels => new[]
    {
        Str(Resource.String.unit_hours), Str(Resource.String.unit_days)
    };

    private string[] RuleTypeLabels => new[]
    {
        Str(Resource.String.rule_type_wired),
        Str(Resource.String.rule_type_wireless_any),
        Str(Resource.String.rule_type_wireless_ssid)
    };

    private SeekBar _intervalSeek = null!;
    private TextView _intervalValue = null!;
    private CompoundButton _switchReauth = null!;
    private View _reauthRows = null!;
    private EditText _reauthValue = null!;
    private MaterialAutoCompleteTextView _reauthUnit = null!;
    private CompoundButton _switchGuard = null!;
    private View _guardRows = null!;
    private EditText _guardThreshold = null!;
    private TextView _guardState = null!;
    private TextView _guardLast = null!;
    private Button _btnGuardProbe = null!;
    private EditText _probeTarget = null!;
    private EditText _probeExternal = null!;
    private EditText _probeFallbackExternal = null!;
    private CompoundButton _switchProbeProxy = null!;
    private EditText _probeTimeout = null!;
    private TextView _probePort = null!;

    private Button _btnRuleAdd = null!;
    private TextView _rulesCurrentLink = null!;
    private TextView _rulesActive = null!;
    private Button _btnRulesCopy = null!;
    private Button _btnRulesPaste = null!;
    private TextView _rulesEmpty = null!;
    private LinearLayout _rulesList = null!;
    private TextView _rulesFallbackHint = null!;
    private TextView _rulesPermissionHint = null!;

    private int _reauthUnitIndex;
    private bool _savingConnectionSettings;

    private TextView _aboutVersion = null!;

    private void BindConnectionSettings()
    {
        _intervalSeek = FindViewById<SeekBar>(Resource.Id.interval_seek)!;
        _intervalValue = FindViewById<TextView>(Resource.Id.interval_value)!;
        _switchReauth = FindViewById<CompoundButton>(Resource.Id.switch_reauth)!;
        _reauthRows = FindViewById<View>(Resource.Id.reauth_rows)!;
        _reauthValue = FindViewById<EditText>(Resource.Id.reauth_value)!;
        _reauthUnit = FindViewById<MaterialAutoCompleteTextView>(Resource.Id.reauth_unit)!;
        _switchGuard = FindViewById<CompoundButton>(Resource.Id.switch_guard)!;
        _guardRows = FindViewById<View>(Resource.Id.guard_rows)!;
        _guardThreshold = FindViewById<EditText>(Resource.Id.guard_threshold)!;
        _guardState = FindViewById<TextView>(Resource.Id.guard_state)!;
        _guardLast = FindViewById<TextView>(Resource.Id.guard_last)!;
        _btnGuardProbe = FindViewById<Button>(Resource.Id.btn_guard_probe)!;
        _probeTarget = FindViewById<EditText>(Resource.Id.probe_target)!;
        _probeExternal = FindViewById<EditText>(Resource.Id.probe_external)!;
        _probeFallbackExternal = FindViewById<EditText>(Resource.Id.probe_fallback_external)!;
        _switchProbeProxy = FindViewById<CompoundButton>(Resource.Id.switch_probe_proxy)!;
        _probeTimeout = FindViewById<EditText>(Resource.Id.probe_timeout)!;
        _probePort = FindViewById<TextView>(Resource.Id.probe_port)!;

        _btnRuleAdd = FindViewById<Button>(Resource.Id.btn_rule_add)!;
        _rulesCurrentLink = FindViewById<TextView>(Resource.Id.rules_current_link)!;
        _rulesActive = FindViewById<TextView>(Resource.Id.rules_active)!;
        _btnRulesCopy = FindViewById<Button>(Resource.Id.btn_rules_copy)!;
        _btnRulesPaste = FindViewById<Button>(Resource.Id.btn_rules_paste)!;
        _rulesEmpty = FindViewById<TextView>(Resource.Id.rules_empty)!;
        _rulesList = FindViewById<LinearLayout>(Resource.Id.rules_list)!;
        _rulesFallbackHint = FindViewById<TextView>(Resource.Id.rules_fallback_hint)!;
        _rulesPermissionHint = FindViewById<TextView>(Resource.Id.rules_permission_hint)!;

        SetupReauthUnit();
        BindDropdown(_reauthUnit, ReauthUnitLabels, 0, i =>
        {
            _reauthUnitIndex = i;
            PersistReauth(true);
        });

        _intervalSeek.ProgressChanged += (_, e) =>
        {
            if (_savingConnectionSettings || _syncing || !_uiReady) return;
            int seconds = MinIntervalSeconds + e.Progress;
            _intervalValue.Text = Str(Resource.String.seconds_format, seconds);
            _runtime.Store.Settings.CheckIntervalSeconds = seconds;
            SaveSettings(Str(Resource.String.label_check_interval));
        };

        _switchReauth.CheckedChange += (_, _) =>
        {
            if (_savingConnectionSettings || _syncing || !_uiReady) return;
            UpdateReauthRows();
            PersistReauth(false);
        };
        _reauthValue.FocusChange += (_, e) =>
        {
            if (!e.HasFocus && _uiReady) PersistReauth(true);
        };
        _reauthValue.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Done)
            {
                PersistReauth(true);
                HideKeyboard();
            }
        };

        _switchGuard.CheckedChange += (_, e) =>
        {
            if (_savingConnectionSettings || _syncing || !_uiReady) return;
            _runtime.Store.Settings.DeviceGuardEnabled = e.IsChecked;
            UpdateGuardRows();
            SaveSettings(Str(Resource.String.label_guard));
            RenderGuardStatus(_runtime.Guard.Status);
            if (e.IsChecked && !_runtime.DemoMode) _runtime.Guard.NotifyNetworkChanged();
        };
        _guardThreshold.FocusChange += (_, e) =>
        {
            if (!e.HasFocus && _uiReady) SaveGuardThreshold(true);
        };
        _guardThreshold.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Done)
            {
                SaveGuardThreshold(true);
                HideKeyboard();
            }
        };

        WireProbeField(_probeTarget);
        WireProbeField(_probeExternal);
        WireProbeField(_probeFallbackExternal);
        WireProbeField(_probeTimeout);
        _switchProbeProxy.CheckedChange += (_, _) =>
        {
            if (_savingConnectionSettings || _syncing || !_uiReady) return;
            PersistProbeSettings();
        };
        _btnGuardProbe.Click += async (_, _) => await ProbeNowAsync();

        _btnRuleAdd.Click += (_, _) => ShowRuleDialog(null);
        _btnRulesCopy.Click += (_, _) => CopyRules();
        _btnRulesPaste.Click += (_, _) => PasteRules();
    }

    private void SetupReauthUnit()
    {
        // 下拉项由 BindDropdown 绑定，这里只保留此方法作为字段初始化入口。
    }

    private void WireProbeField(EditText field)
    {
        field.FocusChange += (_, e) =>
        {
            if (!e.HasFocus && _uiReady) PersistProbeSettings();
        };
        field.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Done)
            {
                PersistProbeSettings();
                HideKeyboard();
            }
        };
    }

    private void LoadConnectionSettingsPage()
    {
        if (_intervalSeek is null) return;
        var s = _runtime.Store.Settings;
        bool previousSync = _syncing;
        bool previousSaving = _savingConnectionSettings;
        _syncing = true;
        _savingConnectionSettings = true;
        try
        {
            int seconds = Math.Clamp(s.CheckIntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds);
            _intervalSeek.Progress = seconds - MinIntervalSeconds;
            _intervalValue.Text = Str(Resource.String.seconds_format, seconds);

            int hours = Math.Clamp(s.ReauthenticateIntervalHours, 0, 8760);
            _switchReauth.Checked = hours > 0;
            _reauthUnitIndex = hours > 0 && hours % 24 == 0 ? 1 : 0;
            _reauthUnit.SetText(ReauthUnitLabels[_reauthUnitIndex], false);
            _reauthValue.Text = (hours == 0 ? 24 : _reauthUnitIndex == 1 ? hours / 24 : hours).ToString();
            UpdateReauthRows();

            _switchGuard.Checked = s.DeviceGuardEnabled;
            _guardThreshold.Text = s.DeviceGuardThreshold.ToString();
            UpdateGuardRows();

            _probeTarget.Text = s.DeviceGuardProbeTarget;
            _probeExternal.Text = s.DeviceGuardExternalProbeTarget;
            _probeFallbackExternal.Text = s.DeviceGuardFallbackExternalProbeTargets;
            _switchProbeProxy.Checked = s.DeviceGuardProbeUseProxyFallback;
            _probeTimeout.Text = s.DeviceGuardProbeTimeoutSeconds.ToString();
        }
        finally
        {
            _syncing = previousSync;
            _savingConnectionSettings = previousSaving;
        }

        _probePort.Text = Str(Resource.String.probe_port_format, _runtime.Profiles.Resolve().Port);
        RenderGuardStatus(_runtime.Guard.Status);
    }

    private void UpdateReauthRows()
    {
        if (_reauthRows is not null)
            _reauthRows.Visibility = _switchReauth.Checked ? ViewStates.Visible : ViewStates.Gone;
    }

    private void UpdateGuardRows()
    {
        if (_guardRows is not null)
            _guardRows.Visibility = _switchGuard.Checked ? ViewStates.Visible : ViewStates.Gone;
    }

    private void PersistReauth(bool showMessage)
    {
        if (_reauthRows is null) return;
        int hours = 0;
        if (_switchReauth.Checked)
        {
            if (!int.TryParse(_reauthValue.Text?.Trim(), out int value) || value <= 0)
            {
                if (showMessage) ShowMessage(Str(Resource.String.error_reauth_interval_invalid));
                return;
            }
            long total = (long)value * (_reauthUnitIndex == 1 ? 24 : 1);
            if (total > 8760)
            {
                if (showMessage) ShowMessage(Str(Resource.String.error_reauth_interval_max));
                return;
            }
            hours = (int)total;
        }

        if (_runtime.Store.Settings.ReauthenticateIntervalHours == hours) return;
        _runtime.Store.Settings.ReauthenticateIntervalHours = hours;
        SaveSettings(Str(Resource.String.label_reauth));
    }

    private void SaveGuardThreshold(bool showMessage)
    {
        if (_guardThreshold is null) return;
        if (!int.TryParse(_guardThreshold.Text?.Trim(), out int value) || value is < 1 or > 50)
        {
            if (showMessage)
            {
                ShowMessage(Str(Resource.String.error_guard_threshold_range));
                _guardThreshold.Text = _runtime.Store.Settings.DeviceGuardThreshold.ToString();
            }
            return;
        }

        if (_runtime.Store.Settings.DeviceGuardThreshold == value) return;
        _runtime.Store.Settings.DeviceGuardThreshold = value;
        if (!_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_settings_save_failed, error));
            return;
        }
        RenderDevices();
        RenderGuardStatus(_runtime.Guard.Status);
        _runtime.Guard.NotifyNetworkChanged();
    }

    private void PersistProbeSettings()
    {
        if (_probeTarget is null) return;
        var s = _runtime.Store.Settings;
        string target = NetworkProbeService.NormalizeTarget(_probeTarget.Text);
        string external = NetworkProbeService.IsValidTarget(_probeExternal.Text)
            ? _probeExternal.Text!.Trim()
            : NetworkProbeService.DefaultExternalTarget;
        string fallbackExternal = NetworkProbeService.NormalizeTargetList(_probeFallbackExternal.Text);
        bool useProxyFallback = _switchProbeProxy.Checked;
        int timeout = int.TryParse(_probeTimeout.Text?.Trim(), out int parsed)
            ? Math.Clamp(parsed, 1, 30)
            : s.DeviceGuardProbeTimeoutSeconds;

        bool changed = s.DeviceGuardProbeTarget != target
            || s.DeviceGuardExternalProbeTarget != external
            || s.DeviceGuardFallbackExternalProbeTargets != fallbackExternal
            || s.DeviceGuardProbeUseProxyFallback != useProxyFallback
            || s.DeviceGuardProbeTimeoutSeconds != timeout;
        s.DeviceGuardProbeTarget = target;
        s.DeviceGuardExternalProbeTarget = external;
        s.DeviceGuardFallbackExternalProbeTargets = fallbackExternal;
        s.DeviceGuardProbeUseProxyFallback = useProxyFallback;
        s.DeviceGuardProbeTimeoutSeconds = timeout;

        if (changed && !_runtime.SaveSettings(out var error))
        {
            _runtime.AddEvent(Str(Resource.String.event_settings_save_failed, error));
            return;
        }

        bool previous = _savingConnectionSettings;
        _savingConnectionSettings = true;
        try
        {
            _probeTarget.Text = target;
            _probeExternal.Text = external;
            _probeFallbackExternal.Text = fallbackExternal;
            _switchProbeProxy.Checked = useProxyFallback;
            _probeTimeout.Text = timeout.ToString();
        }
        finally
        {
            _savingConnectionSettings = previous;
        }
    }

    private void OnRuntimeGuardChanged(DeviceGuardStatus status) => RenderGuardStatus(status);

    private void RenderGuardStatus(DeviceGuardStatus status)
    {
        if (_guardState is null) return;
        _guardState.Text = status.LastProbeAt is null
            ? Str(Resource.String.probe_never)
            : Str(Resource.String.probe_state_format,
                $"{status.LastProbeAt:HH:mm}",
                Str(status.LastProbeOk == true ? Resource.String.probe_time_ok : Resource.String.probe_time_bad));
        SetGuardLast(status.LastMessage);
        _btnGuardProbe.Enabled = !status.Busy;
    }

    private void SetGuardLast(string? raw)
    {
        if (_guardLast is null) return;
        if (string.IsNullOrWhiteSpace(raw))
        {
            _guardLast.Text = "";
            _guardLast.Visibility = ViewStates.Gone;
            return;
        }
        _guardLast.Text = raw.Contains("获取在线设备失败", StringComparison.Ordinal)
            ? Str(Resource.String.guard_last_retry)
            : raw;
        _guardLast.Visibility = ViewStates.Visible;
    }

    private async Task ProbeNowAsync()
    {
        if (_runtime.DemoMode)
        {
            _guardState.Text = Str(Resource.String.probe_time_ok);
            SetGuardLast("");
            return;
        }
        PersistProbeSettings();
        _btnGuardProbe.Enabled = false;
        _guardState.Text = Str(Resource.String.probe_checking);
        SetGuardLast("");
        try
        {
            var result = await _runtime.Guard.ProbeNowAsync();
            _guardState.Text = Str(result.Success ? Resource.String.probe_time_ok : Resource.String.probe_time_bad);
            SetGuardLast(result.Detail);
        }
        catch (Exception ex)
        {
            _guardState.Text = Str(Resource.String.probe_failed);
            SetGuardLast(ex.Message);
        }
        finally
        {
            _btnGuardProbe.Enabled = true;
        }
    }

    // ────────────────────────── 连接规则 ──────────────────────────

    private string DescribeRule(ConnectionRule rule) => rule.MatchType switch
    {
        ConnectionMatchType.Wired => Str(Resource.String.rule_type_wired),
        ConnectionMatchType.WirelessAny => Str(Resource.String.rule_type_wireless_any),
        _ => Str(Resource.String.rule_match_wireless_ssid, rule.Ssid)
    };

    private string DescribeOperator(Operator op) => Str(SnnuRuntime.OperatorNameRes(op));

    private void RefreshRulesUi()
    {
        if (_rulesList is null) return;

        var rules = _runtime.Store.Settings.ConnectionRules ?? new List<ConnectionRule>();
        var access = _runtime.DemoMode
            ? new NetworkAccessInfo
            {
                Kind = NetworkAccessKind.Wireless,
                Ssid = Str(Resource.String.demo_wifi_ssid),
                SsidReliable = true,
                InterfaceDescription = "Wi-Fi",
                At = DateTime.Now
            }
            : _runtime.Access.GetCurrentWithSsid();
        var profile = _runtime.Profiles.Resolve(access);

        string currentLink = access.Kind switch
        {
            NetworkAccessKind.Wired => Str(Resource.String.rules_link_wired),
            NetworkAccessKind.Wireless when access.SsidReliable =>
                Str(Resource.String.rules_link_wireless_ssid, access.Ssid),
            NetworkAccessKind.Wireless => Str(Resource.String.rules_link_wireless),
            _ => Str(Resource.String.rules_link_unknown)
        };

        string source = profile.Rule is { } rule
            ? DescribeRule(rule)
            : Str(Resource.String.rules_default_account);
        string active = Str(Resource.String.rules_active_format, source, DescribeOperator(profile.Operator));

        _rulesCurrentLink.Text = currentLink;
        _rulesActive.Text = active;
        _probePort.Text = Str(Resource.String.probe_port_format, profile.Port);
        bool needsSsid = ConnectionRuleSet.NeedsSsid(rules);
        _rulesPermissionHint.Visibility =
            access.Kind == NetworkAccessKind.Wireless && !access.SsidReliable && needsSsid
                ? ViewStates.Visible
                : ViewStates.Gone;

        _rulesList.RemoveAllViews();
        var inflater = LayoutInflater.From(this)!;
        string? activeRuleId = profile.Rule?.Id;
        for (int i = 0; i < rules.Count; i++)
        {
            var item = rules[i];
            if (item is null) continue;
            var row = inflater.Inflate(Resource.Layout.item_rule, _rulesList, false)!;

            row.FindViewById<TextView>(Resource.Id.rule_match)!.Text = item.MatchType switch
            {
                ConnectionMatchType.Wired => Str(Resource.String.rule_match_wired),
                ConnectionMatchType.WirelessAny => Str(Resource.String.rule_match_wireless_any),
                _ => Str(Resource.String.rule_match_wireless_ssid, item.Ssid)
            };
            row.FindViewById<TextView>(Resource.Id.rule_active_tag)!.Visibility =
                string.Equals(activeRuleId, item.Id, StringComparison.Ordinal) ? ViewStates.Visible : ViewStates.Gone;
            string passwordState = Str(_runtime.Store.LoadRulePassword(item.CredentialKey).Length > 0
                ? Resource.String.rule_password_set
                : Resource.String.rule_password_unset);
            row.FindViewById<TextView>(Resource.Id.rule_detail)!.Text = Str(
                Resource.String.rule_detail_format,
                item.Account,
                DescribeOperator(item.Operator),
                passwordState,
                item.Enabled ? "" : Str(Resource.String.rule_disabled_suffix));

            var up = row.FindViewById<Button>(Resource.Id.rule_up)!;
            var down = row.FindViewById<Button>(Resource.Id.rule_down)!;
            up.Enabled = i > 0;
            down.Enabled = i < rules.Count - 1;
            if (i > 0) up.Click += (_, _) => MoveRule(item, -1);
            if (i < rules.Count - 1) down.Click += (_, _) => MoveRule(item, +1);
            row.FindViewById<Button>(Resource.Id.rule_edit)!.Click += (_, _) => ShowRuleDialog(item);
            row.FindViewById<Button>(Resource.Id.rule_delete)!.Click += (_, _) => DeleteRule(item);

            _rulesList.AddView(row);
        }

        bool hasRules = rules.Count > 0;
        _rulesEmpty.Visibility = hasRules ? ViewStates.Gone : ViewStates.Visible;
        _rulesList.Visibility = hasRules ? ViewStates.Visible : ViewStates.Gone;
        _rulesFallbackHint.Visibility = hasRules ? ViewStates.Visible : ViewStates.Gone;
        _btnRulesCopy.Enabled = hasRules;
    }

    private bool SaveRules(List<ConnectionRule> rules)
    {
        var s = _runtime.Store.Settings;
        var previous = s.ConnectionRules;
        s.ConnectionRules = rules;
        if (!_runtime.SaveSettings(out var error))
        {
            s.ConnectionRules = previous;
            _runtime.AddEvent(Str(Resource.String.event_rule_save_failed, error));
            ShowMessage(Str(Resource.String.rule_save_failed));
            return false;
        }
        return true;
    }

    private void MoveRule(ConnectionRule rule, int delta)
    {
        var moved = ConnectionRuleSet.Move(_runtime.Store.Settings.ConnectionRules, rule.Id, delta);
        if (!SaveRules(moved)) return;
        RefreshRulesUi();
    }

    private void DeleteRule(ConnectionRule rule)
    {
        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Resource.String.rule_delete_title);
        builder.SetMessage(Str(Resource.String.rule_delete_message, DescribeRule(rule)));
        builder.SetPositiveButton(Resource.String.action_delete, (_, _) =>
        {
            var remaining = (_runtime.Store.Settings.ConnectionRules ?? new List<ConnectionRule>())
                .Where(r => r is not null && !string.Equals(r.Id, rule.Id, StringComparison.Ordinal))
                .ToList();
            string key = rule.CredentialKey;
            if (!SaveRules(remaining)) return;
            if (!string.IsNullOrWhiteSpace(key)) _runtime.Store.DeleteRulePassword(key);
            _runtime.AddEvent(Str(Resource.String.rule_deleted_event, DescribeRule(rule)));
            RefreshRulesUi();
        });
        builder.SetNegativeButton(Resource.String.action_cancel, (_, _) => { });
        builder.Show();
    }

    private void ShowRuleDialog(ConnectionRule? existing)
    {
        bool editing = existing is not null;
        ConnectionRule initial;
        if (existing is null)
        {
            var access = _runtime.Access.GetCurrentWithSsid();
            var profile = _runtime.Profiles.Resolve(access);
            initial = new ConnectionRule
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
        }
        else
        {
            initial = new ConnectionRule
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

        var view = LayoutInflater.From(this)!.Inflate(Resource.Layout.dialog_rule, null)!;
        var typeView = view.FindViewById<MaterialAutoCompleteTextView>(Resource.Id.rule_dialog_type)!;
        var ssidLayout = view.FindViewById<View>(Resource.Id.rule_dialog_ssid_layout)!;
        var ssidInput = view.FindViewById<EditText>(Resource.Id.rule_dialog_ssid)!;
        var accountInput = view.FindViewById<EditText>(Resource.Id.rule_dialog_account)!;
        var passwordInput = view.FindViewById<EditText>(Resource.Id.rule_dialog_password)!;
        var operatorView = view.FindViewById<MaterialAutoCompleteTextView>(Resource.Id.rule_dialog_operator)!;
        var enabledSwitch = view.FindViewById<MaterialSwitch>(Resource.Id.rule_dialog_enabled)!;
        var errorView = view.FindViewById<TextView>(Resource.Id.rule_dialog_error)!;

        int selectedType = (int)initial.MatchType;
        int operatorIndex = Array.IndexOf(SnnuRuntime.Operators, initial.Operator);
        if (operatorIndex < 0) operatorIndex = 1;
        int selectedOperator = operatorIndex;

        ssidInput.Text = initial.Ssid;
        accountInput.Text = initial.Account;
        passwordInput.Text = "";
        enabledSwitch.Checked = initial.Enabled;

        void UpdateSsidVisibility() =>
            ssidLayout.Visibility = selectedType == (int)ConnectionMatchType.WirelessSsid
                ? ViewStates.Visible : ViewStates.Gone;

        BindDropdown(typeView, RuleTypeLabels, selectedType, i =>
        {
            selectedType = i;
            UpdateSsidVisibility();
            if (i == (int)ConnectionMatchType.WirelessSsid)
                EnsureSsidPermission();
        });
        BindDropdown(operatorView, SnnuRuntime.Operators.Select(op => Str(SnnuRuntime.OperatorNameRes(op))).ToArray(), operatorIndex, i =>
        {
            selectedOperator = i;
        });
        UpdateSsidVisibility();

        void ShowError(string message)
        {
            errorView.Text = message;
            errorView.Visibility = ViewStates.Visible;
        }

        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(editing ? Resource.String.rule_dialog_title_edit : Resource.String.rule_dialog_title_add);
        builder.SetView(view);
        builder.SetPositiveButton(Resource.String.action_save, (_, _) => { });
        builder.SetNegativeButton(Resource.String.action_cancel, (_, _) => { });
        var dialog = builder.Create();
        dialog.Show();

        dialog.GetButton((int)DialogButtonType.Positive)?.SetOnClickListener(new DelegateClickListener(() =>
        {
            errorView.Visibility = ViewStates.Gone;
            var rules = _runtime.Store.Settings.ConnectionRules ?? new List<ConnectionRule>();

            var candidate = new ConnectionRule
            {
                Id = initial.Id,
                MatchType = (ConnectionMatchType)Math.Clamp(selectedType, 0, 2),
                Ssid = (ConnectionMatchType)Math.Clamp(selectedType, 0, 2) == ConnectionMatchType.WirelessSsid
                    ? (ssidInput.Text ?? "").Trim()
                    : "",
                Account = (accountInput.Text ?? "").Trim(),
                Operator = SnnuRuntime.Operators[Math.Clamp(selectedOperator, 0, SnnuRuntime.Operators.Length - 1)],
                Enabled = enabledSwitch.Checked,
                PasswordRef = initial.PasswordRef
            };

            if (!editing && rules.Count >= ConnectionRuleSet.MaxRules)
            {
                ShowError(Str(Resource.String.rule_error_max, ConnectionRuleSet.MaxRules));
                return;
            }

            var others = rules
                .Where(r => r is not null && !string.Equals(r.Id, candidate.Id, StringComparison.Ordinal))
                .ToList();
            var error = ConnectionRuleSet.Validate(candidate, others);
            if (error is not null)
            {
                ShowError(error);
                return;
            }

            string password = passwordInput.Text ?? "";
            if (!editing && password.Length == 0)
            {
                ShowError(Str(Resource.String.rule_error_password_required));
                return;
            }

            string key = candidate.CredentialKey;
            string previousPassword = _runtime.Store.LoadRulePassword(key);
            if (password.Length > 0 && !_runtime.Store.SaveRulePassword(key, password))
            {
                ShowError(Str(Resource.String.rule_error_password_save));
                return;
            }

            var next = new List<ConnectionRule>(rules.Count + 1);
            bool replaced = false;
            foreach (var r in rules)
            {
                if (r is null) continue;
                if (string.Equals(r.Id, candidate.Id, StringComparison.Ordinal))
                {
                    next.Add(candidate);
                    replaced = true;
                }
                else
                {
                    next.Add(r);
                }
            }
            if (!replaced) next.Add(candidate);

            if (!SaveRules(next))
            {
                if (password.Length > 0)
                    _runtime.Store.SaveRulePassword(key, previousPassword);
                ShowError(Str(Resource.String.rule_error_save_retry));
                return;
            }

            _runtime.AddEvent(Str(editing
                ? Resource.String.rule_edited_event
                : Resource.String.rule_added_event, DescribeRule(candidate)));
            dialog.Dismiss();
            RefreshRulesUi();
            if (candidate.Enabled && candidate.MatchType == ConnectionMatchType.WirelessSsid)
                EnsureSsidPermission();
        }));
    }

    private void CopyRules()
    {
        var rules = (_runtime.Store.Settings.ConnectionRules ?? new List<ConnectionRule>())
            .Where(r => r is not null).ToList();
        if (rules.Count == 0) return;

        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Resource.String.rule_copy_dialog_title);
        builder.SetMessage(Str(Resource.String.rule_copy_dialog_message, rules.Count));
        builder.SetPositiveButton(Resource.String.rule_copy_with_password, (_, _) => CopyRulesCore(rules, includePassword: true));
        builder.SetNeutralButton(Resource.String.rule_copy_without_password, (_, _) => CopyRulesCore(rules, includePassword: false));
        builder.SetNegativeButton(Resource.String.action_cancel, (_, _) => { });
        builder.Show();
    }

    private void CopyRulesCore(List<ConnectionRule> rules, bool includePassword)
    {
        try
        {
            string token = ConnectionRuleSync.Export(rules, _runtime.Store.LoadRulePassword, includePassword);
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            if (clipboard is null) return;
            clipboard.PrimaryClip = ClipData.NewPlainText(Str(Resource.String.clipboard_rule_label), token);
            string suffix = Str(includePassword
                ? Resource.String.rule_copied_with_password_suffix
                : Resource.String.rule_copied_without_password_suffix);
            string message = Str(Resource.String.rule_copied_message, rules.Count, suffix);
            _runtime.AddEvent(message);
            ShowMessage(message);
        }
        catch (Exception ex)
        {
            _runtime.AddEvent(Str(Resource.String.event_rule_copy_failed, ex.Message));
        }
    }

    private void PasteRules()
    {
        string initialText = "";
        try
        {
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            string? clip = clipboard?.PrimaryClip?.GetItemAt(0)?.Text?.Trim();
            if (!string.IsNullOrEmpty(clip) && (clip.StartsWith(ConnectionRuleSync.Prefix, StringComparison.OrdinalIgnoreCase) || clip.StartsWith('{')))
                initialText = clip;
        }
        catch (Exception) { }

        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(24), Dp(8), Dp(24), Dp(4));

        var input = new EditText(this)
        {
            Text = initialText,
            Hint = Str(Resource.String.rule_paste_hint, ConnectionRuleSync.Prefix)
        };
        input.SetSingleLine(false);
        input.SetMinLines(3);
        input.SetMaxLines(7);
        input.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextFlagMultiLine;

        var replaceSwitch = new MaterialSwitch(this)
        {
            Text = Str(Resource.String.rule_paste_replace_label),
            Checked = false
        };
        var replaceLayoutParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(8)
        };

        panel.AddView(input, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        panel.AddView(replaceSwitch, replaceLayoutParams);

        var builder = new MaterialAlertDialogBuilder(this);
        builder.SetTitle(Resource.String.rule_paste_dialog_title);
        builder.SetView(panel);
        builder.SetPositiveButton(Resource.String.action_sync, (_, _) => { });
        builder.SetNegativeButton(Resource.String.action_cancel, (_, _) => { });
        var dialog = builder.Create();
        dialog.Show();

        dialog.GetButton((int)DialogButtonType.Positive)?.SetOnClickListener(new DelegateClickListener(() =>
        {
            var parsed = ConnectionRuleSync.Parse(input.Text);
            if (!parsed.Success)
            {
                ShowMessage(parsed.Error ?? Str(Resource.String.rule_paste_invalid));
                return;
            }

            var mode = replaceSwitch.Checked ? RuleSyncMode.Replace : RuleSyncMode.Merge;
            var merged = ConnectionRuleSync.Merge(_runtime.Store.Settings.ConnectionRules, parsed.Entries, mode);

            var rollback = new List<(string Key, string Password)>();
            foreach (var pair in merged.PasswordsToSave)
            {
                string previous = _runtime.Store.LoadRulePassword(pair.Key);
                rollback.Add((pair.Key, previous));
                if (!_runtime.Store.SaveRulePassword(pair.Key, pair.Value))
                {
                    foreach (var item in rollback) _runtime.Store.SaveRulePassword(item.Key, item.Password);
                    ShowMessage(Str(Resource.String.rule_error_password_save));
                    return;
                }
            }

            if (!SaveRules(merged.Rules))
            {
                foreach (var item in rollback) _runtime.Store.SaveRulePassword(item.Key, item.Password);
                return;
            }

            foreach (var key in merged.CredentialKeysToDelete)
            {
                if (!string.IsNullOrWhiteSpace(key)) _runtime.Store.DeleteRulePassword(key);
            }

            string summary = mode == RuleSyncMode.Replace
                ? Str(Resource.String.rule_paste_sync_replace, merged.AddedCount)
                : Str(Resource.String.rule_paste_sync_merge, merged.AddedCount, merged.UpdatedCount);
            if (merged.SkippedCount > 0)
                summary += Str(Resource.String.rule_paste_skipped_suffix, merged.SkippedCount);
            if (parsed.Warnings.Count > 0)
                summary += Str(Resource.String.rule_paste_warning_suffix, parsed.Warnings.Count);
            _runtime.AddEvent(summary);
            ShowMessage(summary);
            dialog.Dismiss();
            RefreshRulesUi();
        }));
    }

    // ────────────────────────── 关于 ──────────────────────────

    private void BindAbout()
    {
        _aboutVersion = FindViewById<TextView>(Resource.Id.about_version)!;
        try
        {
            var info = PackageManager?.GetPackageInfo(PackageName!, 0);
            string version = info?.VersionName ?? "";
            _aboutVersion.Text = version.Length > 0
                ? Str(Resource.String.about_version_format, version)
                : Str(Resource.String.about_version_unknown);
        }
        catch (Exception)
        {
            _aboutVersion.Text = Str(Resource.String.about_version_unknown);
        }

        BindClick(Resource.Id.about_portal_row, () => OpenUrl("http://202.117.144.205/"));
        BindClick(Resource.Id.about_license, () =>
            OpenUrl("https://github.com/mzh2077/SNNUAutoLogin-GUI/blob/main/LICENSE"));
        BindClick(Resource.Id.btn_github, () =>
            OpenUrl("https://github.com/mzh2077/SNNUAutoLogin-GUI"));
        BindClick(Resource.Id.btn_gitee, () =>
            OpenUrl("https://gitee.com/marike_86/SNNUAutoLogin-GUI"));
        BindClick(Resource.Id.btn_issues_github, () =>
            OpenUrl("https://github.com/mzh2077/SNNUAutoLogin-GUI/issues"));
        BindClick(Resource.Id.btn_issues_gitee, () =>
            OpenUrl("https://gitee.com/marike_86/SNNUAutoLogin-GUI/issues"));
    }

    private void BindClick(int viewId, Action action)
    {
        var view = FindViewById<View>(viewId);
        if (view is not null) view.Click += (_, _) => action();
    }

    private void OpenUrl(string url)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, Android.Net.Uri.Parse(url));
            StartActivity(intent);
        }
        catch (Exception ex)
        {
            ShowMessage(Str(Resource.String.about_open_link_failed, ex.Message));
        }
    }

    // ────────────────────────── 下拉与通用辅助 ──────────────────────────

    private void BindDropdown(AutoCompleteTextView view, string[] labels, int selected, Action<int> onSelected)
    {
        view.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleDropDownItem1Line, labels);
        int index = Math.Clamp(selected, 0, labels.Length - 1);
        view.SetText(labels[index], false);
        view.Click += (_, _) =>
        {
            try { view.ShowDropDown(); } catch (Exception) { }
        };
        view.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= labels.Length) return;
            view.SetText(labels[e.Position], false);
            onSelected(e.Position);
        };
    }

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

}
