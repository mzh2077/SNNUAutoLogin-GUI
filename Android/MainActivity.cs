using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.Navigation;
using SNNUAutoLogin.Services;

namespace SnnuAndroid;

[Activity(MainLauncher = true, Exported = true, Label = "@string/app_name", Theme = "@style/Theme.SNNUAutoLogin")]
public sealed partial class MainActivity : AppCompatActivity
{
    private const int PageHome = 0;
    private const int PageSettings = 1;
    private const int PageAdvanced = 2;
    private const int PageAbout = 3;

    private const int RequestNotification = 9001;
    private const int RequestLocation = 9002;

    private SnnuRuntime _runtime = null!;
    private Handler _handler = null!;
    private NavigationBarView _nav = null!;
    private View[] _pages = null!;
    private int _currentPage = PageHome;
    private bool _syncing;
    private bool _navigating;
    private bool _clockPosted;
    private bool _uiReady;

    private Action? _clockTick;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);

        _runtime = SnnuRuntime.Get(this);
        _handler = new Handler(Looper.MainLooper!);

        StartMonitorService();
        RequestNotificationPermission();

        _nav = FindViewById<NavigationBarView>(Resource.Id.bottom_nav)!;
        _pages = new View[]
        {
            FindViewById<View>(Resource.Id.page_home)!,
            FindViewById<View>(Resource.Id.page_settings)!,
            FindViewById<View>(Resource.Id.page_advanced)!,
            FindViewById<View>(Resource.Id.page_about)!
        };

        BindHome();
        BindSettings();
        BindAdvanced();
        BindAbout();

        _nav.SetOnItemSelectedListener(new NavItemListener(OnNavItemSelected));
        ShowPage(PageHome);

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
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_runtime.BackgroundStopped)
        {
            _runtime.ResumeBackground();
            StartMonitorService();
        }
        if (!_clockPosted)
        {
            _clockPosted = true;
            _handler.Post(_clockTick!);
        }
        RefreshAll();
        _ = RefreshDevicesIfIdleAsync();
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
        if (requestCode == RequestLocation && grantResults.Any(p => p == Permission.Granted))
        {
            _runtime.Access.Invalidate();
            _runtime.Ports.Invalidate();
            RefreshRulesUi();
        }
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
            _runtime.RunOnMain(() => Toast.MakeText(this, "后台服务启动失败：" + ex.Message, ToastLength.Short)?.Show());
        }
    }

    private void RequestNotificationPermission()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions(new[] { Manifest.Permission.PostNotifications }, RequestNotification);
        }
    }

    private void EnsureLocationPermission()
    {
        if (CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted) return;
        RequestPermissions(new[] { Manifest.Permission.AccessFineLocation }, RequestLocation);
    }

    private void OnNavItemSelected(int itemId)
    {
        // 选中底部导航项会同步回调这里；期间再设置 SelectedItemId 会再次触发回调，
        // 递归下去会栈溢出闪退，所以统一用 _navigating 拦住重入。
        if (_navigating) return;
        int page = itemId switch
        {
            Resource.Id.nav_settings => PageSettings,
            Resource.Id.nav_advanced => PageAdvanced,
            Resource.Id.nav_about => PageAbout,
            _ => PageHome
        };
        _navigating = true;
        try { ShowPage(page); }
        finally { _navigating = false; }
    }

    private void SetNavSelection(int page)
    {
        int id = page switch
        {
            PageSettings => Resource.Id.nav_settings,
            PageAdvanced => Resource.Id.nav_advanced,
            PageAbout => Resource.Id.nav_about,
            _ => Resource.Id.nav_home
        };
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
        if (!_navigating) SetNavSelection(page);

        if (page == PageSettings) LoadSettingsPage();
        if (page == PageAdvanced)
        {
            LoadAdvancedPage();
            RefreshRulesUi();
        }
    }

    private void ToolbarSetSubtitle(string text)
    {
        // 工具栏标题保持应用名，页面内部用大标题；这里留作扩展占位。
        _ = text;
    }

    private void RefreshAll()
    {
        _uiReady = false;
        LoadHomeToUi();
        LoadSettingsToUi();
        LoadAdvancedToUi();
        _uiReady = true;
        RenderState();
        ShowCaptcha();
        RenderDevices();
        RenderLogs();
        RenderGuardStatus(_runtime.Guard.Status);
    }

    private void LoadSettingsToUi()
    {
        LoadSettingsPage();
        LoadAdvancedPage();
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
