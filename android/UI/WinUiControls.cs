using System;
using System.Collections.Generic;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using WidgetOrientation = Android.Widget.Orientation;

namespace SnnuAndroid.UI;

/// <summary>
/// WinUI 3 / Fluent 2 风格原生 Android 控件构建库。
/// 遵循 Windows 11 设置应用的 4/8dp 网格：卡片圆角 8dp、描边 1dp、卡片间距 4dp、分组间距 24dp、控件圆角 4dp。
/// </summary>
public static class WinUiControls
{
    public static (ScrollView Scroll, LinearLayout Content) CreateScrollPage(Context ctx, WinUiTheme t)
    {
        var scroll = new ScrollView(ctx)
        {
            FillViewport = true,
            VerticalScrollBarEnabled = true
        };
        scroll.SetBackgroundColor(t.Backdrop);

        var outer = new FrameLayout(ctx);
        int maxW = t.Dp(640);

        var content = new MaxWidthLinearLayout(ctx, maxW) { Orientation = WidgetOrientation.Vertical };
        int hPad = t.Dp(16);
        int topPad = t.Dp(16);
        int bottomPad = t.Dp(24);
        content.SetPadding(hPad, topPad, hPad, bottomPad);

        var colLp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.CenterHorizontal
        };
        outer.AddView(content, colLp);
        scroll.AddView(outer, new ViewGroup.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        return (scroll, content);
    }

    public static TextView CreatePageTitle(Context ctx, WinUiTheme t, string text)
    {
        var tv = new TextView(ctx)
        {
            Text = text
        };
        tv.SetTextSize(ComplexUnitType.Sp, 24);
        tv.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        tv.SetTextColor(t.TextPrimary);
        var lp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(t.Dp(2), 0, 0, t.Dp(16));
        tv.LayoutParameters = lp;
        return tv;
    }

