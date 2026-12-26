using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.AppCompat.App;

using AndroidX.Core.View;
using Google.Android.Material.AppBar;
using Google.Android.Material.Color;
using Google.Android.Material.Navigation;
using Google.Android.Material.Snackbar;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

[Activity(Name = "org.snnuautologin.prototype.MainActivity", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, Label = "@string/app_name", Theme = "@style/Theme.SNNUAutoLogin.Starting")]
[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
public sealed partial class MainActivity : AppCompatActivity
{
    private const int PageHome = 0;
    private const int PageSettings = 1;
    private const int PageAbout = 2;

    private const int RequestNotification = 9001;
    private const int RequestSsidPermission = 9002;
    private const string ShortcutAction = "org.snnuautologin.action.CONNECT";

    private SnnuRuntime _runtime = null!;
    private Handler _handler = null!;
    private MaterialToolbar _toolbar = null!;
    private NavigationBarView _nav = null!;
    private View[] _pages = null!;
    private BackHandler _backHandler = null!;
    private int _currentPage = PageHome;
    private bool _syncing;
    private bool _navigating;
    private bool _clockPosted;
    private bool _uiReady;
    private bool _shortcutPending;

    private Action? _clockTick;
    private Action? _demoTick;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AndroidX.Core.SplashScreen.SplashScreen.InstallSplashScreen(this);
        base.OnCreate(savedInstanceState);
        WindowCompat.SetDecorFitsSystemWindows(Window!, false);
        DynamicColors.ApplyToActivityIfAvailable(this);
        SetContentView(Resource.Layout.activity_main);

        var root = FindViewById<View>(Resource.Id.root)!;
        ViewCompat.SetOnApplyWindowInsetsListener(root, new WindowInsetsListener());
        ApplySystemBarIcons();

        _handler = new Handler(Looper.MainLooper!);
#if DEBUG
        bool demo = Intent?.GetBooleanExtra("demo", false) ?? false;
        _runtime = demo ? SnnuRuntime.CreateDemo(this) : SnnuRuntime.Get(this);
#else
        _runtime = SnnuRuntime.Get(this);
#endif

        if (!_runtime.DemoMode)
        {
            StartMonitorService();
            RequestNotificationPermission();
        }

        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _toolbar.SetNavigationOnClickListener(new DelegateClickListener(() => ReturnFromSecondaryPage()));

        _nav = FindViewById<NavigationBarView>(Resource.Id.bottom_nav)!;
        _pages = new View[]
        {
            FindViewById<View>(Resource.Id.page_home)!,
            FindViewById<View>(Resource.Id.page_settings)!,
            FindViewById<View>(Resource.Id.page_about)!
        };
        ApplyContentWidth();

        BindHome();
        BindSettings();
        BindConnectionSettings();
        BindAbout();

        _backHandler = new BackHandler(ReturnFromSecondaryPage);
        OnBackPressedDispatcher.AddCallback(this, _backHandler);

        _nav.SetOnItemSelectedListener(new NavItemListener(OnNavItemSelected));
        ShowPage(PageHome);
        HandleLaunchIntent(Intent);

        _runtime.StateChanged += OnRuntimeStateChanged;
        _runtime.CaptchaChanged += OnRuntimeCaptchaChanged;
        _runtime.DevicesChanged += OnRuntimeDevicesChanged;
        _runtime.SettingsChanged += OnRuntimeSettingsChanged;
        _runtime.GuardChanged += OnRuntimeGuardChanged;
        _runtime.LogsChanged += OnRuntimeLogsChanged;

        _clockTick = () =>
        {
            if (IsDestroyed) return;
            try { UpdateClockTexts(); }
            catch (Exception) { }
            _handler.PostDelayed(_clockTick!, 1000);
        };
        if (_runtime.DemoMode)
        {
            _demoTick = () =>
            {
                if (IsDestroyed || !_runtime.DemoMode) return;
                if (_currentPage == PageHome)
                {
                    _demoIndex++;
                    RenderState();
                }
                _handler.PostDelayed(_demoTick!, 2500);
            };
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent is null) return;
        Intent = intent;
        HandleLaunchIntent(intent);
        if (_uiReady && _shortcutPending)
        {
            _shortcutPending = false;
            _ = HandleShortcutAsync();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (!_runtime.DemoMode && _runtime.BackgroundStopped)
        {
            _runtime.ResumeBackground();
            StartMonitorService();
        }
        if (!_runtime.DemoMode)
            _runtime.Access.ApplyProcessNetworkBinding();
        if (!_clockPosted)
        {
            _clockPosted = true;
            _handler.Post(_clockTick!);
        }
        RefreshAll();
        UpdateNotificationPermissionRow();
        if (_demoTick is not null)
        {
            _handler.RemoveCallbacks(_demoTick);
            _handler.PostDelayed(_demoTick, 2500);
        }
        if (!_runtime.DemoMode)
            _ = RefreshDevicesIfIdleAsync();
        if (_shortcutPending)
        {
            _shortcutPending = false;
            _ = HandleShortcutAsync();
        }
    }

    protected override void OnPause()
    {
        base.OnPause();
        if (_demoTick is not null) _handler.RemoveCallbacks(_demoTick);
    }

    protected override void OnDestroy()
    {
        _clockPosted = false;
        _handler.RemoveCallbacksAndMessages(null);
        if (_runtime is not null)
        {
            _runtime.StateChanged -= OnRuntimeStateChanged;
            _runtime.CaptchaChanged -= OnRuntimeCaptchaChanged;
            _runtime.DevicesChanged -= OnRuntimeDevicesChanged;
            _runtime.SettingsChanged -= OnRuntimeSettingsChanged;
            _runtime.GuardChanged -= OnRuntimeGuardChanged;
            _runtime.LogsChanged -= OnRuntimeLogsChanged;
        }
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == RequestSsidPermission)
        {
            _runtime.Access.Invalidate();
            _runtime.Ports.Invalidate();
            RefreshRulesUi();
        }
        else if (requestCode == RequestNotification)
        {
            UpdateNotificationPermissionRow();
        }
    }

    private void HandleLaunchIntent(Intent? intent)
    {
        if (intent?.Action == ShortcutAction)
            _shortcutPending = true;
    }

    private async Task HandleShortcutAsync()
    {
        ShowPage(PageHome);
        if (!_runtime.DemoMode)
            await OnConnectClickedAsync(null);
    }

    private void ReturnFromSecondaryPage()
    {
        if (_currentPage == PageAbout)
            ShowPage(PageSettings);
        else if (_currentPage != PageHome)
            ShowPage(PageHome);
    }

    private void ApplyContentWidth()
    {
        int screenDp = Resources!.Configuration!.ScreenWidthDp;
        int width = screenDp >= 600 ? Dp(600) : ViewGroup.LayoutParams.MatchParent;
        foreach (var page in _pages)
        {
            var layout = new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.MatchParent)
            {
                Gravity = GravityFlags.CenterHorizontal
            };
            page.LayoutParameters = layout;
        }
    }

    private void ApplySystemBarIcons()
    {
        try
        {
            var mode = (Android.Content.Res.UiMode)Resources!.Configuration!.UiMode;
            bool night = (mode & Android.Content.Res.UiMode.NightMask) == Android.Content.Res.UiMode.NightYes;
            var controller = WindowCompat.GetInsetsController(Window!, Window!.DecorView);
            if (controller is null) return;
            controller.AppearanceLightStatusBars = !night;
            controller.AppearanceLightNavigationBars = !night;
        }
        catch (Exception) { }
    }

    private void StartMonitorService()
    {
        try
        {
            var intent = new Intent(this, typeof(MonitorService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                StartForegroundService(intent);
            else
                StartService(intent);
        }
        catch (Exception ex)
        {
            ShowMessage(Str(Resource.String.service_start_failed, ex.Message));
        }
    }

    private void RequestNotificationPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)
            || CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted
            || _runtime.Prefs.NotificationAsked)
            return;
        _runtime.Prefs.NotificationAsked = true;
        RequestPermissions(new[] { Manifest.Permission.PostNotifications }, RequestNotification);
    }

    private void EnsureSsidPermission()
    {
        if (_runtime.DemoMode || AndroidNetworkAccess.HasSsidPermission(this)) return;
        if (_runtime.Prefs.WifiPermissionAsked
            && !ShouldShowRequestPermissionRationale(AndroidNetworkAccess.RequiredSsidPermission))
            return;
        _runtime.Prefs.WifiPermissionAsked = true;
        RequestPermissions(new[] { AndroidNetworkAccess.RequiredSsidPermission }, RequestSsidPermission);
    }

    private void OnNavItemSelected(int itemId)
    {
        if (_navigating) return;
        int page = itemId == Resource.Id.nav_settings ? PageSettings : PageHome;
        _navigating = true;
        try { ShowPage(page); }
        finally { _navigating = false; }
    }

    private void SetNavSelection(int page)
    {
        int id = page == PageSettings ? Resource.Id.nav_settings : Resource.Id.nav_home;
        if (_nav.SelectedItemId == id) return;
        _navigating = true;
        try { _nav.SelectedItemId = id; }
        finally { _navigating = false; }
    }

    private void ShowPage(int page)
    {
        if (page < 0 || page >= _pages.Length) return;
        _currentPage = page;
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == page ? ViewStates.Visible : ViewStates.Gone;

        bool secondary = page == PageAbout;
        if (_toolbar is not null)
        {
            _toolbar.Title = GetString(page switch
            {
                PageSettings => Resource.String.title_settings,
                PageAbout => Resource.String.title_about,
                _ => Resource.String.app_name
            });
            if (secondary)
            {
                _toolbar.SetNavigationIcon(Resource.Drawable.ic_arrow_back);
                _toolbar.NavigationContentDescription = GetString(Resource.String.action_back);
            }
            else
            {
                _toolbar.NavigationIcon = null;
            }
        }
        if (_nav is not null)
        {
            _nav.Visibility = secondary ? ViewStates.Gone : ViewStates.Visible;
            if (!secondary && !_navigating) SetNavSelection(page);
        }
        if (_backHandler is not null)
            _backHandler.Enabled = page != PageHome;

        if (page == PageSettings)
        {
            LoadSettingsPage();
            LoadConnectionSettingsPage();
            RefreshRulesUi();
            UpdateNotificationPermissionRow();
        }
    }

    private void RefreshAll()
    {
        _uiReady = false;
        LoadHomeToUi();
        LoadSettingsToUi();
        _uiReady = true;
        RenderState();
        ShowCaptcha();
        RenderDevices();
        RenderLogs();
        RenderGuardStatus(_runtime.Guard.Status);
        UpdateNotificationPermissionRow();
    }

    private void LoadSettingsToUi()
    {
        LoadSettingsPage();
        LoadConnectionSettingsPage();
    }

    private string Str(int resId) => base.GetString(resId);

    private string Str(int resId, params object?[] args)
    {
        var jargs = new Java.Lang.Object[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            jargs[i] = args[i] switch
            {
                null => new Java.Lang.String(""),
                Java.Lang.Object o => o,
                string s => new Java.Lang.String(s),
                int n => Java.Lang.Integer.ValueOf(n)!,
                long l => Java.Lang.Long.ValueOf(l)!,
                _ => new Java.Lang.String(args[i]!.ToString() ?? "")
            };
        }
        return base.GetString(resId, jargs);
    }

    private void ShowMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        try
        {
            Snackbar.Make(FindViewById(Resource.Id.root)!, message, Snackbar.LengthShort)?.Show();
        }
        catch (Exception)
        {
            Toast.MakeText(this, message, ToastLength.Short)?.Show();
        }
    }

    private sealed class WindowInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (v is null || insets is null) return insets!;
            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars())!;
            v!.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return WindowInsetsCompat.Consumed!;
        }
    }

    private sealed class BackHandler : OnBackPressedCallback
    {
        private readonly Action _action;

        public BackHandler(Action action) : base(false) => _action = action;

        public override void HandleOnBackPressed() => _action();
    }

    private sealed class DelegateClickListener : Java.Lang.Object, View.IOnClickListener
    {
        private readonly Action _click;

        public DelegateClickListener(Action click) => _click = click;

        public void OnClick(View? v) => _click();
    }

    private sealed class NavItemListener : Java.Lang.Object, NavigationBarView.IOnItemSelectedListener
    {
        private readonly Action<int> _selected;

        public NavItemListener(Action<int> selected) => _selected = selected;

        public bool OnNavigationItemSelected(IMenuItem item)
        {
            _selected(item.ItemId);
            return true;
        }
    }
}
