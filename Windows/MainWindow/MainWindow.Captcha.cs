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

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WinUI Window lifetime is framework-managed; _closeHook, _deviceActions, and _edgeDock are disposed in OnClosed.")]
public sealed partial class MainWindow
{
    // ────────────────────────── 验证码 ──────────────────────────

    private void OnCaptchaChanged()
    {
        if (!_uiBuilt) return;
        _ = SyncCaptchaAsync();
    }

    private async Task SyncCaptchaAsync(Func<byte[], Task<BitmapImage?>>? loadImage = null)
    {
        if (!_uiBuilt) return;

        var root = Root;
        int imageVersion = ++_captchaImageVersion;

        CaptchaSubmitBtn.IsEnabled = true;
        var captcha = _rt.Coordinator.PendingCaptcha;

        if (captcha is null)
        {
            Fx.Conceal(CaptchaPanel, Fx.FastMs);
            CaptchaPic.Source = null;
            return;
        }

        // 验证码面板长在主页的状态卡里。用户这时候如果在别的页，得先把人带回主页，
        // 否则面板在看不见的地方亮起来，登录就卡在那儿了。
        if (_page != NavPage.Home)
        {
            Navigate(NavPage.Home);
            DispatcherQueue.TryEnqueue(() =>
            {
                try { CaptchaPanel.StartBringIntoView(); } catch { }
            });
        }

        Fx.Reveal(CaptchaPanel);
        CaptchaHint.Text = string.IsNullOrWhiteSpace(captcha.Hint) ? "按图输入后按回车" : captcha.Hint;

        var bitmap = await (loadImage ?? LoadCaptchaImageAsync)(captcha.Bytes);
        // Decoding yields to the UI thread: closing to tray can release this entire tree.
        if (!_uiBuilt || !ReferenceEquals(root, Root) || imageVersion != _captchaImageVersion) return;
        CaptchaPic.Source = bitmap;

        CaptchaBox.Text = "";
        CaptchaBox.Focus(FocusState.Programmatic);
    }

    private int _captchaImageVersion;

    private static async Task<BitmapImage?> LoadCaptchaImageAsync(byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private async Task SubmitCaptchaAsync()
    {
        if (!_uiBuilt || _rt.Exiting) return;
        var root = Root;
        var code = CaptchaBox.Text.Trim();
        if (code.Length == 0)
        {
            CaptchaHint.Text = "还没填验证码";
            CaptchaBox.Focus(FocusState.Programmatic);
            return;
        }

        CaptchaSubmitBtn.IsEnabled = false;
        try
        {
            PersistToStore();
            await _rt.Coordinator.SubmitCaptchaAsync(code);
        }
        finally
        {
            if (_uiBuilt && ReferenceEquals(root, Root)) CaptchaSubmitBtn.IsEnabled = true;
        }
    }

    private async void OnSwitchOutletClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_uiBuilt || _rt.Exiting) return;
            var options = Enum.GetValues<Operator>();
            var picker = new ComboBox
            {
                Style = (Style)Root.Resources["RowInputStyle"],
                ItemsSource = options.Select(OperatorName).ToArray(),
                SelectedIndex = Array.IndexOf(options, ResolveDisplayedOperator(_rt.State, _rt.LastResult))
            };
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "切换出口",
                Content = new StackPanel { Spacing = 12, Children =
                    { new TextBlock { Text = "断开本机连接，并使用所选出口重新登录。本次选择优先于连接规则。", TextWrapping = TextWrapping.Wrap }, picker } },
                PrimaryButtonText = "断开并重新登录",
                CloseButtonText = "取消"
            };
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && picker.SelectedIndex >= 0)
                await ConnectToOutletAsync(options[picker.SelectedIndex]);
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("SWITCH-OUTLET " + ex);
        }
    }

    private Task ConnectToOutletAsync(Operator outlet) => OnConnectClicked(outlet);

    private async Task OnConnectClicked(Operator? outlet = null)
    {
        // 未接入校园网时主按钮是「重新检测」，走检测而不是提交登录
        if (!_uiBuilt || _rt.Exiting) return;
        if (_rt.PortalDown && outlet is null)
        {
            await OnRefreshClicked();
            return;
        }

        bool reconnect = _rt.State == ConnState.Online;
        PersistToStore();

        var profile = _rt.Profiles.Resolve();
        if (string.IsNullOrWhiteSpace(profile.Account))
        {
            _rt.AddLog("请先填写学号");
            StatusNotice.Text = "请先填写学号后再连接";
            StatusNotice.Visibility = Visibility.Visible;
            Navigate(NavPage.Settings);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_uiBuilt) try { AccountBox.Focus(FocusState.Programmatic); } catch { }
            });
            return;
        }

        if (string.IsNullOrEmpty(profile.Password))
        {
            _rt.AddLog("请先填写密码");
            StatusNotice.Text = "请先填写密码后再连接";
            StatusNotice.Visibility = Visibility.Visible;
            Navigate(NavPage.Settings);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_uiBuilt) try { PwdBox.Focus(FocusState.Programmatic); } catch { }
            });
            return;
        }

        ConnectBtn.IsEnabled = false;
        _manualConnecting = true;
        _requestedOperator = outlet;
        try
        {
            await _rt.Coordinator.ManualConnectAsync(switchOutlet: outlet, reconnect: reconnect);
            if (reconnect || outlet is not null || _rt.Coordinator.State == ConnState.Online) _rt.Devices.Invalidate();
            if (_rt.Coordinator.State == ConnState.Online) await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            _rt.AddLog("登录操作失败：" + ex.Message);
            _rt.AddDiagnostic(ex.ToString());
        }
        finally
        {
            _manualConnecting = false;
            _requestedOperator = null;
            if (_uiBuilt) ConnectBtn.IsEnabled = true;
        }
    }

    private void OnRefreshMenuClicked(object sender, RoutedEventArgs e) =>
        Safe.FireAndForget(OnRefreshClicked, ex => _rt.AddDiagnostic("REFRESH-MENU " + ex), "MainWindow.RefreshMenu");

    /// <summary>密码小眼睛：切换明文/密文，图标跟着换。</summary>
    private void OnPwdRevealClicked(object sender, RoutedEventArgs e)
    {
        bool reveal = PwdBox.PasswordRevealMode == PasswordRevealMode.Hidden;
        PwdBox.PasswordRevealMode = reveal ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
        // View（E890）/ Hide（ED1A）一对，线条粗细与其它 Segoe Fluent Icons 一致
        PwdRevealIcon.Glyph = reveal ? "\uED1A" : "\uE890";
        ToolTipService.SetToolTip(PwdRevealBtn, reveal ? "隐藏密码" : "显示密码");
    }

    private async Task OnRefreshClicked()
    {
        if (!_uiBuilt) return;

        RefreshItem.IsEnabled = false;
        StatusNotice.Visibility = Visibility.Collapsed;

        try
        {
            var message = await _rt.Coordinator.RefreshStatusAsync();
            if (_rt.Exiting || !_uiBuilt) return;
            if (message is null) return;

            StatusNotice.Text = message;
            StatusNotice.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            if (_rt.Exiting || !_uiBuilt) return;
            StatusNotice.Text = $"刷新失败：{ex.Message}";
            StatusNotice.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_uiBuilt) RefreshItem.IsEnabled = true;
        }
    }

    private static string OperatorName(Operator op) => op switch
    {
        Operator.Mobile => "中国移动",
        Operator.Unicom => "中国联通",
        Operator.Telecom => "中国电信",
        _ => "校园网直连"
    };
}
