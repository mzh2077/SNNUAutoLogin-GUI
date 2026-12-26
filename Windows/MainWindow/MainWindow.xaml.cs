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

/// <summary>
/// 主窗口 = 纯视图。所有后台状态（凭据、巡检、托盘、日志）都在 <see cref="AppRuntime"/> 里，
/// 所以这里的内容树可以整体丢掉再重建 —— 关窗到托盘后进程只留十几 MB。
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int MaxLogLines = 40;

    /// <summary>运行日志里最多留几条「事件」（原始日志另有上限）。</summary>
    private const int MaxEvents = 12;

    private readonly AppRuntime _rt;
    private readonly ThemeColors _theme;
    private readonly ObservableCollection<LogEntry> Logs = new();
    private readonly ObservableCollection<LogEntry> RawLogs = new();
    private readonly ObservableCollection<UiLog> Events = new();
    private readonly List<UiLog> _eventSource = new(MaxEvents + 2);
    private readonly Queue<LogEntry> _pendingLogs = new();
    private readonly Queue<LogEntry> _pendingRawLogs = new();
    private bool _rawLogLoaded;
    private DispatcherQueueTimer? _logFlush;
    private DispatcherQueueTimer? _uiClock;

    private AppWindow? _appWindow;
    private WindowCloseHook? _closeHook;
    private WindowCornerRounding? _windowRounding;
    private ConnState _lastState = ConnState.Idle;
    private bool _uiReady;
    private bool _uiBuilt;
    private bool _hiddenToTray;
    private bool _windowClosed;
    private bool _closeQueued;
    private DispatcherQueueTimer? _displayRefreshTimer;
    private bool _roundingVisualsQueued;
    private bool _titleBarLayoutQueued;
    private bool _titleBarRegionQueued;
    private bool _settingsInputLayoutQueued;
    private bool _manualConnecting;
    private bool _rawLogRefreshQueued;
    private bool _titleBarRegionApplied;
    private Operator? _requestedOperator;
    private Task? _deviceRefreshTask;
    private bool _deviceRefreshAgain;
    private bool _startHidden;
    private bool _settingsOpen;
    private bool _syncing;
    private bool _guardStatusSeen;
    private string _titleBarRegion = "unset";
    private double _titleBarInset = 146;
    private string _titleBarInsetText = "unset";
    private bool _logScrollQueued;
    private bool _legacyDismissed;
    private bool _legacyCleaning;
    private bool _hasSystemBackdrop;

    internal bool IsHiddenToTray => _hiddenToTray;

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };

    /// <summary>巡检时长的合法范围（秒）。存设置与落盘都用这一份，避免几处各写各的。</summary>
    private const int MinIntervalSeconds = 4;
    private const int MaxIntervalSeconds = 120;

    public MainWindow(AppRuntime runtime)
    {
        _rt = runtime;
        _theme = runtime.Theme;

        BuildUi();

        Title = "SNNU 校园网助手";
        ConfigureWindow();

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            try { PersistToStore(); }
            catch (Exception ex) { _rt.AddDiagnostic("SAVE " + ex); }
        };

        _theme.Changed += OnThemeChanged;
        _rt.StateChanged += OnRuntimeState;
        _rt.Coordinator.CaptchaChanged += OnCaptchaChanged;
        _rt.Logged += OnRuntimeLog;
        _rt.RawLogged += OnRuntimeRawLog;
        _rt.UpdateAvailable += ShowUpdateLink;
        _rt.SettingsChanged += OnRuntimeSettings;
        _rt.LegacyHostsChanged += OnLegacyHostsChanged;
        _rt.Devices.Changed += OnDeviceListChanged;
        _rt.Guard.Changed += OnGuardChanged;

        Activated += OnWindowActivated;
        Closed += OnClosed;
    }

    // ────────────────────────── 窗口外观 ──────────────────────────

    private void ConfigureWindow()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var id = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(id);
        _appWindow = appWindow;

        // ApplicationIcon sets the executable resource; WinUI's HWND needs its own icon.
        try { appWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); }
        catch (Exception ex) { _rt.AddLog("窗口图标加载失败：" + ex.Message); }

        string backdropKind = "none";
        try
        {
            if (Environment.OSVersion.Version.Build >= 22000 && MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                _hasSystemBackdrop = true;
                backdropKind = "mica";
            }
        }
        catch (Exception ex)
        {
            _hasSystemBackdrop = false;
            _rt.AddDiagnostic("BACKDROP-ERR " + ex.Message);
        }
        _rt.AddDiagnostic($"BACKDROP kind={backdropKind} supported={_hasSystemBackdrop} build={Environment.OSVersion.Version.Build}");
        ApplyBackdropFallbackBackground();

        appWindow.Changed += OnAppWindowChanged;
        appWindow.Closing += OnAppWindowClosing;
        _closeHook = new WindowCloseHook(hwnd)
        {
            InterceptClose = OnCloseRequested,
            DisplayChanged = QueueDisplayLayoutRefresh,
            SizeChanged = OnWindowSizeChanged,
            Error = ex => _rt.AddDiagnostic("CLOSEHOOK " + ex)
        };
        if (!_closeHook.Installed)
            _rt.AddDiagnostic("CLOSEHOOK SetWindowSubclass failed");
        InitializeEdgeDock(hwnd);

        double scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1.0;

        int targetW = (int)(520 * scale);

        // 左侧 48 紧凑栏 + 内容最宽 640：520 宽时内容占满，拉宽到 700 以上才开始留白。
        int targetH = (int)(680 * scale);

        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
        var work = area.WorkArea;

        double fit = Math.Min(1.0, Math.Min(work.Width * 0.94 / targetW, work.Height * 0.94 / targetH));
        int w = (int)(targetW * fit);
        int h = (int)(targetH * fit);

        appWindow.Resize(new SizeInt32(w, h));
        appWindow.Move(new PointInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2));

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            try
            {
                presenter.PreferredMinimumWidth = Math.Min(work.Width, (int)(420 * scale));
                presenter.PreferredMinimumHeight = Math.Min(work.Height, (int)(560 * scale));
            }
            catch { }
        }

        _windowRounding = new WindowCornerRounding(hwnd);
        UpdateWindowRounding();
    }

    private void OnWindowSizeChanged()
    {
        if (_windowRounding?.Enabled != true || _hiddenToTray || _windowClosed || _rt.Exiting) return;
        _windowRounding.UpdateRegion(_appWindow, redraw: false);
        QueueWindowRoundingVisuals();
    }

    private void UpdateWindowRounding()
    {
        if (_windowRounding is null || _hiddenToTray || _windowClosed || _rt.Exiting) return;
        try
        {
            _windowRounding.UpdateRegion(_appWindow, redraw: true);
            ApplyWindowRoundingVisuals();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("ROUNDING " + ex);
        }
    }

    private void QueueWindowRoundingVisuals()
    {
        if (_windowRounding?.Enabled != true || _hiddenToTray || _windowClosed || _rt.Exiting || _roundingVisualsQueued) return;
        _roundingVisualsQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _roundingVisualsQueued = false;
            ApplyWindowRoundingVisuals();
        })) _roundingVisualsQueued = false;
    }

    private void ApplyWindowRoundingVisuals()
    {
        if (_windowRounding is null || _hiddenToTray || _windowClosed || _rt.Exiting) return;
        try
        {
            int titleBarHeightPx = GetTitleBarHeightPx();
            _windowRounding.UpdateResizeBorders(_appWindow, titleBarHeightPx);
            if (_uiBuilt && Root is not null)
            {
                bool rounded = _windowRounding.IsRoundedActive;
                var nextRadius = rounded ? new CornerRadius(WindowCornerGeometry.LogicalCornerRadius) : new CornerRadius(0);
                if (Root.CornerRadius != nextRadius)
                    Root.CornerRadius = nextRadius;
                if (WindowCornerFrame is not null)
                {
                    var nextVis = rounded ? Visibility.Visible : Visibility.Collapsed;
                    if (WindowCornerFrame.Visibility != nextVis)
                        WindowCornerFrame.Visibility = nextVis;
                }
            }
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("ROUNDING " + ex);
        }
    }

    private int GetTitleBarHeightPx()
    {
        int titleBarHeightPx = 32;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96.0;
            int tbHeight = AppWindowTitleBar.IsCustomizationSupported() && _appWindow is not null
                ? _appWindow.TitleBar.Height : 0;
            titleBarHeightPx = tbHeight > 0 ? tbHeight : (int)Math.Round(32 * scale);
        }
        catch { }
        return titleBarHeightPx;
    }

    private void QueueDisplayLayoutRefresh()
    {
        if (_hiddenToTray || _windowClosed || _rt.Exiting) return;
        try
        {
            if (_displayRefreshTimer is null)
            {
                _displayRefreshTimer = DispatcherQueue.CreateTimer();
                _displayRefreshTimer.Interval = TimeSpan.FromMilliseconds(120);
                _displayRefreshTimer.IsRepeating = false;
                _displayRefreshTimer.Tick += OnDisplayRefreshTick;
            }
            _displayRefreshTimer.Stop();
            _displayRefreshTimer.Start();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("DISPLAY-QUEUE " + ex);
        }
    }

    private void OnDisplayRefreshTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_hiddenToTray || _windowClosed || _rt.Exiting) return;
        RefreshDisplayLayout();
    }

    private void RefreshDisplayLayout(DockRect? workOverride = null)
    {
        if (_hiddenToTray || _windowClosed || _rt.Exiting || _appWindow is null) return;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;

            var displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Nearest)
                ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is null && workOverride is null) return;

            var area = displayArea?.WorkArea ?? default;
            var work = workOverride ?? new DockRect(area.X, area.Y, area.Width, area.Height);
            if (work.Width <= 0 || work.Height <= 0) return;

            uint dpi = GetDpiForWindow(hwnd);
            double scale = (dpi > 0 ? Math.Max(96u, dpi) : 96u) / 96.0;
            _rt.AddDiagnostic($"DISPLAY scale={scale:F2} work={work} position={_appWindow.Position} size={_appWindow.Size}");
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                try
                {
                    presenter.PreferredMinimumWidth = Math.Max(1, Math.Min(work.Width, (int)(420 * scale)));
                    presenter.PreferredMinimumHeight = Math.Max(1, Math.Min(work.Height, (int)(560 * scale)));
                }
                catch { }

                if (presenter.State == OverlappedPresenterState.Restored)
                {
                    var position = _appWindow.Position;
                    var size = _appWindow.Size;
                    var current = new DockRect(position.X, position.Y, size.Width, size.Height);
                    var fitted = EdgeDockGeometry.Fit(current, work);
                    bool sizeChanged = fitted.Width > 0 && fitted.Height > 0
                        && (fitted.Width != current.Width || fitted.Height != current.Height);
                    bool posChanged = fitted.X != current.X || fitted.Y != current.Y;
                    if (sizeChanged && posChanged)
                        _appWindow.MoveAndResize(new RectInt32(fitted.X, fitted.Y, fitted.Width, fitted.Height));
                    else if (sizeChanged)
                        _appWindow.Resize(new SizeInt32(fitted.Width, fitted.Height));
                    else if (posChanged)
                        _appWindow.Move(new PointInt32(fitted.X, fitted.Y));
                }
            }
            if (!_uiBuilt) return;
            _titleBarInset = double.NaN;
            _titleBarRegionApplied = false;
            _windowRounding?.Reset();
            ApplyTitleBarMetrics();
            UpdateTitleBarInset();
            QueueTitleBarInteractiveRegion();
            QueueSettingsInputLayout();
            _windowRounding?.UpdateRegion(_appWindow, redraw: true);
            QueueWindowRoundingVisuals();
        }
        catch (Exception ex) { _rt.AddLog("显示布局更新失败：" + ex.Message); }
    }

    /// <summary>自定义标题栏。内容树重建后必须重新挂一次（元素实例已换）。</summary>
    private void ApplyTitleBar()
    {
        try
        {
            ExtendsContentIntoTitleBar = true;
            AppTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            SetTitleBar(AppTitleBar);
            ApplyTitleBarMetrics();
        }
        catch { }

        // 右侧留白必须问系统要：caption 按钮宽度随 DPI 变化，写死 146 在 150%/200% 下会错位
        UpdateTitleBarInset();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting) return;
            try
            {
                ApplyTitleBarMetrics();
                UpdateTitleBarInset();
                UpdateTitleBarInteractiveRegion();
                UpdateWindowRounding();
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("TITLEBAR-INIT " + ex);
            }
        });
    }

    private bool _heightOptionTried;
    private int _titleIconBucket;

    /// <summary>
    /// 标题栏小图标按系统缩放挑位图，不做「一张大图缩到 16」。
    ///
    /// 16 逻辑像素在 100/125/150/200% 下分别占 16/20/24/32 物理像素，取不小于需求的
    /// 那一张（175% 要 28，用 32 那张缩小，比把 24 那张拉大清楚）。这些小尺寸用的是
    /// icon-tiny（无学士帽），带帽的版本缩到 16px 只会剩一团白点。
    /// </summary>
    private void ApplyTitleIcon()
    {
        if (TitleIcon is null) return;

        double scale = 1.0;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            scale = GetDpiForWindow(hwnd) / 96.0;
        }
        catch { }
        if (scale <= 0) scale = 1.0;

        double need = 16 * scale;
        int bucket = need <= 16 ? 100 : need <= 20 ? 125 : need <= 24 ? 150 : 200;
        if (bucket == _titleIconBucket) return;
        _titleIconBucket = bucket;

        try
        {
            TitleIcon.Source = new BitmapImage(
                new Uri($"ms-appx:///Assets/titlebar/icon.scale-{bucket}.png"));
        }
        catch (Exception ex) { _rt.AddLog("标题栏图标加载失败：" + ex.Message); }
    }

    /// <summary>
    /// 标题栏行高跟着系统给的真实标题栏高度走。
    ///
    /// 用 Standard：32 逻辑像素，系统的 caption 按钮也是 46×32 贴右沿排，
    /// 行高与按钮同高同中线，不需要再靠 ±3 像素的偏移去凑。
    /// （Tall 会把三枚按钮拉到 41 逻辑像素高，与 Fluent 的 32 规格不符。）
    /// </summary>
    private void ApplyTitleBarMetrics()
    {
        ApplyTitleIcon();
        if (_appWindow is null || TitleBarRow is null) return;

        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            if (Math.Abs(TitleBarRow.Height.Value - 32) > 0.5)
                TitleBarRow.Height = new GridLength(32);
            return;
        }

        if (!_heightOptionTried)
        {
            _heightOptionTried = true;
            try
            {
                var tb = _appWindow.TitleBar;
                tb.PreferredHeightOption = TitleBarHeightOption.Standard;
                Trace($"标题栏高度：opt={tb.PreferredHeightOption} 物理高={tb.Height} " +
                      $"inset={tb.RightInset}");
            }
            catch (Exception ex) { Trace("Standard 设置失败：" + ex.Message); }
        }

        // ⚠ TitleBar.Height 与 RightInset 一样是【物理像素】，XAML 用逻辑像素。
        // 不除 DPI 的话 175% 下会把 72 当成 72 逻辑像素，齿轮比系统按钮低一截。
        double h;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            double px = _appWindow.TitleBar.Height;
            h = px > 0 ? px / scale : 32;
            if (h < 20 || h > 120) h = 32;
        }
        catch { h = 32; }

        if (Math.Abs(TitleBarRow.Height.Value - h) > 0.5)
            TitleBarRow.Height = new GridLength(h);
    }

    /// <summary>
    /// 把标题栏右侧让给系统的三枚按钮。
    ///
    /// RightInset 是物理像素，除以 DPI 就是客户区里那一栏的宽度——caption 按钮
    /// 本来就贴着客户区右沿排，不用再补窗口边框（补了齿轮会压到最小化身上）。
    /// 齿轮自己的宽度也按 caption 按钮的真实宽度算，跟它们一样宽才对得上。
    /// </summary>
    private void UpdateTitleBarInset()
    {
        if (_appWindow is null || AppTitleBar is null) return;

        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            if (Math.Abs(138.0 - _titleBarInset) >= 0.5)
            {
                _titleBarInset = 138.0;
                AppTitleBar.Margin = new Thickness(0, 0, 138.0, 0);
            }
            return;
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1.0;

            int insetPx = _appWindow.TitleBar.RightInset;
            double inset = insetPx > 0 ? insetPx / scale : 138.0;
            if (inset <= 0 || inset > 400) inset = 138.0;

            if (Math.Abs(inset - _titleBarInset) < 0.5) return;

            _titleBarInset = inset;
            _titleBarInsetText =
                $"raw={insetPx} scale={scale:F2} logical={inset:F1} " +
                $"tbH={_appWindow.TitleBar.Height} opt={_appWindow.TitleBar.PreferredHeightOption}";
            AppTitleBar.Margin = new Thickness(0, 0, inset, 0);
        }
        catch (Exception ex)
        {
            _titleBarRegion = "inset-err:" + ex.GetType().Name;
        }
    }

    private void QueueTitleBarInteractiveRegion()
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting || _titleBarRegionQueued) return;
        _titleBarRegionQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _titleBarRegionQueued = false;
            UpdateTitleBarInteractiveRegion();
        })) _titleBarRegionQueued = false;
    }

    private void QueueTitleBarLayoutUpdate()
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting || _titleBarLayoutQueued) return;
        _titleBarLayoutQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _titleBarLayoutQueued = false;
            if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting) return;
            try
            {
                UpdateTitleBarInset();
                UpdateTitleBarInteractiveRegion();
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("TITLEBAR-SIZE " + ex);
            }
        })) _titleBarLayoutQueued = false;
    }

    /// <summary>
    /// 标题栏上已经没有自定义按钮了（设置入口收到左侧导航里），
    /// 这里只需保证直通区域是空的，整条标题栏都归系统拖动。
    /// </summary>
    private void UpdateTitleBarInteractiveRegion()
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting || _appWindow is null || _titleBarRegionApplied) return;

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            var id = Win32Interop.GetWindowIdFromWindow(hwnd);
            InputNonClientPointerSource.GetForWindowId(id)
                .SetRegionRects(NonClientRegionKind.Passthrough, Array.Empty<RectInt32>());
            _titleBarRegion = "none";
            _titleBarRegionApplied = true;
        }
        catch (Exception ex)
        {
            _titleBarRegion = "err:" + ex.GetType().Name;
        }
    }

    // ────────────────────────── 页面导航（NavigationView） ──────────────────────────

    private enum NavPage
    {
        Home,
        Settings,
        Advanced,
        About
    }

    private NavPage _page = NavPage.Home;
    private bool _navSyncing;

    /// <summary>只切可见性，不动动画。重建内容树后恢复停留页面也走这里。</summary>
    private void ApplyPageVisibility(NavPage page)
    {
        if (!_uiBuilt) return;

        // 先把输入行的三列布局算好，再让页面可见。
        // 反过来做的话，设置页会先按 XAML 里的默认列宽排一遍、可见后再跳成 240，
        // 那一下跳变就是切到设置页时看到的"抖"。
        UpdateSettingsInputLayout();

        HomePage.Visibility = page == NavPage.Home ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == NavPage.Settings ? Visibility.Visible : Visibility.Collapsed;
        AdvancedPage.Visibility = page == NavPage.Advanced ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = page == NavPage.About ? Visibility.Visible : Visibility.Collapsed;

        _page = page;
        _settingsOpen = page != NavPage.Home;

        SyncNavSelection(page);

        // 隐藏页里的开关还没量过尺寸，切过来之后补量几拍（模板铺开有先后）
        ScheduleFitToggles();

        if (page == NavPage.Advanced)
        {
            SyncConditionalExpanderChevrons();
            DispatcherQueue.TryEnqueue(SyncConditionalExpanderChevrons);
        }

        // 齿轮显隐变了，标题栏的直通区域要跟着重报
        QueueTitleBarInteractiveRegion();
    }

    private void ScheduleFitToggles()
    {
        if (FitToggleWidths()) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (FitToggleWidths()) return;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => FitToggleWidths());
        });
    }

    // ────────────────────────── 设置页输入卡自适应 ──────────────────────────

    private bool? _inputsStacked;

    /// <summary>开关轨道实测宽度，量到一次后全页复用，避免隐藏页切过去时再补量。</summary>
    private static double? _toggleWidthCache;

    /// <summary>
    /// 学号 / 密码 / 出口运营商三张卡：窗口够宽时输入框与标题同一行、固定 240 靠右；
    /// 卡片宽度小于 440 逻辑像素才换到标题下方并铺满。
    ///
    /// 判据用「窗口宽 - 左侧导航栏 - 页面左右留白」，也就是卡片真实宽度：
    /// 520 的默认窗口卡片正好 440，不换行；420 时是 340，换行。
    /// </summary>
    private void QueueSettingsInputLayout()
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting || _settingsInputLayoutQueued) return;
        _settingsInputLayoutQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _settingsInputLayoutQueued = false;
            try { UpdateSettingsInputLayout(); }
            catch (Exception ex) { _rt.AddDiagnostic("SETTINGS-LAYOUT " + ex); }
        })) _settingsInputLayoutQueued = false;
    }

    private void UpdateSettingsInputLayout()
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting || Root is null) return;

        double width = Root.ActualWidth;
        if (width <= 0) return;

        // 卡片真实宽度 = 客户区宽 - 左侧导航 48 - 页面左右留白 32。
        // 实测：520 窗口客户区约 506，卡片 426；420 窗口卡片 340。
        // 阈值取 420 —— 426 不换行、340 换行，正好分在 520 / 420 两档之间。
        // （按字面 440 卡的话，520 的卡片 426 也会被判成窄窗，默认窗口就换行了。）
        const double NavAndPadding = 80;
        double cardWidth = width - NavAndPadding;
        bool stacked = cardWidth < 420;
        if (_inputsStacked == stacked) return;
        _inputsStacked = stacked;

        ApplyInputRow(AccountIcon, AccountBox, AccountColumn, stacked);
        ApplyInputRow(PwdIcon, PasswordInputHost, PasswordColumn, stacked);
        ApplyInputRow(OperatorIcon, DefaultOperatorBox, OperatorColumn, stacked);
        ApplyInputRow(ProbeInternalIcon, DeviceGuardProbeTargetBox, ProbeInternalColumn, stacked);
        ApplyInputRow(ProbeExternalIcon, DeviceGuardExternalProbeTargetBox, ProbeExternalColumn, stacked);
    }

    private static void ApplyInputRow(FontIcon icon, FrameworkElement input, ColumnDefinition column, bool stacked)
    {
        Grid.SetRow(input, stacked ? 1 : 0);
        Grid.SetColumn(input, stacked ? 1 : 2);
        Grid.SetColumnSpan(input, stacked ? 2 : 1);
        input.Width = stacked ? double.NaN : 240;
        input.MaxWidth = stacked ? double.PositiveInfinity : 240;
        input.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        input.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(0);

        // 图标始终跟标题那一行对齐；换行后控件在下一行，图标不跟着往下沉
        Grid.SetRowSpan(icon, 1);
        column.Width = new GridLength(stacked ? 0 : 240);
    }

    /// <summary>代码里跳页时把左栏选中项拉回来，别让导航和内容对不上。</summary>
    private void SyncNavSelection(NavPage page)
    {
        var item = page switch
        {
            NavPage.Settings => NavSettings,
            NavPage.Advanced => NavAdvanced,
            NavPage.About => NavAbout,
            _ => NavHome
        };

        if (ReferenceEquals(Nav.SelectedItem, item)) return;

        _navSyncing = true;
        try { Nav.SelectedItem = item; } catch { }
        _navSyncing = false;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_uiBuilt || _navSyncing) return;

        var tag = (args.SelectedItemContainer as NavigationViewItem)?.Tag as string;
        var page = tag switch
        {
            "settings" => NavPage.Settings,
            "advanced" => NavPage.Advanced,
            "about" => NavPage.About,
            _ => NavPage.Home
        };

        Navigate(page);
    }

    /// <summary>整页切换。内容多的页给它一段和首帧一致的入场。</summary>
    private void Navigate(NavPage page, bool animate = true)
    {
        if (!_uiBuilt) return;

        bool changed = _page != page;
        ApplyPageVisibility(page);

        if (!animate || !changed) return;

        switch (page)
        {
            case NavPage.Settings:
                SettingsPage.ChangeView(null, 0, null, true);
                Reenter(AccountCard, 0);
                Reenter(BehaviorCard, 30);
                break;

            case NavPage.Advanced:
                AdvancedPage.ChangeView(null, 0, null, true);
                Reenter(IntervalCard, 0);
                Reenter(DeviceGuardCard, 30);
                Reenter(RulesCard, 45);
                break;

            case NavPage.About:
                AboutPage.ChangeView(null, 0, null, true);
                Reenter(AboutCard, 0);
                break;

            default:
                HomePage.ChangeView(null, 0, null, true);
                Reenter(StatusCard, 0);
                Reenter(DeviceCard, 30);
                Reenter(LogCard, 45);
                break;
        }

    }

    /// <summary>自检代码仍在用这个入口：true 去设置页，false 回主页。</summary>
    private void ShowSettingsPage(bool settings, bool animate = true) =>
        Navigate(settings ? NavPage.Settings : NavPage.Home, animate);

    /// <summary>
    /// 换页入场只做 120ms 淡入，不带位移。
    ///
    /// 原来用 FallIn（12px 上移 + 320ms）并给三张卡错开 0/30/45ms 延迟，
    /// 切页那一下会看到卡片先整体上跳、再各自落位，就是"先抖动一会儿才稳定"。
    /// 页面本来就不是重建的，入场动画纯属多余，短暂淡入足够遮盖首帧。
    /// </summary>
    private static void Reenter(FrameworkElement el, int delayMs)
    {
        if (el is null) return;
        el.Opacity = 0;
        Fx.FadeTo(el, 1f, 120);
    }

    /// <summary>标题栏首次布局完成（以及每次改尺寸、换显示器改 DPI）时，按钮才量得到实际宽高。</summary>
    private void OnTitleBarSized(object sender, SizeChangedEventArgs e)
    {
        if (!_uiBuilt || _hiddenToTray || _windowClosed || _rt.Exiting) return;
        QueueTitleBarLayoutUpdate();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        try
        {
            if (OnCloseRequested()) args.Cancel = true;
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("APPWINDOW-CLOSING " + ex);
        }
    }

    /// <summary>窗口最小化：延迟一拍归还工作集，避免打断最小化过渡动画。</summary>
    private async void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        try
        {
            if (_windowClosed || _rt.Exiting) return;

            // 齿轮的点击区按客户区坐标算，窗口一改尺寸就得重报
            if (args.DidSizeChange)
                QueueTitleBarInteractiveRegion();
            if (args.DidSizeChange || args.DidPresenterChange)
            {
                if (_windowRounding?.Enabled == true && !_hiddenToTray)
                    _windowRounding.UpdateRegion(_appWindow, redraw: false);
                QueueWindowRoundingVisuals();
            }

            if (!args.DidPresenterChange) return;
            if (sender.Presenter is not OverlappedPresenter presenter) return;
            if (presenter.State != OverlappedPresenterState.Minimized) return;

            await Task.Delay(1200);
            if (!_uiBuilt || _windowClosed || _rt.Exiting) return;
            if (sender.Presenter is OverlappedPresenter current && current.State == OverlappedPresenterState.Minimized)
                MemoryOptimizer.TrimInBackground(delayMs: 0, force: true);
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("APPWINDOW-CHANGED " + ex);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    internal string RectOf(FrameworkElement el)
    {
        try
        {
            var p = el.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, 0));
            return $"({p.X:F1},{p.Y:F1}) {el.ActualWidth:F1}x{el.ActualHeight:F1}";
        }
        catch
        {
            return "n/a";
        }
    }

    // ────────────────────────── 视图构建 / 拆卸 ──────────────────────────

    /// <summary>构建内容树（首次与从托盘召回时都会走这里）。</summary>
    private void BuildUi()
    {
        if (_uiBuilt) return;

        // These values describe the previous controls, not the new XAML tree.
        _inputsStacked = null;
        _titleBarInset = double.NaN;
        _titleBarRegionApplied = false;
        _rawLogLoaded = false;
        _pendingRawLogs.Clear();

        // 生成的 InitializeComponent() 带 _contentLoaded 守卫，第二次调用会直接返回。
        // 想重建整棵树必须先把这个标志复位，否则所有控件字段都会是 null。
        _contentLoaded = false;
        InitializeComponent();

        ApplyTitleBar();
        ApplyCommandLineOverrides();

        LogList.ItemsSource = RawLogs;
        LogEvents.ItemsSource = Events;
        ShowVersion();
        ShowUpdateLink();

        // 先置位再灌值：ApplyState 都会检查 _uiBuilt
        _uiBuilt = true;

        LoadSettingsToUi();
        FillLogsFromRuntime();
        WireEvents();
        OnDeviceListChanged();

        // 在线设备默认就加载：进窗口就看到当前在线几台，不用再点一次刷新。
        // 放在这里而不是构造函数里，是为了让「加载中」的状态能正常显示出来。
        if (!_rt.IsUiTest) _ = RefreshDevicesAsync();

        ApplyThemeColors();
        ApplyBackdropFallbackBackground();
        UpdateWindowRounding();
        ApplyState(_rt.State, _rt.LastResult, animate: false);

        // 重建窗口时验证码可能已经在了（从托盘召回的情形）
        _ = SyncCaptchaAsync();

        // 时长与倒计时每秒走一格；窗口拆掉时随 _uiBuilt 一起停
        StartUiClock();

        // XAML 重建后默认停在首页，把离开前那一页补回来
        ApplyPageVisibility(_page);

        // 首帧把焦点停在根上：否则框架会把焦点丢给第一个可聚焦按钮（「立即连接」），
        // 打开窗口就顶着一圈焦点框，像是被人点过一样。
        try { Root.Focus(FocusState.Programmatic); } catch { }
    }

    /// <summary>
    /// 拆掉内容树：先落盘，再把 Content 置空并清掉所有命名控件字段，
    /// 让整棵树（含 ListView 容器、文本排版缓存）真正可被回收。
    /// </summary>
    private void TeardownUi()
    {
        if (!_uiBuilt) return;

        PersistToStore();
        _uiBuilt = false;
        _uiReady = false;
        _shownDialog?.Hide();

        // 文本控件跟着树一起没了，重建后要重新等后台推一次守卫状态
        _guardStatusSeen = false;

        try { LogList.ItemsSource = null; } catch { }
        try { LogEvents.ItemsSource = null; } catch { }
        Logs.Clear();
        Events.Clear();
        RawLogs.Clear();
        _pendingLogs.Clear();
        _pendingRawLogs.Clear();
        _rawLogLoaded = false;
        _logFlush?.Stop();
        _logFlush = null;
        _uiClock?.Stop();

        try { SetTitleBar(null); } catch { }
        Content = null;
        DropElementReferences();

        // XAML 卸载有一部分是异步的，等一拍并在后台线程回收，避免阻塞 UI 线程。
        MemoryOptimizer.TrimInBackground(delayMs: 600, force: true);
    }

    /// <summary>关于卡片里的版本号直接读程序集，别再手写一份（以前写死 1.0.0，升级后就对不上了）。</summary>
    private void ShowUpdateLink()
    {
        if (UpdateLink is null || _rt.NewReleaseTag is not { } tag) return;

        UpdateLink.Content = $"发现新版本 {tag} · 前往下载";
        UpdateLink.NavigateUri = new Uri(ReleaseUpdateCheck.ReleaseUrl(tag));
        UpdateLink.Visibility = Visibility.Visible;
    }

    private void ShowVersion()
    {
        try
        {
            var v = typeof(MainWindow).Assembly.GetName().Version;
            AboutVersionText.Text = v is null ? "版本 —" : $"版本 {v.Major}.{v.Minor}.{v.Build}";
        }
        catch { }
    }

    /// <summary>按名字找模板里的子元素（自检用来量开关轨道、输入框内层）。</summary>
    private static FrameworkElement? FindDescendant(DependencyObject root, string name)
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name) return fe;

            var hit = FindDescendant(child, name);
            if (hit is not null) return hit;
        }

        return null;
    }

    /// <summary>把 x:Name 生成的控件字段全部置空，断开它们对已卸载树的强引用。</summary>
    private void DropElementReferences()    {
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var f in GetType().GetFields(flags))
        {
            if (f.IsInitOnly || f.IsStatic) continue;
            if (f.Name == nameof(_shownDialog)) continue;
            if (!typeof(DependencyObject).IsAssignableFrom(f.FieldType)) continue;

            try { f.SetValue(this, null); } catch { }
        }
    }

    /// <summary>
    /// 首帧入场：和系统设置页一样，300ms、12px、每张卡错开 30ms。
    /// 只给当前那一页的卡片做——隐藏页里的元素做动画既看不见又白费一次合成。
    /// </summary>
    private void PlayIntro()
    {
        if (!_uiBuilt) return;

        // 从托盘召回时可能停在别的页，XAML 重建后默认是首页，这里补回来
        ApplyPageVisibility(_page);

        switch (_page)
        {
            case NavPage.Settings:
                Reenter(AccountCard, 0);
                Reenter(BehaviorCard, 30);
                break;

            case NavPage.Advanced:
                Reenter(IntervalCard, 0);
                Reenter(DeviceGuardCard, 30);
                Reenter(RulesCard, 45);
                break;

            case NavPage.About:
                Reenter(AboutCard, 0);
                break;

            default:
                Reenter(StatusCard, 0);
                Reenter(DeviceCard, 30);
                Reenter(LogCard, 45);
                break;
        }
    }

    /// <summary>从托盘召回：内容树在就只显示，不在就重建后再显示。</summary>
    public void RestoreFromTray()
    {
        _edgeDock?.Reveal();
        _edgeDock?.SetEnabled(true);
        _hiddenToTray = false;

        BuildUi();

        try { _appWindow?.Show(); } catch { }
        Activate();
        RefreshDisplayLayout();
        UpdateWindowRounding();

        try { SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)); } catch { }

        PlayIntro();

        RunStartupHooks();
    }

    private void HideToTray()
    {
        if (_rt.Tray?.IsVisible != true) return;
        _edgeDock?.Reveal();
        _edgeDock?.SetEnabled(false);

        _hiddenToTray = true;
        _saveTimer.Stop();
        try { _displayRefreshTimer?.Stop(); } catch { }

        try { _appWindow?.Hide(); } catch { }
        _windowRounding?.Reset();

        TeardownUi();
        _rt.AddLog("窗口已收进托盘，界面资源已释放");
    }

    /// <summary>返回 true 表示已转成驻留托盘，窗口不关闭。</summary>
    private bool OnCloseRequested()
    {
        Trace($"close-requested exiting={_rt.Exiting} tray={(_rt.Store.Settings.MinimizeToTray ? 1 : 0)}");

        if (_rt.Exiting) return !_rt.ShutdownComplete;
        if (_closeQueued) return true;
        // Unload XAML after the native close/display/DPI message stack has unwound.
        _closeQueued = true;
        bool queued = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_windowClosed || _rt.Exiting) return;
                if (_rt.Store.Settings.MinimizeToTray && _rt.EnsureTrayVisible()) HideToTray();
                else _rt.Exit("window-close");
            }
            catch (Exception ex)
            {
                _rt.AddLog("关闭窗口失败：" + ex.Message);
                _rt.AddDiagnostic("CLOSE-REQ " + ex);
            }
            finally { _closeQueued = false; }
        });
        if (!queued) _closeQueued = false;
        return queued;
    }

    internal static void Trace(string msg)
    {
        if (AppRuntime.Current is { } runtime) runtime.AddDiagnostic("WINDOW " + msg);
        else AppRuntime.TraceLine(msg);
    }

    internal static string Mem()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            return $"ws={(int)(p.WorkingSet64 / 1024)}KB priv={(int)(p.PrivateMemorySize64 / 1024)}KB";
        }
        catch { return "n/a"; }
    }

    // ────────────────────────── 系统配色 ──────────────────────────

    private void OnThemeChanged()
    {
        if (!_uiBuilt) return;
        try
        {
            ApplyThemeColors();
            ApplyBackdropFallbackBackground();
            ApplyState(_lastState, _rt.LastResult, animate: false);
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("THEME " + ex);
        }
    }

    private void ApplyThemeColors()
    {
        if (!_uiBuilt) return;

        try
        {
            _theme.Refresh(Root.ActualTheme == ElementTheme.Dark);
            RepaintState(_lastState);
        }
        catch { }
    }

    private void ApplyBackdropFallbackBackground()
    {
        if (_hasSystemBackdrop || !_uiBuilt || Root is null) return;
        try
        {
            var resources = Application.Current?.Resources;
            if (resources is null) return;
            if ((resources.TryGetValue("SolidBackgroundFillColorBaseBrush", out var value)
                 || resources.TryGetValue("ApplicationPageBackgroundThemeBrush", out value))
                && value is Brush brush)
            {
                Root.Background = brush;
            }
        }
        catch { }
    }

    /// <summary>
    /// 界面上显示的这一个状态：标题、一句人话、图标、颜色、是否转圈。
    /// 全程序只有这里能产出状态文案 —— 设备读取失败、日志里的告警都不参与，
    /// 否则就会出现「顶部已连接、下面说连不上」这种自相矛盾。
    /// </summary>
    private readonly record struct StateView(string Title, string Subtitle, string Glyph, Color Color, bool Busy)
    {
        public bool Online => Title == "已连接";
    }

    /// <summary>把巡检状态 + 门户可达性折算成唯一可信的界面状态。</summary>
    private StateView DescribeState(ConnState state, LoginResult? result)
    {
        bool portalDown = _rt.PortalDown;

        switch (state)
        {
            case ConnState.Online:
                string rhythm = _rt.Store.Settings.AutoReconnect
                    ? "校园网正常，正在自动保持在线"
                    : "校园网正常";
                return new StateView("已连接", rhythm, "\uE73E", _theme.Success, false);

            case ConnState.Connecting:
                return new StateView("正在认证", "正在向认证服务器提交账号信息…", "\uE895", _theme.Accent, true);

            case ConnState.Checking:
                return new StateView("正在检测", "正在确认当前网络是否已经认证", "\uE72C", _theme.Accent, true);

            case ConnState.CaptchaRequired:
                return new StateView("正在认证", "需要输入图片验证码才能继续", "\uE8D7", _theme.Caution, false);

            case ConnState.Offline when portalDown:
                return new StateView("未接入校园网", "请先连接校园 Wi-Fi 或网线", "\uE774", _theme.Neutral, false);

            case ConnState.Offline:
                return new StateView("未连接", "点下面的按钮登录校园网", "\uE7BA", _theme.Caution, false);

            case ConnState.Failed when portalDown:
                return new StateView("未接入校园网", "请先连接校园 Wi-Fi 或网线", "\uE774", _theme.Neutral, false);

            case ConnState.Failed:
                string why = result?.Message is { Length: > 0 } m && m != "未认证"
                    ? m
                    : "账号或密码可能不对";
                return new StateView("认证失败", why, "\uE783", _theme.Critical, false);

            default:
                return new StateView("准备就绪", "正在读取本机状态…", "\uE7E8", _theme.Neutral, false);
        }
    }

    /// <summary>把当前状态对应的图标/圆底/进度环重新上色（复用画刷，避免每轮巡检都分配）。</summary>
    private void RepaintState(ConnState state)
    {
        var view = DescribeState(state, _rt.LastResult);
        var brush = BrushCache.Get(view.Color);

        bool glyphChanged = StateIcon.Glyph != view.Glyph;

        StateIcon.Foreground = brush;
        StateIcon.Glyph = view.Glyph;
        BusyRing.Foreground = brush;

        // 忙碌时只留系统进度环，圆底收起来 —— 一个实心淡色圆盘垫在环后面更像"压了个饼"
        HaloRing.Fill = BrushCache.Get(ThemeColors.WithAlpha(view.Color, view.Online ? 0.14 : 0.10));
        HaloRing.Visibility = view.Busy ? Visibility.Collapsed : Visibility.Visible;

        BusyRing.IsActive = view.Busy;
        BusyRing.Visibility = view.Busy ? Visibility.Visible : Visibility.Collapsed;
        StateIcon.Visibility = view.Busy ? Visibility.Collapsed : Visibility.Visible;

        // 图标切换时弹一下，比硬换字形更容易被眼睛接住
        if (glyphChanged && !view.Busy) Fx.Pop(StateIcon, 0.9f, 280);
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        try
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (args.WindowActivationState == WindowActivationState.Deactivated) return;
            _edgeDock?.Reveal();

            if (_startHidden)
            {
                _startHidden = false;
                HideToTray();
                return;
            }

            // 窗口被激活说明用户可能刚换了网：后台刷新接入方式与规则卡片，避免阻塞 UI 线程
            QueueRulesAccessRefresh(invalidate: true);

            // 首帧布局这时才算完，齿轮才量得到实际宽高
            QueueTitleBarInteractiveRegion();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("ACTIVATE " + ex);
        }
    }

    // ────────────────────────── 初始化 ──────────────────────────

    /// <summary>开发期用：--dark 强制深色，配合 --snapshot 验证界面。</summary>
    private void ApplyCommandLineOverrides()
    {
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.Equals("--dark", StringComparison.OrdinalIgnoreCase))
            {
                Root.RequestedTheme = ElementTheme.Dark;
            }
        }
    }

    private void LoadSettingsToUi()
    {
        bool ready = _uiReady;
        _uiReady = false;
        var s = _rt.Store.Settings;

        AccountBox.Text = s.Account;
        PwdBox.Password = _rt.Store.LoadPassword();
        int operatorIndex = Array.IndexOf(new[] { Operator.Campus, Operator.Mobile, Operator.Unicom, Operator.Telecom }, s.Operator);
        if (operatorIndex < 0) operatorIndex = 1;
        DefaultOperatorBox.SelectedIndex = operatorIndex;
        QuickOperatorBox.SelectedIndex = operatorIndex;
        int hours = Math.Clamp(s.ReauthenticateIntervalHours, 0, 8760);
        ReauthenticateSwitch.IsOn = hours > 0;
        ReauthenticateUnitBox.SelectedIndex = hours > 0 && hours % 24 == 0 ? 1 : 0;
        ReauthenticateValueBox.Value = hours == 0 ? 24 : ReauthenticateUnitBox.SelectedIndex == 1 ? hours / 24 : hours;
        UpdateReauthenticateControls();
        AutoStartSwitch.IsOn = s.AutoStart && StartupManager.IsEnabled();
        QuickAutoStartSwitch.IsOn = AutoStartSwitch.IsOn;
        AutoReconnectSwitch.IsOn = s.AutoReconnect;
        QuickReconnectSwitch.IsOn = s.AutoReconnect;
        TraySwitch.IsOn = s.MinimizeToTray;
        LockKeepSwitch.IsOn = s.KeepAliveOnLock;

        // 巡检间隔：Slider 的值就是唯一真值，钳到合法范围再落盘
        IntervalSlider.Value = Math.Clamp(s.CheckIntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds);
        UpdateIntervalDesc();

        DeviceGuardSwitch.IsOn = s.DeviceGuardEnabled;
        DeviceGuardThresholdBox.Value = s.DeviceGuardThreshold;
        DeviceGuardProbeTargetBox.Text = s.DeviceGuardProbeTarget;
        DeviceGuardExternalProbeTargetBox.Text = s.DeviceGuardExternalProbeTarget;
        DeviceGuardTimeoutBox.Value = s.DeviceGuardProbeTimeoutSeconds;
        UpdateGuardUiEnabledState();

        // 后台还没推过状态时，卡片底部的占位文案要跟开关一致：
        // 开关明明开着，下面却写「未启用」，看着像坏了。
        if (!_guardStatusSeen)
            DeviceGuardStateText.Text = "尚未检测";

        SyncLegacyHostsBar();
        _uiReady = ready;

        UpdateGuideCard();
        SyncToggleLabels();

        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
    }

    private void UpdateIntervalDesc()
    {
        int seconds = (int)Math.Round(IntervalSlider.Value);
        IntervalValueText.Text = $"{seconds} 秒";
    }

    /// <summary>开关的「开 / 关」文字放在轨道左边，跟 Windows 11 设置应用一致。</summary>
    private void SyncToggleLabels()
    {
        if (!_uiBuilt) return;

        AutoStartState.Text = AutoStartSwitch.IsOn ? "开" : "关";
        QuickAutoStartState.Text = QuickAutoStartSwitch.IsOn ? "开" : "关";
        AutoReconnectState.Text = AutoReconnectSwitch.IsOn ? "开" : "关";
        QuickReconnectState.Text = QuickReconnectSwitch.IsOn ? "开" : "关";
        LockKeepState.Text = LockKeepSwitch.IsOn ? "开" : "关";
        TrayState.Text = TraySwitch.IsOn ? "开" : "关";
        ReauthState.Text = ReauthenticateSwitch.IsOn ? "开" : "关";
        GuardState.Text = DeviceGuardSwitch.IsOn ? "开" : "关";
    }

    /// <summary>
    /// 系统 ToggleSwitch 模板为「开 / 关」文字预留了 154 的 MinWidth，该值由模板内部决定，
    /// 页面级覆盖无效。控件宽度不改的话，轨道会贴在控件左边，右边缘空出一大截。
    /// 这里读模板里轨道（OuterBorder）的实测宽度，把控件夹到刚好等于轨道。
    /// </summary>
    private bool FitToggleWidths()
    {
        if (!_uiBuilt) return true;

        bool allFitted = true;
        foreach (var toggle in new[]
                 {
                     AutoStartSwitch, QuickAutoStartSwitch,
                     AutoReconnectSwitch, QuickReconnectSwitch,
                     LockKeepSwitch, TraySwitch,
                     ReauthenticateSwitch, DeviceGuardSwitch
                 })
        {
            if (toggle is null) continue;
            if (!double.IsNaN(toggle.Width) && toggle.Width > 1) continue;

            // 已经量到过一次就直接套用缓存值。
            // 隐藏页里的开关模板没铺开，量不到轨道宽度，只能等切过去再补；
            // 那一下补量会让卡片右侧控件突然变窄，也是切页抖动的一部分。
            if (_toggleWidthCache is double cached)
            {
                toggle.Width = cached;
                continue;
            }

            var track = FindDescendant(toggle, "OuterBorder");
            if (track is { ActualWidth: > 1 })
            {
                toggle.Width = track.ActualWidth;
                _toggleWidthCache = track.ActualWidth;
            }
            else
            {
                allFitted = false;
            }
        }
        return allFitted;
    }

    /// <summary>还没填学号时，主页顶部先给一张登录引导卡；填过就收起来。</summary>
    private void UpdateGuideCard()
    {
        if (!_uiBuilt) return;

        bool needSetup = string.IsNullOrWhiteSpace(AccountBox.Text);
        GuideCard.Visibility = needSetup ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>守卫关闭时整段折叠，不留一排灰控件。值本身留着，重新打开不用重填。</summary>
    private void UpdateGuardUiEnabledState()
    {
        bool on = DeviceGuardSwitch.IsOn;
        GuardRows.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SetExpanderExpandable(DeviceGuardCard, on);
    }

    private void FillLogsFromRuntime()
    {
        Logs.Clear();
        Events.Clear();

        foreach (var e in _rt.LogSnapshot)
        {
            Logs.Add(e);
            RecordEvent(e);
        }

        while (Logs.Count > MaxLogLines) Logs.RemoveAt(0);

        UpdateLogBadge();
        ScrollLogToEnd();
    }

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

    // ────────────────────────── 连接规则 ──────────────────────────

    private string? _displayedRuleId;
    private int _rulesRefreshVersion;

    private void QueueRulesAccessRefresh(bool invalidate = false)
    {
        if (!_uiBuilt || _windowClosed || _rt.Exiting) return;
        bool needSsid = ConnectionRuleSet.NeedsSsid(_rt.Store.Settings.ConnectionRules);
        if (!invalidate && _rt.Access.IsCacheFresh(needSsid)) return;

        int version = ++_rulesRefreshVersion;
        var root = Root;
        _ = Task.Run(() =>
        {
            try
            {
                if (invalidate) _rt.Access.Invalidate();
                var info = needSsid ? _rt.Access.GetCurrentWithSsid() : _rt.Access.GetCurrent();
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (_uiBuilt && !_windowClosed && !_rt.Exiting
                            && ReferenceEquals(root, Root) && version == _rulesRefreshVersion)
                        {
                            RefreshRulesUi(onlyIfChanged: true, accessOverride: info);
                        }
                    }
                    catch (Exception ex)
                    {
                        _rt.AddDiagnostic("RULES-UI " + ex);
                    }
                });
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("RULES-ACCESS " + ex);
            }
        });
    }

    /// <summary>刷新规则列表与「当前接入 / 生效规则」两行。</summary>
    private void RefreshRulesUi(bool onlyIfChanged = false, NetworkAccessInfo? accessOverride = null)
    {
        if (!_uiBuilt) return;

        var rules = _rt.Store.Settings.ConnectionRules;
        var access = accessOverride ?? _rt.Access.GetCached();
        var profile = _rt.Profiles.Resolve(access);
        var currentLink = access.Kind switch
        {
            NetworkAccessKind.Wired => "有线",
            NetworkAccessKind.Wireless when access.SsidReliable => $"无线 · SSID『{access.Ssid}』",
            NetworkAccessKind.Wireless => "无线",
            _ => "未知"
        };

        var source = profile.Rule is { } rule ? DescribeRule(rule) : "默认账号";
        var activeRule = $"当前使用：{source} · {OperatorName(profile.Operator)}";
        if (access.Kind == NetworkAccessKind.Wireless && !access.SsidReliable && ConnectionRuleSet.NeedsSsid(rules))
        {
            var reason = access.SsidAccessDenied
                ? "Windows 拒绝读取 SSID，请检查位置访问权限"
                : "未能读取 SSID";
            activeRule += $"（{reason}）";
        }

        // 端口这类技术细节挪到探测设置里，规则卡上只说人话
        if (ProbePortText is { } port) port.Text = $"当前连接入口 {profile.Port}";

        var ruleId = profile.Rule?.Id;
        if (onlyIfChanged && _displayedRuleId == ruleId
            && RulesCurrentLinkText.Text == currentLink && RulesActiveText.Text == activeRule)
            return;

        _displayedRuleId = ruleId;
        RulesCurrentLinkText.Text = currentLink;
        RulesActiveText.Text = activeRule;

        var ordered = rules.Where(r => r is not null).ToList();
        var items = new List<RuleItem>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            bool active = string.Equals(ruleId, r.Id, StringComparison.Ordinal);
            items.Add(new RuleItem(
                r,
                active,
                _rt.Store.HasRulePassword(r.CredentialKey),
                canMoveUp: i > 0,
                canMoveDown: i < ordered.Count - 1));
        }

        RulesList.ItemsSource = items;
        bool hasRules = items.Count > 0;
        RulesEmptyPanel.Visibility = hasRules ? Visibility.Collapsed : Visibility.Visible;
        RulesListPanel.Visibility = hasRules ? Visibility.Visible : Visibility.Collapsed;
        RulesFallbackHint.Visibility = hasRules ? Visibility.Visible : Visibility.Collapsed;
        RulesCopyBtn.IsEnabled = hasRules;
    }

    private void OnRulesCopyClicked(object sender, RoutedEventArgs e) => _ = CopyRulesAsync();

    private void OnRulesPasteClicked(object sender, RoutedEventArgs e) => _ = PasteRulesAsync();

    private async Task CopyRulesAsync()
    {
        try
        {
            if (!_uiBuilt || _rt.Exiting) return;
            var rules = _rt.Store.Settings.ConnectionRules;
            if (rules.Count == 0)
            {
                _rt.AddLog("还没有可复制的连接规则");
                return;
            }

            bool hasAnyPassword = rules.Any(r => r is not null && _rt.Store.HasRulePassword(r.CredentialKey));
            var includePwdBox = new CheckBox
            {
                Content = "同时包含各规则的独立密码",
                IsChecked = hasAnyPassword,
                IsEnabled = hasAnyPassword
            };

            var panel = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"将当前 {rules.Count} 条连接规则编码为文本，在另一台设备的「粘贴同步」里粘贴即可。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    includePwdBox,
                    new TextBlock
                    {
                        Text = hasAnyPassword
                            ? "提示：规则文本中密码为明文编码，请勿发到公开群聊或网络。"
                            : "当前所有规则都使用全局密码或未设独立密码。",
                        Style = (Style)Root.Resources["HintStyle"]
                    }
                }
            };

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "复制连接规则",
                Content = panel,
                PrimaryButtonText = "复制到剪贴板",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };

            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

            bool includePwd = includePwdBox.IsChecked == true && hasAnyPassword;
            string token = ConnectionRuleSync.Export(rules, _rt.Store.LoadRulePassword, includePwd);
            CopyToClipboard(token, $"已复制 {rules.Count} 条连接规则到剪贴板" + (includePwd ? "（含密码）" : "（不含密码）"));
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("RULES-COPY " + ex);
        }
    }

    private async Task PasteRulesAsync()
    {
        try
        {
            if (!_uiBuilt || _rt.Exiting) return;

            string initialText = "";
            try
            {
                var view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.Text))
                {
                    string clip = (await view.GetTextAsync())?.Trim() ?? "";
                    if (clip.StartsWith(ConnectionRuleSync.Prefix, StringComparison.OrdinalIgnoreCase)
                        || clip.StartsWith('{'))
                    {
                        initialText = clip;
                    }
                }
            }
            catch { }

            if (!_uiBuilt || _windowClosed || _rt.Exiting) return;

            var inputStyle = (Style)Root.Resources["RowInputStyle"];
            var inputBox = new TextBox
            {
                Style = inputStyle,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 96,
                PlaceholderText = $"粘贴 {ConnectionRuleSync.Prefix}... 规则文本",
                Text = initialText
            };

            var modeBox = new ComboBox
            {
                Style = inputStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            modeBox.Items.Add("合并更新（同网络覆盖，保留其余规则）");
            modeBox.Items.Add("覆盖替换（清空本机旧规则）");
            modeBox.SelectedIndex = 0;

            var previewText = new TextBlock { Style = (Style)Root.Resources["HintStyle"] };
            var errorText = new TextBlock
            {
                Style = (Style)Root.Resources["ErrorTextStyle"],
                Visibility = Visibility.Collapsed
            };

            void UpdatePreview()
            {
                if (string.IsNullOrWhiteSpace(inputBox.Text))
                {
                    previewText.Text = "请粘贴从另一台设备「复制规则」得到的文本。";
                    previewText.Visibility = Visibility.Visible;
                    errorText.Visibility = Visibility.Collapsed;
                    return;
                }

                var p = ConnectionRuleSync.Parse(inputBox.Text);
                if (p.Success)
                {
                    bool hasPwd = p.Entries.Any(e => e.Password is not null);
                    previewText.Text = $"识别到 {p.Entries.Count} 条规则"
                        + (hasPwd ? "（含独立密码）" : "（不含独立密码）")
                        + (p.Warnings.Count > 0 ? $"，已忽略 {p.Warnings.Count} 条无效项" : "");
                    previewText.Visibility = Visibility.Visible;
                    errorText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    previewText.Visibility = Visibility.Collapsed;
                    errorText.Text = p.Error ?? "格式无效";
                    errorText.Visibility = Visibility.Visible;
                }
            }

            inputBox.TextChanged += (_, _) => UpdatePreview();
            UpdatePreview();

            var titleStyle = (Style)Root.Resources["RowTitleStyle"];
            var panel = new StackPanel
            {
                Spacing = 10,
                Width = 340,
                Children =
                {
                    new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "规则文本", Style = titleStyle }, inputBox } },
                    new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "同步方式", Style = titleStyle }, modeBox } },
                    previewText,
                    errorText
                }
            };

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "粘贴同步连接规则",
                Content = panel,
                PrimaryButtonText = "同步",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };

            RuleSyncParseResult? confirmed = null;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                var parsed = ConnectionRuleSync.Parse(inputBox.Text);
                if (!parsed.Success)
                {
                    errorText.Text = parsed.Error ?? "格式无效";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }
                confirmed = parsed;
            };

            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || confirmed is null) return;

            var mode = modeBox.SelectedIndex == 1 ? RuleSyncMode.Replace : RuleSyncMode.Merge;
            var merged = ConnectionRuleSync.Merge(_rt.Store.Settings.ConnectionRules, confirmed.Entries, mode);

            var rollback = new List<(string Key, string? PreviousPassword)>();
            foreach (var (key, pwd) in merged.PasswordsToSave)
            {
                string prev = _rt.Store.LoadRulePassword(key);
                rollback.Add((key, string.IsNullOrEmpty(prev) ? null : prev));
                if (!_rt.Store.SaveRulePassword(key, pwd))
                {
                    foreach (var (rk, rpwd) in rollback)
                        _rt.Store.SaveRulePassword(rk, rpwd);
                    _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
                    return;
                }
            }

            if (!SaveRules(merged.Rules))
            {
                foreach (var (rk, rpwd) in rollback)
                    _rt.Store.SaveRulePassword(rk, rpwd);
                return;
            }

            foreach (var key in merged.CredentialKeysToDelete)
            {
                if (!_rt.Store.DeleteRulePassword(key))
                    _rt.AddLog("部分旧规则的密码清理失败，可忽略");
            }

            RefreshRulesUi();
            QueueRulesAccessRefresh(invalidate: true);
            _rt.TriggerWifiAutoConnect(triggerScan: true);

            string summary = mode == RuleSyncMode.Replace
                ? $"已覆盖同步 {merged.AddedCount} 条连接规则"
                : $"已同步连接规则：新增 {merged.AddedCount} 条，更新 {merged.UpdatedCount} 条";
            if (merged.SkippedCount > 0) summary += $"，跳过 {merged.SkippedCount} 条";
            _rt.AddLog(summary);
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("RULES-PASTE " + ex);
        }
    }

    /// <summary>添加一条规则。</summary>
    private void OnRuleAddClicked(object sender, RoutedEventArgs e) => _ = AddRuleAsync();

    private async Task AddRuleAsync()
    {
        var dialogResult = await ShowRuleDialogAsync(null);
        if (dialogResult is not { } added) return;

        var nextRules = new List<ConnectionRule>(_rt.Store.Settings.ConnectionRules) { added.Rule };
        if (!string.IsNullOrEmpty(added.NewPassword)
            && !_rt.Store.SaveRulePassword(added.Rule.CredentialKey, added.NewPassword))
        {
            _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
            return;
        }

        if (!SaveRules(nextRules))
        {
            _rt.Store.DeleteRulePassword(added.Rule.CredentialKey);
            return;
        }

        _rt.AddLog($"已添加连接规则：{DescribeRule(added.Rule)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: true);
    }

    /// <summary>编辑一条规则。</summary>
    private void OnRuleEditClicked(object sender, RoutedEventArgs e) => _ = EditRuleAsync(sender);

    private async Task EditRuleAsync(object sender)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var dialogResult = await ShowRuleDialogAsync(target);
        if (dialogResult is not { } edited) return;

        var current = _rt.Store.Settings.ConnectionRules;
        int index = current.FindIndex(r => string.Equals(r.Id, target.Id, StringComparison.Ordinal));
        if (index < 0) return;

        var nextRules = new List<ConnectionRule>(current);
        nextRules[index] = edited.Rule;

        string? previousPassword = null;
        bool passwordChanged = !string.IsNullOrEmpty(edited.NewPassword);
        if (passwordChanged)
        {
            previousPassword = _rt.Store.LoadRulePassword(edited.Rule.CredentialKey);
            if (!_rt.Store.SaveRulePassword(edited.Rule.CredentialKey, edited.NewPassword))
            {
                _rt.AddLog("规则密码保存失败，请检查本地配置目录的写入权限");
                return;
            }
        }

        if (!SaveRules(nextRules))
        {
            if (passwordChanged) _rt.Store.SaveRulePassword(edited.Rule.CredentialKey, previousPassword);
            return;
        }

        _rt.AddLog($"已修改连接规则：{DescribeRule(edited.Rule)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: true);
    }

    private void OnRuleMoveUpClicked(object sender, RoutedEventArgs e) => MoveRule(sender, -1);

    private void OnRuleMoveDownClicked(object sender, RoutedEventArgs e) => MoveRule(sender, +1);

    private void MoveRule(object sender, int delta)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var nextRules = ConnectionRuleSet.Move(_rt.Store.Settings.ConnectionRules, target.Id, delta);
        if (!SaveRules(nextRules)) return;

        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
        _rt.TriggerWifiAutoConnect(triggerScan: false);
    }

    /// <summary>删除一条规则（连带删掉它的密码）。</summary>
    private void OnRuleDeleteClicked(object sender, RoutedEventArgs e) => _ = DeleteRuleAsync(sender);

    private async Task DeleteRuleAsync(object sender)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ConnectionRule target) return;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "删除这条连接规则？",
            Content = $"「{DescribeRule(target)}」会被删除，这条规则保存的密码也会一并清除。",
            PrimaryButtonText = "删除",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Secondary
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        var nextRules = _rt.Store.Settings.ConnectionRules
            .Where(r => !string.Equals(r.Id, target.Id, StringComparison.Ordinal))
            .ToList();

        if (!SaveRules(nextRules)) return;

        // 凭据的删除失败只记日志，不阻断删除
        if (!_rt.Store.DeleteRulePassword(target.CredentialKey))
            _rt.AddLog("该规则的密码清理失败，请稍后重试");

        _rt.AddLog($"已删除连接规则：{DescribeRule(target)}");
        RefreshRulesUi();
        QueueRulesAccessRefresh(invalidate: false);
    }

    /// <summary>规则增删改之后统一落盘（不原地修改旧列表，避免后台线程枚举冲突）。</summary>
    private bool SaveRules(List<ConnectionRule> candidateRules)
    {
        var s = _rt.Store.Settings;
        var previous = s.ConnectionRules;
        var valid = ConnectionRuleSet.ValidateSet(candidateRules, out var dropped);

        foreach (var d in dropped) _rt.AddLog($"有一条连接规则未生效：{d}");

        s.ConnectionRules = valid;
        if (!_rt.Store.Save())
        {
            s.ConnectionRules = previous;
            _rt.AddLog("连接规则保存失败，请检查本地配置目录的写入权限");
            return false;
        }

        // 规则变了，生效档案也要跟着重算
        _rt.Access.Invalidate();
        return true;
    }

    private static string DescribeRule(ConnectionRule rule) => rule.MatchType switch
    {
        ConnectionMatchType.Wired => "有线",
        ConnectionMatchType.WirelessAny => "无线（任意 SSID）",
        _ => $"无线（指定 SSID『{rule.Ssid}』）"
    };

    /// <summary>规则编辑对话框。返回 null 表示用户取消。</summary>
    private async Task<(ConnectionRule Rule, string? NewPassword)?> ShowRuleDialogAsync(ConnectionRule? existing)
    {
        bool editing = existing is not null;

        ConnectionRule rule;
        string initialPassword = "";
        if (existing is null)
        {
            // 只在添加规则时读取 SSID，档案解析复用这次查询结果。
            var access = _rt.Access.GetCurrentWithSsid();
            var profile = _rt.Profiles.Resolve(access);
            rule = new ConnectionRule
            {
                Id = Guid.NewGuid().ToString("N"),
                MatchType = access.Kind == NetworkAccessKind.Wireless
                    ? ConnectionMatchType.WirelessSsid
                    : ConnectionMatchType.Wired,
                Ssid = access.SsidReliable ? access.Ssid : "",
                Account = profile.Account,
                Operator = profile.Operator,
                Enabled = true
            };
            initialPassword = profile.Password;
        }
        else
        {
            rule = new ConnectionRule
            {
                Id = existing.Id,
                MatchType = existing.MatchType,
                Ssid = existing.Ssid,
                Account = existing.Account,
                Operator = existing.Operator,
                Enabled = existing.Enabled,
                PasswordRef = existing.PasswordRef
            };
        }

        var inputStyle = (Style)Root.Resources["RowInputStyle"];
        var matchBox = new ComboBox { Style = inputStyle, HorizontalAlignment = HorizontalAlignment.Stretch };
        matchBox.Items.Add("有线");
        matchBox.Items.Add("无线（任意 SSID）");
        matchBox.Items.Add("无线（指定 SSID）");
        matchBox.SelectedIndex = (int)rule.MatchType;

        var ssidBox = new TextBox { Style = inputStyle, MaxLength = 32, PlaceholderText = "例如：校园网", Text = rule.Ssid };
        var accountBox = new TextBox { Style = inputStyle, PlaceholderText = "学号", Text = rule.Account };

        var pwdBox = new PasswordBox
        {
            Style = inputStyle,
            Password = initialPassword,
            PasswordRevealMode = PasswordRevealMode.Peek,
            PlaceholderText = editing ? "留空表示不修改" : "校园网密码"
        };

        var operators = Enum.GetValues<Operator>();
        var operatorBox = new ComboBox
        {
            Style = inputStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = operators.Select(OperatorName).ToArray(),
            SelectedIndex = Array.IndexOf(operators, rule.Operator)
        };

        var errorText = new TextBlock
        {
            Style = (Style)Root.Resources["ErrorTextStyle"],
            Visibility = Visibility.Collapsed
        };

        void UpdateSsidEnabled()
        {
            ssidBox.IsEnabled = matchBox.SelectedIndex == (int)ConnectionMatchType.WirelessSsid;
        }

        matchBox.SelectionChanged += (_, _) => UpdateSsidEnabled();
        UpdateSsidEnabled();

        var panel = new StackPanel { Spacing = 10, Width = 320 };

        var titleStyle = (Style)Root.Resources["RowTitleStyle"];
        var hintStyle = (Style)Root.Resources["HintStyle"];

        void AddRow(string label, string description, Control control)
        {
            panel.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = label, Style = titleStyle },
                    new TextBlock { Text = description, Style = hintStyle },
                    control
                }
            });
        }

        AddRow("匹配方式", "按当前接入方式决定这条规则何时生效", matchBox);
        AddRow("SSID", "无线网络的名称，只在「无线（指定 SSID）」时生效", ssidBox);
        AddRow("账号", "登录校园网用的学号", accountBox);
        AddRow("密码", "该学号对应的密码，编辑时留空表示不修改", pwdBox);
        AddRow("出口", "运营商出口，决定这段流量从哪条链路出去", operatorBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = editing ? "编辑连接规则" : "添加连接规则",
            Content = panel,
            PrimaryButtonText = "保存",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        string? confirmedPassword = null;

        dialog.PrimaryButtonClick += (_, args) =>
        {
            rule.MatchType = (ConnectionMatchType)Math.Max(0, matchBox.SelectedIndex);
            rule.Ssid = rule.MatchType == ConnectionMatchType.WirelessSsid ? ssidBox.Text.Trim() : "";
            rule.Account = accountBox.Text.Trim();
            rule.Operator = operatorBox.SelectedIndex >= 0
                ? operators[operatorBox.SelectedIndex] : Operator.Campus;

            if (!editing && _rt.Store.Settings.ConnectionRules.Count >= ConnectionRuleSet.MaxRules)
            {
                errorText.Text = $"最多只能配置 {ConnectionRuleSet.MaxRules} 条连接规则";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            // 唯一性校验：把别的规则都算上（自己除外）
            var others = new List<ConnectionRule>();
            foreach (var r in _rt.Store.Settings.ConnectionRules)
            {
                if (!string.Equals(r.Id, rule.Id, StringComparison.Ordinal)) others.Add(r);
            }

            var error = ConnectionRuleSet.Validate(rule, others);
            if (error is not null)
            {
                errorText.Text = error;
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;      // 别关掉对话框，让用户改
                return;
            }

            string password = pwdBox.Password;
            if (string.IsNullOrEmpty(password) && !editing)
            {
                // 新建时密码必填：编辑留空是「不改」，新建留空是「没填」
                errorText.Text = "请填写密码";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            confirmedPassword = password;
        };

        var result = await ShowDialogAsync(dialog);
        return result == ContentDialogResult.Primary ? (rule, confirmedPassword) : null;
    }

    /// <summary>规则列表的一行（供界面绑定）。</summary>
    private sealed class RuleItem
    {
        public RuleItem(ConnectionRule rule, bool isActive, bool hasPassword, bool canMoveUp, bool canMoveDown)
        {
            Rule = rule;
            IsActive = isActive;
            CanMoveUp = canMoveUp;
            CanMoveDown = canMoveDown;

            MatchText = rule.MatchType switch
            {
                ConnectionMatchType.Wired => "有线",
                ConnectionMatchType.WirelessAny => "无线（任意 SSID）",
                _ => $"无线（指定 SSID）· SSID：{rule.Ssid}"
            };

            DetailText = $"账号 {rule.Account} · 出口 {DescribeOperator(rule.Operator)} · 密码{(hasPassword ? "已设置" : "未设置")}";
        }

        public ConnectionRule Rule { get; }
        public bool IsActive { get; }
        public bool CanMoveUp { get; }
        public bool CanMoveDown { get; }
        public string MatchText { get; }
        public string DetailText { get; }
    }

    /// <summary>运营商出口的中文名。</summary>
    private static string DescribeOperator(Operator op) => op switch
    {
        Operator.Campus => "校园网直连",
        Operator.Mobile => "中国移动",
        Operator.Unicom => "中国联通",
        Operator.Telecom => "中国电信",
        _ => op.ToString()
    };

    /// <summary>开关关掉时整段折叠，同时隐藏无可展开内容的箭头，避免点开看到空白卡片。</summary>
    private void UpdateReauthenticateControls()
    {
        bool on = ReauthenticateSwitch.IsOn;
        ReauthRows.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SetExpanderExpandable(ReauthExpander, on);
        ReauthenticateValueBox.Maximum = ReauthenticateUnitBox.SelectedIndex == 1 ? 365 : 8760;
    }

    private static void SetExpanderExpandable(Expander? expander, bool expandable)
    {
        if (expander is null) return;
        expander.IsExpanded = expandable;
        var chevron = FindDescendant(expander, "ExpandCollapseChevronBorder")
            ?? FindDescendant(expander, "ExpandCollapseChevron");
        if (chevron is not null)
            chevron.Visibility = expandable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncConditionalExpanderChevrons()
    {
        if (!_uiBuilt) return;
        SetExpanderExpandable(ReauthExpander, ReauthenticateSwitch.IsOn);
        SetExpanderExpandable(DeviceGuardCard, DeviceGuardSwitch.IsOn);
    }

    private void OnConditionalExpanderLoaded(object sender, RoutedEventArgs e)
        => SyncConditionalExpanderChevrons();

    private void OnReauthExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (!_uiBuilt || ReauthenticateSwitch.IsOn) return;
        sender.IsExpanded = false;
    }

    private void OnDeviceGuardExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (!_uiBuilt || DeviceGuardSwitch.IsOn) return;
        sender.IsExpanded = false;
    }

    private void WireEvents()
    {
        ConnectBtn.Click += async (_, _) =>
        {
            try { await OnConnectClicked(); }
            catch (Exception ex) { _rt.AddDiagnostic("CONNECT-BTN " + ex); }
        };

        // 设置页三张输入卡：窗口窄于 440 才把输入框换到标题下方
        Root.SizeChanged += (_, _) => QueueSettingsInputLayout();
        Root.ActualThemeChanged += (_, _) => OnThemeChanged();

        AccountBox.TextChanged += (_, _) =>
        {
            ScheduleSave();
            if (_uiReady) UpdateGuideCard();
        };
        PwdBox.PasswordChanged += (_, _) => ScheduleSave();
        DefaultOperatorBox.SelectionChanged += (_, _) =>
        {
            if (!_uiReady || _syncing) return;
            int index = DefaultOperatorBox.SelectedIndex;
            if (index >= 0)
            {
                _syncing = true;
                try { QuickOperatorBox.SelectedIndex = index; } catch { }
                _syncing = false;
            }
            ScheduleSave();
        };
        ReauthenticateSwitch.Toggled += (_, _) =>
        {
            UpdateReauthenticateControls();
            SyncToggleLabels();
            ScheduleSave();
        };
        ReauthenticateValueBox.ValueChanged += (_, _) => ScheduleSave();
        ReauthenticateValueBox.RegisterPropertyChangedCallback(NumberBox.TextProperty,
            (_, _) => ScheduleSave());
        ReauthenticateUnitBox.SelectionChanged += (_, _) => { UpdateReauthenticateControls(); ScheduleSave(); };

        AutoStartSwitch.Toggled += (_, _) =>
        {
            if (!_uiReady || _syncing) return;
            MirrorToggle(AutoStartSwitch, QuickAutoStartSwitch);
            SyncToggleLabels();
            PersistToStore();
        };
        QuickAutoStartSwitch.Toggled += (_, _) =>
        {
            if (!_uiReady || _syncing) return;
            MirrorToggle(QuickAutoStartSwitch, AutoStartSwitch);
            SyncToggleLabels();
            PersistToStore();
        };
        AutoReconnectSwitch.Toggled += (_, _) =>
        {
            if (!_uiReady || _syncing) return;
            MirrorToggle(AutoReconnectSwitch, QuickReconnectSwitch);
            SyncToggleLabels();
            ScheduleSave();
        };
        QuickReconnectSwitch.Toggled += (_, _) =>
        {
            if (!_uiReady || _syncing) return;
            MirrorToggle(QuickReconnectSwitch, AutoReconnectSwitch);
            SyncToggleLabels();
            ScheduleSave();
        };
        LockKeepSwitch.Toggled += (_, _) =>
        {
            if (!_uiReady) return;
            _rt.Store.Settings.KeepAliveOnLock = LockKeepSwitch.IsOn;
            SyncToggleLabels();
            ScheduleSave();
            _rt.ApplyLockPolicy();   // 开关一动就生效，不用等下次锁屏
        };
        TraySwitch.Toggled += (_, _) =>
        {
            if (!_uiReady) return;
            _rt.Store.Settings.MinimizeToTray = TraySwitch.IsOn;
            SyncToggleLabels();
            ScheduleSave();
            _rt.RefreshTray();
        };
        IntervalSlider.ValueChanged += (_, _) =>
        {
            UpdateIntervalDesc();
            ScheduleSave();
        };

        // 同时在线设备监测
        DeviceGuardSwitch.Toggled += (_, _) =>
        {
            UpdateGuardUiEnabledState();
            SyncToggleLabels();
            ScheduleSave();
            UpdateGuardSummarySettings();
        };
        DeviceGuardThresholdBox.ValueChanged += (_, _) => UpdateGuardSummarySettings();
        DeviceGuardThresholdBox.RegisterPropertyChangedCallback(NumberBox.TextProperty,
            (_, _) => UpdateGuardSummarySettings());
        DeviceGuardProbeTargetBox.TextChanged += (_, _) => ScheduleSave();
        DeviceGuardExternalProbeTargetBox.TextChanged += (_, _) => ScheduleSave();
        DeviceGuardTimeoutBox.ValueChanged += (_, args) =>
        {
            if (!_uiReady) return;
            if (!double.IsNaN(args.NewValue))
                _rt.Store.Settings.DeviceGuardProbeTimeoutSeconds = Math.Clamp((int)Math.Round(args.NewValue), 1, 30);
            ScheduleSave();
        };
        // 「立即检测一次」与「添加规则」的点击在 XAML 里直接绑到处理器，这里不再重复接线

        // 验证码：点按钮或直接回车提交
        CaptchaSubmitBtn.Click += (_, _) => _ = SubmitCaptchaAsync();
        CaptchaRefreshBtn.Click += (_, _) => _ = _rt.Coordinator.RefreshCaptchaAsync();
        CaptchaBox.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            _ = SubmitCaptchaAsync();
        };

        // 主按钮按下时轻微回弹（合成线程 Scale 通道，不参与布局）
        Fx.PressFeedback(ConnectBtn);
        Fx.PressFeedback(CaptchaSubmitBtn);

        // 在线设备：展开时若上次没取到列表，补拉一次；重试走卡片里的链接
        DeviceRetryBtn.Click += async (_, _) =>
        {
            try { await OnDeviceRefreshClicked(); }
            catch (Exception ex) { _rt.AddDiagnostic("DEV-RETRY " + ex); }
        };

        // 日志：复制与清空
        LogCopyBtn.Click += (_, _) => CopyEventLog();
        LogClearBtn.Click += async (_, _) =>
        {
            try { await ClearEventLogAsync(); }
            catch (Exception ex) { _rt.AddDiagnostic("LOG-CLEAR " + ex); }
        };
        RawLogCopyBtn.Click += (_, _) => CopyRawLog();
        RawLogOpenBtn.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "snnu_trace.txt"))
                    { UseShellExecute = true });
            }
            catch (Exception ex) { _rt.AddLog("打开原始日志失败：" + ex.Message); _rt.AddDiagnostic(ex.ToString()); }
        };
        RawLogExpander.Expanding += (_, _) => FillRawLogs();

        LegacyCleanBtn.Click += (_, _) => OnLegacyCleanClicked();
        LegacyDismissBtn.Click += (_, _) =>
        {
            _legacyDismissed = true;
            Fx.Conceal(LegacyHostsBar);
        };

        // ── 主页上的快捷设置（和设置页是同一份配置，双向镜像） ──
        QuickEditAccountBtn.Click += (_, _) =>
        {
            Navigate(NavPage.Settings);
            DispatcherQueue.TryEnqueue(() =>
            {
                try { AccountBox.Focus(FocusState.Programmatic); } catch { }
            });
        };

        QuickOperatorBox.SelectionChanged += async (_, _) =>
        {
            try
            {
                if (!_uiReady) return;
                if (_syncing) return;

                int index = QuickOperatorBox.SelectedIndex;
                if (index < 0) return;

                _syncing = true;
                DefaultOperatorBox.SelectedIndex = index;
                _syncing = false;

                ScheduleSave();

                // 已经连着的时候换出口，旧认证其实挂在原来的出口上，问一句要不要立刻重连
                if (_rt.State != ConnState.Online) return;

                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "换到「" + OperatorName(OperatorAt(index)) + "」？",
                    Content = "现在这条连接还挂在原来的出口上。要立刻重新登录吗？不重连的话，下一次掉线后才会用新出口。",
                    PrimaryButtonText = "立刻重连",
                    CloseButtonText = "以后再说",
                    DefaultButton = ContentDialogButton.Primary
                };

                if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
                    await ConnectToOutletAsync(OperatorAt(index));
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("QUICK-OP " + ex);
            }
        };

        // ── 首次使用：登录引导 ──
        GuideSaveBtn.Click += async (_, _) =>
        {
            try
            {
                string account = GuideAccountBox.Text.Trim();
                if (account.Length == 0)
                {
                    ShowGuideError("先填一下学号。");
                    return;
                }

                if (GuidePwdBox.Password.Length == 0)
                {
                    ShowGuideError("再填一下密码。");
                    return;
                }

                _uiReady = false;
                AccountBox.Text = account;
                PwdBox.Password = GuidePwdBox.Password;
                int index = GuideOperatorBox.SelectedIndex;
                if (index >= 0)
                {
                    DefaultOperatorBox.SelectedIndex = index;
                    QuickOperatorBox.SelectedIndex = index;
                }

                _uiReady = true;
                GuideErrorText.Visibility = Visibility.Collapsed;
                PersistToStore();
                UpdateGuideCard();

                await OnConnectClicked();
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("GUIDE-SAVE " + ex);
            }
        };

        _uiReady = true;
    }

    /// <summary>主页那两个开关只是设置页开关的镜像，改动要互相带上，避免两处不一致。</summary>
    private void MirrorToggle(ToggleSwitch source, ToggleSwitch target)
    {
        if (_syncing) return;

        _syncing = true;
        try { target.IsOn = source.IsOn; } catch { }
        _syncing = false;
    }

    private void ShowGuideError(string message)
    {
        GuideErrorText.Text = message;
        GuideErrorText.Visibility = Visibility.Visible;
    }

    private static Operator OperatorAt(int index) => index switch
    {
        0 => Operator.Campus,
        2 => Operator.Unicom,
        3 => Operator.Telecom,
        _ => Operator.Mobile
    };

    // ────────────────────────── 运行日志交互 ──────────────────────────

    /// <summary>复制给开发者看的这一份：时间 + 一句人话 + 重复次数。</summary>
    private void CopyEventLog()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in Events)
        {
            sb.Append(e.Time).Append("  ").Append(e.Text);
            if (e.Count > 1) sb.Append("（×").Append(e.Count).Append('）');
            sb.AppendLine();
        }

        if (sb.Length == 0) sb.AppendLine("（暂无事件）");
        CopyToClipboard(sb.ToString());
    }

    private void CopyRawLog()
        => CopyToClipboard(GetRawLogText());

    private string GetRawLogText()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in _rt.RawLogSnapshot) sb.Append(e.Time).Append("  ").AppendLine(e.Text);
        if (sb.Length == 0) sb.AppendLine("（暂无日志）");
        return sb.ToString();
    }

    private void CopyToClipboard(string text, string successLog = "日志已复制到剪贴板")
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            _rt.AddLog(successLog);
        }
        catch (Exception ex)
        {
            _rt.AddLog($"复制失败：{ex.Message}");
        }
    }

    private async Task ClearEventLogAsync()
    {
        if (Events.Count == 0) return;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "清空运行日志？",
            Content = "只清空这里显示的事件，不影响账号和设置。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        Events.Clear();
        Logs.Clear();
        _rt.ClearLogs();
        UpdateLogBadge();
        LogEmptyText.Visibility = Visibility.Visible;
    }

    // ────────────────────────── 运行时事件 ──────────────────────────

    private void OnRuntimeState(ConnState state, LoginResult? result)
    {
        if (!_uiBuilt) return;
        try
        {
            ApplyState(state, result, animate: true);
            RefreshRulesUi(onlyIfChanged: true);
            if (!_rt.IsUiTest && !_manualConnecting && state == ConnState.Online
                && _rt.Devices.State != DeviceListState.Ready)
                _ = RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("UI-STATE " + ex);
        }
    }

    private void OnRuntimeLog(string text)
    {
        if (!_uiBuilt) return;

        // 日志常常成串到来（网络变化 → 巡检 → 认证）。逐条插进 ItemsControl 会让
        // 列表每次重排 + 播放过渡动画，肉眼就是「一顿一顿」。先攒在队列里，按帧合并。
        _pendingLogs.Enqueue(new LogEntry { Time = DateTime.Now.ToString("HH:mm:ss"), Text = text });

        _logFlush ??= DispatcherQueue.CreateTimer();
        if (_logFlush.IsRunning) return;

        _logFlush.Interval = TimeSpan.FromMilliseconds(90);
        _logFlush.IsRepeating = false;
        _logFlush.Tick += OnLogFlushTick;
        _logFlush.Start();
    }

    private void FillRawLogs()
    {
        _pendingRawLogs.Clear();
        RawLogs.Clear();
        foreach (var entry in _rt.RawLogSnapshot) RawLogs.Add(entry);
        _rawLogLoaded = true;
        if (RawLogs.Count > 0 && RawLogExpander.IsExpanded) LogList.ScrollIntoView(RawLogs[^1]);
    }

    private void OnRuntimeRawLog(LogEntry entry)
    {
        if (!_uiBuilt || !RawLogExpander.IsExpanded) return;
        if (_rawLogLoaded)
        {
            _pendingRawLogs.Enqueue(entry);
            while (_pendingRawLogs.Count > AppRuntime.MaxRawLogLines)
                _pendingRawLogs.Dequeue();
        }
        if (_rawLogRefreshQueued) return;

        _rawLogRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _rawLogRefreshQueued = false;
            try
            {
                if (!_uiBuilt || !RawLogExpander.IsExpanded)
                {
                    _pendingRawLogs.Clear();
                    return;
                }

                if (!_rawLogLoaded)
                {
                    FillRawLogs();
                    return;
                }

                if (_pendingRawLogs.Count == 0) return;
                while (_pendingRawLogs.Count > 0)
                    RawLogs.Add(_pendingRawLogs.Dequeue());
                while (RawLogs.Count > AppRuntime.MaxRawLogLines)
                    RawLogs.RemoveAt(0);
                if (RawLogs.Count > 0)
                    LogList.ScrollIntoView(RawLogs[^1]);
            }
            catch (Exception ex)
            {
                _rt.AddDiagnostic("RAWLOG-UI " + ex);
            }
        })) _rawLogRefreshQueued = false;
    }

    private void OnLogFlushTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        _logFlush = null;

        if (!_uiBuilt || _pendingLogs.Count == 0) return;

        try
        {
            // 一次只补最需要的尾部若干条，避免积压时整表重排
            int skip = Math.Max(0, _pendingLogs.Count - MaxLogLines);
            while (_pendingLogs.Count > 0)
            {
                var e = _pendingLogs.Dequeue();
                if (skip-- > 0) continue;
                Logs.Add(e);
                RecordEvent(e);
            }

            while (Logs.Count > MaxLogLines) Logs.RemoveAt(0);
            ScrollLogToEnd();
        }
        catch (Exception ex)
        {
            _rt.AddDiagnostic("LOGFLUSH " + ex);
        }
    }

    // ────────────────────────── 日志提炼 ──────────────────────────

    /// <summary>
    /// 把一行内部日志翻译成一句人话；返回 null 表示这条只进原始日志，不往界面上放。
    /// 界面上只留「登录成功 / 掉线重连 / 失败原因 / 验证码 / 网络变化」这几类，
    /// 「守卫状态」「巡检」这种词对普通学生没有意义。
    /// </summary>
    private static string? DescribeEvent(string raw)
    {
        if (raw.StartsWith("登录成功", StringComparison.Ordinal))
            return "已连接校园网";

        if (raw.StartsWith("检测到未认证", StringComparison.Ordinal))
            return "检测到掉线，正在自动重连";

        if (raw.StartsWith("登录失败：", StringComparison.Ordinal))
            return "登录失败：" + raw["登录失败：".Length..];

        if (raw.StartsWith("验证码未通过", StringComparison.Ordinal))
            return "验证码不对，请重新输入";

        if (raw.Contains("需要输入图片验证码", StringComparison.Ordinal)
            || raw.Contains("要求输入验证码", StringComparison.Ordinal)
            || raw.Contains("验证码已过期", StringComparison.Ordinal))
            return "需要输入验证码";

        if (raw.Contains("认证门户不可达", StringComparison.Ordinal))
            return "当前不在校园网，自动登录已暂停";

        if (raw.StartsWith("定时重新认证到期", StringComparison.Ordinal)
            || raw.StartsWith("收到重新认证请求", StringComparison.Ordinal))
            return "按计划重新认证";

        if (raw.StartsWith("本机连接已断开", StringComparison.Ordinal))
            return "已断开连接，稍后会自动重连";

        if (raw.StartsWith("断开原连接失败", StringComparison.Ordinal))
            return "断开旧连接失败，这次没有继续";

        if (raw.Contains("网络状态变化", StringComparison.Ordinal)
            || raw.Contains("网络已切换", StringComparison.Ordinal)
            || raw.Contains("网络发生变化", StringComparison.Ordinal))
            return "网络发生变化，正在重新认证";

        if (raw.StartsWith("刷新失败", StringComparison.Ordinal)
            || raw.StartsWith("刷新超时", StringComparison.Ordinal))
            return "刷新状态失败，请稍后再试";

        return null;
    }

    /// <summary>收一条事件；同一句话在 10 分钟内重复出现就归并计数。</summary>
    private void RecordEvent(LogEntry raw)
    {
        if (DescribeEvent(raw.Text) is not { } text) return;

        if (Events.Count > 0 && Events[^1].Text == text
            && DateTime.Now - Events[^1].At < TimeSpan.FromMinutes(10))
        {
            var last = Events[^1];
            last.Count++;
            last.Time = raw.Time;
            UpdateLogBadge();
            return;
        }

        Events.Add(new UiLog { At = DateTime.Now, Time = raw.Time, Text = text });

        while (Events.Count > MaxEvents) Events.RemoveAt(0);
        UpdateLogBadge();
    }

    private void UpdateLogBadge()
    {
        if (!_uiBuilt) return;
        LogBadge.Text = Events.Count == 0 ? "暂无" : $"{Events.Count} 条";
        LogEmptyText.Visibility = Events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRuntimeSettings()
    {
        if (!_uiBuilt) return;
        LoadSettingsToUi();
        RefreshDeviceSummary();
    }

    private void ScrollLogToEnd()
    {
        if (_logScrollQueued) return;
        _logScrollQueued = true;

        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _logScrollQueued = false;
            if (!_uiBuilt) return;
            try
            {
                if (LogScroll?.ScrollableHeight > 0)
                    LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
                if (RawLogScroll?.ScrollableHeight > 0)
                    RawLogScroll.ChangeView(null, RawLogScroll.ScrollableHeight, null, true);
            }
            catch { }
        }))
        {
            _logScrollQueued = false;
        }
    }

    // ────────────────────────── 状态渲染 ──────────────────────────

    private void ApplyState(ConnState state, LoginResult? result, bool animate)
    {
        if (!_uiBuilt) return;

        // --demo-data 出图时冻结真实状态，免得拍到一半被真实账号覆盖
        if (_demoFrozen) return;

        _lastState = state;
        var view = DescribeState(state, result);

        // 状态一变，上一次刷新留下的提示就过期了
        StatusNotice.Visibility = Visibility.Collapsed;

        RepaintState(state);

        // 文字变化走交叉淡入：状态在「正在认证 → 已连接」之间跳变时不会硬切一下
        Fx.SwapText(StateTitle, view.Title, animate);
        Fx.SwapText(StateSubtitle, view.Subtitle, animate, 4f, 200);

        string account = result?.Account ?? _rt.Profiles.Resolve(_rt.Access.GetCached()).Account;

        // 未连接时 Resolve 可能拿不到档案里的账号，回退到设置里保存的学号，
        // 状态卡上至少能看到当前配的是哪个账号。
        if (string.IsNullOrWhiteSpace(account)) account = _rt.Store.Settings.Account;

        AccText.Text = ShortAccount(account);

        // 未连接时也显示设置里存着的学号，只有真的没填过才写「未设置」。
        CurrentAccountText.Text = string.IsNullOrWhiteSpace(account) ? "未设置" : ShortAccount(account);

        // 出口标签统一成两个字，不再区分「当前出口 / 待用出口」
        CurrentOperatorLabel.Text = "出口";
        var op = ResolveDisplayedOperator(state, result);
        CurrentOperatorText.Text = OperatorName(op);

        // 没值的字段整格藏起来，不留「—」占位
        string ip = state == ConnState.Online ? result?.Ip ?? "" : "";
        IpText.Text = ip;
        IpCell.Visibility = ip.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateClockTexts();
        UpdateAutoPill();

        // 主按钮跟着状态走：不在校园网时点「连接」没有意义，改成重新检测
        bool portalDown = _rt.PortalDown;
        ConnectLabel.Text = AppRuntime.LoginActionLabelFor(state, portalDown);

        ConnectIcon.Glyph = portalDown
            ? "\uE72C"
            : state switch
            {
                ConnState.Online => "\uE72C",
                ConnState.Connecting => "\uE895",
                _ => "\uE7E8"
            };

        // 认证进行中再点主按钮只会重复提交，先禁掉；其余状态都可点
        ConnectBtn.IsEnabled = !view.Busy && !_rt.Exiting;
        SwitchOutletItem.IsEnabled = !view.Busy && !_rt.Exiting;
        DisconnectItem.IsEnabled = state == ConnState.Online;

        // 一直在线的话日志会一条都没有，看起来像坏了。连上时补一条「当前已连接」。
        if (state == ConnState.Online && Events.Count == 0)
        {
            Events.Add(new UiLog
            {
                At = DateTime.Now,
                Time = DateTime.Now.ToString("HH:mm:ss"),
                Text = "当前已连接校园网"
            });
            UpdateLogBadge();
        }
    }

    /// <summary>账号去掉 @mobile 这类出口后缀，信息格里放不下也没必要看。</summary>
    private static string ShortAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return "—";
        int at = account.IndexOf('@');
        return at > 0 ? account[..at] : account;
    }

    private Operator ResolveDisplayedOperator(ConnState state, LoginResult? result)
    {
        if (state == ConnState.Connecting && _requestedOperator is { } requested)
            return requested;
        if (state == ConnState.Online)
            return PortalClient.ResolveOperatorFromPortalAccount(result?.Account, _rt.Coordinator.ActiveOperator);
        return _rt.Coordinator.ActiveOperator;
    }

    /// <summary>每秒刷新一次：已连接时长、下次巡检倒计时。没值的整格隐藏。</summary>
    private void UpdateClockTexts()
    {
        if (!_uiBuilt) return;

        bool online = _lastState == ConnState.Online;

        // 没连接的时候不该显示上一次的时长，那会让人以为现在还连着
        string duration = online ? FormatDuration(_rt.LastResult?.LoginTime) : "";
        bool hasDuration = duration.Length > 0 && duration != "—";
        string nextDurationText = hasDuration ? duration : "";
        var nextDurationVis = hasDuration ? Visibility.Visible : Visibility.Collapsed;
        if (!string.Equals(DurationText.Text, nextDurationText, StringComparison.Ordinal))
            DurationText.Text = nextDurationText;
        if (DurationCell.Visibility != nextDurationVis)
            DurationCell.Visibility = nextDurationVis;

        // 「下次检查」只在已连接时显示，倒计时不显示「马上」
        // 息屏暂停时显示「已暂停」，别拿占位等待的 3600 秒当倒计时
        string nextCountdownText = _rt.ChecksPaused
            ? "已暂停"
            : $"{Math.Max(1, _rt.SecondsUntilNextCheck)} 秒后";
        if (!string.Equals(CountdownText.Text, nextCountdownText, StringComparison.Ordinal))
            CountdownText.Text = nextCountdownText;
        var nextCountdownVis = online ? Visibility.Visible : Visibility.Collapsed;
        if (CountdownCell.Visibility != nextCountdownVis)
            CountdownCell.Visibility = nextCountdownVis;
    }

    private static string FormatDuration(string? loginTime)
    {
        if (string.IsNullOrWhiteSpace(loginTime)) return "—";
        if (!DateTime.TryParse(loginTime, out var at)) return "—";

        var span = DateTime.Now - at;
        if (span < TimeSpan.Zero) return "刚刚";
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时 {(int)span.Minutes} 分";
        return $"{(int)span.TotalDays} 天 {(int)span.Hours} 小时";
    }

    /// <summary>UI 秒表：只在窗口存在时跑，拆树时停掉。</summary>
    private void StartUiClock()
    {
        _uiClock ??= DispatcherQueue.CreateTimer();
        _uiClock.Interval = TimeSpan.FromSeconds(1);
        _uiClock.IsRepeating = true;
        _uiClock.Tick -= OnUiClockTick;
        _uiClock.Tick += OnUiClockTick;
        _uiClock.Start();
    }

    private void OnUiClockTick(DispatcherQueueTimer sender, object args)
    {
        if (!_uiBuilt)
        {
            try { sender.Stop(); } catch { }
            return;
        }

        try { UpdateClockTexts(); }
        catch (Exception ex) { _rt.AddDiagnostic("CLOCK-TICK " + ex); }
    }

    /// <summary>自动重连状态现在只体现在那两个开关上，这里顺手把开关文字刷一遍。</summary>
    private void UpdateAutoPill()
    {
        if (!_uiBuilt) return;

        SyncToggleLabels();
    }

    // ────────────────────────── 交互 ──────────────────────────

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

    // ────────────────────────── 旧版 hosts 残留 ──────────────────────────

    private void OnLegacyHostsChanged()
    {
        if (!_uiBuilt) return;
        SyncLegacyHostsBar();
    }

    /// <summary>只在检测到旧标记块时显示提示条；用户手动关掉后本次运行不再弹。</summary>
    private void SyncLegacyHostsBar()
    {
        if (!_uiBuilt || _legacyCleaning) return;

        if (!_rt.HasLegacyHosts || _legacyDismissed)
        {
            if (LegacyHostsBar.Visibility == Visibility.Visible) Fx.Conceal(LegacyHostsBar);
            return;
        }

        LegacyHostsText.Text = _rt.LegacyHostsEntries > 0
            ? $"旧版「网络加速」留下 {_rt.LegacyHostsEntries} 条 hosts 记录，可还原为系统默认解析。"
            : "旧版「网络加速」改过系统解析，可还原为系统默认。";

        LegacyCleanBtn.Content = "还原解析";
        LegacyCleanBtn.IsEnabled = true;
        LegacyCleanBtn.Visibility = Visibility.Visible;

        if (LegacyHostsBar.Visibility != Visibility.Visible)
            Fx.Reveal(LegacyHostsBar, 6f, Fx.NormalMs);
    }

    private async void OnLegacyCleanClicked()
    {
        if (!_uiBuilt || _legacyCleaning) return;

        var root = Root;
        _legacyCleaning = true;
        LegacyCleanBtn.IsEnabled = false;
        LegacyCleanBtn.Content = "还原中…";
        LegacyHostsText.Text = "正在还原系统 hosts，会请求一次管理员授权…";

        try
        {
            var r = await _rt.CleanLegacyHostsAsync();
            if (!_uiBuilt || !ReferenceEquals(root, Root)) return;

            if (r.Status is HostsCleanStatus.Cleaned or HostsCleanStatus.NothingToDo)
            {
                LegacyHostsText.Text = r.Message;
                LegacyCleanBtn.Visibility = Visibility.Collapsed;

                await Task.Delay(2200);
                if (!_uiBuilt || !ReferenceEquals(root, Root)) return;
                Fx.Conceal(LegacyHostsBar);
            }
            else
            {
                LegacyHostsText.Text = r.Message;
                LegacyCleanBtn.Content = "重试";
                LegacyCleanBtn.IsEnabled = true;
                if (LegacyHostsBar.Visibility != Visibility.Visible)
                    Fx.Reveal(LegacyHostsBar, 6f, Fx.NormalMs);
            }
        }
        catch (Exception ex)
        {
            if (!_uiBuilt || !ReferenceEquals(root, Root)) return;
            LegacyHostsText.Text = "还原失败：" + ex.Message;
            LegacyCleanBtn.Content = "重试";
            LegacyCleanBtn.IsEnabled = true;
            if (LegacyHostsBar.Visibility != Visibility.Visible)
                Fx.Reveal(LegacyHostsBar, 6f, Fx.NormalMs);
        }
        finally
        {
            _legacyCleaning = false;
        }
    }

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

    private async void OnRefreshMenuClicked(object sender, RoutedEventArgs e)
    {
        try { await OnRefreshClicked(); }
        catch (Exception ex) { _rt.AddDiagnostic("REFRESH-MENU " + ex); }
    }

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

    // ────────────────────────── 持久化 ──────────────────────────

    private void ScheduleSave()
    {
        if (!_uiReady) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private int ReadGuardProbeTimeout()
    {
        // 文本在 NumberBox 提交 Value 前也可能已被编辑。
        return int.TryParse(DeviceGuardTimeoutBox.Text, out int seconds)
            ? Math.Clamp(seconds, 1, 30)
            : _rt.Store.Settings.DeviceGuardProbeTimeoutSeconds;
    }

    private void UpdateGuardProbeSettings()
    {
        var s = _rt.Store.Settings;
        s.DeviceGuardProbeTarget = NetworkProbeService.NormalizeTarget(DeviceGuardProbeTargetBox.Text);
        s.DeviceGuardExternalProbeTarget = NetworkProbeService.IsValidTarget(DeviceGuardExternalProbeTargetBox.Text)
            ? DeviceGuardExternalProbeTargetBox.Text.Trim() : NetworkProbeService.DefaultExternalTarget;

        s.DeviceGuardProbeTimeoutSeconds = ReadGuardProbeTimeout();
    }

    /// <summary>把界面上的值写回运行时配置（关窗/退出前必须先调）。</summary>
    public void PersistToStore()
    {
        if (_rt.Exiting) return;
        if (!_uiBuilt) return;

        var s = _rt.Store.Settings;
        bool trayChanged = s.AutoReconnect != AutoReconnectSwitch.IsOn
            || s.MinimizeToTray != TraySwitch.IsOn;
        s.Account = AccountBox.Text.Trim();
        var operators = new[] { Operator.Campus, Operator.Mobile, Operator.Unicom, Operator.Telecom };
        if (DefaultOperatorBox.SelectedIndex >= 0) s.Operator = operators[DefaultOperatorBox.SelectedIndex];
        double interval = double.TryParse(ReauthenticateValueBox.Text, out double parsedInterval)
            ? parsedInterval
            : ReauthenticateValueBox.Value;
        int multiplier = ReauthenticateUnitBox.SelectedIndex == 1 ? 24 : 1;
        s.ReauthenticateIntervalHours = ReauthenticateSwitch.IsOn
            ? (int)Math.Clamp(double.IsFinite(interval) ? Math.Round(interval) * multiplier : 24, 1, 8760)
            : 0;
        s.AutoReconnect = AutoReconnectSwitch.IsOn;
        s.MinimizeToTray = TraySwitch.IsOn;
        s.KeepAliveOnLock = LockKeepSwitch.IsOn;

        // 巡检间隔：Slider 的值就是唯一真值，钳到合法范围再落盘
        double raw = IntervalSlider.Value;
        s.CheckIntervalSeconds = double.IsNaN(raw)
            ? s.CheckIntervalSeconds
            : Math.Clamp((int)Math.Round(raw), MinIntervalSeconds, MaxIntervalSeconds);

        s.DeviceGuardEnabled = DeviceGuardSwitch.IsOn;

        s.DeviceGuardThreshold = ReadGuardThreshold();

        UpdateGuardProbeSettings();

        bool settingsSaved = _rt.Store.Save();
        bool passwordSaved = _rt.Store.SavePassword(PwdBox.Password);
        if (!settingsSaved || !passwordSaved)
            _rt.AddLog("账号或密码保存失败，重启后可能丢失，请检查本地配置目录的写入权限");

        bool autoStartChanged = !_rt.IsUiTest && AutoStartSwitch.IsOn != s.AutoStart;
        if (autoStartChanged)
            _rt.SetAutoStart(AutoStartSwitch.IsOn);

        UpdateAutoPill();
        RefreshDeviceSummary();
        if (_lastState != ConnState.Online)
        {
            var effective = _rt.Profiles.Resolve(_rt.Access.GetCached());
            AccText.Text = ShortAccount(effective.Account);
            CurrentOperatorText.Text = OperatorName(_rt.Coordinator.ActiveOperator);
        }
        _rt.ApplyLockPolicy();
        if (trayChanged && !autoStartChanged)
            _rt.RefreshTray();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _windowClosed = true;
        Trace($"closed windowClosed={_windowClosed} exiting={_rt.Exiting} shutdownComplete={_rt.ShutdownComplete}");

        if (_appWindow is not null)
        {
            try { _appWindow.Changed -= OnAppWindowChanged; } catch { }
            try { _appWindow.Closing -= OnAppWindowClosing; } catch { }
        }
        try { _shownDialog?.Hide(); } catch { }
        try { _edgeDock?.Dispose(); } catch { }
        try { _deviceActions.Dispose(); } catch { }
        try { PersistToStore(); } catch { }

        try { _saveTimer.Stop(); } catch { }
        try { _uiClock?.Stop(); } catch { }
        try { _displayRefreshTimer?.Stop(); } catch { }
        _displayRefreshTimer = null;
        _uiBuilt = false;

        _theme.Changed -= OnThemeChanged;
        _rt.StateChanged -= OnRuntimeState;
        _rt.Logged -= OnRuntimeLog;
        _rt.RawLogged -= OnRuntimeRawLog;
        _rt.UpdateAvailable -= ShowUpdateLink;
        _rt.SettingsChanged -= OnRuntimeSettings;
        _rt.LegacyHostsChanged -= OnLegacyHostsChanged;
        _rt.Coordinator.CaptchaChanged -= OnCaptchaChanged;
        _rt.Devices.Changed -= OnDeviceListChanged;
        _rt.Guard.Changed -= OnGuardChanged;

        try { _closeHook?.Dispose(); } catch { }
        _closeHook = null;
        _windowRounding = null;

        _rt.OnWindowTornDown(this);
    }
}

/// <summary>按颜色复用 SolidColorBrush，避免每次巡检/状态刷新都 new 一次。</summary>
internal static class BrushCache
{
    private static readonly System.Collections.Generic.Dictionary<uint, SolidColorBrush> Cache = new();

    public static SolidColorBrush Get(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

        if (Cache.TryGetValue(key, out var b)) return b;

        if (Cache.Count > 64) Cache.Clear();

        b = new SolidColorBrush(c);
        Cache[key] = b;
        return b;
    }
}

/// <summary>
/// 运行日志里的一条「事件」：已经翻译成人话，重复出现只加计数。
/// 原始日志仍然完整地躺在设置页的「原始调试日志」里。
/// </summary>
public sealed class UiLog : System.ComponentModel.INotifyPropertyChanged
{
    private string _time = "";
    private int _count = 1;

    public DateTime At { get; init; }
    public string Text { get; init; } = "";

    public string Time
    {
        get => _time;
        set
        {
            if (_time == value) return;
            _time = value;
            Raise(nameof(Time));
        }
    }

    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            Raise(nameof(Count));
            Raise(nameof(CountText));
        }
    }

    public string CountText => _count > 1 ? $"重复 {_count} 次" : "";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}