    public static TextView CreateGroupHeader(Context ctx, WinUiTheme t, string text, bool isFirst = false)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 14);
        tv.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        tv.SetTextColor(t.TextPrimary);
        var lp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(t.Dp(2), isFirst ? t.Dp(4) : t.Dp(22), 0, t.Dp(8));
        tv.LayoutParameters = lp;
        return tv;
    }

    public static TextView CreateRowTitle(Context ctx, WinUiTheme t, string text)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 14);
        tv.SetTextColor(t.TextPrimary);
        return tv;
    }

    public static TextView CreateRowDesc(Context ctx, WinUiTheme t, string text)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 12);
        tv.SetTextColor(t.TextSecondary);
        return tv;
    }

    public static TextView CreateMetaLabel(Context ctx, WinUiTheme t, string text)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 11.5f);
        tv.SetTextColor(t.TextSecondary);
        return tv;
    }

    public static TextView CreateMetaValue(Context ctx, WinUiTheme t, string text)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 14);
        tv.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        tv.SetTextColor(t.TextPrimary);
        tv.Ellipsize = TextUtils.TruncateAt.End;
        tv.SetSingleLine(true);
        return tv;
    }

    public static GradientDrawable CreateCardDrawable(WinUiTheme t, Color? fill = null, Color? stroke = null, float radiusDp = 8f)
    {
        var gd = new GradientDrawable();
        gd.SetShape(ShapeType.Rectangle);
        gd.SetCornerRadius(t.Dpf(radiusDp));
        gd.SetColor(fill ?? t.Card);
        gd.SetStroke(Math.Max(1, t.Dp(1)), stroke ?? t.CardStroke);
        return gd;
    }

    public static LinearLayout CreateCard(Context ctx, WinUiTheme t, int bottomMarginDp = 4, bool horizontal = false)
    {
        var card = new LinearLayout(ctx)
        {
            Orientation = horizontal ? WidgetOrientation.Horizontal : WidgetOrientation.Vertical
        };
        card.Background = CreateCardDrawable(t);
        card.SetPadding(t.Dp(16), t.Dp(12), t.Dp(16), t.Dp(12));
        var lp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.BottomMargin = t.Dp(bottomMarginDp);
        card.LayoutParameters = lp;
        return card;
    }

    public static View CreateDivider(Context ctx, WinUiTheme t, int hMarginDp = 0, int vMarginDp = 0)
    {
        var v = new View(ctx);
        v.SetBackgroundColor(t.Divider);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, t.Dp(1)));
        lp.SetMargins(t.Dp(hMarginDp), t.Dp(vMarginDp), t.Dp(hMarginDp), t.Dp(vMarginDp));
        v.LayoutParameters = lp;
        return v;
    }

    public static ImageView CreateIconView(Context ctx, WinUiTheme t, FluentIconKind kind, Color? color = null, int sizeDp = 20)
    {
        int px = t.Dp(sizeDp);
        var iv = new ImageView(ctx);
        iv.SetImageDrawable(new FluentIconDrawable(kind, color ?? t.TextSecondary, px));
        iv.LayoutParameters = new LinearLayout.LayoutParams(px, px)
        {
            Gravity = GravityFlags.CenterVertical
        };
        return iv;
    }

    public static Button CreateAccentButton(Context ctx, WinUiTheme t, string text)
    {
        var btn = new Button(ctx)
        {
            Text = text,
            TransformationMethod = null
        };
        btn.SetAllCaps(false);
        btn.SetTextSize(ComplexUnitType.Sp, 14);
        btn.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        btn.SetTextColor(t.AccentText);
        btn.SetPadding(t.Dp(16), t.Dp(8), t.Dp(16), t.Dp(8));
        btn.SetMinHeight(t.Dp(38));
        btn.SetMinimumHeight(t.Dp(38));
        btn.SetMinWidth(0);
        btn.SetMinimumWidth(0);
        btn.StateListAnimator = null;

        var content = new GradientDrawable();
        content.SetCornerRadius(t.Dpf(4));
        content.SetColor(t.Accent);
        btn.Background = new RippleDrawable(ColorStateList.ValueOf(t.Ripple), content, null);
        return btn;
    }

    public static Button CreateStandardButton(Context ctx, WinUiTheme t, string text, bool small = false)
    {
        var btn = new Button(ctx)
        {
            Text = text,
            TransformationMethod = null
        };
        btn.SetAllCaps(false);
        btn.SetTextSize(ComplexUnitType.Sp, small ? 12.5f : 14f);
        btn.SetTextColor(t.TextPrimary);
        btn.SetPadding(t.Dp(small ? 12 : 16), t.Dp(small ? 5 : 8), t.Dp(small ? 12 : 16), t.Dp(small ? 5 : 8));
        int minH = t.Dp(small ? 30 : 38);
        btn.SetMinHeight(minH);
        btn.SetMinimumHeight(minH);
        btn.SetMinWidth(0);
        btn.SetMinimumWidth(0);
        btn.StateListAnimator = null;

        btn.Background = new RippleDrawable(
            ColorStateList.ValueOf(t.Ripple),
            CreateControlBoxDrawable(t, focused: false),
            null);
        return btn;
    }

    public static TextView CreateLinkButton(Context ctx, WinUiTheme t, string text, Action onClick)
    {
        var tv = new TextView(ctx)
        {
            Text = text,
            Clickable = true,
            Focusable = true
        };
        tv.SetTextSize(ComplexUnitType.Sp, 13);
        tv.SetTextColor(t.Accent);
        tv.SetPadding(t.Dp(4), t.Dp(4), t.Dp(4), t.Dp(4));
        tv.Click += (_, _) => onClick();
        return tv;
    }

    public static TextView CreateBadge(Context ctx, WinUiTheme t, string text, Color? bg = null, Color? fg = null)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(ComplexUnitType.Sp, 11);
        tv.SetTextColor(fg ?? t.TextSecondary);
        tv.SetPadding(t.Dp(8), t.Dp(2), t.Dp(8), t.Dp(2));
        var gd = new GradientDrawable();
        gd.SetCornerRadius(t.Dpf(10));
        gd.SetColor(bg ?? t.BadgeFill);
        tv.Background = gd;
        return tv;
    }

    public static Drawable CreateControlBoxDrawable(WinUiTheme t, bool focused)
    {
        var baseBox = new GradientDrawable();
        baseBox.SetCornerRadius(t.Dpf(4));
        baseBox.SetColor(t.ControlFill);
        baseBox.SetStroke(Math.Max(1, t.Dp(1)), t.ControlBorder);

        var bottomBar = new GradientDrawable();
        bottomBar.SetCornerRadii(new float[] { 0, 0, 0, 0, t.Dpf(4), t.Dpf(4), t.Dpf(4), t.Dpf(4) });
        bottomBar.SetColor(focused ? t.Accent : t.ControlBottomStroke);

        var layer = new LayerDrawable(new Drawable[] { baseBox, bottomBar });
        int barH = Math.Max(2, t.Dp(focused ? 2 : 1));
        layer.SetLayerGravity(1, GravityFlags.Bottom);
        layer.SetLayerHeight(1, barH);
        layer.SetLayerInsetLeft(1, t.Dp(1));
        layer.SetLayerInsetRight(1, t.Dp(1));
        return layer;
    }

    public static EditText CreateTextInput(Context ctx, WinUiTheme t, string hint, InputTypes inputType = InputTypes.ClassText)
    {
        var et = new EditText(ctx)
        {
            Hint = hint,
            InputType = inputType,
            SaveEnabled = false
        };
        et.SetTextSize(ComplexUnitType.Sp, 14);
        et.SetTextColor(t.TextPrimary);
        et.SetHintTextColor(t.TextTertiary);
        et.SetSingleLine(true);
        et.SetPadding(t.Dp(12), t.Dp(8), t.Dp(12), t.Dp(8));
        et.SetMinHeight(t.Dp(38));
        et.Background = CreateControlBoxDrawable(t, focused: false);
        et.FocusChange += (_, e) => et.Background = CreateControlBoxDrawable(t, focused: e.HasFocus);
        return et;
    }

    public static (LinearLayout Container, EditText Input) CreatePasswordInput(Context ctx, WinUiTheme t, string hint)
    {
        var host = new LinearLayout(ctx)
        {
            Orientation = WidgetOrientation.Horizontal
        };
        host.SetGravity(GravityFlags.CenterVertical);
        host.Background = CreateControlBoxDrawable(t, focused: false);

        var et = new EditText(ctx)
        {
            Hint = hint,
            InputType = InputTypes.ClassText | InputTypes.TextVariationPassword,
            SaveEnabled = false
        };
        et.SetTextSize(ComplexUnitType.Sp, 14);
        et.SetTextColor(t.TextPrimary);
        et.SetHintTextColor(t.TextTertiary);
        et.SetSingleLine(true);
        et.SetPadding(t.Dp(12), t.Dp(8), t.Dp(4), t.Dp(8));
        et.SetMinHeight(t.Dp(38));
        et.Background = null;
        et.FocusChange += (_, e) => host.Background = CreateControlBoxDrawable(t, focused: e.HasFocus);

        bool revealed = false;
        var eyeIcon = new FluentIconDrawable(FluentIconKind.Eye, t.TextSecondary, t.Dp(18));
        var eyeBtn = new ImageButton(ctx)
        {
            ContentDescription = "显示或隐藏密码"
        };
        eyeBtn.SetImageDrawable(eyeIcon);
        eyeBtn.SetBackgroundColor(Color.Transparent);
        eyeBtn.SetPadding(t.Dp(8), t.Dp(8), t.Dp(10), t.Dp(8));
        eyeBtn.Click += (_, _) =>
        {
            revealed = !revealed;
            int sel = et.SelectionStart;
            et.InputType = revealed
                ? InputTypes.ClassText | InputTypes.TextVariationVisiblePassword
                : InputTypes.ClassText | InputTypes.TextVariationPassword;
            et.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
            if (sel >= 0 && sel <= (et.Text?.Length ?? 0)) et.SetSelection(sel);
            eyeBtn.SetImageDrawable(new FluentIconDrawable(
                revealed ? FluentIconKind.EyeOff : FluentIconKind.Eye, t.TextSecondary, t.Dp(18)));
        };

        host.AddView(et, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        host.AddView(eyeBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        return (host, et);
    }

    public static (FrameLayout Container, Spinner Spinner) CreateComboBox(Context ctx, WinUiTheme t, IList<string> items)
    {
        var box = new FrameLayout(ctx)
        {
            Background = CreateControlBoxDrawable(t, focused: false)
        };

        var spinner = new Spinner(ctx, SpinnerMode.Dropdown)
        {
            Adapter = new FluentSpinnerAdapter(ctx, t, items),
            Background = null
        };
        spinner.SetMinimumHeight(t.Dp(38));
        spinner.SetPadding(t.Dp(4), 0, t.Dp(28), 0);

        var chevron = CreateIconView(ctx, t, FluentIconKind.ChevronDown, t.TextSecondary, 16);
        var chevLp = new FrameLayout.LayoutParams(t.Dp(16), t.Dp(16))
        {
            Gravity = GravityFlags.End | GravityFlags.CenterVertical,
            RightMargin = t.Dp(10)
        };

        box.AddView(spinner, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        box.AddView(chevron, chevLp);
        return (box, spinner);
    }

    public static (LinearLayout Card, FluentSwitch Switch, TextView StateLabel) CreateToggleCard(
        Context ctx, WinUiTheme t, string title, string? description, FluentIconKind? icon = null)
    {
        var card = CreateCard(ctx, t, bottomMarginDp: 4, horizontal: true);
        card.SetGravity(GravityFlags.CenterVertical);
        card.SetMinimumHeight(t.Dp(58));

        if (icon.HasValue)
        {
            var iv = CreateIconView(ctx, t, icon.Value, t.TextSecondary, 20);
            var ivLp = (LinearLayout.LayoutParams)iv.LayoutParameters!;
            ivLp.RightMargin = t.Dp(14);
            card.AddView(iv);
        }

        var textCol = new LinearLayout(ctx) { Orientation = WidgetOrientation.Vertical };
        textCol.AddView(CreateRowTitle(ctx, t, title));
        if (!string.IsNullOrWhiteSpace(description))
        {
            var desc = CreateRowDesc(ctx, t, description);
            var dlp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = t.Dp(2)
            };
            textCol.AddView(desc, dlp);
        }
        card.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = t.Dp(12)
        });

        var stateLabel = CreateRowDesc(ctx, t, "关");
        var sw = new FluentSwitch(ctx, t);
        sw.VisualStateChanged += v => stateLabel.Text = v ? "开" : "关";

        card.AddView(stateLabel, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = t.Dp(8)
        });
        card.AddView(sw);

        card.Clickable = true;
        card.Click += (_, _) => sw.SetChecked(!sw.IsChecked, notify: true);

        return (card, sw, stateLabel);
    }

    public static WinUiExpander CreateExpander(
        Context ctx, WinUiTheme t, string title, string? description,
        FluentIconKind? icon = null, View? trailingControl = null, bool expandedByDefault = false)
    {
        return new WinUiExpander(ctx, t, title, description, icon, trailingControl, expandedByDefault);
    }

    public static void StyleSeekBar(SeekBar seekBar, WinUiTheme t)
    {
        seekBar.ProgressTintList = ColorStateList.ValueOf(t.Accent);
        seekBar.ProgressBackgroundTintList = ColorStateList.ValueOf(t.ControlBorder);
        seekBar.ThumbTintList = ColorStateList.ValueOf(t.Accent);
    }

    private sealed class MaxWidthLinearLayout(Context context, int maxWidthPx) : LinearLayout(context)
    {
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            int width = MeasureSpec.GetSize(widthMeasureSpec);
            var mode = MeasureSpec.GetMode(widthMeasureSpec);
            if (maxWidthPx > 0 && width > maxWidthPx)
                widthMeasureSpec = MeasureSpec.MakeMeasureSpec(maxWidthPx, mode);
            base.OnMeasure(widthMeasureSpec, heightMeasureSpec);
        }
    }

    private sealed class FluentSpinnerAdapter : ArrayAdapter<string>
    {
        private readonly WinUiTheme _theme;

        public FluentSpinnerAdapter(Context context, WinUiTheme theme, IList<string> items)
            : base(context, global::Android.Resource.Layout.SimpleSpinnerItem, items)
        {
            _theme = theme;
        }

        public override View GetView(int position, View? convertView, ViewGroup parent)
        {
            var tv = convertView as TextView ?? new TextView(Context!);
            tv.Text = GetItem(position) ?? "";
            tv.SetTextSize(ComplexUnitType.Sp, 14);
            tv.SetTextColor(_theme.TextPrimary);
            tv.SetPadding(_theme.Dp(8), _theme.Dp(8), _theme.Dp(8), _theme.Dp(8));
            tv.SetSingleLine(true);
            tv.Ellipsize = TextUtils.TruncateAt.End;
            return tv;
        }

        public override View GetDropDownView(int position, View? convertView, ViewGroup? parent)
        {
            var tv = convertView as TextView ?? new TextView(Context!);
            tv.Text = GetItem(position) ?? "";
            tv.SetTextSize(ComplexUnitType.Sp, 14);
            tv.SetTextColor(_theme.TextPrimary);
            tv.SetBackgroundColor(_theme.Card);
            tv.SetPadding(_theme.Dp(14), _theme.Dp(12), _theme.Dp(14), _theme.Dp(12));
            return tv;
        }
    }
}

