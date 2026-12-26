using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SNNUAutoLogin.Services;

namespace SNNUAutoLogin;

public sealed class LogEntry
{
    public string Time { get; init; } = "";
    public string Text { get; init; } = "";
}

/// <summary>
/// 进程级运行时：凭据、巡检状态机、托盘、日志缓冲全部在这里，与 UI 生命周期解耦。
/// 窗口只是一个可随时拆卸的视图 —— 关窗到托盘时把 XAML 内容树整个丢掉，
/// 工作集能从 ~160MB 掉到 11MB 左右，召回来再重新构建。
/// </summary>
public sealed class AppRuntime : IAsyncDisposable
{
    private const int MaxLogLines = 60;
    internal const int MaxRawLogLines = 2000;

    private readonly List<LogEntry> _logs = new(MaxLogLines + 4);
    private readonly List<LogEntry> _rawLogs = new();
    private readonly object _logGate = new();
    private static readonly object TraceGate = new();
    private static readonly List<string> TraceBuffer = new(64);
    private static bool _traceFlushScheduled;
    private static int _traceWriteCount;

    private MainWindow? _window;
    private NetworkWatch? _netWatch;
    private WifiAutoConnector? _wifiAuto;
    private SessionGuard? _session;
    private readonly StayAwake _stayAwake = new();
    private volatile bool _suspended;
    private long _suspendToken;
    private bool _disposed;

    public static AppRuntime? Current { get; private set; }

    public CredentialStore Store { get; } = new();
    internal bool IsUiTest { get; }
    public ThemeColors Theme { get; }
    public LoginCoordinator Coordinator { get; }
    public DeviceManager Devices { get; }
    public DispatcherQueue Dispatcher { get; }
    public TrayIcon? Tray { get; private set; }

    /// <summary>接入方式识别（网卡类型 + SSID）。</summary>
    public NetworkAccessService Access { get; }

    /// <summary>生效档案解析（连接规则 → 账号 / 密码 / 出口）。</summary>
    public ConnectionProfileResolver Profiles { get; }

    /// <summary>门户接入端口发现者：端口由服务端分配，程序自己问门户要。</summary>
    public PortalPortDiscovery Ports { get; }

    /// <summary>独立外网探测。</summary>
    public NetworkProbeService Probe { get; }

    /// <summary>同时在线设备监测。</summary>
    public DeviceGuardService Guard { get; }

    /// <summary>全程序共用一个门户客户端：省 HTTP 连接池，也保证同一端口的会话是同一份。</summary>
    private readonly PortalClient _portal = new();

    /// <summary>旧版本「网络加速」在系统 hosts 里留下的标记块是否还在。</summary>
    public bool HasLegacyHosts { get; private set; }

    public ConnState State { get; private set; } = ConnState.Idle;
    public LoginResult? LastResult { get; private set; }
    public bool Exiting { get; private set; }
    internal bool ShutdownComplete { get; private set; }

    /// <summary>认证门户当前是否不可达（多半是不在校园网）。界面用它区分「未连接」与「不在校园网」。</summary>
    public bool PortalDown => Coordinator.PortalDown;

    /// <summary>下一次巡检预计在第几秒后（0 表示正在巡检或已暂停）。</summary>
    public int SecondsUntilNextCheck
    {
        get
        {
            if (Coordinator.LastCheckAt is not { } at) return 0;
            var elapsed = (DateTime.Now - at).TotalSeconds;
            int left = (int)Math.Ceiling(Coordinator.CurrentDelaySeconds - elapsed);
            return Math.Clamp(left, 0, 999);
        }
    }

    /// <summary>状态中文标题（托盘提示与窗口共用）。</summary>
    public string StateLabel { get; private set; } = "待机";

    /// <summary>主操作按钮文案（窗口主按钮与托盘菜单共用）。</summary>
    public static string LoginActionLabelFor(ConnState state, bool portalDown) => portalDown
        ? "重新检测"
        : state switch
        {
            ConnState.Online => "重新登录",
            ConnState.Connecting => "正在认证…",
            _ => "立即连接"
        };

    public string LoginActionLabel => LoginActionLabelFor(State, PortalDown);

