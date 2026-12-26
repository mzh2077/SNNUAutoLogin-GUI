using System;
using CommunityToolkit.Mvvm.ComponentModel;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

/// <summary>在线设备摘要与下线动作保护规则的纯逻辑 ViewModel。</summary>
public sealed partial class DeviceSummaryViewModel : ObservableObject
{
    private string _summaryText = "在线设备：尚未读取";

    public string SummaryText
    {
        get => _summaryText;
        set => SetProperty(ref _summaryText, value);
    }

    public static int ClampThreshold(string? typedText, double numericValue, int fallback)
    {
        if (int.TryParse(typedText, out int typed))
            return Math.Clamp(typed, 1, 50);
        return double.IsFinite(numericValue)
            ? (int)Math.Clamp(Math.Round(numericValue), 1, 50)
            : fallback;
    }

    public static string Describe(DeviceListState state, int count, bool enabled, int threshold)
    {
        if (state == DeviceListState.Idle) return "在线设备：尚未读取";
        if (count == 0) return state switch
        {
            DeviceListState.Loading => "在线设备：正在读取…",
            DeviceListState.Failed => "在线设备暂时读不到",
            _ => "在线设备：当前没有设备"
        };
        return enabled ? $"当前 {count} 台设备在线 · 守卫阈值 {threshold} 台" : $"当前 {count} 台设备在线";
    }

    public string Update(DeviceListState state, int count, bool enabled, int threshold)
    {
        SummaryText = Describe(state, count, enabled, threshold);
        return SummaryText;
    }

    public static bool CanForceOffline(OnlineDevice? device) =>
        device is not null && !device.IsCurrent && device.CanForceOffline;
}