/// <summary>Windows 11 WinUI 3 风格 42×22dp 药丸切换开关。</summary>
public sealed class FluentSwitch : View
{
    private readonly WinUiTheme _theme;
    private readonly Paint _trackPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _borderPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _thumbPaint = new(PaintFlags.AntiAlias);
    private bool _checked;

    public bool IsChecked
    {
        get => _checked;
        set => SetChecked(value, notify: false);
    }

    public event Action<bool>? CheckedChanged;
    internal event Action<bool>? VisualStateChanged;

    public FluentSwitch(Context context, WinUiTheme theme) : base(context)
    {
        _theme = theme;
        Clickable = true;
        Focusable = true;
        _borderPaint.SetStyle(Paint.Style.Stroke);
        _borderPaint.StrokeWidth = Math.Max(1.5f, theme.Dpf(1.25f));
        _trackPaint.SetStyle(Paint.Style.Fill);
        _thumbPaint.SetStyle(Paint.Style.Fill);
        Click += (_, _) => SetChecked(!_checked, notify: true);
    }

    public void SetChecked(bool value, bool notify)
    {
        if (_checked == value) return;
        _checked = value;
        Invalidate();
        VisualStateChanged?.Invoke(_checked);
        if (notify) CheckedChanged?.Invoke(_checked);
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        SetMeasuredDimension(_theme.Dp(42), _theme.Dp(22));
    }

