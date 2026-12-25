using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using SNNUAutoLogin.Services;

namespace SnnuAndroid.Services;

public sealed class LogEntry
{
    public string Time { get; init; } = "";
    public string Text { get; init; } = "";
    public int Count { get; set; } = 1;
    public string CountText => Count > 1 ? $"×{Count}" : "";
}

/// <summary>
/// Android 全局运行时：复刻 Windows AppRuntime，统一管理凭据、网络监听、端口发现、
/// 登录状态机、在线设备、并发守卫、息屏策略、日志缓冲与版本更新检查。
/// </summary>
public sealed class AndroidAppRuntime : IDisposable
{
    private const int MaxLogLines = 60;
    public const int MaxRawLogLines = 2000;

    private readonly Context _context;
    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private readonly object _logGate = new();
    private readonly object _traceGate = new();
    private readonly List<LogEntry> _logs = new(MaxLogLines + 4);
    private readonly List<LogEntry> _rawLogs = new();
    private readonly PortalClient _portal = new();
    private ScreenReceiver? _screenReceiver;
    private bool _started;
    private bool _isScreenOff;
    private bool _disposed;

    public static AndroidAppRuntime? Current { get; private set; }

    public AndroidCredentialStore Store { get; }
    public AndroidNetworkAccessService Access { get; }
    public PortalPortDiscovery Ports { get; }
    public ConnectionProfileResolver Profiles { get; }
    public NetworkProbeService Probe { get; }
    public LoginCoordinator Coordinator { get; }
    public DeviceManager Devices { get; }
    public DeviceGuardService Guard { get; }

    public ConnState State { get; private set; } = ConnState.Idle;
    public LoginResult? LastResult { get; private set; }
    public string StateLabel { get; private set; } = "待机";
    public bool PortalDown => Coordinator.PortalDown;
    public bool ChecksPaused => Coordinator.PeriodicPaused;
    public string? NewReleaseTag { get; private set; }
    public string TraceFilePath { get; }

    public int SecondsUntilNextCheck
    {
        get
        {
            if (Coordinator.LastCheckAt is not { } at) return 0;
            double elapsed = (DateTime.Now - at).TotalSeconds;
            int left = (int)Math.Ceiling(Coordinator.CurrentDelaySeconds - elapsed);
            return Math.Clamp(left, 0, 999);
        }
    }

    public EffectiveProfile ActiveProfile => Profiles.Resolve();

    public event Action<ConnState, LoginResult?>? StateChanged;
    public event Action? DevicesChanged;
    public event Action<DeviceGuardStatus>? GuardChanged;
    public event Action? LogsChanged;
    public event Action? RawLogsChanged;
    public event Action? SettingsChanged;
    public event Action? CaptchaChanged;
    public event Action? NetworkInfoChanged;
    public event Action? UpdateAvailable;

    public AndroidAppRuntime(Context context)
    {
        _context = context.ApplicationContext ?? context;

        string traceDir = _context.FilesDir?.AbsolutePath
            ?? _context.GetExternalFilesDir(null)?.AbsolutePath
            ?? Path.GetTempPath();
        TraceFilePath = Path.Combine(traceDir, "snnu_trace.txt");

        Store = new AndroidCredentialStore(_context);
        Store.Load();

        Access = new AndroidNetworkAccessService(_context);
        Probe = new NetworkProbeService();
        Ports = new PortalPortDiscovery(_portal);
        Profiles = new ConnectionProfileResolver(Store, Access, Ports);

        var dispatcher = new EventDispatcher(
            () => Looper.MyLooper() == Looper.MainLooper,
            action => _uiHandler.Post(() => action()));

        Coordinator = new LoginCoordinator(
            Store, dispatcher, Profiles, Ports,
            launchedAtStartup: Store.Settings.AutoStart,
            client: _portal);
        Coordinator.StateChanged += OnCoordinatorStateChanged;
        Coordinator.Log += AddLog;
        Coordinator.CaptchaChanged += () => NotifyUi(() => CaptchaChanged?.Invoke());
        _portal.Diagnostics += AddDiagnostic;

        Devices = new DeviceManager(dispatcher, _portal, ownsClient: false);
        Devices.Changed += () => NotifyUi(() => DevicesChanged?.Invoke());

        Guard = new DeviceGuardService(
            Store,
            _portal,
            Probe,
            () => Profiles.Resolve().Port,
            () => Coordinator.RequestReauthenticate(),
            AddLog);
        Guard.Changed += status => NotifyUi(() => GuardChanged?.Invoke(status));

        Access.NetworkChanged += OnNetworkChanged;

        if (!string.IsNullOrWhiteSpace(Store.LastNotice))
            AddLog(Store.LastNotice);

        AddLog("程序启动");
        Current = this;
        _ = CheckForUpdateAsync();
    }

