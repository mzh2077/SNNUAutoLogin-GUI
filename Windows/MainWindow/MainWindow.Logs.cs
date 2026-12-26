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
    private void CopyEventLog() => CopyToClipboard(_logsVm.FormatEventLog());

    private void CopyRawLog()
        => CopyToClipboard(GetRawLogText());

    private string GetRawLogText() =>
        LogsViewModel.FormatRawLog(_rt.RawLogSnapshot.Select(e => (e.Time, e.Text)));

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

        _logsVm.Clear();
        Logs.Clear();
        _rt.ClearLogs();
        UpdateLogBadge();
    }

    // ────────────────────────── 日志提炼 ──────────────────────────

    private static string? DescribeEvent(string raw) => LogsViewModel.DescribeEvent(raw);

    /// <summary>收一条事件；同一句话在 10 分钟内重复出现就归并计数。</summary>
    private void RecordEvent(LogEntry raw)
    {
        if (_logsVm.RecordEvent(raw.Time, raw.Text))
            UpdateLogBadge();
    }

    private void UpdateLogBadge()
    {
        if (!_uiBuilt) return;
        LogBadge.Text = _logsVm.BadgeText;
        LogEmptyText.Visibility = _logsVm.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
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
