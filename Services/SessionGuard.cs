using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 监听「锁屏 / 解锁 / 从睡眠恢复」。
///
/// 用一个独立线程上的隐藏顶层窗口接 WTS 会话通知，而不是挂在 WinUI 主窗口上 ——
/// 这样 <c>--tray</c> 开机自启（从来不创建窗口）时也照样能收到通知。
/// 窗口不可见、无 WS_VISIBLE、带 WS_EX_TOOLWINDOW，不会出现在任务栏或 Alt+Tab 里。
/// </summary>
public sealed class SessionGuard : IDisposable
{
    private const string ClassName = "SNNUAutoLogin.SessionGuard";

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WM_POWERBROADCAST = 0x0218;

    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;

    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    /// <summary>显示器开关状态（0 关 / 1 开 / 2 变暗）。</summary>
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;

    private static readonly Guid GuidConsoleDisplayState =
        new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private const int NOTIFY_FOR_THIS_SESSION = 0;

    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;

    private readonly WndProcDelegate _proc;      // 必须字段持有，委托被回收后回调就成了野指针
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private IntPtr _hwnd;
    private IntPtr _displayNotify;
    private volatile bool _locked;
    private volatile bool _displayOff;
    private volatile bool _available;
    private volatile bool _disposed;

    /// <summary>当前是否处于锁屏状态。</summary>
    public bool IsLocked => _locked;

    /// <summary>开发自检用：隐藏窗口句柄（0 表示没建起来）。</summary>
    internal IntPtr Handle => _hwnd;

    /// <summary>开发自检用：息屏通知是否注册成功（失败时只是收不到 PBT_POWERSETTINGCHANGE）。</summary>
    internal bool DisplayNotifyRegistered => _displayNotify != IntPtr.Zero;

    /// <summary>当前显示器是否已关闭（息屏）。合盖与电源键息屏都会走到这里。</summary>
    public bool IsDisplayOff => _displayOff;

    /// <summary>WTS 会话通知是否注册成功（失败时仍可用手动模拟，只是收不到真实事件）。</summary>
    public bool Available => _available;

    /// <summary>锁屏状态变化（在监听线程上触发，订阅方自行派发到 UI 线程）。</summary>
    public event Action<bool>? LockChanged;

    /// <summary>息屏 / 亮屏（在监听线程上触发）。</summary>
    public event Action<bool>? DisplayChanged;

    /// <summary>系统即将进入睡眠 / 连接待机。用来在睡下去之前先停手。</summary>
    public event Action? Suspended;

    /// <summary>系统从睡眠恢复。</summary>
    public event Action? Resumed;

    public SessionGuard()
    {
        _proc = WndProc;
    }

    public void Start()
    {
        if (_thread is not null) return;

        _thread = new Thread(ThreadProc)
        {
            IsBackground = true,
            Name = "SNNU.SessionGuard"
        };
        _thread.Start();

        // 等窗口建好再返回：启动阶段就要知道初始是锁屏还是解锁
        _ready.Wait(2000);
    }