    public event Action<ConnState, LoginResult?>? StateChanged;
    public event Action<string>? Logged;
    public event Action<LogEntry>? RawLogged;
    public event Action? UpdateAvailable;
    public string? NewReleaseTag { get; private set; }

    /// <summary>托盘菜单里改了配置（窗口若开着需要回读）。</summary>
    public event Action? SettingsChanged;

    /// <summary>旧 hosts 残留状态变化（清理完成后界面收起提示条）。</summary>
    public event Action? LegacyHostsChanged;

    public AppRuntime(DispatcherQueue dispatcher, bool launchedAtStartup = false, bool uiTest = false)
    {
        Current = this;
        Dispatcher = dispatcher;
        IsUiTest = uiTest;
        if (uiTest)
            Store = new CredentialStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "SNNUAutoLogin-ui-" + Guid.NewGuid().ToString("N")));

        Store.Load();

        // 首次启动与便携目录移动后也要注册/修复；关闭时清除遗留项。
        if (!uiTest && !StartupManager.SetEnabled(Store.Settings.AutoStart))
        {
            Store.Settings.AutoStart = StartupManager.IsEnabled();
            Store.Save();
            AddLog("开机自启设置失败，请检查当前用户的启动项权限");
        }

        Theme = new ThemeColors(dispatcher);

        Access = new NetworkAccessService();
        Probe = new NetworkProbeService();

        // 接入端口是门户按线路分配的，程序自己问门户要 —— 不让用户从下拉框里挑
        Ports = new PortalPortDiscovery(_portal);

        Profiles = new ConnectionProfileResolver(Store, Access, Ports);

        var eventDispatcher = new EventDispatcher(() => dispatcher.HasThreadAccess, action => dispatcher.TryEnqueue(() => SafeInvoke("EVENT", action)));
        Coordinator = new LoginCoordinator(Store, eventDispatcher, Profiles, Ports, launchedAtStartup, client: _portal);
        Coordinator.StateChanged += OnStateChanged;
        Coordinator.Log += AddLog;
        // The shared portal has one diagnostic subscription below, including login requests.
        _portal.Diagnostics += AddDiagnostic;

        // 门户客户端是共用的，所以这里不让 DeviceManager 负责释放它
        Devices = new DeviceManager(eventDispatcher, _portal, ownsClient: false);

        Guard = new DeviceGuardService(
            Store,
            _portal,
            Probe,
            () => Profiles.Resolve().Port,
            RequestGuardReauthentication,
            AddLog,
            CanGuardReauthenticate,
            Coordinator.TryDisconnectForGuardAsync);

        HasLegacyHosts = HostsCleanup.HasLegacyBlock();
        LegacyHostsEntries = HasLegacyHosts ? HostsCleanup.CountLegacyEntries() : 0;

        if (!string.IsNullOrWhiteSpace(Store.LastNotice))
            AddLog(Store.LastNotice);

        AddLog("程序启动");
        AddLog(Store.Settings.AutoStart && StartupManager.IsEnabled()
            ? "开机自启已注册"
            : "开机自启未启用");
        _ = CheckForUpdateAsync();
    }

    private async Task CheckForUpdateAsync()
    {
        var installed = typeof(AppRuntime).Assembly.GetName().Version;
        if (installed is null) return;

        try
        {
            var tag = await ReleaseUpdateCheck.FindUpdateAsync(installed).ConfigureAwait(false);
            if (tag is null) return;

            Dispatcher.TryEnqueue(() => SafeInvoke("UPDATE", () =>
            {
                if (Exiting) return;
                NewReleaseTag = tag;
                AddLog($"发现新版本 {tag}");
                UpdateAvailable?.Invoke();
            }));
        }
        catch (System.Net.Http.HttpRequestException) { }
        catch (OperationCanceledException) { }
        catch (System.Text.Json.JsonException) { }
    }

    public MainWindow? Window => _window;

    public IReadOnlyList<LogEntry> LogSnapshot
    {
        get
        {
            lock (_logGate) return _logs.ToArray();
        }
    }

    public IReadOnlyList<LogEntry> RawLogSnapshot
    {
        get { lock (_logGate) return _rawLogs.ToArray(); }
    }

    public void AddDiagnostic(string text)
    {
        var entry = new LogEntry { Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), Text = text };
        lock (_logGate)
        {
            _rawLogs.Add(entry);
            if (_rawLogs.Count > MaxRawLogLines) _rawLogs.RemoveRange(0, _rawLogs.Count - MaxRawLogLines);
        }
        TraceLine(text);
        void Notify() { try { RawLogged?.Invoke(entry); } catch { } }
        if (Dispatcher.HasThreadAccess) Notify();
        else Dispatcher.TryEnqueue(Notify);
    }

    // ────────────────────────── 托盘 ──────────────────────────

    /// <summary>注册托盘图标；失败只记日志，不影响巡检。</summary>
    public void AttachTray()
    {
        if (Tray is not null) return;

        try
        {
            Tray = new TrayIcon();
            Tray.ShowRequested += () => Dispatcher.TryEnqueue(() => SafeInvoke("TRAY-SHOW", ShowWindow));
            Tray.CommandInvoked += cmd => Dispatcher.TryEnqueue(() => SafeInvoke("TRAY-CMD", () => OnTrayCommand(cmd)));
            Tray.Error += ex => AddDiagnostic("TRAY " + ex);

            bool ok = Tray.Show(MenuState(), Environment.ProcessPath ?? "");
            AddLog(ok ? "已驻留任务栏托盘" : "托盘图标注册失败（系统未接受）");
        }
        catch (Exception ex)
        {
            AddLog($"托盘图标创建失败：{ex.Message}");
        }
    }

    public bool EnsureTrayVisible()
    {
        if (IsUiTest || _disposed || Exiting) return false;
        if (Tray is null) AttachTray();
        else Tray.EnsureVisible(MenuState(), Environment.ProcessPath ?? "");
        return Tray?.IsVisible == true;
    }

    /// <summary>连接状态到托盘图标三态的映射：登录失败/需要验证码显示感叹号，已连接正常，其余未连接。</summary>
    private static TrayIconKind IconKindOf(ConnState s) => s switch
    {
        ConnState.Online => TrayIconKind.Connected,
        ConnState.Failed or ConnState.CaptchaRequired => TrayIconKind.Error,
        _ => TrayIconKind.Disconnected
    };

    private TrayMenuState MenuState() => new()
    {
        LoginLabel = LoginActionLabel,
        AutoStart = Store.Settings.AutoStart,
        AutoReconnect = Store.Settings.AutoReconnect,
        MinimizeToTray = Store.Settings.MinimizeToTray,
        Tip = $"SNNU 校园网助手 · {StateLabel}",
        IconKind = IconKindOf(State)
    };

    public void RefreshTray() => Tray?.UpdateState(MenuState());

    private void OnTrayCommand(int cmd)
    {
        if (Tray is null) return;

        switch (cmd)
        {
            case TrayIcon.CmdLogin:
                _ = Coordinator.ManualConnectAsync();
                break;

            case TrayIcon.CmdToggleAutoStart:
                SetAutoStart(!Store.Settings.AutoStart);
                break;

            case TrayIcon.CmdToggleReconnect:
                Store.Settings.AutoReconnect = !Store.Settings.AutoReconnect;
                Store.Save();
                NotifySettingsChanged();
                RefreshTray();
                break;

            case TrayIcon.CmdToggleTray:
                Store.Settings.MinimizeToTray = !Store.Settings.MinimizeToTray;
                Store.Save();
                NotifySettingsChanged();
                RefreshTray();
                break;

            case TrayIcon.CmdExit:
                Exit("tray-menu");
                break;
        }
    }

    public void SetAutoStart(bool enabled)
    {
        if (StartupManager.SetEnabled(enabled))
            AddLog(enabled ? "开机自启已注册" : "开机自启已关闭");
        else
            AddLog("开机自启设置失败，请检查当前用户的启动项权限");

        Store.Settings.AutoStart = StartupManager.IsEnabled();
        Store.Save();
        NotifySettingsChanged();
        RefreshTray();
    }

    private void NotifySettingsChanged()
    {
        try { SettingsChanged?.Invoke(); }
        catch (Exception ex) { AddDiagnostic("SETTINGS-CHANGED " + ex); }
    }

    private void SafeInvoke(string tag, Action action)
    {
        try { action(); }
        catch (Exception ex) { AddDiagnostic($"{tag} {ex}"); }
    }

    // ────────────────────────── 巡检 ──────────────────────────

    public void Start()
    {
        if (Exiting || _disposed) return;
        Coordinator.Start();
        StartSessionWatch();

        // 网络一通（重连 Wi-Fi、换网、休眠唤醒）就立刻补一次认证，不等下一个轮询周期
        _netWatch = new NetworkWatch(Dispatcher, () => OnNetworkChanged("检测到网络状态变化，立即重新认证", triggerWifiScan: true));
        _netWatch.Start();

        if (!IsUiTest)
        {
            _wifiAuto = new WifiAutoConnector(
                Dispatcher,
                Store,
                Access,
                () => OnNetworkChanged(null, triggerWifiScan: false),
                () => Exiting || _disposed || Coordinator.PeriodicPaused,
                AddLog);
            _wifiAuto.Start();
        }

        // 同时在线设备监测：自己一个后台循环，不占巡检的锁
        Guard.Start();

        // 启动期的临时分配（XAML 解析、字体排版、图标解码）仅在无可见窗口时回收，
        // 避免交互期间 EmptyWorkingSet 触发页面错误导致窗口卡顿。
        MemoryOptimizer.TrimInBackground(6000, force: true, emptyWorkingSet: true,
            shouldTrim: () => _window is null || _window.IsHiddenToTray);
        MemoryOptimizer.TrimInBackground(25000, force: true, emptyWorkingSet: true,
            shouldTrim: () => _window is null || _window.IsHiddenToTray);
    }

    // ────────────────────────── 锁屏保持 ──────────────────────────

    /// <summary>当前是否处于锁屏状态（开机自启无窗口时同样有效）。</summary>
    public bool IsSessionLocked => _session?.IsLocked == true;

    /// <summary>WTS 会话通知是否注册成功。</summary>
    public bool SessionWatchAvailable => _session?.Available == true;

    /// <summary>是否正持有「系统不睡眠」的请求，界面与自检用。</summary>
    public bool StayAwakeActive => _stayAwake.Active;

    /// <summary>最近一次申领的 Win32 返回值（0 表示失败），自检用。</summary>
    public uint StayAwakeResult => _stayAwake.LastResult;

    /// <summary>最近一次实际提交的 ES_* 标志位，自检用。</summary>
    public uint StayAwakeApplied => _stayAwake.LastApplied;

    private void StartSessionWatch()
    {
        if (_session is not null) return;

        try
        {
            _stayAwake.Start();

            _session = new SessionGuard();
            _session.LockChanged += locked => Dispatcher.TryEnqueue(() => SafeInvoke("SESSION-LOCK", () => OnSessionLockChanged(locked)));
            _session.DisplayChanged += off => Dispatcher.TryEnqueue(() => SafeInvoke("SESSION-DISPLAY", () => OnDisplayChanged(off)));
            _session.Suspended += () => Dispatcher.TryEnqueue(() => SafeInvoke("SESSION-SUSPEND", OnSystemSuspended));
            _session.Resumed += () => Dispatcher.TryEnqueue(() => SafeInvoke("SESSION-RESUME", OnSystemResumed));
            _session.Start();

            if (!_session.Available)
                AddLog("锁屏监听未注册成功，锁屏保持可能不生效");
            else if (Store.Settings.KeepAliveOnLock)
                AddLog("锁屏保持已开启");

            ApplyLockPolicy();
        }
        catch (Exception ex)
        {
            AddLog($"锁屏监听启动失败：{ex.Message}");
        }
    }

    /// <summary>按「设置开关 + 当前是否离开」决定是否让系统保持运行、是否暂停周期巡检。</summary>
    public void ApplyLockPolicy()
    {
        if (_disposed) return;

        bool keep = Store.Settings.KeepAliveOnLock;
        bool locked = IsSessionLocked;
        bool displayOff = _session?.IsDisplayOff == true;

        // 「人不在」有三种表现：锁屏、息屏、系统已进入待机。
        // 以前只看锁屏，合盖后 Windows 可能几十秒都不发 WTS 锁屏，甚至根本不发，
        // 巡检就一直在待机里敲门户（每次 8 秒超时），S0 待机被反复打断，风扇跟着转。
        bool away = locked || displayOff || _suspended;

        _stayAwake.Set(keep && locked);

        // 关掉「锁屏保持」时，人不在就不发任何主动网络请求。网络变化、系统唤醒仍会触发单轮检测，
        // 不影响回来之后的重连。
        bool wasPaused = Coordinator.PeriodicPaused;
        bool pause = away && !keep;
        Coordinator.PeriodicPaused = pause;
        Guard.PeriodicPaused = pause;

        if (wasPaused && !pause)
        {
            Coordinator.RequestImmediateCheck();
            Guard.NotifyNetworkChanged();
            _wifiAuto?.TriggerCheck(triggerScan: true);
        }
    }

    public void TriggerWifiAutoConnect(bool triggerScan = true) => _wifiAuto?.TriggerCheck(triggerScan);

    /// <summary>周期巡检是否已因息屏而暂停（界面用它改倒计时文案）。</summary>
    public bool ChecksPaused => Coordinator.PeriodicPaused;

    private void OnSessionLockChanged(bool locked)
    {
        ApplyLockPolicy();
        bool paused = Coordinator.PeriodicPaused;

        if (locked)
        {
            AddLog(paused
                ? "已锁屏：暂停周期巡检，网络变化或解锁后恢复"
                : "已锁屏：保持认证在线，系统暂不睡眠");
        }
        else
        {
            AddLog("已解锁：恢复周期巡检与系统电源策略");

            // 锁屏期间如果 Portal 要验证码，界面上是看不见的，解锁后再把窗口叫回来
            if (Coordinator.State == ConnState.CaptchaRequired) ShowWindow();
        }

        // 息屏且不需要保活时别主动敲门户，否则刚要待机就被叫醒
        if (!paused) Coordinator.RequestImmediateCheck();
    }

    private void OnDisplayChanged(bool off)
    {
        bool before = Coordinator.PeriodicPaused;
        ApplyLockPolicy();
        bool after = Coordinator.PeriodicPaused;

        if (before == after) return;

        AddLog(after
            ? "屏幕已关闭：暂停周期巡检，亮屏后恢复"
            : "屏幕已点亮：恢复周期巡检");
    }

    private void OnSystemSuspended()
    {
        _suspended = true;
        long token = System.Threading.Interlocked.Increment(ref _suspendToken);
        ApplyLockPolicy();
        AddLog("系统即将进入待机：暂停周期巡检");

        // 保险：个别时候系统否决了这次待机，不会补发恢复通知，标志位会一直挂着。
        _ = Task.Delay(TimeSpan.FromSeconds(90)).ContinueWith(_ =>
        {
            if (System.Threading.Interlocked.Read(ref _suspendToken) != token) return;

            Dispatcher.TryEnqueue(() =>
            {
                if (!_suspended) return;
                _suspended = false;
                ApplyLockPolicy();
                AddLog("待机未真正进入，已恢复周期巡检");
            });
        }, TaskScheduler.Default);
    }

    private void OnSystemResumed()
    {
        _suspended = false;
        System.Threading.Interlocked.Increment(ref _suspendToken);

        // 睡眠会丢掉执行状态请求，醒来先重新申领，再立刻补一次认证
        _stayAwake.Reassert();
        ApplyLockPolicy();
        AddLog("系统从睡眠恢复，重新检测认证状态");
        OnNetworkChanged(null, triggerWifiScan: true);
    }

    private void OnNetworkChanged(string? logMessage, bool triggerWifiScan)
    {
        if (!string.IsNullOrEmpty(logMessage)) AddLog(logMessage);
        Access.Invalidate();
        Ports.Invalidate();
        Devices.Invalidate();
        Coordinator.InvalidateNetwork();
        Guard.NotifyNetworkChanged();
        if (triggerWifiScan) _wifiAuto?.TriggerCheck(triggerScan: true);
    }

    private bool CanGuardReauthenticate()
    {
        var profile = Profiles.Resolve();
        return !Coordinator.HasPendingCaptcha && profile.Account.Length != 0 && profile.Password.Length != 0;
    }

    private void RequestGuardReauthentication()
    {
        Devices.Invalidate();
        Coordinator.RequestReauthenticate();
    }

    /// <summary>开发自检：模拟一次锁屏 / 解锁，走真实事件的同一处理路径。</summary>
    internal void SimulateSessionLock(bool locked) => _session?.SimulateLock(locked);

    /// <summary>开发自检：模拟息屏 / 亮屏。</summary>
    internal void SimulateDisplayOff(bool off) => _session?.SimulateDisplay(off);

    /// <summary>当前显示器是否已关闭。</summary>
    public bool DisplayIsOff => _session?.IsDisplayOff == true;

    /// <summary>开发自检用：会话监听的内部状态。</summary>
    internal string SessionDebug => _session is { } s
        ? $"hwnd=0x{s.Handle.ToInt64():X} avail={s.Available} display={s.DisplayNotifyRegistered} locked={s.IsLocked} off={s.IsDisplayOff}"
        : "null";

    private void OnStateChanged(ConnState state, LoginResult? result)
    {
        AddDiagnostic($"STATE {State} -> {state} result={result?.Message ?? "(none)"}");
        State = state;
        LastResult = result;
        StateLabel = LabelOf(state);

        Tray?.UpdateState(MenuState());

        // 要验证码就得有人看着：把窗口叫回来（驻留托盘时也算）。
        // 锁屏时叫了也看不见，等解锁时再召回。
        if (state == ConnState.CaptchaRequired && !IsSessionLocked)
            Dispatcher.TryEnqueue(() => SafeInvoke("CAPTCHA-SHOW", ShowWindow));

        try { StateChanged?.Invoke(state, result); }
        catch (Exception ex) { AddDiagnostic("STATE-CHANGED " + ex); }
    }

    public static string LabelOf(ConnState s) => s switch
    {
        ConnState.Online => "已连接",
        ConnState.CaptchaRequired => "需要验证码",
        ConnState.Connecting => "正在登录",
        ConnState.Offline => "未登录",
        ConnState.Failed => "登录失败",
        ConnState.Checking => "正在检测",
        _ => "待机"
    };

    public void AddLog(string text)
    {
        AddDiagnostic(text);
        var entry = new LogEntry { Time = DateTime.Now.ToString("HH:mm:ss"), Text = text };

        lock (_logGate)
        {
            _logs.Add(entry);
            if (_logs.Count > MaxLogLines) _logs.RemoveRange(0, _logs.Count - MaxLogLines);
        }

        // 运行日志同时落一份到临时目录，程序关掉后还能查

        // 调用方可能在后台线程（加速服务的测速/写入都在线程池里），
        // 而日志最终会写进绑定 ListView 的 ObservableCollection —— 必须在 UI 线程触发。
        if (Dispatcher.HasThreadAccess)
        {
            try { Logged?.Invoke(text); } catch { }
        }
        else
        {
            Dispatcher.TryEnqueue(() =>
            {
                try { Logged?.Invoke(text); } catch { }
            });
        }
    }

    /// <summary>清空内存里的运行日志（界面上的「清空」按钮）。磁盘上的 trace 不动，方便事后排查。</summary>
    public void ClearLogs()
    {
        lock (_logGate) _logs.Clear();
    }

    /// <summary>
    /// 把一行运行日志追加到临时目录的 snnu_trace.txt（异步批量落盘，避免在 UI 线程同步写文件卡顿）。
    /// </summary>
    internal static void TraceLine(string text)
    {
        try
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {text}\n";
            bool schedule = false;
            bool immediate = false;
            lock (TraceGate)
            {
                TraceBuffer.Add(line);
                if (TraceBuffer.Count >= 64)
                {
                    immediate = true;
                }
                else if (!_traceFlushScheduled)
                {
                    _traceFlushScheduled = true;
                    schedule = true;
                }
            }

            if (immediate)
            {
                _ = Task.Run(FlushTrace);
            }
            else if (schedule)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(250).ConfigureAwait(false);
                        FlushTrace();
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    internal static void FlushTrace()
    {
        try
        {
            lock (TraceGate)
            {
                _traceFlushScheduled = false;
                if (TraceBuffer.Count == 0) return;

                string chunk = string.Concat(TraceBuffer);
                TraceBuffer.Clear();
                AppendTraceChunkToDisk(chunk);
            }
        }
        catch { }
    }

    private static void AppendTraceChunkToDisk(string chunk)
    {
        string temp = System.IO.Path.GetTempPath();
        string tracePath = System.IO.Path.Combine(temp, "snnu_trace.txt");
        if ((++_traceWriteCount & 0x3F) == 0 && System.IO.File.Exists(tracePath))
        {
            var info = new System.IO.FileInfo(tracePath);
            if (info.Length > 2 * 1024 * 1024)
            {
                string prevPath = System.IO.Path.Combine(temp, "snnu_trace.prev.txt");
                System.IO.File.Move(tracePath, prevPath, overwrite: true);
            }
        }
        System.IO.File.AppendAllText(tracePath, chunk);
    }

    // ────────────────────────── 旧版 hosts 残留 ──────────────────────────

    /// <summary>旧标记块里的记录条数，用于提示文案（启动时算一次）。</summary>
    public int LegacyHostsEntries { get; private set; }

    /// <summary>
    /// 把旧版本写进 hosts 的标记块删掉。需要管理员权限，会弹一次 UAC。
    /// 成功后清掉标记，界面据此收起提示条。
    /// </summary>
    public async Task<HostsCleanResult> CleanLegacyHostsAsync()
    {
        if (!HasLegacyHosts)
            return new(HostsCleanStatus.NothingToDo, 0, "没有需要还原的条目");

        AddLog("正在还原系统 hosts（需要管理员权限）…");

        var r = await HostsCleanup.RemoveAsync(
            onElevating: () => AddLog("等待管理员授权…")).ConfigureAwait(false);

        if (r.Status is HostsCleanStatus.Cleaned or HostsCleanStatus.NothingToDo)
        {
            HasLegacyHosts = false;
            LegacyHostsEntries = 0;
            Dispatcher.TryEnqueue(() =>
            {
                try { LegacyHostsChanged?.Invoke(); } catch { }
            });
        }

        AddLog(r.Message);
        return r;
    }

    // ────────────────────────── 窗口生命周期 ──────────────────────────

    /// <summary>显示主窗口；窗口内容树已被释放时重新构建。</summary>
    public void ShowWindow()
    {
        if (_disposed || Exiting) return;

        if (_window is null)
        {
            _window = new MainWindow(this);
        }

        _window.RestoreFromTray();
    }

    /// <summary>窗口把它自己销毁了（内容树已释放），通知运行时。</summary>
    public void OnWindowTornDown(MainWindow window)
    {
        if (ReferenceEquals(_window, window)) _window = null;
    }

    public async void Exit(string reason = "unspecified")
    {
        if (Exiting) return;
        AddDiagnostic($"LIFECYCLE Exit requested reason={reason} pid={Environment.ProcessId}");
        try { _window?.PersistToStore(); } catch { }
        Exiting = true;
        try
        {
            await DisposeAsync();
        }
        catch (Exception ex)
        {
            AddLog($"退出清理失败：{ex.Message}");
        }
        finally
        {
            ShutdownComplete = true;
            FlushTrace();
            try { Application.Current.Exit(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _wifiAuto?.Dispose();
        _wifiAuto = null;

        _netWatch?.Dispose();
        _netWatch = null;

        _session?.Dispose();
        _session = null;
        _stayAwake.Set(false);
        Tray?.Dispose();
        Tray = null;

        try
        {
            await Task.WhenAll(Guard.DisposeAsync().AsTask(),
                Coordinator.DisposeAsync().AsTask(), Devices.DisposeAsync().AsTask());
        }
        finally
        {
            _stayAwake.Dispose();
            Ports.Dispose();
            Probe.Dispose();
            _portal.Dispose();
            Theme.Dispose();
        }
    }
}