    protected override void OnDraw(Canvas canvas)
    {
        float w = Width;
        float h = Height;
        float pad = _theme.Dpf(1);
        float r = (h - pad * 2f) / 2f;
        var rect = new RectF(pad, pad, w - pad, h - pad);

        if (_checked)
        {
            _trackPaint.Color = _theme.Accent;
            canvas.DrawRoundRect(rect, r, r, _trackPaint);

            _thumbPaint.Color = _theme.AccentText;
            float thumbR = h * 0.29f;
            canvas.DrawCircle(w - pad - r, h / 2f, thumbR, _thumbPaint);
        }
        else
        {
            _trackPaint.Color = Color.Transparent;
            _borderPaint.Color = _theme.TextSecondary;
            canvas.DrawRoundRect(rect, r, r, _borderPaint);

            _thumbPaint.Color = _theme.TextSecondary;
            float thumbR = h * 0.26f;
            canvas.DrawCircle(pad + r, h / 2f, thumbR, _thumbPaint);
        }
    }
}

/// <summary>WinUI 3 SettingsExpanderStyle 折叠卡片。</summary>
public sealed class WinUiExpander : LinearLayout
{
    private readonly WinUiTheme _theme;
    private readonly ImageView _chevron;
    private readonly View _divider;
    private bool _expanded;