    private void ThreadProc()
    {
        IntPtr hInst = IntPtr.Zero;
        string className = $"{ClassName}.{Environment.ProcessId}.{Guid.NewGuid():N}";
        bool classRegistered = false;
        try
        {
            hInst = GetModuleHandleW(null);

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = hInst,
                lpszClassName = className
            };

            classRegistered = RegisterClassExW(ref wc) != 0;

            _hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW, className, ClassName,
                0, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
                return;

            if (_disposed)
                return;

            _available = WTSRegisterSessionNotification(_hwnd, NOTIFY_FOR_THIS_SESSION);

            // 息屏通知：S0 待机机型合盖后屏幕先灭，这时程序就该停手，
            // 不能等 WTS 锁屏（可能几十秒甚至根本不发），更不能等 PBT_APMSUSPEND（那时系统已经在睡了）。
            // 单独包 try：这个 API 缺失时只丢息屏判断，锁屏监听必须继续工作。
            try
            {
                Guid display = GuidConsoleDisplayState;
                _displayNotify = RegisterPowerSettingNotification(
                    _hwnd, ref display, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch
            {
                _displayNotify = IntPtr.Zero;
            }

            // 初始状态：锁屏时输入桌面是 Winlogon，OpenInputDesktop 会因权限被拒
            _locked = IsWorkstationLocked();
            try { _ready.Set(); } catch (ObjectDisposedException) { }

            while (!_disposed && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            // 系统层面拿不到通知时保持静默：只影响锁屏策略，不影响认证主流程。
            // 但不能完全静默 —— 这里出错会让消息循环根本没跑起来，界面看着一切正常，
            // 实际收不到任何锁屏/息屏通知（表现为「合盖了程序还在巡检」）。
            // 只留最近一次，超过 64KB 就不再追加，免得越积越大。
            try
            {
                string path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "snnu_guard_err.txt");

                var info = new System.IO.FileInfo(path);
                if (!info.Exists || info.Length < 64 * 1024)
                {
                    System.IO.File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {ex}\n");
                }
            }
            catch { }
        }
        finally
        {
            IntPtr h = _hwnd;
            _hwnd = IntPtr.Zero;
            if (_displayNotify != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(_displayNotify); } catch { }
                _displayNotify = IntPtr.Zero;
            }
            if (h != IntPtr.Zero)
            {
                if (_available)
                {
                    try { WTSUnRegisterSessionNotification(h); } catch { }
                    _available = false;
                }
                try { DestroyWindow(h); } catch { }
            }
            if (classRegistered && hInst != IntPtr.Zero)
            {
                try { UnregisterClassW(className, hInst); } catch { }
            }
            GC.KeepAlive(_proc);
            try { _ready.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_WTSSESSION_CHANGE:
                {
                    int code = (int)wParam.ToInt64();
                    if (code == WTS_SESSION_LOCK) RaiseLock(true);
                    else if (code == WTS_SESSION_UNLOCK) RaiseLock(false);
                    break;
                }

                case WM_POWERBROADCAST:
                {
                    int code = (int)wParam.ToInt64();

                    if (code is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
                    {
                        try { Resumed?.Invoke(); } catch { }
                    }
                    else if (code == PBT_APMSUSPEND)
                    {
                        try { Suspended?.Invoke(); } catch { }
                    }
                    else if (code == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                    {
                        var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                        if (setting.PowerSetting == GuidConsoleDisplayState && setting.DataLength >= 4)
                        {
                            // 0 = 关，1 = 开，2 = 变暗（变暗仍算在用）
                            RaiseDisplay(setting.Data == 0);
                        }
                    }
                    break;
                }

                case WM_CLOSE:
                    if (!_disposed) return IntPtr.Zero;

                    if (_displayNotify != IntPtr.Zero)
                    {
                        try { UnregisterPowerSettingNotification(_displayNotify); } catch { }
                        _displayNotify = IntPtr.Zero;
                    }
                    try { WTSUnRegisterSessionNotification(hWnd); } catch { }
                    DestroyWindow(hWnd);
                    _hwnd = IntPtr.Zero;
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch
        {
            // 不允许任何托管异常穿过 Win32 窗口过程边界
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void RaiseLock(bool locked)
    {
        if (_locked == locked) return;
        _locked = locked;

        try { LockChanged?.Invoke(locked); } catch { }
    }

    private void RaiseDisplay(bool off)
    {
        if (_displayOff == off) return;
        _displayOff = off;

        try { DisplayChanged?.Invoke(off); } catch { }
    }

    /// <summary>开发自检：把锁屏/解锁消息投给自己的窗口，走与真实事件完全相同的处理路径。</summary>
    internal void SimulateLock(bool locked)
    {
        IntPtr h = _hwnd;
        if (h == IntPtr.Zero) return;

        PostMessageW(h, WM_WTSSESSION_CHANGE,
            locked ? WTS_SESSION_LOCK : WTS_SESSION_UNLOCK, IntPtr.Zero);
    }

    /// <summary>
    /// 开发自检：投一条显示器状态变更消息。必须用 SendMessage 同步送达，
    /// 否则缓冲区在 WndProc 读之前就被释放了。
    /// </summary>
    internal void SimulateDisplay(bool off)
    {
        IntPtr h = _hwnd;
        if (h == IntPtr.Zero) return;

        var setting = new POWERBROADCAST_SETTING
        {
            PowerSetting = GuidConsoleDisplayState,
            DataLength = 4,
            Data = off ? 0u : 1u
        };

        IntPtr buf = Marshal.AllocHGlobal(Marshal.SizeOf<POWERBROADCAST_SETTING>());
        try
        {
            Marshal.StructureToPtr(setting, buf, false);
            SendMessageW(h, WM_POWERBROADCAST, (IntPtr)PBT_POWERSETTINGCHANGE, buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool IsWorkstationLocked()
    {
        IntPtr h = OpenInputDesktop(0, false, DESKTOP_SWITCHDESKTOP);
        if (h != IntPtr.Zero)
        {
            CloseDesktop(h);
            return false;
        }

        // 5 = ERROR_ACCESS_DENIED：当前输入桌面不是我们的，说明停在 Winlogon
        return Marshal.GetLastWin32Error() == 5;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr h = _hwnd;
        if (h != IntPtr.Zero) PostMessageW(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        bool exited = true;
        try { exited = _thread?.Join(1500) ?? true; } catch { }
        if (exited)
            _ready.Dispose();
    }

    // ────────────────────────── Win32 ──────────────────────────

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    /// <summary>
    /// PBT_POWERSETTINGCHANGE 的 lParam 指向这个结构。Data 在真实消息里是变长字节数组，
    /// 这里只订阅 DWORD 型设置（显示器状态），所以直接按 uint 读前 4 字节。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public uint Data;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(
        IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
