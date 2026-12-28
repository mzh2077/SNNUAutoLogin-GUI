using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace SNNUAutoLogin.Services;

/// <summary>托盘提示的三种连接状态，图标与窗口统一使用彩色主图标。</summary>
public enum TrayIconKind
{
    Connected,
    Disconnected,
    Error
}

public sealed class TrayMenuState
{
    public string LoginLabel { get; set; } = "立即连接";
    public bool AutoStart { get; set; }
    public bool AutoReconnect { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public string Tip { get; set; } = "SNNU 校园网助手";

    /// <summary>图标形态。默认按「未连接」显示，状态变化时由 AppRuntime 显式赋值。</summary>
    public TrayIconKind IconKind { get; set; } = TrayIconKind.Disconnected;
}

/// <summary>
/// 任务栏通知区域图标（纯 Win32 Shell_NotifyIcon，不引入任何第三方托盘库）。
/// 用一个隐藏的普通窗口接收回调消息，菜单走系统原生 TrackPopupMenu。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    public const int CmdShow = 1001;
    public const int CmdLogin = 1002;
    public const int CmdToggleAutoStart = 1003;
    public const int CmdToggleReconnect = 1004;
    public const int CmdToggleTray = 1005;
    public const int CmdExit = 1006;

    private const int WM_APP = 0x8000;
    private const int WM_CLOSE = 0x0010;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_COMMAND = 0x0111;
    private const int WM_NULL = 0x0000;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON = 0x02;
    private const uint NIF_TIP = 0x04;

    private const uint NIM_ADD = 0x00;
    private const uint NIM_MODIFY = 0x01;
    private const uint NIM_DELETE = 0x02;
    private const uint NIM_SETVERSION = 0x04;

    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint MF_CHECKED = 0x0008;
    private const uint MF_DEFAULT = 0x1000;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_LEFTALIGN = 0x0000;

    /// <summary>
    /// 跨进程唤醒消息：第二次启动程序时向已经常驻的实例广播它，
    /// 由托盘隐藏窗口接住并把主窗口叫出来（而不是弹「已在运行」的对话框）。
    /// </summary>
    public static readonly uint WakeMessage = RegisterWindowMessageW("SNNUAutoLogin.Wake.v1");

    private const int HWND_BROADCAST = 0xFFFF;

    /// <summary>向所有顶层窗口广播唤醒消息，由已运行的实例响应。</summary>
    public static void BroadcastWake()
    {
        if (WakeMessage == 0) return;
        try { PostMessageW((IntPtr)HWND_BROADCAST, WakeMessage, IntPtr.Zero, IntPtr.Zero); }
        catch { }
    }

    private readonly WndProcDelegate _wndProc;
    private readonly string _className;
    private readonly uint _taskbarCreatedMsg;

    private IntPtr _hwnd;
    private IntPtr _icon;
    private TrayMenuState _state = new();
    private bool _added;
    private bool _version4;
    private bool _menuOpen;
    private bool _disposed;
    private long _lastReaddAttemptTick;

    // 图标按 状态 × 任务栏主题 组合，句柄加载后缓存，避免每次状态变化都读写磁盘。
    private TrayIconKind _iconKind = TrayIconKind.Disconnected;
    private bool _lightTaskbar = true;
    private string _lastTip = "";
    private string _assetDir = AppContext.BaseDirectory;
    private readonly Dictionary<string, IntPtr> _iconCache = new();
    private readonly HashSet<IntPtr> _sharedIcons = new();

    public bool IsVisible => _added && !_disposed;

    public event Action? ShowRequested;
    public event Action<int>? CommandInvoked;
    public event Action<Exception>? Error;

    public TrayIcon()
    {
        ApplyMenuTheme();
        _wndProc = WndProc;
        _className = "SNNUAutoLogin.TrayHost." + Guid.NewGuid().ToString("N");
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var hInstance = GetModuleHandleW(null);
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className
        };

        if (RegisterClassExW(ref wc) == 0)
            throw new InvalidOperationException("RegisterClassEx 失败");

        _hwnd = CreateWindowExW(0, _className, "SNNUAutoLogin.Tray", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("创建托盘消息窗口失败");
    }

    /// <summary>最近一次点击的菜单项（供宿主判断）。</summary>
    public int LastCommand { get; private set; } = -1;

    public bool EnsureVisible(TrayMenuState state, string exePath)
    {
        if (IsVisible) return true;
        if (_disposed) return false;
        return Show(state, exePath);
    }