    public LinearLayout Body { get; }
    public LinearLayout Header { get; }

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            ApplyExpandedState();
        }
    }

    public WinUiExpander(
        Context ctx, WinUiTheme t, string title, string? description,
        FluentIconKind? icon, View? trailingControl, bool expandedByDefault) : base(ctx)
    {
        _theme = t;
        Orientation = WidgetOrientation.Vertical;
        Background = WinUiControls.CreateCardDrawable(t);
        var rootLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        rootLp.BottomMargin = t.Dp(4);
        LayoutParameters = rootLp;

        Header = new LinearLayout(ctx) { Orientation = WidgetOrientation.Horizontal };
        Header.SetGravity(GravityFlags.CenterVertical);
        Header.SetPadding(t.Dp(16), t.Dp(12), t.Dp(14), t.Dp(12));
        Header.SetMinimumHeight(t.Dp(62));
        Header.Clickable = true;
        Header.Click += (_, _) => IsExpanded = !IsExpanded;

        if (icon.HasValue)
        {
            var iv = WinUiControls.CreateIconView(ctx, t, icon.Value, t.TextSecondary, 20);
            var ivLp = (LinearLayout.LayoutParams)iv.LayoutParameters!;
            ivLp.RightMargin = t.Dp(14);
            Header.AddView(iv);
        }

        var textCol = new LinearLayout(ctx) { Orientation = WidgetOrientation.Vertical };
        textCol.AddView(WinUiControls.CreateRowTitle(ctx, t, title));
        if (!string.IsNullOrWhiteSpace(description))
        {
            var desc = WinUiControls.CreateRowDesc(ctx, t, description);
            textCol.AddView(desc, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = t.Dp(2)
            });
        }
        Header.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = t.Dp(8)
        });

        if (trailingControl is not null)
        {
            Header.AddView(trailingControl, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = t.Dp(10)
            });
        }

        _chevron = WinUiControls.CreateIconView(ctx, t, FluentIconKind.ChevronDown, t.TextSecondary, 18);
        Header.AddView(_chevron);

        _divider = WinUiControls.CreateDivider(ctx, t);
        Body = new LinearLayout(ctx) { Orientation = WidgetOrientation.Vertical };
        Body.SetPadding(t.Dp(16), t.Dp(12), t.Dp(16), t.Dp(14));
        Body.SetBackgroundColor(t.CardSecondary);

        AddView(Header, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        AddView(_divider);
        AddView(Body, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _expanded = expandedByDefault;
        ApplyExpandedState();
    }

    private void ApplyExpandedState()
    {
        _divider.Visibility = _expanded ? ViewStates.Visible : ViewStates.Gone;
        Body.Visibility = _expanded ? ViewStates.Visible : ViewStates.Gone;
        _chevron.SetImageDrawable(new FluentIconDrawable(
            _expanded ? FluentIconKind.ChevronUp : FluentIconKind.ChevronDown,
            _theme.TextSecondary, _theme.Dp(18)));
    }
}

