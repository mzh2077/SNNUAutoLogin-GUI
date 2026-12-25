using System;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using SNNUAutoLogin.Services;
using SnnuAndroid.Services;
using SnnuAndroid.UI;

namespace SnnuAndroid;

[Activity(
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity
{
    private const int ReqNotifications = 1001;
    private const int ReqLocation = 1002;

    private AndroidAppRuntime? _rt;
    private WinUiTheme _t = null!;
    private Handler? _clockHandler;
    private Java.Lang.IRunnable? _clockTick;

    private FrameLayout _pageHost = null!;
    private WinUiNavBar _navBar = null!;
    private View _headerDot = null!;
    private TextView _headerStatus = null!;

    private HomePageView _homePage = null!;
    private SettingsPageView _settingsPage = null!;
    private AdvancedPageView _advancedPage = null!;
    private AboutPageView _aboutPage = null!;

    private int _currentPage;
    private bool _subscribed;
    private bool _uiReady;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        try
        {
            _t = new WinUiTheme(this);
            _rt = AndroidAppRuntime.Current ?? new AndroidAppRuntime(this);
            _rt.Start();

            if (SnnuApplication.StartupException is { } startupEx)
                _rt.AddDiagnostic($"Recovered startup exception: {startupEx}");

            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetFitsSystemWindows(true);
            root.SetBackgroundColor(_t.Backdrop);

            root.AddView(BuildTitleBar(), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            _pageHost = new FrameLayout(this);
            root.AddView(_pageHost, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, 0, 1f));

            _homePage = new HomePageView(this, _t, _rt, () => SwitchPage(1));
            _settingsPage = new SettingsPageView(this, _t, _rt, RequestNotificationPermission, ShowToast);
            _advancedPage = new AdvancedPageView(this, _t, _rt, RequestLocationPermission, ShowToast);
            _aboutPage = new AboutPageView(this, _t, _rt, ShowToast);

            _pageHost.AddView(_homePage.Root);
            _pageHost.AddView(_settingsPage.Root);
            _pageHost.AddView(_advancedPage.Root);
            _pageHost.AddView(_aboutPage.Root);

            _navBar = new WinUiNavBar(this, _t, new[]
            {
                ("主页", FluentIconKind.Home),
                ("设置", FluentIconKind.Settings),
                ("高级设置", FluentIconKind.Advanced),
                ("关于", FluentIconKind.About)
            });
            _navBar.TabSelected += SwitchPage;
            root.AddView(_navBar, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            SetContentView(root);
            ConfigureSystemBars();

            SwitchPage(0);
            UpdateHeaderBadge();

            var handler = new Handler(Looper.MainLooper!);
            Java.Lang.IRunnable? tick = null;
            tick = new Java.Lang.Runnable(() =>
            {
                _homePage.TickClock();
                handler.PostDelayed(tick!, 1000);
            });
            _clockHandler = handler;
            _clockTick = tick;

            _uiReady = true;
            SubscribeRuntime();
            if (_rt.Store.Settings.MinimizeToTray)
                RequestNotificationPermission();
        }
        catch (Exception ex)
        {
            _uiReady = false;
            SnnuApplication.RecordFatal("MainActivity.OnCreate", ex);
            ShowStartupErrorFallback(ex);
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (!_uiReady || _rt is null) return;

        _rt.SyncKeepAliveService(this);
        _homePage.RefreshAll();
        _settingsPage.Refresh();
        _advancedPage.RefreshAll();
        _aboutPage.RefreshUpdateState();
        UpdateHeaderBadge();

        if (_clockHandler is not null && _clockTick is not null)
        {
            _clockHandler.RemoveCallbacks(_clockTick);
            _clockHandler.PostDelayed(_clockTick, 1000);
        }
    }

    protected override void OnPause()
    {
        if (_clockHandler is not null && _clockTick is not null)
            _clockHandler.RemoveCallbacks(_clockTick);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _uiReady = false;
        if (_clockHandler is not null && _clockTick is not null)
            _clockHandler.RemoveCallbacks(_clockTick);
        _clockTick?.Dispose();
        _clockTick = null;
        _clockHandler?.Dispose();
        _clockHandler = null;
        _homePage?.Dispose();
        _headerDotDrawable?.Dispose();
        _headerDotDrawable = null;
        UnsubscribeRuntime();
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (!_uiReady || _rt is null) return;

        if (requestCode == ReqLocation)
        {
            _rt.NotifyPermissionUpdated();
            _advancedPage.RefreshRulesAndNetwork();
        }
        else if (requestCode == ReqNotifications)
        {
            _rt.SyncKeepAliveService(this);
        }
    }

    private void ShowStartupErrorFallback(Exception ex)
    {
        try
        {
            var theme = _t ?? new WinUiTheme(this);
            var (scroll, col) = WinUiControls.CreateScrollPage(this, theme);
            col.AddView(WinUiControls.CreatePageTitle(this, theme, "启动异常"));

            var card = WinUiControls.CreateCard(this, theme, bottomMarginDp: 8);
            var desc = WinUiControls.CreateRowDesc(this, theme, "应用界面初始化失败，请复制下方错误信息反馈：");
            card.AddView(desc);

            var errView = new TextView(this) { Text = ex.ToString() };
            errView.Typeface = Typeface.Monospace;
            errView.SetTextSize(ComplexUnitType.Sp, 11);
            errView.SetTextColor(theme.Critical);
            errView.SetTextIsSelectable(true);
            card.AddView(errView, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = theme.Dp(10)
            });

            var copyBtn = WinUiControls.CreateAccentButton(this, theme, "复制错误日志");
            copyBtn.Click += (_, _) =>
            {
                var cm = GetSystemService(ClipboardService) as Android.Content.ClipboardManager;
                if (cm is not null)
                    cm.PrimaryClip = ClipData.NewPlainText("SNNU 启动异常", ex.ToString());
                Toast.MakeText(this, "已复制错误日志", ToastLength.Short)?.Show();
            };
            card.AddView(copyBtn, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = theme.Dp(12)
            });

            col.AddView(card);
            SetContentView(scroll);
        }
        catch
        {
        }
    }

    private View BuildTitleBar()
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bar.SetBackgroundColor(_t.Backdrop);

        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(_t.Dp(16), _t.Dp(10), _t.Dp(16), _t.Dp(10));

        var logo = new ImageView(this);
        logo.SetImageResource(Resource.Drawable.app_logo);
        row.AddView(logo, new LinearLayout.LayoutParams(_t.Dp(22), _t.Dp(22)));

        var title = new TextView(this) { Text = "SNNU 校园网助手" };
        title.SetTextSize(ComplexUnitType.Sp, 15);
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        title.SetTextColor(_t.TextPrimary);
        row.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            LeftMargin = _t.Dp(10)
        });

        var pill = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        pill.SetGravity(GravityFlags.CenterVertical);
        pill.SetPadding(_t.Dp(10), _t.Dp(4), _t.Dp(10), _t.Dp(4));
        pill.Background = WinUiControls.CreateCardDrawable(_t, _t.Card, _t.CardStroke, 12f);

        _headerDot = new View(this);
        pill.AddView(_headerDot, new LinearLayout.LayoutParams(_t.Dp(8), _t.Dp(8))
        {
            RightMargin = _t.Dp(6)
        });

        _headerStatus = new TextView(this) { Text = _rt?.StateLabel ?? "待机" };
        _headerStatus.SetTextSize(ComplexUnitType.Sp, 12);
        _headerStatus.SetTextColor(_t.TextSecondary);
        pill.AddView(_headerStatus);

        row.AddView(pill);
        bar.AddView(row);
        bar.AddView(WinUiControls.CreateDivider(this, _t));
        return bar;
    }

    private void SwitchPage(int index)
    {
        _currentPage = index;
        _navBar.SelectTab(index, notify: false);
        _homePage.Root.Visibility = index == 0 ? ViewStates.Visible : ViewStates.Gone;
        _settingsPage.Root.Visibility = index == 1 ? ViewStates.Visible : ViewStates.Gone;
        _advancedPage.Root.Visibility = index == 2 ? ViewStates.Visible : ViewStates.Gone;
        _aboutPage.Root.Visibility = index == 3 ? ViewStates.Visible : ViewStates.Gone;

        if (index == 0) _homePage.RefreshAll();
        else if (index == 1) _settingsPage.Refresh();
        else if (index == 2) _advancedPage.RefreshAll();
        else if (index == 3) _aboutPage.RefreshUpdateState();
    }

    private GradientDrawable? _headerDotDrawable;

    private void UpdateHeaderBadge()
    {
        if (_rt is null) return;
        _headerStatus.Text = _rt.StateLabel;
        var color = _rt.State switch
        {
            ConnState.Online => _t.Success,
            ConnState.CaptchaRequired => _t.Caution,
            ConnState.Failed => _t.Critical,
            ConnState.Checking or ConnState.Connecting => _t.Accent,
            _ => _t.Neutral
        };
        if (_headerDotDrawable is null)
        {
            _headerDotDrawable = new GradientDrawable();
            _headerDotDrawable.SetShape(ShapeType.Oval);
            _headerDot.Background = _headerDotDrawable;
        }
        _headerDotDrawable.SetColor(color);
    }

    private void ConfigureSystemBars()
    {
        try
        {
            var window = Window;
            if (window is null) return;
#pragma warning disable CS0618, CA1422
            window.SetStatusBarColor(_t.Backdrop);
            window.SetNavigationBarColor(_t.Card);
#pragma warning restore CS0618, CA1422

            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var ctrl = window.InsetsController;
                if (ctrl is not null)
                {
                    int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars
                        | WindowInsetsControllerAppearance.LightNavigationBars);
                    ctrl.SetSystemBarsAppearance(_t.IsDark ? 0 : mask, mask);
                }
            }
            else
            {
#pragma warning disable CS0618, CA1422
                int flags = (int)window.DecorView.SystemUiVisibility;
                if (!_t.IsDark)
                {
                    flags |= (int)SystemUiFlags.LightStatusBar;
                    if (OperatingSystem.IsAndroidVersionAtLeast(26))
                        flags |= (int)SystemUiFlags.LightNavigationBar;
                }
                else
                {
                    flags &= ~(int)SystemUiFlags.LightStatusBar;
                    if (OperatingSystem.IsAndroidVersionAtLeast(26))
                        flags &= ~(int)SystemUiFlags.LightNavigationBar;
                }
                window.DecorView.SystemUiVisibility = (StatusBarVisibility)flags;
#pragma warning restore CS0618, CA1422
            }
        }
        catch
        {
        }
    }

    private void RequestNotificationPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        if (CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted) return;
        RequestPermissions(new[] { Manifest.Permission.PostNotifications }, ReqNotifications);
    }

    private void RequestLocationPermission()
    {
        if (CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted) return;
        RequestPermissions(new[] { Manifest.Permission.AccessFineLocation }, ReqLocation);
    }

    private void ShowToast(string message)
    {
        if (IsFinishing || IsDestroyed) return;
        Toast.MakeText(ApplicationContext ?? this, message, ToastLength.Short)?.Show();
        if (_currentPage == 0 && _uiReady) _homePage.ShowNotice(message);
    }

    private void SubscribeRuntime()
    {
        if (_subscribed || _rt is null) return;
        _subscribed = true;
        _rt.StateChanged += OnStateChanged;
        _rt.DevicesChanged += OnDevicesChanged;
        _rt.GuardChanged += OnGuardChanged;
        _rt.LogsChanged += OnLogsChanged;
        _rt.RawLogsChanged += OnRawLogsChanged;
        _rt.SettingsChanged += OnSettingsChanged;
        _rt.CaptchaChanged += OnCaptchaChanged;
        _rt.NetworkInfoChanged += OnNetworkInfoChanged;
        _rt.UpdateAvailable += OnUpdateAvailable;
    }

    private void UnsubscribeRuntime()
    {
        if (!_subscribed || _rt is null) return;
        _subscribed = false;
        _rt.StateChanged -= OnStateChanged;
        _rt.DevicesChanged -= OnDevicesChanged;
        _rt.GuardChanged -= OnGuardChanged;
        _rt.LogsChanged -= OnLogsChanged;
        _rt.RawLogsChanged -= OnRawLogsChanged;
        _rt.SettingsChanged -= OnSettingsChanged;
        _rt.CaptchaChanged -= OnCaptchaChanged;
        _rt.NetworkInfoChanged -= OnNetworkInfoChanged;
        _rt.UpdateAvailable -= OnUpdateAvailable;
    }

    private void OnStateChanged(ConnState _, LoginResult? __)
    {
        if (!_uiReady) return;
        UpdateHeaderBadge();
        _homePage.RefreshStatus();
    }

    private void OnDevicesChanged() { if (_uiReady) _homePage.RefreshDevices(); }
    private void OnGuardChanged(DeviceGuardStatus s) { if (_uiReady) _advancedPage.RefreshGuardStatus(s); }
    private void OnLogsChanged() { if (_uiReady) _homePage.RefreshLogs(); }
    private void OnRawLogsChanged() { if (_uiReady) _advancedPage.RefreshRawLogs(); }
    private void OnSettingsChanged()
    {
        if (!_uiReady) return;
        _homePage.RefreshGuideAndQuickSettings();
        _settingsPage.Refresh();
        _advancedPage.RefreshAll();
    }
    private void OnCaptchaChanged() { if (_uiReady) _homePage.RefreshCaptcha(); }
    private void OnNetworkInfoChanged() { if (_uiReady) _advancedPage.RefreshRulesAndNetwork(); }
    private void OnUpdateAvailable()
    {
        if (!_uiReady) return;
        _homePage.RefreshUpdateBanner();
        _aboutPage.RefreshUpdateState();
    }
}
