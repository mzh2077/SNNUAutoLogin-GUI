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
            return _instance ??= new SnnuRuntime(context.ApplicationContext!, false);
        }
    }

#if DEBUG
    /// <summary>演示用独立实例：不进入全局单例，不读写真实设置与凭据，不绑定进程网络。</summary>
    public static SnnuRuntime CreateDemo(Context context) => new(context.ApplicationContext!, true);
#endif

    private SnnuRuntime(Context context, bool demoMode)
    {
        DemoMode = demoMode;
        _context = context;
        _handler = new Handler(Looper.MainLooper!);

        Store = new AndroidCredentials(context, persist: !demoMode);
        Store.Load();
        Prefs = new AndroidPreferences(context, persist: !demoMode);
        Access = new AndroidNetworkAccess(context);
        if (!demoMode)
            Access.ApplyProcessNetworkBinding();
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
            RequestGuardReauthentication,
            text => AddEvent(_context.GetString(Resource.String.event_guard_prefix) + (text ?? "")),
            CanGuardReauthenticate,
            Coordinator.TryDisconnectForGuardAsync);

        Coordinator.StateChanged += (_, _) => StateChanged?.Invoke();
        Coordinator.CaptchaChanged += () => CaptchaChanged?.Invoke();
        Coordinator.Log += AddEvent;
        Coordinator.DiagnosticLog += text => RunOnMain(() => AddRawLog(text));
        Devices.Changed += () => DevicesChanged?.Invoke();
        Guard.Changed += status => RunOnMain(() => GuardChanged?.Invoke(status));

        if (!demoMode)
            AddEvent(_context.GetString(Resource.String.event_app_start));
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

    public AndroidCredentials Store { get; }
    public AndroidPreferences Prefs { get; }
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
    public bool DemoMode { get; }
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
        if (DemoMode || _started) return;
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
        AddEvent(_context.GetString(Resource.String.event_background_stopped));
    }

    public void ResumeBackground()
    {
        if (!_backgroundStopped) return;
        _backgroundStopped = false;
        Coordinator.PeriodicPaused = false;
        Guard.PeriodicPaused = false;
        Coordinator.RequestImmediateCheck();
        Guard.NotifyNetworkChanged();
        AddEvent(_context.GetString(Resource.String.event_background_resumed));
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
        if (DemoMode) return;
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
        if (DemoMode) return;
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
        if (DemoMode) return;
        RunOnMain(() =>
        {
            Access.ApplyProcessNetworkBinding();
            Access.Invalidate();
            Ports.Invalidate();
            Profiles.SetDiscoveredPort(0);
            Devices.Invalidate();
            Coordinator.InvalidateNetwork();
            Guard.NotifyNetworkChanged();
            AddEvent(_context.GetString(Resource.String.event_network_changed));
        });
    }

    public static int LoginActionLabelRes(ConnState state, bool portalDown) => portalDown
        ? Resource.String.action_recheck
        : state switch
        {
            ConnState.Online => Resource.String.action_reconnect,
            ConnState.Connecting => Resource.String.action_connecting,
            _ => Resource.String.action_connect
        };

    public static int OperatorNameRes(Operator op) => op switch
    {
        Operator.Campus => Resource.String.operator_campus,
        Operator.Mobile => Resource.String.operator_mobile,
        Operator.Unicom => Resource.String.operator_unicom,
        Operator.Telecom => Resource.String.operator_telecom,
        _ => Resource.String.operator_campus
    };

    public string OperatorLabel(Operator op) => _context.GetString(OperatorNameRes(op));

    public static readonly Operator[] Operators =
    {
        Operator.Campus, Operator.Mobile, Operator.Unicom, Operator.Telecom
    };

    public string NotificationText()
    {
        int labelRes = Coordinator.State switch
        {
            ConnState.Online => Resource.String.state_connected,
            ConnState.CaptchaRequired => Resource.String.captcha_title,
            ConnState.Connecting => Resource.String.state_connecting,
            ConnState.Offline => Coordinator.PortalDown ? Resource.String.state_not_campus : Resource.String.state_offline,
            ConnState.Failed => Coordinator.PortalDown ? Resource.String.state_not_campus : Resource.String.state_failed,
            ConnState.Checking => Resource.String.state_checking,
            _ => Resource.String.state_ready
        };
        string label = _context.GetString(labelRes) ?? "";
        string? ip = Coordinator.State == ConnState.Online ? Coordinator.LastResult?.Ip : null;
        return string.IsNullOrWhiteSpace(ip) ? label : $"{label} · {ip}";
    }
}
