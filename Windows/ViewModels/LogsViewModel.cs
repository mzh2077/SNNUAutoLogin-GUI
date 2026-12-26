using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SNNUAutoLogin;

/// <summary>
/// 运行日志里的一条「事件」：已经翻译成人话，重复出现只加计数。
/// 原始日志仍然完整地躺在设置页的「原始调试日志」里。
/// </summary>
public sealed partial class UiLog : ObservableObject
{
    public DateTime At { get; init; }
    public string Text { get; init; } = "";

    private string _time = "";
    private int _count = 1;

    public string Time
    {
        get => _time;
        set => SetProperty(ref _time, value);
    }

    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, value))
                OnPropertyChanged(nameof(CountText));
        }
    }

    public string CountText => Count > 1 ? $"重复 {Count} 次" : "";
}

/// <summary>
/// 最近事件日志的纯逻辑 ViewModel，不依赖任何 WinUI 类型，可独立单元测试。
/// </summary>
public sealed partial class LogsViewModel : ObservableObject
{
    public const int MaxEvents = 12;
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(10);

    public ObservableCollection<UiLog> Events { get; } = new();

    public string BadgeText => Events.Count == 0 ? "暂无" : $"{Events.Count} 条";
    public bool IsEmpty => Events.Count == 0;

    /// <summary>
    /// 把一行内部日志翻译成一句人话；返回 null 表示这条只进原始日志，不往界面上放。
    /// 界面上只留「登录成功 / 掉线重连 / 失败原因 / 验证码 / 网络变化」这几类，
    /// 「守卫状态」「巡检」这种词对普通学生没有意义。
    /// </summary>
    public static string? DescribeEvent(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;

        if (raw.StartsWith("登录成功", StringComparison.Ordinal))
            return "已连接校园网";

        if (raw.StartsWith("检测到未认证", StringComparison.Ordinal))
            return "检测到掉线，正在自动重连";

        if (raw.StartsWith("登录失败：", StringComparison.Ordinal))
            return "登录失败：" + raw["登录失败：".Length..];

        if (raw.StartsWith("验证码未通过", StringComparison.Ordinal))
            return "验证码不对，请重新输入";

        if (raw.Contains("需要输入图片验证码", StringComparison.Ordinal)
            || raw.Contains("要求输入验证码", StringComparison.Ordinal)
            || raw.Contains("验证码已过期", StringComparison.Ordinal))
            return "需要输入验证码";

        if (raw.Contains("认证门户不可达", StringComparison.Ordinal))
            return "当前不在校园网，自动登录已暂停";

        if (raw.StartsWith("定时重新认证到期", StringComparison.Ordinal)
            || raw.StartsWith("收到重新认证请求", StringComparison.Ordinal))
            return "按计划重新认证";

        if (raw.StartsWith("本机连接已断开", StringComparison.Ordinal))
            return "已断开连接，稍后会自动重连";

        if (raw.StartsWith("断开原连接失败", StringComparison.Ordinal))
            return "断开旧连接失败，这次没有继续";

        if (raw.Contains("网络状态变化", StringComparison.Ordinal)
            || raw.Contains("网络已切换", StringComparison.Ordinal)
            || raw.Contains("网络发生变化", StringComparison.Ordinal))
            return "网络发生变化，正在重新认证";

        if (raw.StartsWith("刷新失败", StringComparison.Ordinal)
            || raw.StartsWith("刷新超时", StringComparison.Ordinal))
            return "刷新状态失败，请稍后再试";

        return null;
    }

    /// <summary>收一条事件；同一句话在 10 分钟内重复出现就归并计数。</summary>
    public bool RecordEvent(string time, string rawText, DateTime? now = null)
    {
        if (DescribeEvent(rawText) is not { } text) return false;
        DateTime timestamp = now ?? DateTime.Now;

        if (Events.Count > 0 && Events[^1].Text == text
            && timestamp - Events[^1].At < DedupeWindow)
        {
            var last = Events[^1];
            last.Count++;
            last.Time = time;
            NotifySummaryChanged();
            return true;
        }

        Events.Add(new UiLog { At = timestamp, Time = time, Text = text });
        while (Events.Count > MaxEvents) Events.RemoveAt(0);
        NotifySummaryChanged();
        return true;
    }

    public void Clear()
    {
        Events.Clear();
        NotifySummaryChanged();
    }

    public string FormatEventLog()
    {
        var sb = new StringBuilder();
        foreach (var e in Events)
        {
            sb.Append(e.Time).Append("  ").Append(e.Text);
            if (e.Count > 1) sb.Append("（×").Append(e.Count).Append('）');
            sb.AppendLine();
        }

        if (sb.Length == 0) sb.AppendLine("（暂无事件）");
        return sb.ToString();
    }

    public static string FormatRawLog(IEnumerable<(string Time, string Text)> entries)
    {
        var sb = new StringBuilder();
        foreach (var (time, text) in entries)
            sb.Append(time).Append("  ").AppendLine(text);
        if (sb.Length == 0) sb.AppendLine("（暂无日志）");
        return sb.ToString();
    }

    public void NotifySummaryChanged()
    {
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(IsEmpty));
    }
}
