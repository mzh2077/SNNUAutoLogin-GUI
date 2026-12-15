using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SNNUAutoLogin.Services;
using Windows.UI;

namespace SNNUAutoLogin;

/// <summary>
/// 开发期自检钩子：出图、托盘生命周期、内存下沉验证。
/// 全部靠命令行参数触发，发布版里不参与正常流程。
/// </summary>
public sealed partial class MainWindow
{
    private bool _hooksRan;

    /// <summary>--demo-data 出图期间冻结真实状态，避免真实学号/出口被拍进截图。</summary>
    private bool _demoFrozen;

    private DeviceManager? _demoDevices;

    /// <summary>导航诊断：把每一步追加到 %TEMP%\snnu_nav.txt（出问题时看断在哪）。</summary>
    internal static void NavTrace(string s)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_nav.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {s}\n");
        }
        catch { }
    }

    internal void RunStartupHooks()
    {
        if (_hooksRan) return;
        _hooksRan = true;

        var argv = Environment.GetCommandLineArgs();

        // 自检：把一张假验证码塞进来，检查面板布局与交互（配合 --snapshot 出图）
        if (argv.AsSpan().Contains("--captcha-demo")) Guard(RunCaptchaDemoAsync);

        // 自检：用 AutomationPeer.Invoke 走一遍「点导航项」的路径，定位点击闪退
        if (argv.AsSpan().Contains("--click-nav")) Guard(RunClickNavAsync);

        if (argv.AsSpan().Contains("--snapshot")) Guard(RunSnapshotAsync);
        else if (argv.AsSpan().Contains("--ui-test")) Guard(RunUiSelfTestAsync);
        else if (argv.AsSpan().Contains("--motion")) Guard(RunMotionTestAsync);
        else if (argv.AsSpan().Contains("--mem")) Guard(RunMemReportAsync);
        else if (argv.AsSpan().Contains("--lock-test")) Guard(RunLockKeepTestAsync);
        else if (argv.AsSpan().Contains("--test-close")) Guard(RunCloseTestAsync);
        else if (argv.AsSpan().Contains("--test-tray")) Guard(RunTrayFootprintTestAsync);
        else if (argv.AsSpan().Contains("--test-min")) Guard(RunMinimizeTestAsync);
        else if (argv.AsSpan().Contains("--test-exit")) Guard(RunExitWhileHiddenAsync);
    }

    /// <summary>开发钩子异常不能静默吞掉（fire-and-forget 的 async 方法默认会）。</summary>
    private void Guard(Func<Task> hook)
    {
        _ = Run();

        async Task Run()
        {
            try
            {
                await hook();
            }
            catch (Exception ex)
            {
                Trace("hook-failed: " + ex);
                try
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_hook_error.txt"),
                        ex.ToString());
                }
                catch { }
            }
        }
    }

    /// <summary>用 AutomationPeer 的 Invoke 走一遍导航项「点击」，把每一步写进 snnu_nav.txt。</summary>
    private async Task RunClickNavAsync()
    {
        await Task.Delay(2200);
        NavTrace("== click-nav begin");

        var items = new (string Tag, Microsoft.UI.Xaml.Controls.NavigationViewItem Item)[]
        {
            ("settings", NavSettings),
            ("advanced", NavAdvanced),
            ("about", NavAbout),
            ("home", NavHome)
        };

        foreach (var (tag, item) in items)
        {
            NavTrace($"invoke {tag}");
            try
            {
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer
                    .CreatePeerForElement(item);
                NavTrace($"  peer={peer?.GetType().Name ?? "null"}");
                var pattern = peer?.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke);
                NavTrace($"  pattern={pattern?.GetType().Name ?? "null"}");
                if (pattern is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider inv)
                {
                    inv.Invoke();
                    NavTrace($"  invoked ok, page={_page}");
                }
                else if (peer is Microsoft.UI.Xaml.Automation.Provider.ISelectionItemProvider sel)
                {
                    sel.Select();
                    NavTrace($"  selected ok, page={_page}");
                }
            }
            catch (Exception ex)
            {
                NavTrace($"  EX {ex.GetType().Name}: {ex.Message}");
            }
            await Task.Delay(700);
        }

        NavTrace("== click-nav end");
        await CaptureAsync();
        _rt.Exit();
    }

    /// <summary>驻留托盘（内容树已释放）时点"退出"，进程必须真的结束、且不残留托盘图标。</summary>
    private async Task RunExitWhileHiddenAsync()
    {
        await Task.Delay(2200);
        // The settings page starts collapsed; its input templates/theme resources
        // must be realized before checking their effective border brushes.
        ShowSettingsPage(true, animate: false);
        await Task.Delay(260);
        CheckFormInputBorders();
        HideToTray();
        await Task.Delay(2000);

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_exit.txt"),
            $"before-exit = {Mem()} built={_uiBuilt}\n", System.Text.Encoding.UTF8);

        _rt.Exit();
    }

    private void CheckFormInputBorders()
    {
        foreach (var control in new Microsoft.UI.Xaml.Controls.Control[]
        {
            AccountBox, PwdBox, CaptchaBox, DeviceGuardProbeTargetBox, DeviceGuardExternalProbeTargetBox,
            DeviceGuardThresholdBox, DeviceGuardTimeoutBox, DefaultOperatorBox,
            ReauthenticateValueBox, ReauthenticateUnitBox
        })
        {
            control.ApplyTemplate();
            if (control.BorderBrush is not SolidColorBrush || !control.BorderThickness.Equals(new Thickness(1)))
                throw new InvalidOperationException($"输入框边框样式错误：{control.Name} ({control.BorderBrush?.GetType().Name}, {control.BorderThickness})");
        }

        DeviceGuardThresholdBox.ApplyTemplate();
        if (FindDescendant(DeviceGuardThresholdBox, "InputBox") is not Microsoft.UI.Xaml.Controls.TextBox
            { BorderBrush: SolidColorBrush })
            throw new InvalidOperationException("数字框的内部文本框未使用实色边框");
    }

    private async Task RunMinimizeTestAsync()
    {
        await Task.Delay(3000);
        if (_appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
            p.Minimize();
    }

    private Microsoft.UI.Xaml.Controls.ScrollViewer CurrentPageScroll() => _page switch
    {
        NavPage.Settings => SettingsPage,
        NavPage.Advanced => AdvancedPage,
        NavPage.About => AboutPage,
        _ => HomePage
    };

    private async Task RunSnapshotAsync()
    {
        await Task.Delay(2400);

        var argv = Environment.GetCommandLineArgs();

        // --demo-filled：填一个演示账号让首次引导卡收起，用来看正常有账号时的版式
        if (argv.AsSpan().Contains("--demo-filled"))
        {
            AccountBox.Text = "demo-user";
            PwdBox.Password = "demo1234";
            AccText.Text = "demo-user";
            UpdateGuideCard();
        }

        // SNNU_WIN_W=<逻辑像素>：按指定宽度截图，用来看 420 / 520 / 800 三档版式
        if (_appWindow is not null
            && int.TryParse(Environment.GetEnvironmentVariable("SNNU_WIN_W"), out int winW)
            && winW is >= 400 and <= 1400)
        {
            double scaleW = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
            if (scaleW <= 0) scaleW = 1.0;
            _appWindow.Resize(new Windows.Graphics.SizeInt32((int)(winW * scaleW), _appWindow.Size.Height));
            await Task.Delay(700);
        }

        // --page settings / advanced / about：截指定页；--advanced 顺手展开探测设置
        // SNNU_ANIM=1：走带动画的导航（复现 Release 裁剪版点导航闪退用）
        if (argv.AsSpan().Contains("--page"))
        {
            bool anim = Environment.GetEnvironmentVariable("SNNU_ANIM") == "1";
            if (argv.AsSpan().Contains("advanced")) Navigate(NavPage.Advanced, animate: anim);
            else if (argv.AsSpan().Contains("about")) Navigate(NavPage.About, animate: anim);
            else if (argv.AsSpan().Contains("settings")) Navigate(NavPage.Settings, animate: anim);

            if (argv.AsSpan().Contains("--advanced"))
            {
                GuardAdvancedExpander.IsExpanded = true;
                ReauthenticateSwitch.IsOn = true;
                DeviceGuardSwitch.IsOn = true;
                ReauthExpander.IsExpanded = true;
                DeviceGuardCard.IsExpanded = true;
                RulesCard.IsExpanded = true;
            }

            await Task.Delay(500);

            var scroll = CurrentPageScroll();

            // --scroll-bottom：滚到页尾，用来看下半屏有没有错位
            if (argv.AsSpan().Contains("--scroll-bottom"))
            {
                scroll.UpdateLayout();
                scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                await Task.Delay(500);
            }

            // SNNU_SCROLL_TO=<逻辑像素>：滚到指定位置，一次看中间那一段
            if (int.TryParse(Environment.GetEnvironmentVariable("SNNU_SCROLL_TO"), out int offset))
            {
                scroll.ChangeView(null, offset, null, true);
                await Task.Delay(400);
            }
        }

        // --demo-events：灌几条假事件并展开日志，用来看事件列表的排版与合并计数
        if (argv.AsSpan().Contains("--demo-events"))
        {
            string now = DateTime.Now.ToString("HH:mm:ss");
            foreach (var text in new[]
            {
                "登录成功 · demo-user · 10.138.47.56",
                "登录成功 · demo-user · 10.138.47.56",
                "检测到未认证，正在自动登录…",
                "认证门户不可达（可能不在校园网），已放慢巡检",
                "登录失败：密码错误",
                "网络状态变化，立即重新检测"
            })
            {
                RecordEvent(new LogEntry { Time = now, Text = text });
            }

            LogCard.IsExpanded = true;
            await Task.Delay(200);

            // 事件加完内容变高，之前滚到的底部已失效，重新贴底
            if (argv.AsSpan().Contains("--scroll-bottom"))
            {
                var sc = CurrentPageScroll();
                sc.UpdateLayout();
                sc.ChangeView(null, sc.ScrollableHeight, null, true);
                await Task.Delay(400);
            }
        }

        // --expand-devices：展开在线设备列表
        if (argv.AsSpan().Contains("--expand-devices"))
        {
            DeviceCard.IsExpanded = true;
            await Task.Delay(300);
        }

        // --shot-full：先把窗口拉高，让右栏所有卡片进入可视区，便于一次看全版式
        if (Environment.GetCommandLineArgs().AsSpan().Contains("--shot-full") && _appWindow is not null)
        {
            try
            {
                int height = int.TryParse(Environment.GetEnvironmentVariable("SNNU_SHOT_HEIGHT"), out var h)
                    ? Math.Clamp(h, 700, 2600)
                    : 1080;

                // 宽度保持当前值（480 逻辑像素），只把高度拉高，让整页进一屏
                _appWindow.Resize(new Windows.Graphics.SizeInt32(_appWindow.Size.Width, height));
                await Task.Delay(1000);
            }
            catch { }
        }

        // --demo-data：换成演示账号与演示设备再出图，README 截图不能露出真实学号、IP、MAC
        if (Environment.GetCommandLineArgs().AsSpan().Contains("--demo-data"))
        {
            await InjectDemoDataAsync();
            await Task.Delay(420);
        }

        await CaptureAsync();
        _rt.Exit();
    }

    /// <summary>
    /// 出图专用：写一套假数据进界面（在线状态、demo-user、192.0.2.x 设备），
    /// 立刻冻结后续真实状态刷新。只在 --snapshot --demo-data 时走。
    /// </summary>
    private async Task InjectDemoDataAsync()
    {
        ApplyState(ConnState.Online,
            LoginResult.Online("demo-user@mobile", "192.0.2.10", "2026-12-05 23:30:00"), false);

        // 上面这次是演示状态，之后就冻结，别让真实巡检把它覆盖回去
        _demoFrozen = true;

        _demoDevices ??= new DeviceManager(EventDispatcher.Inline, new DemoDevicePortal(), ownsClient: false);
        await RefreshDevicesAsync(_demoDevices);
        DeviceCard.IsExpanded = true;
        await Task.Delay(160);
    }

    /// <summary>出图用的假门户：固定返回两台 192.0.2.x 文档地址设备。</summary>
    private sealed class DemoDevicePortal : IOnlineDevicePortal
    {
        public Task<DeviceListResult> GetOnlineDevicesAsync(int port, System.Threading.CancellationToken ct = default)
            => Task.FromResult(DeviceListResult.Ok(
                new[]
                {
                    new OnlineDevice { DeviceName = "演示电脑", Ip = "192.0.2.10", Mac = "02:00:00:00:00:01", IsCurrent = true },
                    new OnlineDevice { DeviceName = "演示手机", Ip = "192.0.2.11", Mac = "02:00:00:00:00:02", SessionId = "demo" }
                }, null));

        public Task<bool> DisconnectAsync(int port, System.Threading.CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<bool> ForceOfflineAsync(string frameUrl, string sessionId, System.Threading.CancellationToken ct = default)
            => Task.FromResult(true);

        public void Dispose() { }
    }

    /// <summary>模拟点右上角关闭：应转成托盘驻留 + 释放内容树，召回后应能重建。</summary>
    private async Task RunCloseTestAsync()
    {
        await Task.Delay(3000);
        string before = Mem();

        Trace("before-close");
        PostMessageW(WinRT.Interop.WindowNative.GetWindowHandle(this), 0x0010, IntPtr.Zero, IntPtr.Zero);
        await Task.Delay(1500);

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        bool hidden = !IsWindowVisible(hwnd);
        bool tornDown = !_uiBuilt && Content is null;
        string afterClose = Mem();

        // 等回收完成后测量
        await Task.Delay(2500);
        string settled = Mem();

        RestoreFromTray();
        await Task.Delay(1600);
        string restored = Mem();

        var report =
            $"pid        = {Environment.ProcessId}\n" +
            $"mem.before = {before}\n" +
            $"mem.hidden = {afterClose}\n" +
            $"mem.settle = {settled}\n" +
            $"mem.back   = {restored}\n" +
            $"trayMode   = {_rt.Store.Settings.MinimizeToTray}\n" +
            $"hidden     = {_hiddenToTray}\n" +
            $"vis.hidden = {hidden}\n" +
            $"tornDown   = {tornDown}\n" +
            $"rebuilt    = {_uiBuilt}\n" +
            $"tray       = {_rt.Tray is not null}\n" +
            $"tip        = {AppRuntime.LabelOf(_rt.State)}\n";

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_tray.txt"), report,
            System.Text.Encoding.UTF8);

        _rt.Exit();
    }

    /// <summary>
    /// 量化「收进托盘」前后的常驻占用，并连做 3 轮验证重建没有累积泄漏。
    /// </summary>
    private async Task RunTrayFootprintTestAsync()
    {
        await Task.Delay(2500);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"pid     = {Environment.ProcessId}");
        sb.AppendLine($"visible = {Mem()}");

        for (int i = 1; i <= 3; i++)
        {
            HideToTray();
            await Task.Delay(2800);
            sb.AppendLine($"hide#{i}  = {Mem()}  built={_uiBuilt} content={(Content is null ? "null" : "alive")}");

            RestoreFromTray();
            await Task.Delay(2200);
            sb.AppendLine($"back#{i}  = {Mem()}  built={_uiBuilt} " +
                          $"sw={AutoStartSwitch.ActualWidth:F0} logs={Logs.Count} state={_lastState}");
        }

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_footprint.txt"),
            sb.ToString(), System.Text.Encoding.UTF8);

        _rt.Exit();
    }

    /// <summary>
    /// 带动画地走一遍「未登录 → 正在登录 → 已连接」，逐段出图。
    /// 验证交叉淡入结束后文字确实回到 Opacity=1，图标也确实换回来了。
    /// </summary>
    private async Task RunMotionTestAsync()
    {
        await Task.Delay(1600);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"start     = {Mem()}");

        ApplyState(ConnState.Offline, null, animate: true);
        await Task.Delay(520);
        sb.AppendLine($"offline   = title='{StateTitle.Text}' op={StateTitle.Opacity:F2} " +
                      $"sub='{StateSubtitle.Text}' op2={StateSubtitle.Opacity:F2} busy={BusyRing.IsActive}");
        await SaveElementAsync(StatusCard, "snnu_motion_offline.png");

        ApplyState(ConnState.Connecting, null, animate: true);
        await Task.Delay(520);
        sb.AppendLine($"connecting= title='{StateTitle.Text}' op={StateTitle.Opacity:F2} " +
                      $"busy={BusyRing.IsActive} halo={HaloRing.Visibility}");
        await SaveElementAsync(StatusCard, "snnu_motion_connecting.png");

        ApplyState(ConnState.Online, null, animate: true);
        await Task.Delay(900);
        sb.AppendLine($"online    = title='{StateTitle.Text}' op={StateTitle.Opacity:F2} " +
                      $"glyph=U+{(int)StateIcon.Glyph[0]:X4} busy={BusyRing.IsActive}");
        await SaveElementAsync(StatusCard, "snnu_motion_online.png");

        sb.AppendLine($"end       = {Mem()}");

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_motion.txt"),
            sb.ToString(), System.Text.Encoding.UTF8);

        await Task.Delay(400);
        _rt.Exit();
    }

    /// <summary>窗口可见时的内存曲线：跨过启动后 20 秒那次自动 Trim，采样三次。</summary>
    private async Task RunMemReportAsync()
    {
        await Task.Delay(3000);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"t=3s   = {Mem()}");

        await Task.Delay(22000);
        sb.AppendLine($"t=25s  = {Mem()}");

        await Task.Delay(6000);
        sb.AppendLine($"t=31s  = {Mem()}");

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_mem.txt"),
            sb.ToString(), System.Text.Encoding.UTF8);

        _rt.Exit();
    }

    /// <summary>
    /// 验证「锁屏保持」：模拟一次锁屏 → 读 powercfg 的执行状态请求 → 模拟解锁 → 再读一次。
    /// 用 PostMessage 投 WTS 会话消息，走的是与真实锁屏完全相同的处理路径。
    /// </summary>
    private async Task RunLockKeepTestAsync()
    {
        await Task.Delay(2500);
        if (!_uiBuilt) return;

        // 自检会来回改这个开关，结束前要还原，别把用户的设置留成另一个值
        bool originalKeep = _rt.Store.Settings.KeepAliveOnLock;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"setting          = {_rt.Store.Settings.KeepAliveOnLock}  wts={_rt.SessionWatchAvailable}");
        sb.AppendLine($"session          = {_rt.SessionDebug}");
        sb.AppendLine($"locked(before)   = {_rt.IsSessionLocked}");
        sb.AppendLine($"display(before)  = {_rt.DisplayIsOff}");
        sb.AppendLine($"awake(before)    = {_rt.StayAwakeActive}  paused={_rt.ChecksPaused}");

        // 回归点：合盖时 Windows 往往先关屏、几十秒后才锁屏，甚至根本不锁屏。
        // 以前只认锁屏，这段时间巡检照跑，把 S0 待机反复叫醒 —— 风扇就是这么转起来的。
        _rt.Store.Settings.KeepAliveOnLock = false;
        _rt.ApplyLockPolicy();
        _rt.SimulateDisplayOff(true);
        await Task.Delay(900);
        sb.AppendLine($"display off      = {_rt.DisplayIsOff}  paused={_rt.ChecksPaused}（未锁屏，期望 True / True）");

        _rt.SimulateDisplayOff(false);
        await Task.Delay(600);
        sb.AppendLine($"display on       = {_rt.DisplayIsOff}  paused={_rt.ChecksPaused}（期望 False / False）");

        _rt.SimulateSessionLock(true);
        await Task.Delay(1500);
        sb.AppendLine($"locked(after)    = {_rt.IsSessionLocked}");
        sb.AppendLine($"awake(after)     = {_rt.StayAwakeActive}  applied=0x{_rt.StayAwakeApplied:X}  ok={_rt.StayAwakeResult != 0}");
        sb.AppendLine($"paused(after)    = {_rt.ChecksPaused}（锁屏 + 关掉保持，期望 True）");

        // 关掉开关应立即释放，不需要等到解锁
        _rt.Store.Settings.KeepAliveOnLock = false;
        _rt.ApplyLockPolicy();
        await Task.Delay(700);
        sb.AppendLine($"switch off       = awake {_rt.StayAwakeActive}  paused={_rt.ChecksPaused}（锁屏中，期望 False / True）");

        _rt.Store.Settings.KeepAliveOnLock = true;
        _rt.ApplyLockPolicy();
        await Task.Delay(700);
        sb.AppendLine($"switch on        = awake {_rt.StayAwakeActive}  paused={_rt.ChecksPaused}（期望 True / False）");

        sb.AppendLine("--- powercfg /requests（锁屏中，需管理员才有输出）---");
        sb.AppendLine(ReadExecutionRequests());

        _rt.SimulateSessionLock(false);
        await Task.Delay(1800);
        sb.AppendLine($"locked(unlock)   = {_rt.IsSessionLocked}");
        sb.AppendLine($"awake(unlock)    = {_rt.StayAwakeActive}  applied=0x{_rt.StayAwakeApplied:X}  paused={_rt.ChecksPaused}（期望 False / False）");
        sb.AppendLine("--- powercfg /requests（解锁后，需管理员才有输出）---");
        sb.AppendLine(ReadExecutionRequests());

        _rt.Store.Settings.KeepAliveOnLock = originalKeep;
        _rt.ApplyLockPolicy();
        sb.AppendLine($"restored keep    = {originalKeep}  paused={_rt.ChecksPaused}");

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_lock.txt"),
            sb.ToString(), System.Text.Encoding.UTF8);

        await Task.Delay(600);
        _rt.Exit();
    }

    /// <summary>只取「执行状态」一节：进程路径是 ASCII，不会被控制台代码页影响。</summary>
    private static string ReadExecutionRequests()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powercfg.exe", "/requests")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return "powercfg 启动失败";

            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);

            var lines = text.Split('\n');
            var sb = new System.Text.StringBuilder();
            foreach (var line in lines)
            {
                var t = line.TrimEnd('\r');
                if (t.Contains("SNNUAutoLogin", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("EXECUTION", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase))
                    sb.AppendLine(t);
            }

            return sb.Length == 0 ? "（无相关请求）" : sb.ToString();
        }
        catch (Exception ex)
        {
            return "读取失败：" + ex.Message;
        }
    }

    /// <summary>把 %TEMP%\snnu_captcha_sample.png 当作验证码塞进状态机，用于界面自检。</summary>
    private async Task RunCaptchaDemoAsync()
    {
        await Task.Delay(800);
        if (!_uiBuilt) return;

        try
        {
            var png = System.IO.File.ReadAllBytes(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_captcha_sample.png"));
            _rt.Coordinator.InjectCaptchaForTest(png);
        }
        catch (Exception ex)
        {
            Trace("captcha-demo 失败: " + ex.Message);
            return;
        }

        // 顺带走一遍提交流程：当前已在线，提交应当直接把状态推回「已连接」并收起面板
        if (!Environment.GetCommandLineArgs().AsSpan().Contains("--captcha-submit")) return;

        await Task.Delay(1200);
        var r = await _rt.Coordinator.SubmitCaptchaAsync("A7K2");
        await Task.Delay(600);

        var report =
            $"result     = ok={r.Success} online={r.AlreadyOnline} msg={r.Message}\n" +
            $"state      = {_rt.Coordinator.State}\n" +
            $"pending    = {(_rt.Coordinator.PendingCaptcha is null ? "null" : "present")}\n" +
            $"panel      = {CaptchaPanel.Visibility}\n" +
            $"pic        = {(CaptchaPic.Source is null ? "null" : "image")}\n" +
            $"box        = '{CaptchaBox.Text}'\n" +
            $"title      = {StateTitle.Text}\n";

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_captcha_test.txt"),
            report, System.Text.Encoding.UTF8);

        await Task.Delay(800);
        _rt.Exit();
    }

    /// <summary>把窗口内容渲染为 PNG（仅用于开发期视觉验证）。</summary>
    internal async Task CaptureAsync()
    {
        try
        {
            // RenderTargetBitmap 只画 XAML 树，取不到 Mica 背板。截图前铺一层
            // Mica 回退底色，让预览与实际观感一致（真实运行时这里仍是系统背板）。
            var originalBg = Root.Background;
            Root.Background = new SolidColorBrush(_theme.IsDark
                ? Color.FromArgb(255, 0x20, 0x20, 0x20)
                : Color.FromArgb(255, 0xF3, 0xF3, 0xF3));

            var rtb = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await rtb.RenderAsync(Root);

            var pixels = await rtb.GetPixelsAsync();

            Root.Background = originalBg;
            var buffer = new byte[pixels.Length];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels))
            {
                reader.ReadBytes(buffer);
            }

            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_shot.png");

            string Sample(int x, int y)
            {
                int w = rtb.PixelWidth, h = rtb.PixelHeight;
                if (x < 0 || y < 0 || x >= w || y >= h) return "oob";
                int i = (y * w + x) * 4;
                return $"A{buffer[i + 3]:X2} R{buffer[i + 2]:X2} G{buffer[i + 1]:X2} B{buffer[i]:X2}";
            }

            using var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, mem);

            encoder.SetPixelData(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96, buffer);

            await encoder.FlushAsync();

            var size = (uint)mem.Size;
            var png = new byte[size];
            using (var reader = new Windows.Storage.Streams.DataReader(mem.GetInputStreamAt(0)))
            {
                await reader.LoadAsync(size);
                reader.ReadBytes(png);
            }

            System.IO.File.WriteAllBytes(path, png);

            var geom =
                $"appwindow  = {AppWindow.Size.Width} x {AppWindow.Size.Height}\n" +
                $"root       = {Root.ActualWidth} x {Root.ActualHeight}\n" +
                $"statusCard = {StatusCard.ActualWidth} x {StatusCard.ActualHeight}\n" +
                $"tbInset    = {_titleBarInset:F1} ({_titleBarInsetText})\n" +
                $"tbRegion   = {_titleBarRegion}\n" +
                $"ringHost   = {RingHost.ActualWidth} x {RingHost.ActualHeight}\n" +
                $"connectBtn = {ConnectBtn.ActualWidth} x {ConnectBtn.ActualHeight}\n" +
                $"accountCard= {AccountCard.ActualWidth} x {AccountCard.ActualHeight}\n" +
                $"behaviorCrd= {BehaviorCard.ActualWidth} x {BehaviorCard.ActualHeight}\n" +
                $"logCard    = {LogCard.ActualWidth} x {LogCard.ActualHeight}\n" +
                $"rtb        = {rtb.PixelWidth} x {rtb.PixelHeight}\n" +
                $"interval   = {RectOf(IntervalSlider)} val={IntervalSlider.Value}\n" +
                $"toggle     = {RectOf(AutoStartSwitch)} minW={AutoStartSwitch.MinWidth} pad={AutoStartSwitch.Padding}\n" +
                $"settingsOp = {_rt.Store.Settings.Operator} ({(int)_rt.Store.Settings.Operator})\n" +
                $"theme      = dark={_theme.IsDark} accent=#{_theme.Accent.R:X2}{_theme.Accent.G:X2}{_theme.Accent.B:X2}\n" +
                $"success    = #{_theme.Success.R:X2}{_theme.Success.G:X2}{_theme.Success.B:X2}\n" +
                $"caution    = #{_theme.Caution.R:X2}{_theme.Caution.G:X2}{_theme.Caution.B:X2}\n" +
                $"uiReady    = {_uiReady}\n" +
                $"tray       = {(_rt.Tray is null ? "none" : "ok")}\n" +
                $"px.topLeft  = {Sample(6, 6)}\n" +
                $"px.leftEdge = {Sample(6, rtb.PixelHeight / 2)}\n" +
                $"px.topRight = {Sample(rtb.PixelWidth - 8, 6)}\n" +
                $"px.botLeft  = {Sample(6, rtb.PixelHeight - 8)}\n" +
                $"px.card    = {Sample((int)(StatusCard.ActualWidth / 2), 120)}\n";
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_geom.txt"), geom, System.Text.Encoding.UTF8);

            _rt.AddLog($"界面快照已保存：{path}");
        }
        catch (Exception ex)
        {
            _rt.AddLog($"快照失败：{ex.Message}");
            try
            {
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_shot_error.txt"), ex.ToString());
            }
            catch { }
        }
    }
}
