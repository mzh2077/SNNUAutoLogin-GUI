using System.Text;
using Android.Content;
using Android.OS;
using Android.Util;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

public sealed record LogEntry(string Time, string Text);

/// <summary>Android 端运行时的唯一入口：设置、门户、巡检、在线设备与同时在线设备监测都在这里。</summary>
public sealed class SnnuRuntime
{
    private const int MaxEvents = 60;
    private const int MaxRawLogs = 2000;
    private const string LogTag = "SNNUAutoLogin";

    private static readonly object InstanceGate = new();
    private static SnnuRuntime? _instance;

    private readonly Context _context;
    private readonly Handler _handler;
    private readonly List<LogEntry> _events = new();
    private readonly List<LogEntry> _rawLogs = new();
    private readonly object _logGate = new();
    private bool _started;
    private bool _backgroundStopped;

    public static SnnuRuntime Get(Context context)
    {
        lock (InstanceGate)
        {
            return _instance ??= new SnnuRuntime(context.ApplicationContext!);
        }
    }

    private SnnuRuntime(Context context)
    {
        _context = context;
        _handler = new Handler(Looper.MainLooper!);

        Store = new AndroidCredentials(context);
        Store.Load();
        Access = new AndroidNetworkAccess(context);
        Portal = new PortalClient();
        Ports = new PortalPortDiscovery(Portal);
        Profiles = new ConnectionProfileResolver(Store, Access, Ports, allowDefaultRulePassword: true);
        Probe = new NetworkProbeService();

        var dispatcher = new EventDispatcher(
            () => Looper.MyLooper() == Looper.MainLooper,
            action =>
            {
                if (Looper.MyLooper() == Looper.MainLooper)
                {
                    action();
                    return true;
                }
                _handler.Post(action);
                return true;
            });

        Coordinator = new LoginCoordinator(Store, dispatcher, Profiles, Ports, launchedAtStartup: false, client: Portal);
        Devices = new DeviceManager(dispatcher, Portal, ownsClient: false);
        Guard = new DeviceGuardService(
            Store,
            Portal,
            Probe,
            () => Profiles.Resolve().Port,
            () => Coordinator.RequestReauthenticate(),
            text => AddEvent("同时在线设备监测：" + text));

        Coordinator.StateChanged += (_, _) => StateChanged?.Invoke();
        Coordinator.CaptchaChanged += () => CaptchaChanged?.Invoke();
        Coordinator.Log += AddEvent;
        Coordinator.DiagnosticLog += text => RunOnMain(() => AddRawLog(text));
        Devices.Changed += () => DevicesChanged?.Invoke();
        Guard.Changed += status => RunOnMain(() => GuardChanged?.Invoke(status));

        AddEvent("程序启动");
    }

    public AndroidCredentials Store { get; }
    public AndroidNetworkAccess Access { get; }
    public PortalClient Portal { get; }
    public PortalPortDiscovery Ports { get; }
    public ConnectionProfileResolver Profiles { get; }
    public NetworkProbeService Probe { get; }
    public LoginCoordinator Coordinator { get; }
    public DeviceManager Devices { get; }
    public DeviceGuardService Guard { get; }

    public event Action? StateChanged;
    public event Action? CaptchaChanged;
    public event Action? DevicesChanged;
    public event Action? SettingsChanged;
    public event Action<DeviceGuardStatus>? GuardChanged;
    public event Action? LogsChanged;

    public bool Started => _started;
    public bool BackgroundStopped => _backgroundStopped;
    public bool PortalDown => Coordinator.PortalDown;
    public bool ChecksPaused => Coordinator.PeriodicPaused;

    public IReadOnlyList<LogEntry> EventsSnapshot
    {
        get
        {
            lock (_logGate) return _events.ToArray();
        }
    }

    public IReadOnlyList<LogEntry> RawLogsSnapshot
    {
        get
        {
            lock (_logGate) return _rawLogs.ToArray();
        }
    }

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

