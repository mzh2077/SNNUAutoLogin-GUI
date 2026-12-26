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
    // ────────────────────────── 运行日志交互 ──────────────────────────

    /// <summary>复制给开发者看的这一份：时间 + 一句人话 + 重复次数。</summary>
    private void CopyEventLog()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in Events)
        {
            sb.Append(e.Time).Append("  ").Append(e.Text);
            if (e.Count > 1) sb.Append("（×").Append(e.Count).Append('）');
            sb.AppendLine();
        }

        if (sb.Length == 0) sb.AppendLine("（暂无事件）");
        CopyToClipboard(sb.ToString());
    }

    private void CopyRawLog()
        => CopyToClipboard(GetRawLogText());

    private string GetRawLogText()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in _rt.RawLogSnapshot) sb.Append(e.Time).Append("  ").AppendLine(e.Text);
        if (sb.Length == 0) sb.AppendLine("（暂无日志）");
        return sb.ToString();
    }

    private void CopyToClipboard(string text, string successLog = "日志已复制到剪贴板")
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            _rt.AddLog(successLog);
        }
        catch (Exception ex)
        {
            _rt.AddLog($"复制失败：{ex.Message}");
        }
    }

    private async Task ClearEventLogAsync()
    {
        if (Events.Count == 0) return;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空运行日志？",
            Content = "只清空这里显示的事件，不影响账号和设置。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        Events.Clear();
        Logs.Clear();
        _rt.ClearLogs();
        UpdateLogBadge();
        LogEmptyText.Visibility = Visibility.Visible;
    }

    // ────────────────────────── 日志提炼 ──────────────────────────

    /// <summary>
    /// 把一行内部日志翻译成一句人话；返回 null 表示这条只进原始日志，不往界面上放。
    /// 界面上只留「登录成功 / 掉线重连 / 失败原因 / 验证码 / 网络变化」这几类，
    /// 「守卫状态」「巡检」这种词对普通学生没有意义。
    /// </summary>
    private static string? DescribeEvent(string raw)
    {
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
    private void RecordEvent(LogEntry raw)
    {
        if (DescribeEvent(raw.Text) is not { } text) return;

        if (Events.Count > 0 && Events[^1].Text == text
            && DateTime.Now - Events[^1].At < TimeSpan.FromMinutes(10))
        {
            var last = Events[^1];
            last.Count++;
            last.Time = raw.Time;
            UpdateLogBadge();
            return;
        }

        Events.Add(new UiLog { At = DateTime.Now, Time = raw.Time, Text = text });

        while (Events.Count > MaxEvents) Events.RemoveAt(0);
        UpdateLogBadge();
    }

    private void UpdateLogBadge()
    {
        if (!_uiBuilt) return;
        LogBadge.Text = Events.Count == 0 ? "暂无" : $"{Events.Count} 条";
        LogEmptyText.Visibility = Events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRuntimeSettings()
    {
        if (!_uiBuilt) return;
        LoadSettingsToUi();
        RefreshDeviceSummary();
    }

    private void ScrollLogToEnd()
    {
        if (_logScrollQueued) return;
        _logScrollQueued = true;

        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _logScrollQueued = false;
            if (!_uiBuilt) return;
            try
            {
                if (LogScroll?.ScrollableHeight > 0)
                    LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
                if (RawLogScroll?.ScrollableHeight > 0)
                    RawLogScroll.ChangeView(null, RawLogScroll.ScrollableHeight, null, true);
            }
            catch { }
        }))
        {
            _logScrollQueued = false;
        }
    }
}
