using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

public sealed partial class MainWindow
{
    // ────────────────────────── 断网自动换 Wi-Fi ──────────────────────────

    private int ReadWifiFailoverRounds()
    {
        double raw = double.TryParse(WifiFailoverRoundsBox.Text, out double parsed)
            ? parsed
            : WifiFailoverRoundsBox.Value;
        if (!double.IsFinite(raw))
            return WifiFailoverService.NormalizeRounds(_rt.Store.Settings.WifiFailoverRounds);
        return Math.Clamp((int)Math.Round(raw), WifiFailoverService.MinRounds, WifiFailoverService.MaxRounds);
    }

    private int ReadWifiFailoverCooldownMinutes()
    {
        double raw = double.TryParse(WifiFailoverCooldownBox.Text, out double parsed)
            ? parsed
            : WifiFailoverCooldownBox.Value;
        if (!double.IsFinite(raw))
            return WifiFailoverService.NormalizeCooldownMinutes(_rt.Store.Settings.WifiFailoverCooldownMinutes);
        return Math.Clamp((int)Math.Round(raw), WifiFailoverService.MinCooldownMinutes, WifiFailoverService.MaxCooldownMinutes);
    }

    private int ReadWifiFailoverSettleTimeoutSeconds()
    {
        double raw = double.TryParse(WifiFailoverSettleTimeoutBox.Text, out double parsed)
            ? parsed
            : WifiFailoverSettleTimeoutBox.Value;
        if (!double.IsFinite(raw))
            return WifiFailoverService.NormalizeSettleTimeoutSeconds(_rt.Store.Settings.WifiFailoverSettleTimeoutSeconds);
        return Math.Clamp((int)Math.Round(raw), WifiFailoverService.MinSettleTimeoutSeconds, WifiFailoverService.MaxSettleTimeoutSeconds);
    }

    private void UpdateWifiFailoverUiState()
    {
        if (!_uiBuilt) return;

        int eligible = WifiFailoverPlanner.CountEligibleRules(_rt.Store.Settings.ConnectionRules);
        bool canEnable = eligible >= 2;

        if (!canEnable && WifiFailoverSwitch.IsOn)
        {
            bool prevReady = _uiReady;
            _uiReady = false;
            WifiFailoverSwitch.IsOn = false;
            _rt.Store.Settings.WifiFailoverEnabled = false;
            _uiReady = prevReady;
            if (_uiReady)
            {
                ScheduleSave();
                _rt.Engine.OnSettingsSaved();
            }
        }

        WifiFailoverSwitch.IsEnabled = canEnable;
        bool on = WifiFailoverSwitch.IsOn;
        WifiFailoverRows.Visibility = on || !canEnable ? Visibility.Visible : Visibility.Collapsed;
        WifiFailoverRuleHint.Visibility = canEnable ? Visibility.Collapsed : Visibility.Visible;
        WifiFailoverRuleHint.Text = $"当前有 {eligible} 条启用的「无线（指定 SSID）」规则，至少需要 2 条才能开启";
        SetExpanderExpandable(WifiFailoverCard, on);
        WifiFailoverStateLabel.Text = on ? "开" : "关";
    }

    private void OnWifiFailoverChanged(WifiFailoverStatus status)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!_uiBuilt || _windowClosed) return;

                WifiFailoverStatusText.Text = status.State switch
                {
                    WifiFailoverState.Watching => string.IsNullOrWhiteSpace(status.LastMessage) ? "监视中" : status.LastMessage,
                    WifiFailoverState.Switching => string.IsNullOrWhiteSpace(status.LastMessage) ? "正在切换 Wi-Fi…" : status.LastMessage,
                    WifiFailoverState.Settling => string.IsNullOrWhiteSpace(status.LastMessage) ? "正在认证并检测外网…" : status.LastMessage,
                    WifiFailoverState.Cooldown => string.IsNullOrWhiteSpace(status.LastMessage) ? "冷却中" : status.LastMessage,
                    WifiFailoverState.Recovered => string.IsNullOrWhiteSpace(status.LastMessage) ? "已恢复上线" : status.LastMessage,
                    _ => string.IsNullOrWhiteSpace(status.LastMessage) ? "已关闭" : status.LastMessage
                };
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("FAILOVER-UI " + ex);
            }
        });
    }

    private void OnWifiFailoverExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (!_uiBuilt || WifiFailoverSwitch.IsOn) return;
        sender.IsExpanded = false;
    }

    private void UpdateWifiFailoverSettings()
    {
        if (!_uiReady || !_uiBuilt) return;
        var s = _rt.Store.Settings;
        s.WifiFailoverEnabled = WifiFailoverSwitch.IsOn;
        s.WifiFailoverRounds = ReadWifiFailoverRounds();
        s.WifiFailoverCooldownMinutes = ReadWifiFailoverCooldownMinutes();
        s.WifiFailoverSettleTimeoutSeconds = ReadWifiFailoverSettleTimeoutSeconds();
        s.WifiFailoverKeepFallback = WifiFailoverKeepFallbackSwitch.IsOn;
        ScheduleSave();
        _rt.Engine.OnSettingsSaved();
    }
}