    public void Start()
    {
        if (_started) return;
        _started = true;
        Coordinator.Start();
        Guard.Start();
    }

    /// <summary>通知栏点「退出后台」时暂停定时巡检，直到用户再次打开应用。</summary>
    public void StopBackground()
    {
        _backgroundStopped = true;
        Coordinator.PeriodicPaused = true;
        Guard.PeriodicPaused = true;
        AddEvent("已退出后台巡检");
    }

    public void ResumeBackground()
    {
        if (!_backgroundStopped) return;
        _backgroundStopped = false;
        Coordinator.PeriodicPaused = false;
        Guard.PeriodicPaused = false;
        Coordinator.RequestImmediateCheck();
        Guard.NotifyNetworkChanged();
        AddEvent("已恢复后台巡检");
    }

    public void RunOnMain(Action action)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            action();
            return;
        }
        _handler.Post(action);
    }

    public void AddEvent(string text)
    {
        var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), text);
        lock (_logGate)
        {
            _events.Add(entry);
            if (_events.Count > MaxEvents) _events.RemoveRange(0, _events.Count - MaxEvents);
        }
        if (Looper.MyLooper() == Looper.MainLooper)
            LogsChanged?.Invoke();
        else
            _handler.Post(() => LogsChanged?.Invoke());
    }

    public void ClearEvents()
    {
        lock (_logGate) _events.Clear();
        LogsChanged?.Invoke();
    }

    private void AddRawLog(string text)
    {
        try { Log.Debug(LogTag, text); } catch (Exception) { }
        var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), text);
        lock (_logGate)
        {
            _rawLogs.Add(entry);
            if (_rawLogs.Count > MaxRawLogs) _rawLogs.RemoveRange(0, _rawLogs.Count - MaxRawLogs);
        }
    }

    public string BuildEventLogText()
    {
        var sb = new StringBuilder();
        foreach (var entry in EventsSnapshot)
            sb.Append(entry.Time).Append(' ').AppendLine(entry.Text);
        return sb.ToString().TrimEnd();
    }

    public bool SaveSettings(out string? error)
    {
        bool saved = Store.SaveSettings(Store.Settings, out error);
        if (saved) SettingsChanged?.Invoke();
        return saved;
    }

    public void NetworkChanged()
    {
        RunOnMain(() =>
        {
            Access.Invalidate();
            Ports.Invalidate();
            Profiles.SetDiscoveredPort(0);
            Devices.Invalidate();
            Coordinator.InvalidateNetwork();
            Guard.NotifyNetworkChanged();
            AddEvent("检测到网络状态变化，立即重新认证");
        });
    }

    public static string LoginActionLabelFor(ConnState state, bool portalDown) => portalDown
        ? "重新检测"
        : state switch
        {
            ConnState.Online => "重新登录",
            ConnState.Connecting => "正在认证…",
            _ => "立即连接"
        };

    public static string OperatorName(Operator op) => op switch
    {
        Operator.Campus => "校园网直连",
        Operator.Mobile => "中国移动",
        Operator.Unicom => "中国联通",
        Operator.Telecom => "中国电信",
        _ => "校园网直连"
    };

    public static readonly Operator[] Operators =
    {
        Operator.Campus, Operator.Mobile, Operator.Unicom, Operator.Telecom
    };

    public string NotificationText()
    {
        string label = Coordinator.State switch
        {
            ConnState.Online => "已连接",
            ConnState.CaptchaRequired => "需要验证码",
            ConnState.Connecting => "正在认证",
            ConnState.Offline => Coordinator.PortalDown ? "未接入校园网" : "未连接",
            ConnState.Failed => Coordinator.PortalDown ? "未接入校园网" : "认证失败",
            ConnState.Checking => "正在检测",
            _ => "待机"
        };
        string? ip = Coordinator.State == ConnState.Online ? Coordinator.LastResult?.Ip : null;
        return string.IsNullOrWhiteSpace(ip) ? label : $"{label} · {ip}";
    }
}