    private int _startedFlag;

    public void Start()
    {
        if (_disposed || System.Threading.Interlocked.Exchange(ref _startedFlag, 1) != 0) return;
        _started = true;

        try { Access.StartWatching(); }
        catch (Exception ex) { AddDiagnostic($"Access.StartWatching failed: {ex}"); }

        try { RegisterScreenReceiver(); }
        catch (Exception ex) { AddDiagnostic($"RegisterScreenReceiver failed: {ex}"); }

        ApplyLockPolicy();

        Coordinator.Start();
        Guard.Start();
    }

    public void SyncKeepAliveService(Context foregroundContext, bool allowWithoutNotificationPermission = false)
    {
        AndroidKeepAliveService.SyncServiceState(foregroundContext, this, allowWithoutNotificationPermission);
    }

    public IReadOnlyList<LogEntry> LogSnapshot
    {
        get { lock (_logGate) return _logs.ToArray(); }
    }

    public IReadOnlyList<LogEntry> RawLogSnapshot
    {
        get { lock (_logGate) return _rawLogs.ToArray(); }
    }

    public void ClearLogs()
    {
        lock (_logGate) _logs.Clear();
        NotifyUi(() => LogsChanged?.Invoke());
    }

    public void AddLog(string text)
    {
        AddDiagnostic(text);
        lock (_logGate)
        {
            if (_logs.Count > 0 && string.Equals(_logs[^1].Text, text, StringComparison.Ordinal))
            {
                _logs[^1].Count++;
            }
            else
            {
                _logs.Add(new LogEntry { Time = DateTime.Now.ToString("HH:mm:ss"), Text = text });
                if (_logs.Count > MaxLogLines)
                    _logs.RemoveRange(0, _logs.Count - MaxLogLines);
            }
        }
        NotifyUi(() => LogsChanged?.Invoke());
    }

    public void AddDiagnostic(string text)
    {
        var entry = new LogEntry
        {
            Time = DateTime.Now.ToString("HH:mm:ss.fff"),
            Text = text
        };
        lock (_logGate)
        {
            _rawLogs.Add(entry);
            if (_rawLogs.Count > MaxRawLogLines)
                _rawLogs.RemoveRange(0, _rawLogs.Count - MaxRawLogLines);
        }
        WriteTraceLine(text);
        NotifyUi(() => RawLogsChanged?.Invoke());
    }

    public void ApplySettings(AppSettings updated, bool invalidateDevices = false)
    {
        Store.SaveSettings(updated);
        if (invalidateDevices) Devices.Invalidate();
        ApplyLockPolicy();
        AndroidKeepAliveService.SyncServiceState(_context, this);
        NotifyUi(() => SettingsChanged?.Invoke());
    }

    public async Task<bool> DisconnectSelfAsync()
    {
        Coordinator.SuppressAuto(true);
        AddLog("正在断开本机连接…");
        bool ok = await Devices.DisconnectSelfAsync(ActiveProfile.Port);
        AddLog(ok ? "本机连接已断开（已暂停自动重连，点「立即连接」恢复）" : "断开本机连接失败");
        await Coordinator.RefreshStatusAsync();
        return ok;
    }

    public void NotifyPermissionUpdated()
    {
        Access.Invalidate();
        NotifyUi(() => NetworkInfoChanged?.Invoke());
    }

    public void ApplyLockPolicy()
    {
        if (_disposed) return;

        bool keep = Store.Settings.KeepAliveOnLock;
        bool wasPaused = Coordinator.PeriodicPaused;
        bool pause = _isScreenOff && !keep;

        Coordinator.PeriodicPaused = pause;
        Guard.PeriodicPaused = pause;

        if (wasPaused && !pause)
        {
            Coordinator.RequestImmediateCheck();
            Guard.NotifyNetworkChanged();
        }
    }

    private void OnNetworkChanged()
    {
        AddLog("检测到网络状态变化，刷新接入与认证状态");
        Access.Invalidate();
        Ports.Invalidate();
        Devices.Invalidate();
        Guard.NotifyNetworkChanged();
        Coordinator.InvalidateNetwork();
        NotifyUi(() => NetworkInfoChanged?.Invoke());
    }

    private void OnCoordinatorStateChanged(ConnState state, LoginResult? result)
    {
        AddDiagnostic($"STATE {State} -> {state} result={result?.Message ?? "(none)"}");
        bool becameOnline = state == ConnState.Online && State != ConnState.Online;
        State = state;
        LastResult = result;
        StateLabel = LabelOf(state);

        if (becameOnline && Devices.State == DeviceListState.Idle)
            _ = Devices.RefreshAsync(Profiles.Resolve().Port);

        NotifyUi(() => StateChanged?.Invoke(state, result));
    }

