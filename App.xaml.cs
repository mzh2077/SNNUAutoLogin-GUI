using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

public partial class App : Application
{
    private const int RecoveryWindowMs = 15_000;
    private const int MaxRecoveriesPerWindow = 5;

    private readonly object _recoveryGate = new();
    private readonly Queue<long> _xamlRecoveries = new();
    private AppRuntime? _runtime;
    private Mutex? _singleInstance;
    private bool _isTestMode;

    public App()
    {
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            bool recover = !_isTestMode
                && _runtime?.Exiting != true
                && !IsFatalException(e.Exception)
                && TryConsumeRecoveryBudget();
            CrashLog("Xaml", e.Exception, handled: recover);
            e.Handled = recover;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            CrashLog("AppDomain", e.ExceptionObject as Exception, handled: !e.IsTerminating);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog("UnobservedTask", e.Exception, handled: true);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            var rt = AppRuntime.Current;
            AppRuntime.TraceLine(
                $"LIFECYCLE ProcessExit pid={Environment.ProcessId} exiting={rt?.Exiting} shutdownComplete={rt?.ShutdownComplete}");
            AppRuntime.FlushTrace();
        };
    }

    private bool TryConsumeRecoveryBudget()
    {
        long now = Environment.TickCount64;
        lock (_recoveryGate)
        {
            while (_xamlRecoveries.Count > 0 && now - _xamlRecoveries.Peek() > RecoveryWindowMs)
                _xamlRecoveries.Dequeue();

            if (_xamlRecoveries.Count >= MaxRecoveriesPerWindow)
                return false;

            _xamlRecoveries.Enqueue(now);
            return true;
        }
    }

    private static bool IsFatalException(Exception? ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException
                or AppDomainUnloadedException
                or BadImageFormatException
                or InvalidProgramException
                or SEHException
                or TypeInitializationException)
            {
                return true;
            }
        }
        return false;
    }

    private static void CrashLog(string source, Exception? ex, bool? handled = null)
    {
        try
        {
            string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var ver = typeof(App).Assembly.GetName().Version;
            string handledText = handled is bool h ? $" handled={h}" : "";
            var path = Path.Combine(Path.GetTempPath(), "snnu_crash.txt");
            File.AppendAllText(path,
                $"[{time}] {source}{handledText} pid={Environment.ProcessId} v={ver} os=\"{Environment.OSVersion}\"\n{ex?.ToString() ?? "(null)"}\n\n");
            AppRuntime.TraceLine($"CRASH {source}{handledText}: {ex?.GetType().Name}: {ex?.Message}");
            AppRuntime.FlushTrace();
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs();
        bool Has(string s) => argv.Any(a => a.Equals(s, StringComparison.OrdinalIgnoreCase));
        _isTestMode = Has("--ui-test") || Has("--snapshot");

        AppRuntime.TraceLine(
            $"LIFECYCLE Start v={typeof(App).Assembly.GetName().Version} os=\"{Environment.OSVersion}\" pid={Environment.ProcessId} args=\"{string.Join(' ', argv.Skip(1))}\"");

        if (Has("--diag"))
        {
            Diagnostics.WriteReport();
            Exit();
            return;
        }

        // 出网探测自检：按当前设置做一次独立探测（不碰门户、不改认证状态）
        if (Has("--probe"))
        {
            Diagnostics.RunProbe();
            Exit();
            return;
        }

        // 在线设备自检：只读取一次在线设备表，核对守卫的触发条件（只读）
        if (Has("--devices"))
        {
            Diagnostics.RunDevices();
            Exit();
            return;
        }

        // 连接规则自检：判定当前接入方式并算出实际生效的账号与端口（只读）
        if (Has("--rules"))
        {
            Diagnostics.RunRules();
            Exit();
            return;
        }

        // WLAN 原始探针：打印 wlanapi 原始缓冲，用于定位 SSID 偏移（只读）
        if (Has("--wlan"))
        {
            Diagnostics.RunWlan();
            Exit();
            return;
        }

        // 登录页解析自检（不联网）：确认验证码字段/图片/表单地址认得出来
        if (Has("--login-selftest"))
        {
            Services.LoginSelfTest.Run();
            Exit();
            return;
        }

        // Visual checks use empty temporary settings and never start authentication or register startup.
        if (Has("--ui-test") || Has("--snapshot"))
        {
            _runtime = new AppRuntime(DispatcherQueue.GetForCurrentThread(), uiTest: true);
            _runtime.ShowWindow();
            return;
        }

        // 单实例：两个进程同时认证会互相把对方踢下线
        _singleInstance = new Mutex(true, @"Local\SNNUAutoLogin.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            _singleInstance.Dispose();
            _singleInstance = null;
            AppRuntime.TraceLine($"LIFECYCLE SingleInstanceExit pid={Environment.ProcessId}");
            // 已有实例在跑（它的窗口可能已经被释放）：广播唤醒，然后静默退出
            if (!Has("--tray")) TrayIcon.BroadcastWake();
            Exit();
            return;
        }

        _runtime = new AppRuntime(DispatcherQueue.GetForCurrentThread(), launchedAtStartup: Has("--tray"));
        _runtime.ExitingStarted += ReleaseSingleInstanceMutex;
        _runtime.AttachTray();

        // --tray（开机自启路径）：完全不创建窗口，进程只跑托盘 + 巡检
        // 托盘注册失败时退回带窗口的形态，否则程序没有任何入口可以找回
        if (!Has("--tray") || _runtime.Tray?.IsVisible != true)
        {
            _runtime.ShowWindow();

            // 首帧先出：巡检线程、网络事件订阅、托盘状态写入都放到下一轮低优先级，
            // 窗口不会因为「启动时同时干活」而晚 100~200ms 才画出来。
            var dq = DispatcherQueue.GetForCurrentThread();
            if (dq is not null) dq.TryEnqueue(DispatcherQueuePriority.Low, _runtime.Start);
            else _runtime.Start();

            return;
        }

        _runtime.Start();
    }

    private void ReleaseSingleInstanceMutex()
    {
        var mutex = Interlocked.Exchange(ref _singleInstance, null);
        if (mutex is null) return;
        try { mutex.ReleaseMutex(); } catch { }
        try { mutex.Dispose(); } catch { }
    }
}