/// <summary>主页状态卡 46dp 圆形状态光环 + 图标 / 忙碌进度环。</summary>
public sealed class StatusHaloView : FrameLayout
{
    private readonly WinUiTheme _theme;
    private readonly GradientDrawable _halo;
    private readonly ImageView _icon;
    private readonly ProgressBar _busy;

    public StatusHaloView(Context ctx, WinUiTheme t) : base(ctx)
    {
        _theme = t;
        int size = t.Dp(46);
        LayoutParameters = new LinearLayout.LayoutParams(size, size)
        {
            Gravity = GravityFlags.CenterVertical
        };

        _halo = new GradientDrawable();
        _halo.SetShape(ShapeType.Oval);
        _halo.SetColor(t.BadgeFill);
        Background = _halo;

        int iconSize = t.Dp(20);
        _icon = new ImageView(ctx);
        AddView(_icon, new LayoutParams(iconSize, iconSize) { Gravity = GravityFlags.Center });

        int ringSize = t.Dp(26);
        _busy = new ProgressBar(ctx) { Indeterminate = true, Visibility = ViewStates.Gone };
        _busy.IndeterminateTintList = ColorStateList.ValueOf(t.Accent);
        AddView(_busy, new LayoutParams(ringSize, ringSize) { Gravity = GravityFlags.Center });
    }