    private void OnScreenStateChanged(bool screenOff)
    {
        _isScreenOff = screenOff;
        ApplyLockPolicy();
        bool paused = Coordinator.PeriodicPaused;
        if (screenOff)
        {
            AddLog(paused
                ? "已息屏：暂停周期巡检，亮屏或网络变化后恢复"
                : "已息屏：保持认证在线");
        }
        else
        {
            AddLog("已亮屏：恢复周期巡检");
            if (!paused) Coordinator.RequestImmediateCheck();
        }
        NotifyUi(() => StateChanged?.Invoke(State, LastResult));
    }

    private void RegisterScreenReceiver()
    {
        if (_screenReceiver is not null) return;
        _screenReceiver = new ScreenReceiver(OnScreenStateChanged);
        var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _context.RegisterReceiver(_screenReceiver, filter, ReceiverFlags.NotExported);
        else
            _context.RegisterReceiver(_screenReceiver, filter);
    }

    private async Task CheckForUpdateAsync()
    {
        try
        {
            var ver = GetInstalledVersion();
            var tag = await ReleaseUpdateCheck.FindUpdateAsync(ver).ConfigureAwait(false);
            if (tag is null || _disposed) return;

            NotifyUi(() =>
            {
                if (_disposed) return;
                NewReleaseTag = tag;
                AddLog($"发现新版本 {tag}");
                UpdateAvailable?.Invoke();
            });
        }
        catch
        {
        }
    }

    public async Task<string?> CheckUpdateManuallyAsync()
    {
        var ver = GetInstalledVersion();
        var tag = await ReleaseUpdateCheck.FindUpdateAsync(ver);
        if (tag is not null)
        {
            NewReleaseTag = tag;
            NotifyUi(() => UpdateAvailable?.Invoke());
        }
        return tag;
    }

    public Version GetInstalledVersion()
    {
        string verName = GetInstalledVersionName();
        return Version.TryParse(verName.Split('-')[0], out var parsed)
            ? parsed
            : new Version(2, 0, 5);
    }

    public string GetInstalledVersionName()
    {
        try
        {
            var pm = _context.PackageManager;
            if (pm is null || string.IsNullOrEmpty(_context.PackageName)) return "2.0.5";
            var info = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetPackageInfo(_context.PackageName,
                    Android.Content.PM.PackageManager.PackageInfoFlags.Of((Android.Content.PM.PackageInfoFlagsLong)0))
                : GetPackageInfoLegacy(pm, _context.PackageName);
            return info?.VersionName ?? "2.0.5";
        }
        catch
        {
            return "2.0.5";
        }
    }

    private static Android.Content.PM.PackageInfo? GetPackageInfoLegacy(
        Android.Content.PM.PackageManager pm, string pkg)
    {
#pragma warning disable CS0618, CA1422
        return pm.GetPackageInfo(pkg, 0);
#pragma warning restore CS0618, CA1422
    }

    private int _traceWriteCount;

    private void WriteTraceLine(string text)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {text}\n";
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                lock (_traceGate)
                {
                    if ((++_traceWriteCount & 0x3F) == 0 && File.Exists(TraceFilePath))
                    {
                        var info = new FileInfo(TraceFilePath);
                        if (info.Length > 2 * 1024 * 1024)
                        {
                            string prev = TraceFilePath + ".prev";
                            File.Move(TraceFilePath, prev, overwrite: true);
                        }
                    }
                    File.AppendAllText(TraceFilePath, line);
                }
            }
            catch
            {
            }
        });
    }

    private void NotifyUi(Action action)
    {
        if (_disposed) return;
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            try { action(); } catch { }
        }
        else
        {
            _uiHandler.Post(() =>
            {
                if (_disposed) return;
                try { action(); } catch { }
            });
        }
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

    public static string OperatorName(Operator op) => op switch
    {
        Operator.Campus => "校园网直连",
        Operator.Mobile => "中国移动",
        Operator.Unicom => "中国联通",
        Operator.Telecom => "中国电信",
        _ => "中国移动"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_screenReceiver is not null)
        {
            try { _context.UnregisterReceiver(_screenReceiver); } catch { }
            _screenReceiver.Dispose();
            _screenReceiver = null;
        }
        Access.Dispose();
        Guard.Dispose();
        Coordinator.Dispose();
        Devices.Dispose();
        Ports.Dispose();
        Probe.Dispose();
        _portal.Dispose();
    }

    private sealed class ScreenReceiver(Action<bool> onChanged) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == Intent.ActionScreenOff) onChanged(true);
            else if (intent?.Action == Intent.ActionScreenOn) onChanged(false);
        }
    }
}
