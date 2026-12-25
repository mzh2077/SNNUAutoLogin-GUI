using System;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using SNNUAutoLogin.Services;
using SnnuAndroid.Services;

namespace SnnuAndroid.UI;

/// <summary>
/// 关于页（对应 Windows MainWindow AboutPage）：
/// 官方应用图标、版本号、检查更新、门户地址、源码仓库、问题反馈与开源许可声明。
/// </summary>
public sealed class AboutPageView
{
    private readonly Activity _activity;
    private readonly WinUiTheme _t;
    private readonly AndroidAppRuntime _rt;
    private readonly Action<string> _showMessage;
    private readonly Button _checkUpdateBtn;
    private readonly TextView _updateResultText;

    public View Root { get; }

    public AboutPageView(
        Activity activity,
        WinUiTheme theme,
        AndroidAppRuntime runtime,
        Action<string> showMessage)
    {
        _activity = activity;
        _t = theme;
        _rt = runtime;
        _showMessage = showMessage;

        var (scroll, col) = WinUiControls.CreateScrollPage(activity, theme);
        Root = scroll;

        col.AddView(WinUiControls.CreatePageTitle(activity, theme, "关于"));

        // ── 应用信息卡片 ──
        var hero = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 10);
        var heroRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        heroRow.SetGravity(GravityFlags.CenterVertical);

        var logo = new ImageView(activity);
        logo.SetImageResource(Resource.Drawable.app_logo);
        heroRow.AddView(logo, new LinearLayout.LayoutParams(theme.Dp(48), theme.Dp(48)));

        var titleCol = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var appName = WinUiControls.CreateRowTitle(activity, theme, "SNNU 校园网助手");
        appName.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        var versionTv = WinUiControls.CreateRowDesc(activity, theme, $"版本 {runtime.GetInstalledVersionName()}");
        titleCol.AddView(appName);
        titleCol.AddView(versionTv, MarginTop(2));
        heroRow.AddView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            LeftMargin = theme.Dp(14)
        });

        _checkUpdateBtn = WinUiControls.CreateStandardButton(activity, theme, "检查更新", small: true);
        _checkUpdateBtn.Click += async (_, _) => await CheckUpdateAsync();
        heroRow.AddView(_checkUpdateBtn);
        hero.AddView(heroRow);

        _updateResultText = WinUiControls.CreateRowDesc(activity, theme, "");
        _updateResultText.Visibility = ViewStates.Gone;
        hero.AddView(_updateResultText, MarginTop(8));
        col.AddView(hero);

        // ── 认证门户 ──
        col.AddView(BuildLinkCard(
            "认证门户",
            ("202.117.144.205", "http://202.117.144.205/")));

        // ── 源代码 ──
        col.AddView(BuildLinkCard(
            "源代码",
            ("GitHub", "https://github.com/mzh2077/SNNUAutoLogin-GUI"),
            ("Gitee", "https://gitee.com/mzh2077/SNNUAutoLogin-GUI")));

        // ── 问题反馈 ──
        col.AddView(BuildLinkCard(
            "问题反馈",
            ("GitHub Issues", "https://github.com/mzh2077/SNNUAutoLogin-GUI/issues"),
            ("Gitee Issues", "https://gitee.com/mzh2077/SNNUAutoLogin-GUI/issues")));

        // ── 开源许可 ──
        var licenseCard = WinUiControls.CreateCard(activity, theme, bottomMarginDp: 4, horizontal: true);
        licenseCard.SetGravity(GravityFlags.CenterVertical);
        var licLeft = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        licLeft.AddView(WinUiControls.CreateRowTitle(activity, theme, "开源许可"));
        licLeft.AddView(WinUiControls.CreateRowDesc(activity, theme, "图标来自 Microsoft Fluent System Icons"), MarginTop(2));
        licenseCard.AddView(licLeft, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        licenseCard.AddView(WinUiControls.CreateRowDesc(activity, theme, "PolyForm Noncommercial 1.0"));
        col.AddView(licenseCard);

        _updateResultText.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_rt.NewReleaseTag))
                OpenUrl(ReleaseUpdateCheck.ReleaseUrl(_rt.NewReleaseTag!));
        };
        RefreshUpdateState();
    }

    public void RefreshUpdateState()
    {
        if (string.IsNullOrWhiteSpace(_rt.NewReleaseTag))
        {
            _updateResultText.Clickable = false;
            _updateResultText.Visibility = ViewStates.Gone;
            return;
        }
        _updateResultText.Text = $"发现新版本 {_rt.NewReleaseTag}，点击此处前往下载";
        _updateResultText.SetTextColor(_t.Accent);
        _updateResultText.Clickable = true;
        _updateResultText.Visibility = ViewStates.Visible;
    }

    private View BuildLinkCard(string title, params (string Label, string Url)[] links)
    {
        var card = WinUiControls.CreateCard(_activity, _t, bottomMarginDp: 4, horizontal: true);
        card.SetGravity(GravityFlags.CenterVertical);
        card.AddView(WinUiControls.CreateRowTitle(_activity, _t, title),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var right = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        right.SetGravity(GravityFlags.CenterVertical);
        for (int i = 0; i < links.Length; i++)
        {
            string url = links[i].Url;
            var link = WinUiControls.CreateLinkButton(_activity, _t, links[i].Label, () => OpenUrl(url));
            if (i > 0)
            {
                ((LinearLayout.LayoutParams?)link.LayoutParameters)?.Dispose();
                var lp = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = _t.Dp(8)
                };
                right.AddView(link, lp);
            }
            else
            {
                right.AddView(link);
            }
        }
        card.AddView(right);
        return card;
    }

    private async System.Threading.Tasks.Task CheckUpdateAsync()
    {
        _checkUpdateBtn.Enabled = false;
        _checkUpdateBtn.Text = "检查中";
        try
        {
            string? tag = await _rt.CheckUpdateManuallyAsync();
            if (_activity.IsFinishing || _activity.IsDestroyed) return;
            if (tag is not null)
            {
                RefreshUpdateState();
                _showMessage($"发现新版本 {tag}");
            }
            else
            {
                _updateResultText.Text = "当前已是最新版本";
                _updateResultText.SetTextColor(_t.TextSecondary);
                _updateResultText.Clickable = false;
                _updateResultText.Visibility = ViewStates.Visible;
            }
        }
        catch
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
                _showMessage("检查更新失败，请确认网络畅通");
        }
        finally
        {
            if (!_activity.IsFinishing && !_activity.IsDestroyed)
            {
                _checkUpdateBtn.Enabled = true;
                _checkUpdateBtn.Text = "检查更新";
            }
        }
    }

    private void OpenUrl(string url)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            _activity.StartActivity(intent);
        }
        catch { }
    }

    private LinearLayout.LayoutParams MarginTop(int dp) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = _t.Dp(dp)
        };
}