    public void SetState(Color haloBg, Color iconColor, FluentIconKind icon, bool busy)
    {
        _halo.SetColor(haloBg);
        _icon.SetImageDrawable(new FluentIconDrawable(icon, iconColor, _theme.Dp(20)));
        _icon.Visibility = busy ? ViewStates.Gone : ViewStates.Visible;
        _busy.Visibility = busy ? ViewStates.Visible : ViewStates.Gone;
    }
}

/// <summary>WinUI 3 风格底部四标签导航栏（带 3dp 强调色选中指示条）。</summary>
public sealed class WinUiNavBar : LinearLayout
{
    private sealed record TabSlot(
        LinearLayout Root,
        View Indicator,
        ImageView Icon,
        TextView Label,
        FluentIconKind Kind);

    private readonly WinUiTheme _theme;
    private readonly List<TabSlot> _tabs = new();
    private int _selectedIndex = -1;

    public event Action<int>? TabSelected;

    public WinUiNavBar(Context ctx, WinUiTheme t, (string Label, FluentIconKind Icon)[] items) : base(ctx)
    {
        _theme = t;
        Orientation = WidgetOrientation.Vertical;
        SetBackgroundColor(t.Card);

        AddView(WinUiControls.CreateDivider(ctx, t));

        var row = new LinearLayout(ctx) { Orientation = WidgetOrientation.Horizontal };
        row.SetPadding(t.Dp(6), t.Dp(4), t.Dp(6), t.Dp(6));

        for (int i = 0; i < items.Length; i++)
        {
            int idx = i;
            var (label, kind) = items[i];
            var tab = new LinearLayout(ctx)
            {
                Orientation = WidgetOrientation.Vertical,
                Clickable = true,
                Focusable = true
            };
            tab.SetGravity(GravityFlags.CenterHorizontal);
            tab.SetPadding(t.Dp(4), t.Dp(4), t.Dp(4), t.Dp(4));

            var indicator = new View(ctx);
            var indBg = new GradientDrawable();
            indBg.SetCornerRadius(t.Dpf(2));
            indBg.SetColor(t.Accent);
            indicator.Background = indBg;
            indicator.Visibility = ViewStates.Invisible;
            tab.AddView(indicator, new LayoutParams(t.Dp(22), t.Dp(3)) { BottomMargin = t.Dp(4) });

            var icon = WinUiControls.CreateIconView(ctx, t, kind, t.TextSecondary, 20);
            tab.AddView(icon);

            var tv = new TextView(ctx) { Text = label };
            tv.SetTextSize(ComplexUnitType.Sp, 11);
            tv.SetTextColor(t.TextSecondary);
            tab.AddView(tv, new LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = t.Dp(2)
            });

            tab.Click += (_, _) => SelectTab(idx, notify: true);
            row.AddView(tab, new LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            _tabs.Add(new TabSlot(tab, indicator, icon, tv, kind));
        }

        AddView(row, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        SelectTab(0, notify: false);
    }

    public void SelectTab(int index, bool notify)
    {
        if (index < 0 || index >= _tabs.Count) return;
        if (_selectedIndex == index) return;
        _selectedIndex = index;

        for (int i = 0; i < _tabs.Count; i++)
        {
            var slot = _tabs[i];
            bool active = i == index;
            slot.Indicator.Visibility = active ? ViewStates.Visible : ViewStates.Invisible;
            var color = active ? _theme.Accent : _theme.TextSecondary;
            slot.Icon.SetImageDrawable(new FluentIconDrawable(slot.Kind, color, _theme.Dp(20)));
            slot.Label.SetTextColor(color);
            slot.Label.SetTypeface(Typeface.Default, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            slot.Root.Background = active
                ? WinUiControls.CreateCardDrawable(_theme, _theme.AccentSoftFill, Color.Transparent, 6f)
                : null;
        }

        if (notify) TabSelected?.Invoke(index);
    }
}