    public bool Show(TrayMenuState state, string exePath)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        try
        {
            _state = state;
            _iconKind = state.IconKind;
            _lightTaskbar = IsLightTaskbar();
            _assetDir = string.IsNullOrEmpty(exePath)
                ? AppContext.BaseDirectory
                : Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            _icon = PickIcon();

            var data = BuildData();
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.uCallbackMessage = WM_TRAYICON;
            data.hIcon = _icon;
            data.szTip = Clip(state.Tip, 127);

            bool ok = false;
            if (_added)
            {
                ok = Shell_NotifyIconW(NIM_MODIFY, ref data);
            }
            if (!ok)
            {
                ok = Shell_NotifyIconW(NIM_ADD, ref data);
                if (ok)
                {
                    data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
                    _version4 = Shell_NotifyIconW(NIM_SETVERSION, ref data);
                }
            }

            _added = ok;
            _lastTip = ok ? data.szTip : "";
            return _added;
        }
        catch (Exception ex)
        {
            _added = false;
            _lastTip = "";
            try { Error?.Invoke(ex); } catch { }
            return false;
        }
    }

    /// <summary>只更新提示文字（状态变化时调用）。</summary>
    public void UpdateTip(string tip)
    {
        _state.Tip = tip;
        if (!_added || _disposed) return;

        string clipped = Clip(tip, 127);
        if (string.Equals(clipped, _lastTip, StringComparison.Ordinal)) return;

        var data = BuildData();
        data.uFlags = NIF_TIP;
        data.szTip = clipped;
        if (Shell_NotifyIconW(NIM_MODIFY, ref data))
            _lastTip = clipped;
    }

    public void UpdateState(TrayMenuState state)
    {
        if (_disposed) return;
        _state = state;
        bool iconChanged = state.IconKind != _iconKind;
        _iconKind = state.IconKind;

        if (!_added)
        {
            long now = Environment.TickCount64;
            if (_lastReaddAttemptTick == 0 || now - _lastReaddAttemptTick >= 30_000)
            {
                _lastReaddAttemptTick = now;
                Show(state, Environment.ProcessPath ?? "");
            }
            return;
        }

        if (iconChanged)
        {
            _icon = PickIcon();
            var iconData = BuildData();
            iconData.uFlags = NIF_ICON;
            iconData.hIcon = _icon;
            Shell_NotifyIconW(NIM_MODIFY, ref iconData);
        }

        UpdateTip(state.Tip);
    }

    private NOTIFYICONDATA BuildData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = ""
    };

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_CLOSE && !_disposed)
            {
                return IntPtr.Zero;
            }

            // 保留主题通知和资源命名兼容；两套资源现在都使用统一的彩色主图标。
            if (msg == WM_SETTINGCHANGE || msg == WM_DWMCOLORIZATIONCOLORCHANGED)
            {
                ApplyMenuTheme();
                if (_added && IsLightTaskbar() != _lightTaskbar)
                {
                    _lightTaskbar = !_lightTaskbar;
                    _icon = PickIcon();
                    var d = BuildData();
                    d.uFlags = NIF_ICON;
                    d.hIcon = _icon;
                    Shell_NotifyIconW(NIM_MODIFY, ref d);
                }
            }

            if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
            {
                // 资源管理器重启后图标会被清掉，重新挂一次
                _added = false;
                Show(_state, Environment.ProcessPath ?? "");
                return IntPtr.Zero;
            }

            if (msg == WakeMessage && WakeMessage != 0)
            {
                ShowRequested?.Invoke();
                return IntPtr.Zero;
            }

            if (msg == WM_TRAYICON)
            {
                int mouse = (int)(lParam.ToInt64() & 0xFFFF);

                if (mouse is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
                {
                    ShowRequested?.Invoke();
                    return IntPtr.Zero;
                }

                // NOTIFYICON_VERSION_4 下右键会先后触发 WM_RBUTTONUP 和 WM_CONTEXTMENU；
                // 只响应 WM_CONTEXTMENU（同时覆盖右键与键盘 Shift+F10），避免菜单弹两次。
                if (_version4 ? mouse == WM_CONTEXTMENU : mouse is WM_RBUTTONUP or WM_CONTEXTMENU)
                {
                    ShowMenu();
                    return IntPtr.Zero;
                }
            }

            if (msg == WM_COMMAND)
            {
                int id = (int)(wParam.ToInt64() & 0xFFFF);
                LastCommand = id;
                CommandInvoked?.Invoke(id);
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            try { Error?.Invoke(ex); } catch { }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (_menuOpen || _disposed) return;
        ApplyMenuTheme();
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        _menuOpen = true;
        try
        {
            string loginLabel = string.IsNullOrWhiteSpace(_state.LoginLabel) ? "立即连接" : _state.LoginLabel;
            AppendMenu(menu, MF_STRING | MF_DEFAULT, (UIntPtr)CmdShow, "显示主窗口");
            AppendMenu(menu, MF_STRING, (UIntPtr)CmdLogin, loginLabel);
            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

            AppendMenu(menu, MF_STRING | (_state.AutoStart ? MF_CHECKED : 0),
                (UIntPtr)CmdToggleAutoStart, "开机自动启动");
            AppendMenu(menu, MF_STRING | (_state.AutoReconnect ? MF_CHECKED : 0),
                (UIntPtr)CmdToggleReconnect, "掉线自动重连");
            AppendMenu(menu, MF_STRING | (_state.MinimizeToTray ? MF_CHECKED : 0),
                (UIntPtr)CmdToggleTray, "关闭窗口时最小化到托盘");

            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenu(menu, MF_STRING, (UIntPtr)CmdExit, "退出");

            GetCursorPos(out POINT pt);

            // 必须先抢前台，否则点菜单外面不会自动消失
            SetForegroundWindow(_hwnd);

            int cmd = (int)TrackPopupMenu(menu,
                TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_LEFTALIGN,
                pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);

            if (_disposed) return;

            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == 0) return;

            LastCommand = cmd;
            if (cmd == CmdShow) ShowRequested?.Invoke();
            else CommandInvoked?.Invoke(cmd);
        }
        finally
        {
            _menuOpen = false;
            DestroyMenu(menu);
        }
    }

    private static string Clip(string s, int max) =>
        s.Length <= max ? s : s[..max];

    /// <summary>读系统任务栏主题，兼容已有托盘资源文件命名。</summary>
    private static bool IsLightTaskbar()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? v = key?.GetValue("SystemUsesLightTheme");
            return v is int i ? i != 0 : true;
        }
        catch { return true; }
    }

    /// <summary>
    /// 按「状态 × 主题」取图标句柄。ico 文件缺失时回退到从 exe 抽主图标。
    /// 保留状态/主题文件名用于兼容；各文件均由同一个彩色主图标生成。
    /// </summary>
    private IntPtr PickIcon()
    {
        string kind = _iconKind switch
        {
            TrayIconKind.Connected => "connected",
            TrayIconKind.Error => "error",
            _ => "disconnected"
        };
        string theme = _lightTaskbar ? "dark" : "light";
        string key = kind + "_" + theme;

        if (_iconCache.TryGetValue(key, out var cached)) return cached;

        IntPtr icon = IntPtr.Zero;
        try
        {
            string path = Path.Combine(_assetDir, "Assets", "tray", $"tray_{key}.ico");
            // 用 ExtractIconEx 而不是 LoadImageW：本机 LoadImageW 从文件加载 ico 一律
            // 返回 err=1813（连系统标准 ICO 也失败），ExtractIconEx 则稳定可用。
            if (File.Exists(path) && ExtractIconExW(path, 0, out var large, out var small, 1) > 0)
            {
                icon = small != IntPtr.Zero ? small : large;
                if (icon == small && large != IntPtr.Zero) DestroyIcon(large);
                else if (icon == large && small != IntPtr.Zero) DestroyIcon(small);
            }
        }
        catch { }

        if (icon == IntPtr.Zero)
        {
            (icon, bool shared) = LoadAppIcon(Path.Combine(_assetDir, "SNNUAutoLogin.exe"));
            if (shared && icon != IntPtr.Zero) _sharedIcons.Add(icon);
        }
        _iconCache[key] = icon;
        return icon;
    }

    private static (IntPtr Handle, bool Shared) LoadAppIcon(string exePath)
    {
        try
        {
            if (!string.IsNullOrEmpty(exePath) && ExtractIconExW(exePath, 0, out var large, out var small, 1) > 0)
            {
                if (small != IntPtr.Zero)
                {
                    if (large != IntPtr.Zero) DestroyIcon(large);
                    return (small, false);
                }
                if (large != IntPtr.Zero) return (large, false);
            }
        }
        catch { }

        return (LoadIconW(IntPtr.Zero, (IntPtr)32512), true); // IDI_APPLICATION（共享句柄，不可 DestroyIcon）
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _lastTip = "";
            if (_added)
            {
                var data = BuildData();
                Shell_NotifyIconW(NIM_DELETE, ref data);
                _added = false;
            }

            foreach (var icon in _iconCache.Values)
            {
                if (icon != IntPtr.Zero && !_sharedIcons.Contains(icon)) DestroyIcon(icon);
            }
            _iconCache.Clear();
            _sharedIcons.Clear();
            _icon = IntPtr.Zero;

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }

            UnregisterClassW(_className, GetModuleHandleW(null));
        }
        catch { }
    }

    // ────────────────────────── Win32 ──────────────────────────

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string className, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName,
        int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? item);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y,
        int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconExW(string file, int index,
        out IntPtr large, out IntPtr small, int count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>启用 Windows 10 1903+ / Windows 11 原生现代深浅色托盘菜单样式。</summary>
    private static void ApplyMenuTheme()
    {
        try
        {
            if (Environment.OSVersion.Version.Build < 18362) return;
            _ = SetPreferredAppMode(1); // AllowDark: 跟随系统浅色/深色主题
            FlushMenuThemes();
        }
        catch { }
    }

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr iconName);
}

