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
    // ────────────────────────── 同时在线设备监测 ──────────────────────────

    /// <summary>守卫状态变化（后台线程触发，切回 UI 线程刷新卡片）。</summary>
    private void OnGuardChanged(DeviceGuardStatus status)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!_uiBuilt || _windowClosed) return;

                _guardStatusSeen = true;

                // 状态行只说「上次检测」这一件事，检测前不摆「在线 0 台」这种误导数字
                DeviceGuardStateText.Text = status.LastProbeAt is null
                    ? "尚未检测"
                    : $"{status.LastProbeAt:HH:mm} · {(status.LastProbeOk == true ? "网络正常" : "网络不通")}";

                SetGuardDetail(status.LastMessage);

                RefreshRulesUi(onlyIfChanged: true);
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("GUARD-UI " + ex);
            }
        });
    }

    /// <summary>
    /// 守卫的内部提示（“获取在线设备失败，本轮跳过（连接超时）”）不进界面，
    /// 换成一句用户能看懂的话；其余状态原样放展开区最后一行。
    /// </summary>
    private void SetGuardDetail(string? raw)
    {
        if (!_uiBuilt) return;

        if (string.IsNullOrWhiteSpace(raw))
        {
            DeviceGuardLastText.Text = "";
            DeviceGuardLastText.Visibility = Visibility.Collapsed;
            return;
        }

        DeviceGuardLastText.Text = raw.Contains("获取在线设备失败", StringComparison.Ordinal)
            ? "暂时无法获取设备信息，稍后会自动重试"
            : raw;
        DeviceGuardLastText.Visibility = Visibility.Visible;
    }

    /// <summary>「立即检测一次」：只探测，不处置。</summary>
    private void OnGuardProbeNowClicked(object sender, RoutedEventArgs e) => _ = ProbeNowAsync();

    private async Task ProbeNowAsync()
    {
        if (!_uiBuilt) return;
        var root = Root;
        DeviceGuardProbeNowBtn.IsEnabled = false;
        DeviceGuardStateText.Text = "正在检测…";
        SetGuardDetail(null);

        try
        {
            UpdateGuardProbeSettings();
            var result = await _rt.Guard.ProbeNowAsync();
            if (!_uiBuilt || !ReferenceEquals(root, Root)) return;
            DeviceGuardStateText.Text = result.Success ? "网络正常" : "网络不通";
            SetGuardDetail(result.Detail);
        }
        catch (Exception ex)
        {
            if (!_uiBuilt || !ReferenceEquals(root, Root)) return;
            DeviceGuardStateText.Text = "检测失败";
            SetGuardDetail(ex.Message);
        }
        finally
        {
            if (_uiBuilt && ReferenceEquals(root, Root))
            {
                DeviceGuardProbeNowBtn.IsEnabled = true;
                UpdateGuardUiEnabledState();
            }
        }
    }

    // ────────────────────────── 在线设备 ──────────────────────────

    /// <summary>在线设备列表。门户在线控制页里的设备表格。</summary>
    private void OnDeviceListChanged()
    {
        if (!_uiBuilt) return;
        RenderDeviceList(_rt.Devices);
    }

    private void RenderDeviceList(DeviceManager dm)
    {
        if (!_uiBuilt) return;

        DeviceList.ItemsSource = dm.Devices;

        // 读取中只在标题行转一个小环，内容区不写「正在读取…」，
        // 免得文字出现又消失把卡片撑高一次。
        bool loading = dm.State == DeviceListState.Loading;
        DeviceSummaryRing.IsActive = loading;
        DeviceSummaryRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;

        DeviceSummary.Text = DescribeDevices(dm.State, dm.Devices.Count,
            _rt.Store.Settings.DeviceGuardEnabled, _rt.Store.Settings.DeviceGuardThreshold);
        DeviceRefreshBtn.IsEnabled = dm.State != DeviceListState.Loading;
        DeviceEmptyText.Visibility = !loading && dm.Devices.Count == 0 && dm.State != DeviceListState.Failed
            ? Visibility.Visible : Visibility.Collapsed;
        DeviceEmptyText.Text = dm.State switch
        {
            DeviceListState.Loading => "正在从认证门户读取在线设备…",
            DeviceListState.Ready => "认证门户当前没有返回在线设备。",
            _ => "尚未读取，点击刷新查看在线设备。"
        };

        bool failed = dm.State == DeviceListState.Failed || !string.IsNullOrEmpty(dm.Error);
        DeviceErrorRow.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed)
        {
            DeviceErrorText.Text = "设备读取失败：" + dm.Error;
            DeviceErrorText.Visibility = Visibility.Visible;
        }
    }

    private void OnDeviceCardExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        // 自检环境全程不联网：展开设备卡不再顺手去读真实门户（替身由自检自己注入）。
        if (!_uiBuilt || _rt.IsUiTest) return;
        if (_rt.Devices.State is DeviceListState.Idle or DeviceListState.Failed) _ = RefreshDevicesAsync();
    }

    private async Task OnDeviceRefreshClicked()
    {
        await RefreshDevicesAsync();
    }

    private async void OnDevicesRefreshClicked(object sender, RoutedEventArgs e)
    {
        try { await RefreshDevicesAsync(); }
        catch (Exception ex) { _rt.AddDiagnostic("DEV-REFRESH " + ex); }
    }

    /// <summary>
    /// 拉一次在线设备列表。
    ///
    /// 端口取当前生效档案里的那个 —— 门户按线路分配接入端口，
    /// 所以这里不能写死，得跟着门户分配的结果走。
    /// </summary>
    private Task RefreshDevicesAsync(DeviceManager? source = null)
    {
        if (!_uiBuilt || _rt.Exiting) return Task.CompletedTask;
        if (_deviceRefreshTask is { IsCompleted: false })
        {
            _deviceRefreshAgain = true;
            return _deviceRefreshTask;
        }
        return _deviceRefreshTask = RefreshDevicesCoreAsync(source ?? _rt.Devices);
    }

    private async Task RefreshDevicesCoreAsync(DeviceManager source)
    {
        var root = Root;
        DeviceRefreshBtn.IsEnabled = false;

        try
        {
            do
            {
                _deviceRefreshAgain = false;
                if (!_rt.IsUiTest && await _rt.Ports.DiscoverAsync() is { } assigned)
                    _rt.Profiles.SetDiscoveredPort(assigned);
                await source.RefreshAsync(_rt.Profiles.Resolve().Port);
            } while (_deviceRefreshAgain && _uiBuilt && !_rt.Exiting);
            if (_uiBuilt && ReferenceEquals(root, Root)) RenderDeviceList(source);
        }
        catch (Exception ex)
        {
            _rt.AddLog("设备读取失败：" + ex.Message);
            _rt.AddDiagnostic(ex.ToString());
        }
        finally
        {
            if (_uiBuilt && ReferenceEquals(root, Root)) DeviceRefreshBtn.IsEnabled = true;
        }
    }

    /// <summary>下线别的设备（门户里的「强制下线」）。</summary>
    private async void OnDeviceOfflineClicked(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (!_uiBuilt) return;
        if ((sender as FrameworkElement)?.Tag is not OnlineDevice device) return;

        if (device.IsCurrent || !device.CanForceOffline)
        {
            _rt.AddLog("这是本机的连接，请用「更多 → 断开本机连接」");
            return;
        }

        var button = sender as Button;
        if (button is not null) button.IsEnabled = false;
        try
        {
            _rt.AddLog($"正在下线 {device.DisplayName}（{device.Ip}）…");
            var outcome = await _deviceActions.RunAsync(ct => _rt.Devices.TakeOfflineAsync(device, ct));
            ShowDeviceActionResult(outcome, $"{device.DisplayName} 已下线");
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("DEV-OFFLINE " + ex);
        }
        finally { if (button is not null && _uiBuilt) try { button.IsEnabled = true; } catch { } }
    }

    /// <summary>断开本机当前这条连接：收在「更多」里，且要二次确认。</summary>
    private async void OnDisconnectMenuClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_uiBuilt || _rt.State != ConnState.Online) return;

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "断开本机连接？",
                Content = "断开后校园网会马上掉线。开了「掉线自动重连」的话，稍后会自动连回来。",
                PrimaryButtonText = "断开",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

            _rt.AddLog("正在断开本机连接…");

            var outcome = await _deviceActions.RunAsync(ct => _rt.Devices.DisconnectSelfAsync(ct));
            ShowDeviceActionResult(outcome, "本机连接已断开");
            if (outcome == DeviceActionOutcome.Succeeded) _rt.Coordinator.RequestImmediateCheck();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("DISCONNECT " + ex);
        }
    }
}
