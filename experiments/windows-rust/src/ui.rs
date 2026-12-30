//! GPUI 界面：按原版 Windows 11 / WinUI 3 版式还原，并接入后台引擎。
//!
//! 网络、登录、设备、探测都在 `engine` 线程里跑；这里只负责画界面和把用户操作翻译成 `Command`。
//! 动效全部走 GPUI 的 `with_animation`（一次性过渡 / 循环旋转）与 `with_spring`（开关、图标弹跳）。

use std::cell::RefCell;
use std::collections::VecDeque;
use std::rc::Rc;
use std::sync::Arc;
use std::time::{Duration, Instant};

use gpui::prelude::*;
use gpui::{
    Anchor, AnyElement, Animation, AnimationExt, Background, BoxShadow, ClickEvent, ClipboardItem,
    Context, CursorStyle, Div, ElementId, FocusHandle, FontWeight, Image, ImageFormat,
    KeyDownEvent, MouseButton, MouseDownEvent, MouseMoveEvent, PathBuilder, Rgba, SharedString,
    SpringAnimation, SpringConfig, Stateful, Window, WindowControlArea, anchored, canvas, deferred,
    div, img, linear_color_stop, linear_gradient, point, px, relative, rgb, solid_background,
};

use crate::config::{self, ConnectionRule, Settings};
use crate::engine::{
    APP_VERSION, BusyKind, Command, ConnState, EngineHandle, Event, Level, Severity, Snapshot,
};
use crate::platform::{self, TrayEvent, TrayState, TrayStatus};
use crate::portal::OnlineInfo;

// ────────────────────────── Fluent 浅色主题色板 ──────────────────────────

const FONT: &str = "Microsoft YaHei UI";
const ICON_FONT: &str = "Segoe Fluent Icons";

const BG: u32 = 0xF3F3F3;
const TEXT: u32 = 0x1A1A1A;
const TEXT_2: u32 = 0x5C5C5C;
const TEXT_3: u32 = 0x8A8A8A;
const ACCENT: u32 = 0x0067C0;
const ACCENT_HOVER: u32 = 0x1975C5;
const SUCCESS: u32 = 0x0F7B0F;
const CAUTION: u32 = 0x9D5D00;
const CRITICAL: u32 = 0xC42B1C;
const NEUTRAL: u32 = 0x5C5C5C;

// ────────────────────────── 玻璃材质层（系统亚克力/Mica 之上） ──────────────────────────
//
// 窗口背后由系统画模糊（platform::enable_window_glass），界面里每一层都只用半透明表面：
//   模糊底 → 内容面板（较透）→ 卡片（略亮）→ 输入框/按钮 → 菜单（最实，保证可读）。
// 任何一处都不能写不透明底色，否则会把后面的模糊盖住。

fn white_a(a: f32) -> Rgba {
    rgb(0xFFFFFF).opacity(a)
}

fn ink_a(a: f32) -> Rgba {
    rgb(0x0F1A2A).opacity(a)
}

/// 卡片：上亮下略暗的薄玻璃，带一点竖向高光。
fn glass_card_bg() -> Background {
    linear_gradient(
        180.,
        linear_color_stop(white_a(0.74), 0.0),
        linear_color_stop(white_a(0.52), 1.0),
    )
}

/// 内容面板：比卡片更透，让模糊背景透出来。
fn glass_pane_bg() -> Background {
    linear_gradient(
        170.,
        linear_color_stop(white_a(0.52), 0.0),
        linear_color_stop(white_a(0.36), 1.0),
    )
}

/// 浮层（菜单、下拉、抽屉）：无法模糊后面的界面内容，所以白得更实一些。
fn glass_raised_bg() -> Background {
    linear_gradient(
        180.,
        linear_color_stop(rgb(0xFCFDFF).opacity(0.96), 0.0),
        linear_color_stop(rgb(0xF3F6FB).opacity(0.92), 1.0),
    )
}

/// 导航抽屉：盖在内容上方，要更实一些才不晃眼。
fn glass_drawer_bg() -> Background {
    linear_gradient(
        180.,
        linear_color_stop(rgb(0xFBFCFE).opacity(0.985), 0.0),
        linear_color_stop(rgb(0xF4F6FA).opacity(0.96), 1.0),
    )
}

/// 输入框、小按钮、下拉框的底。
fn glass_fill() -> Rgba {
    white_a(0.56)
}

// ────────────────────────── 状态与数据 ──────────────────────────

#[derive(Clone, Copy, PartialEq, Eq)]
enum Page {
    Home,
    Settings,
    Advanced,
    About,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum OpSource {
    Quick,
    Settings,
    Rule,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Field {
    Account,
    Password,
    Captcha,
    ProbeTarget,
    ExternalTarget,
    FallbackTargets,
    RuleSsid,
    RuleAccount,
    RulePassword,
}

impl Field {
    fn max_len(self) -> usize {
        match self {
            Field::Account => 64,
            Field::Password => 64,
            Field::Captcha => 8,
            Field::ProbeTarget => 120,
            Field::ExternalTarget => 120,
            Field::FallbackTargets => 400,
            Field::RuleSsid => 64,
            Field::RuleAccount => 64,
            Field::RulePassword => 64,
        }
    }

    fn is_rule(self) -> bool {
        matches!(self, Field::RuleSsid | Field::RuleAccount | Field::RulePassword)
    }
}

struct Fields {
    account: FocusHandle,
    password: FocusHandle,
    captcha: FocusHandle,
    probe_target: FocusHandle,
    external_target: FocusHandle,
    fallback: FocusHandle,
    rule_ssid: FocusHandle,
    rule_account: FocusHandle,
    rule_password: FocusHandle,
}

#[derive(Clone)]
struct RuleEdit {
    index: Option<usize>,
    original_id: String,
    match_type: u8,
    ssid: String,
    account: String,
    operator: u8,
    password: String,
    has_saved_password: bool,
    password_cleared: bool,
}

#[derive(Clone)]
struct Notice {
    severity: Severity,
    message: String,
}

struct LogEntry {
    time: String,
    level: Level,
    text: String,
}

struct StateView {
    title: &'static str,
    subtitle: String,
    glyph: &'static str,
    tone: u32,
    halo: f32,
    busy: bool,
    online: bool,
}

// ────────────────────────── 时间与文本格式 ──────────────────────────

fn now_time() -> String {
    jiff::Zoned::now().strftime("%H:%M:%S").to_string()
}

fn now_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

fn operator_name(op: u8) -> &'static str {
    config::operator_label(op)
}

fn operator_from_account(account: &str, fallback: u8) -> u8 {
    if let Some((base, suffix)) = account.rsplit_once('@')
        && !base.is_empty()
    {
        match suffix.to_ascii_lowercase().as_str() {
            "mobile" => return 1,
            "unicom" => return 2,
            "telecom" => return 3,
            "campus" | "edu" => return 0,
            _ => {}
        }
    }
    fallback
}

fn short_account(account: &str) -> String {
    let a = account.trim();
    if a.is_empty() {
        return "—".to_string();
    }
    match a.split_once('@') {
        Some((base, _)) if !base.is_empty() => base.to_string(),
        _ => a.to_string(),
    }
}

fn days_from_civil(y: i64, m: i64, d: i64) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let doy = (153 * (m + if m > 2 { -3 } else { 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146097 + doe - 719468
}

fn parse_civil(input: &str) -> Option<i64> {
    let mut parts = input.split_whitespace();
    let date = parts.next()?;
    let time = parts.next()?;
    let mut d = date.split('-');
    let year: i64 = d.next()?.parse().ok()?;
    let month: i64 = d.next()?.parse().ok()?;
    let day: i64 = d.next()?.parse().ok()?;
    let mut t = time.split(':');
    let hour: i64 = t.next()?.parse().ok()?;
    let minute: i64 = t.next()?.parse().ok()?;
    let second: i64 = t
        .next()
        .unwrap_or("0")
        .split('.')
        .next()
        .unwrap_or("0")
        .parse()
        .unwrap_or(0);
    Some(days_from_civil(year, month, day) * 86_400 + hour * 3_600 + minute * 60 + second)
}

fn duration_text(login_time: &str) -> Option<String> {
    let start = parse_civil(login_time)?;
    let now_raw = jiff::Zoned::now().strftime("%Y-%m-%d %H:%M:%S").to_string();
    let now = parse_civil(&now_raw)?;
    let span = (now - start).max(0);
    Some(if span < 60 {
        "刚刚".to_string()
    } else if span < 3_600 {
        format!("{} 分钟", span / 60)
    } else if span < 86_400 {
        format!("{} 小时 {} 分", span / 3_600, (span % 3_600) / 60)
    } else {
        format!("{} 天 {} 小时", span / 86_400, (span % 86_400) / 3_600)
    })
}

fn countdown_from(ms: Option<u64>) -> String {
    let Some(t) = ms else {
        return "—".to_string();
    };
    let now = now_ms();
    if t <= now {
        "即将".to_string()
    } else {
        format!("{} 秒后", ((t - now + 999) / 1000).max(1))
    }
}

fn countdown_long(ms: u64) -> String {
    let now = now_ms();
    if ms <= now {
        return "即将".to_string();
    }
    let secs = (ms - now) / 1000;
    if secs >= 3600 {
        format!("{} 小时 {} 分后", secs / 3600, (secs % 3600) / 60)
    } else if secs >= 60 {
        format!("{} 分钟后", secs / 60)
    } else {
        format!("{} 秒后", secs.max(1))
    }
}

fn ago_text(ts_ms: u64) -> String {
    let d = now_ms().saturating_sub(ts_ms) / 1000;
    if d < 2 {
        "刚刚".to_string()
    } else if d < 60 {
        format!("{d} 秒前")
    } else if d < 3600 {
        format!("{} 分钟前", d / 60)
    } else {
        format!("{} 小时前", d / 3600)
    }
}

// ────────────────────────── 动效与颜色工具 ──────────────────────────

fn ease_out_cubic(t: f32) -> f32 {
    let x = 1.0 - t.clamp(0.0, 1.0);
    1.0 - x * x * x
}

fn anim_in(ms: u64) -> Animation {
    Animation::new(Duration::from_millis(ms)).with_easing(ease_out_cubic)
}

fn spring_pop() -> SpringConfig {
    SpringConfig::new(420.0, 22.0, 1.0)
}

fn spring_toggle() -> SpringConfig {
    SpringConfig::new(460.0, 34.0, 1.0)
}

fn lerp_color(a: u32, b: u32, t: f32) -> u32 {
    let t = t.clamp(0.0, 1.0);
    let ch = |shift: u32| -> u32 {
        let x = ((a >> shift) & 0xFF) as f32;
        let y = ((b >> shift) & 0xFF) as f32;
        ((x + (y - x) * t).round().clamp(0.0, 255.0)) as u32
    };
    (ch(16) << 16) | (ch(8) << 8) | ch(0)
}

fn truncate_chars(s: &mut String, max: usize) {
    while s.chars().count() > max {
        s.pop();
    }
}

fn detect_image_format(bytes: &[u8]) -> ImageFormat {
    if bytes.starts_with(&[0x89, b'P', b'N', b'G']) {
        ImageFormat::Png
    } else if bytes.starts_with(&[0xFF, 0xD8]) {
        ImageFormat::Jpeg
    } else if bytes.starts_with(b"GIF8") {
        ImageFormat::Gif
    } else if bytes.starts_with(b"BM") {
        ImageFormat::Bmp
    } else if bytes.len() > 12 && &bytes[0..4] == b"RIFF" && &bytes[8..12] == b"WEBP" {
        ImageFormat::Webp
    } else {
        ImageFormat::Png
    }
}

fn make_gpui_image(bytes: &[u8]) -> Option<Arc<Image>> {
    if bytes.is_empty() {
        return None;
    }
    Some(Arc::new(Image::from_bytes(
        detect_image_format(bytes),
        bytes.to_vec(),
    )))
}

// ────────────────────────── 无状态样式小工具 ──────────────────────────

fn icon(glyph: &'static str, size: f32, color: u32) -> Div {
    div()
        .flex_none()
        .font_family(ICON_FONT)
        .text_size(px(size))
        .line_height(px(size * 1.15))
        .text_color(rgb(color))
        .child(glyph)
}

fn card() -> Div {
    div()
        .bg(glass_card_bg())
        .border_1()
        .border_color(white_a(0.60))
        .rounded(px(10.))
        .shadow(vec![
            BoxShadow::new(px(0.), px(2.), rgb(0x0B1B33).opacity(0.06).into()).blur_radius(px(12.))
        ])
}

fn settings_card() -> Div {
    card()
        .min_h(px(68.))
        .px(px(16.))
        .py(px(12.))
        .flex()
        .items_center()
        .gap(px(12.))
}

fn meta_cell(label: &'static str, value: String) -> Div {
    div()
        .flex_1()
        .min_w(px(0.))
        .flex()
        .flex_col()
        .gap(px(2.))
        .child(
            div()
                .text_size(px(12.))
                .line_height(px(16.))
                .text_color(rgb(TEXT_2))
                .child(label),
        )
        .child(
            div()
                .text_size(px(14.))
                .line_height(px(19.))
                .text_color(rgb(TEXT))
                .truncate()
                .child(value),
        )
}

fn page_title(title: &'static str) -> Div {
    div()
        .text_size(px(28.))
        .line_height(px(36.))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(TEXT))
        .mb(px(20.))
        .child(title)
}

fn group_header(title: &'static str, first: bool) -> Div {
    let el = div()
        .text_size(px(14.))
        .line_height(px(19.))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(TEXT))
        .ml(px(2.))
        .mb(px(8.))
        .child(title);
    if first { el } else { el.mt(px(24.)) }
}

fn pill(glyph: &'static str, label: &str, fg: u32, bg: u32) -> Div {
    div()
        .flex_none()
        .h(px(22.))
        .px(px(8.))
        .flex()
        .items_center()
        .gap(px(4.))
        .rounded_full()
        .bg(rgb(bg).opacity(0.62))
        .border_1()
        .border_color(rgb(fg).opacity(0.16))
        .child(icon(glyph, 10., fg))
        .child(
            div()
                .text_size(px(11.))
                .line_height(px(15.))
                .text_color(rgb(fg))
                .child(label.to_string()),
        )
}

fn detail_box() -> Div {
    div()
        .flex()
        .flex_col()
        .gap(px(10.))
        .px(px(16.))
        .py(px(12.))
        .mb(px(4.))
        .bg(ink_a(0.035))
        .border_1()
        .border_color(ink_a(0.05))
        .rounded(px(8.))
}

fn detail_row(label: &'static str, desc: Option<&'static str>, control: impl IntoElement) -> Div {
    let mut left = div()
        .flex_1()
        .min_w(px(0.))
        .flex()
        .flex_col()
        .gap(px(2.))
        .child(
            div()
                .text_size(px(13.))
                .line_height(px(18.))
                .text_color(rgb(TEXT))
                .child(label),
        );
    if let Some(d) = desc {
        left = left.child(
            div()
                .text_size(px(11.))
                .line_height(px(15.))
                .text_color(rgb(TEXT_3))
                .child(d),
        );
    }
    div()
        .flex()
        .items_center()
        .gap(px(12.))
        .child(left)
        .child(control)
}

fn labeled_row(label: &'static str, control: impl IntoElement) -> Div {
    div()
        .flex()
        .flex_col()
        .gap(px(4.))
        .child(
            div()
                .text_size(px(12.))
                .line_height(px(16.))
                .text_color(rgb(TEXT_2))
                .child(label),
        )
        .child(control)
}

fn spinner_canvas(delta: f32, size: f32, color: u32, track: u32) -> impl IntoElement {
    canvas(
        move |_bounds, _window, _cx| {},
        move |bounds, _, window, _cx| {
            let c = bounds.center();
            let r = bounds.size.width.as_f32().min(bounds.size.height.as_f32()) * 0.5 - 1.5;
            if r <= 0.5 {
                return;
            }
            let mut pb = PathBuilder::stroke(px(2.0));
            let n = 40;
            for i in 0..=n {
                let a = i as f32 / n as f32 * std::f32::consts::TAU;
                let pt = point(c.x + px(r * a.cos()), c.y + px(r * a.sin()));
                if i == 0 {
                    pb.move_to(pt);
                } else {
                    pb.line_to(pt);
                }
            }
            pb.close();
            if let Ok(path) = pb.build() {
                window.paint_path(path, rgb(track));
            }
            let sweep = 0.68 * std::f32::consts::TAU;
            let start = delta * std::f32::consts::TAU - std::f32::consts::FRAC_PI_2;
            let mut pb = PathBuilder::stroke(px(2.0));
            let segs = 28;
            for i in 0..=segs {
                let a = start + sweep * (i as f32 / segs as f32);
                let pt = point(c.x + px(r * a.cos()), c.y + px(r * a.sin()));
                if i == 0 {
                    pb.move_to(pt);
                } else {
                    pb.line_to(pt);
                }
            }
            if let Ok(path) = pb.build() {
                window.paint_path(path, rgb(color));
            }
        },
    )
    .size(px(size))
}

fn spinner_el(id: &'static str, size: f32, color: u32, track: u32) -> impl IntoElement {
    div()
        .size(px(size))
        .flex()
        .items_center()
        .justify_center()
        .with_animation(
            id,
            Animation::new(Duration::from_millis(900)).repeat(),
            move |el, t| el.child(spinner_canvas(t, size, color, track)),
        )
}

fn step_button(
    id: String,
    glyph: &'static str,
    enabled: bool,
    handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
) -> Stateful<Div> {
    let base = div()
        .id(id)
        .flex_none()
        .size(px(26.))
        .flex()
        .items_center()
        .justify_center()
        .rounded(px(6.))
        .bg(glass_fill())
        .border_1()
        .border_color(ink_a(0.12))
        .child(icon(glyph, 10., if enabled { TEXT_2 } else { 0xB8B8B8 }));
    if enabled {
        base.cursor_pointer()
            .hover(|s| s.bg(white_a(0.80)))
            .active(|s| s.bg(white_a(0.62)))
            .on_click(handler)
    } else {
        base.opacity(0.55)
    }
}

fn device_glyph(name: &str) -> &'static str {
    let n = name.to_lowercase();
    if n.contains("phone")
        || n.contains("手机")
        || n.contains("iphone")
        || n.contains("android")
        || n.contains("ipad")
        || n.contains("pad")
        || n.contains("平板")
    {
        "\u{E8EA}"
    } else {
        "\u{E7F8}"
    }
}

// ────────────────────────── 视图 ──────────────────────────

pub struct AppView {
    engine: EngineHandle,
    snapshot: Snapshot,
    settings: Settings,
    autostart: bool,
    logs: VecDeque<LogEntry>,
    notice: Option<Notice>,
    notice_seq: usize,
    page: Page,
    page_epoch: usize,
    more_open: bool,
    operator_open: bool,
    operator_source: OpSource,
    nav_open: bool,
    nav_epoch: usize,
    show_devices: bool,
    show_logs: bool,
    menu_epoch: usize,
    // 可编辑字段的本地缓冲
    fields: Fields,
    account_buf: String,
    password_buf: String,
    captcha_buf: String,
    probe_target_buf: String,
    external_target_buf: String,
    fallback_buf: String,
    show_password: bool,
    captcha_id: u64,
    captcha_img: Option<Arc<Image>>,
    captcha_error: Option<String>,
    rule_edit: Option<RuleEdit>,
    rule_epoch: usize,
    // 动效相关
    last_state_key: String,
    pop_epoch: usize,
    copied_at: Option<Instant>,
    slider_geom: Rc<RefCell<Option<(f32, f32)>>>,
    // 托盘 / 窗口
    last_tray_key: String,
    start_hidden: bool,
    allow_close: bool,
    close_guard_installed: bool,
    last_tick_sec: u64,
    title_icon: Arc<Image>,
    logo: Arc<Image>,
    /// 主窗口的系统毛玻璃材质是否已启用（没启用就用实色兜底）
    glass: bool,
}

impl AppView {
    /// 根背景：玻璃材质生效时只罩一层很淡的冷色渐变（不挡模糊），否则退回不透明底色。
    fn root_background(&self) -> Background {
        if self.glass {
            linear_gradient(
                160.,
                linear_color_stop(white_a(0.22), 0.0),
                linear_color_stop(rgb(0xDCE9FB).opacity(0.08), 1.0),
            )
        } else {
            solid_background(rgb(BG))
        }
    }

    pub fn new(cx: &mut Context<Self>, start_hidden: bool) -> Self {
        let (mut settings, imported) = match config::load_settings() {
            Ok((s, imported)) => (s, imported),
            Err(e) => {
                eprintln!("settings load error: {e}");
                (Settings::default(), false)
            }
        };
        settings.normalize();
        let (password, password_err) = match config::load_password() {
            Ok(p) => (p, None),
            Err(e) => (String::new(), Some(e)),
        };
        let autostart = platform::auto_start_enabled();
        // 以注册表的真实状态为准，避免配置里留着和系统不一致的旧值
        settings.auto_start = autostart;

        let fields = Fields {
            account: cx.focus_handle(),
            password: cx.focus_handle(),
            captcha: cx.focus_handle(),
            probe_target: cx.focus_handle(),
            external_target: cx.focus_handle(),
            fallback: cx.focus_handle(),
            rule_ssid: cx.focus_handle(),
            rule_account: cx.focus_handle(),
            rule_password: cx.focus_handle(),
        };

        let engine = EngineHandle::start(settings.clone(), password.clone());
        let snapshot = Snapshot {
            state: ConnState::Starting,
            portal_down: false,
            busy: None,
            last_message: None,
            port: None,
            ssid: None,
            last_checked_ms: None,
            next_check_ms: None,
            auto_failures: 0,
            captcha: None,
            devices: Default::default(),
            paused_reason: "",
            next_reauth_ms: None,
            effective_account: settings.account.clone(),
            effective_operator: settings.operator,
            effective_rule: None,
            external_ok: None,
        };

        let mut view = Self {
            engine,
            snapshot,
            account_buf: settings.account.clone(),
            password_buf: password.clone(),
            captcha_buf: String::new(),
            probe_target_buf: settings.device_guard_probe_target.clone(),
            external_target_buf: settings.device_guard_external_probe_target.clone(),
            fallback_buf: settings.device_guard_fallback_external_probe_targets.clone(),
            show_password: false,
            captcha_id: 0,
            captcha_img: None,
            captcha_error: None,
            rule_edit: None,
            rule_epoch: 0,
            settings,
            autostart,
            logs: VecDeque::new(),
            notice: None,
            notice_seq: 0,
            page: Page::Home,
            page_epoch: 0,
            more_open: false,
            operator_open: false,
            operator_source: OpSource::Quick,
            nav_open: false,
            nav_epoch: 0,
            show_devices: false,
            show_logs: false,
            menu_epoch: 0,
            fields,
            last_state_key: String::new(),
            pop_epoch: 0,
            copied_at: None,
            slider_geom: Rc::new(RefCell::new(None)),
            last_tray_key: String::new(),
            start_hidden,
            allow_close: false,
            close_guard_installed: false,
            last_tick_sec: 0,
            title_icon: Arc::new(Image::from_bytes(
                ImageFormat::Png,
                include_bytes!("../assets/app-icon.png").to_vec(),
            )),
            logo: Arc::new(Image::from_bytes(
                ImageFormat::Png,
                include_bytes!("../assets/app-logo.png").to_vec(),
            )),
            glass: platform::glass_enabled(),
        };

        if imported {
            view.push_log(Level::Info, "首次启动：已从原版 WinUI 设置只读导入（不改写原版文件）");
        } else {
            view.push_log(Level::Info, "已读取实验版自己的配置");
        }
        if let Some(err) = password_err {
            view.push_log(Level::Err, &format!("读取保存的密码失败：{err}"));
        } else if view.password_buf.is_empty() {
            view.push_log(Level::Warn, "还没有保存密码，请到设置页填写");
        } else {
            view.push_log(
                Level::Ok,
                &format!(
                    "已用 DPAPI 解出保存的密码（{} 位）",
                    view.password_buf.chars().count()
                ),
            );
        }
        if view.settings.account.trim().is_empty() {
            view.push_log(Level::Warn, "还没有填写学号，请到设置页填写");
        }

        view.sync_tray();
        view.spawn_pump(cx);
        // 等 GPUI 的窗口初始化跑完，按真实 DPI 校正一次窗口大小并居中（见 platform 里的说明）
        cx.spawn(async move |_this, cx| {
            cx.background_executor()
                .timer(Duration::from_millis(60))
                .await;
            platform::fit_and_center_main_window(520.0, 680.0);
        })
        .detach();
        if start_hidden {
            cx.spawn(async move |this, cx| {
                cx.background_executor()
                    .timer(Duration::from_millis(180))
                    .await;
                let _ = this.update(cx, |this, _| {
                    if this.start_hidden {
                        platform::hide_main_window();
                        this.start_hidden = false;
                    }
                });
            })
            .detach();
        }
        view
    }

    // ────────────────────────── 事件循环 ──────────────────────────

    fn spawn_pump(&mut self, cx: &mut Context<Self>) {
        cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor()
                    .timer(Duration::from_millis(100))
                    .await;
                if this.update(cx, |this, cx| this.tick(cx)).is_err() {
                    break;
                }
            }
        })
        .detach();
    }

    /// 每 100ms 跑一次：收引擎事件、收托盘事件、更新倒计时。
    fn tick(&mut self, cx: &mut Context<Self>) -> bool {
        let mut dirty = false;
        loop {
            match self.engine.try_recv() {
                Some(Event::Snapshot(snap)) => {
                    self.apply_snapshot(*snap);
                    dirty = true;
                }
                Some(Event::Log { level, text }) => {
                    self.push_log(level, &text);
                    dirty = true;
                }
                Some(Event::Notice { severity, message }) => {
                    self.set_notice(severity, message);
                    dirty = true;
                }
                None => break,
            }
        }

        for ev in platform::poll_tray_events() {
            dirty = true;
            match ev {
                TrayEvent::Show => {
                    self.start_hidden = false;
                    platform::show_main_window();
                    cx.activate(true);
                }
                TrayEvent::Login => {
                    self.engine.send(Command::LoginNow { force: true });
                }
                TrayEvent::ToggleAutoStart => {
                    self.on_toggle_autostart();
                }
                TrayEvent::ToggleAutoReconnect => {
                    self.toggle_auto_reconnect();
                }
                TrayEvent::ToggleTray => {
                    self.settings.minimize_to_tray = !self.settings.minimize_to_tray;
                    self.persist_and_apply();
                    self.set_notice(
                        Severity::Info,
                        if self.settings.minimize_to_tray {
                            "已开启：关闭窗口时最小化到托盘"
                        } else {
                            "已关闭：关闭窗口时直接退出"
                        },
                    );
                }
                TrayEvent::Exit => {
                    self.allow_close = true;
                    self.engine.send(Command::Shutdown);
                    cx.quit();
                }
            }
        }

        let sec = now_ms() / 1000;
        if sec != self.last_tick_sec {
            self.last_tick_sec = sec;
            dirty = true;
        }
        if self.copied_at.is_some_and(|t| t.elapsed() > Duration::from_millis(1600)) {
            self.copied_at = None;
            dirty = true;
        }
        if dirty {
            self.sync_tray();
            cx.notify();
        }
        true
    }

    fn apply_snapshot(&mut self, snap: Snapshot) {
        let key = format!("{}:{:?}", snap.state_key(), snap.busy.is_some());
        if key != self.last_state_key {
            self.last_state_key = key;
            self.pop_epoch += 1;
        }
        match &snap.captcha {
            Some(c) => {
                if c.id != self.captcha_id {
                    self.captcha_id = c.id;
                    self.captcha_img = c.image.as_ref().and_then(|b| make_gpui_image(b));
                    self.captcha_error = c.image_error.clone();
                    self.captcha_buf.clear();
                }
            }
            None => {
                self.captcha_id = 0;
                self.captcha_img = None;
                self.captcha_error = None;
                if !self.captcha_buf.is_empty() {
                    self.captcha_buf.clear();
                }
            }
        }
        self.snapshot = snap;
    }

    fn push_log(&mut self, level: Level, text: &str) {
        self.logs.push_front(LogEntry {
            time: now_time(),
            level,
            text: text.to_string(),
        });
        while self.logs.len() > 200 {
            self.logs.pop_back();
        }
    }

    fn set_notice(&mut self, severity: Severity, message: impl Into<String>) {
        self.notice = Some(Notice {
            severity,
            message: message.into(),
        });
        self.notice_seq += 1;
    }

    fn sync_tray(&mut self) {
        let online = self.snapshot.online().is_some();
        let busy = self.snapshot.busy.is_some();
        let status = match &self.snapshot.state {
            ConnState::Online(_) => TrayStatus::Connected,
            ConnState::Failed(_) => TrayStatus::Error,
            _ => TrayStatus::Disconnected,
        };
        let tip = match &self.snapshot.state {
            ConnState::Online(info) => match info.account.as_deref().filter(|a| !a.trim().is_empty()) {
                Some(acc) => format!("SNNU 校园网助手 · 已连接（{}）", short_account(acc)),
                None => "SNNU 校园网助手 · 已连接".to_string(),
            },
            ConnState::CaptchaRequired(_) => "SNNU 校园网助手 · 需要输入验证码".to_string(),
            ConnState::Failed(_) => "SNNU 校园网助手 · 认证失败".to_string(),
            ConnState::Offline if self.snapshot.portal_down => {
                "SNNU 校园网助手 · 未接入校园网".to_string()
            }
            ConnState::Checking | ConnState::Connecting => "SNNU 校园网助手 · 正在处理…".to_string(),
            _ => "SNNU 校园网助手 · 未连接".to_string(),
        };
        let login_label = if busy {
            "正在处理…".to_string()
        } else if online {
            "重新登录".to_string()
        } else {
            "立即连接".to_string()
        };
        let state = TrayState {
            status,
            tip,
            login_label,
            auto_start: self.autostart,
            auto_reconnect: self.settings.auto_reconnect,
            minimize_to_tray: self.settings.minimize_to_tray,
        };
        let key = format!(
            "{:?}|{}|{}|{}|{}|{}",
            state.status,
            state.tip,
            state.login_label,
            state.auto_start,
            state.auto_reconnect,
            state.minimize_to_tray
        );
        if key != self.last_tray_key {
            platform::update_tray(state);
            self.last_tray_key = key;
        }
    }

    // ────────────────────────── 配置 / 开关 ──────────────────────────

    fn persist_and_apply(&mut self) {
        self.settings.normalize();
        if let Err(e) = config::save_settings(&self.settings) {
            self.set_notice(Severity::Error, format!("保存设置失败：{e}"));
        }
        self.engine.send(Command::SetSettings(Box::new(self.settings.clone())));
        self.sync_tray();
    }

    fn send_settings_only(&mut self) {
        self.engine.send(Command::SetSettings(Box::new(self.settings.clone())));
        self.sync_tray();
    }

    fn on_toggle_autostart(&mut self) {
        let target = !self.autostart;
        match platform::set_auto_start(target) {
            Ok(verified) => {
                self.autostart = verified;
                self.settings.auto_start = verified;
                self.persist_and_apply();
                self.set_notice(
                    Severity::Success,
                    if verified {
                        "已开启开机自动启动（登录 Windows 后在托盘运行）"
                    } else {
                        "已关闭开机自动启动"
                    },
                );
            }
            Err(e) => {
                self.set_notice(Severity::Error, format!("设置开机自启动失败：{e}"));
            }
        }
    }

    fn toggle_auto_reconnect(&mut self) {
        self.settings.auto_reconnect = !self.settings.auto_reconnect;
        self.persist_and_apply();
        self.set_notice(
            Severity::Info,
            if self.settings.auto_reconnect {
                "已开启掉线自动重连"
            } else {
                "已关闭掉线自动重连"
            },
        );
    }

    fn switch_operator(&mut self, idx: u8) {
        self.settings.operator = idx.min(3);
        self.persist_and_apply();
        self.set_notice(
            Severity::Info,
            format!("出口运营商已切换为 {} 并保存", operator_name(self.settings.operator)),
        );
    }

    fn reload_config(&mut self) {
        match config::load_settings() {
            Ok((s, _)) => {
                self.settings = s;
                self.settings.normalize();
                self.account_buf = self.settings.account.clone();
                self.probe_target_buf = self.settings.device_guard_probe_target.clone();
                self.external_target_buf = self.settings.device_guard_external_probe_target.clone();
                self.fallback_buf = self.settings.device_guard_fallback_external_probe_targets.clone();
                self.autostart = platform::auto_start_enabled();
                match config::load_password() {
                    Ok(p) => {
                        self.password_buf = p.clone();
                        self.engine.send(Command::SetPassword(p));
                    }
                    Err(e) => self.push_log(Level::Err, &format!("重新读取密码失败：{e}")),
                }
                self.rule_edit = None;
                self.send_settings_only();
                self.push_log(Level::Info, "已从磁盘重新读取配置");
                self.set_notice(Severity::Info, "已重新读取配置");
            }
            Err(e) => {
                self.push_log(Level::Err, &format!("重新读取配置失败：{e}"));
                self.set_notice(Severity::Error, format!("重新读取配置失败：{e}"));
            }
        }
    }

    // ────────────────────────── 文本字段 ──────────────────────────

    fn focus_of(&self, field: Field) -> &FocusHandle {
        match field {
            Field::Account => &self.fields.account,
            Field::Password => &self.fields.password,
            Field::Captcha => &self.fields.captcha,
            Field::ProbeTarget => &self.fields.probe_target,
            Field::ExternalTarget => &self.fields.external_target,
            Field::FallbackTargets => &self.fields.fallback,
            Field::RuleSsid => &self.fields.rule_ssid,
            Field::RuleAccount => &self.fields.rule_account,
            Field::RulePassword => &self.fields.rule_password,
        }
    }

    fn field_value(&self, field: Field) -> &str {
        match field {
            Field::Account => &self.account_buf,
            Field::Password => &self.password_buf,
            Field::Captcha => &self.captcha_buf,
            Field::ProbeTarget => &self.probe_target_buf,
            Field::ExternalTarget => &self.external_target_buf,
            Field::FallbackTargets => &self.fallback_buf,
            Field::RuleSsid => self.rule_edit.as_ref().map(|r| r.ssid.as_str()).unwrap_or(""),
            Field::RuleAccount => self.rule_edit.as_ref().map(|r| r.account.as_str()).unwrap_or(""),
            Field::RulePassword => self.rule_edit.as_ref().map(|r| r.password.as_str()).unwrap_or(""),
        }
    }

    fn field_mut(&mut self, field: Field) -> Option<&mut String> {
        match field {
            Field::Account => Some(&mut self.account_buf),
            Field::Password => Some(&mut self.password_buf),
            Field::Captcha => Some(&mut self.captcha_buf),
            Field::ProbeTarget => Some(&mut self.probe_target_buf),
            Field::ExternalTarget => Some(&mut self.external_target_buf),
            Field::FallbackTargets => Some(&mut self.fallback_buf),
            Field::RuleSsid => self.rule_edit.as_mut().map(|r| &mut r.ssid),
            Field::RuleAccount => self.rule_edit.as_mut().map(|r| &mut r.account),
            Field::RulePassword => self.rule_edit.as_mut().map(|r| &mut r.password),
        }
    }

    fn handle_field_key(&mut self, field: Field, ev: &KeyDownEvent, cx: &mut Context<Self>) {
        let ks = ev.keystroke.clone();
        let key = ks.key.as_str();
        let ctrl = ks.modifiers.control;
        let mut changed = false;
        let mut submit = false;
        let mut cancel = false;
        match key {
            "backspace" => {
                if let Some(s) = self.field_mut(field) {
                    changed = s.pop().is_some();
                }
            }
            "escape" => cancel = true,
            "enter" | "return" => submit = true,
            _ if ctrl && key.eq_ignore_ascii_case("v") => {
                if let Some(text) = cx.read_from_clipboard().and_then(|c| c.text()) {
                    if let Some(s) = self.field_mut(field) {
                        let before = s.chars().count();
                        for c in text.chars() {
                            if !c.is_control() {
                                s.push(c);
                            }
                        }
                        truncate_chars(s, field.max_len());
                        changed = s.chars().count() != before;
                    }
                }
            }
            _ if ctrl || ks.modifiers.alt => {}
            _ => {
                if let Some(ch) = ks.key_char.as_ref() {
                    if let Some(s) = self.field_mut(field) {
                        let before = s.chars().count();
                        for c in ch.chars() {
                            if !c.is_control() && c != '\u{7f}' {
                                s.push(c);
                            }
                        }
                        truncate_chars(s, field.max_len());
                        changed = s.chars().count() != before;
                    }
                }
            }
        }
        if changed {
            self.on_field_changed(field);
        }
        if submit {
            self.on_field_submit(field);
        }
        if cancel {
            self.on_field_cancel(field);
        }
        cx.notify();
    }

    fn on_field_changed(&mut self, field: Field) {
        match field {
            Field::Account => {
                self.settings.account = self.account_buf.trim().to_string();
                self.persist_and_apply();
            }
            Field::Password => match config::save_password(&self.password_buf) {
                Ok(()) => {
                    self.engine.send(Command::SetPassword(self.password_buf.clone()));
                }
                Err(e) => self.set_notice(Severity::Error, format!("保存密码失败：{e}")),
            },
            Field::ProbeTarget => {
                self.settings.device_guard_probe_target = self.probe_target_buf.trim().to_string();
                self.persist_and_apply();
            }
            Field::ExternalTarget => {
                self.settings.device_guard_external_probe_target =
                    self.external_target_buf.trim().to_string();
                self.persist_and_apply();
            }
            Field::FallbackTargets => {
                self.settings.device_guard_fallback_external_probe_targets = self.fallback_buf.clone();
                self.persist_and_apply();
            }
            _ => {}
        }
    }

    fn on_field_submit(&mut self, field: Field) {
        match field {
            Field::Captcha => self.submit_captcha(),
            Field::Account => {
                if self.settings.account.trim().is_empty() {
                    self.set_notice(Severity::Warning, "学号不能为空");
                } else {
                    self.set_notice(Severity::Success, "学号已保存");
                }
            }
            Field::Password => {
                if self.password_buf.is_empty() {
                    self.set_notice(Severity::Warning, "密码为空，自动重连无法登录");
                } else {
                    self.set_notice(
                        Severity::Success,
                        format!("密码已用 DPAPI 加密保存（{} 位）", self.password_buf.chars().count()),
                    );
                }
            }
            Field::ProbeTarget | Field::ExternalTarget | Field::FallbackTargets => {
                self.set_notice(Severity::Success, "探测目标已保存");
            }
            Field::RuleSsid | Field::RuleAccount | Field::RulePassword => self.save_rule_edit(),
        }
    }

    fn on_field_cancel(&mut self, field: Field) {
        if field.is_rule() {
            self.rule_edit = None;
        } else if field == Field::Captcha {
            self.captcha_buf.clear();
        }
    }

    fn submit_captcha(&mut self) {
        let code = self.captcha_buf.trim().to_string();
        if code.is_empty() {
            self.set_notice(Severity::Warning, "请先输入验证码");
        } else {
            self.engine.send(Command::SubmitCaptcha(code));
            self.set_notice(Severity::Info, "正在提交验证码…");
        }
    }

    // ────────────────────────── 滑块 / 步进 ──────────────────────────

    fn set_interval_from_x(&mut self, x: f32) -> bool {
        let Some((left, width)) = *self.slider_geom.borrow() else {
            return false;
        };
        if width <= 1.0 {
            return false;
        }
        let frac = ((x - left) / width).clamp(0.0, 1.0);
        let v = (4.0 + frac * 116.0).round().clamp(4.0, 120.0) as u64;
        if self.settings.check_interval_seconds == v {
            return false;
        }
        self.settings.check_interval_seconds = v;
        self.persist_and_apply();
        true
    }

    fn stepper(
        &self,
        id: &'static str,
        value: u64,
        unit: &'static str,
        step: u64,
        min: u64,
        max: u64,
        apply: impl Fn(&mut AppView, u64) + Copy + 'static,
        cx: &mut Context<Self>,
    ) -> Div {
        let minus_ok = value > min;
        let plus_ok = value < max;
        let minus = step_button(
            format!("{id}-minus"),
            "\u{E738}",
            minus_ok,
            cx.listener(move |this, _, _, cx| {
                let next = value.saturating_sub(step).max(min);
                if next != value {
                    apply(this, next);
                    this.persist_and_apply();
                    cx.notify();
                }
            }),
        );
        let plus = step_button(
            format!("{id}-plus"),
            "\u{E710}",
            plus_ok,
            cx.listener(move |this, _, _, cx| {
                let next = value.saturating_add(step).min(max);
                if next != value {
                    apply(this, next);
                    this.persist_and_apply();
                    cx.notify();
                }
            }),
        );
        let label = if unit.is_empty() {
            value.to_string()
        } else {
            format!("{value} {unit}")
        };
        div()
            .flex()
            .items_center()
            .gap(px(6.))
            .flex_none()
            .child(minus)
            .child(
                div()
                    .min_w(px(64.))
                    .flex()
                    .justify_center()
                    .text_size(px(13.))
                    .text_color(rgb(TEXT))
                    .child(label),
            )
            .child(plus)
    }

    // ────────────────────────── 规则编辑 ──────────────────────────

    fn begin_new_rule(&mut self) {
        let ssid = self.snapshot.ssid.clone().unwrap_or_default();
        self.rule_edit = Some(RuleEdit {
            index: None,
            original_id: String::new(),
            match_type: if ssid.is_empty() { 1 } else { 2 },
            ssid,
            account: self.settings.account.clone(),
            operator: self.settings.operator,
            password: String::new(),
            has_saved_password: false,
            password_cleared: false,
        });
        self.rule_epoch += 1;
        self.close_menus();
        self.set_notice(Severity::Info, "填写规则后点「保存规则」或按回车");
    }

    fn begin_edit_rule(&mut self, index: usize) {
        if let Some(rule) = self.settings.connection_rules.get(index).cloned() {
            self.rule_edit = Some(RuleEdit {
                index: Some(index),
                original_id: rule.id.clone(),
                match_type: rule.match_type,
                ssid: rule.ssid.clone(),
                account: rule.account.clone(),
                operator: rule.operator,
                password: String::new(),
                has_saved_password: config::rule_has_password(&rule),
                password_cleared: false,
            });
            self.rule_epoch += 1;
            self.close_menus();
        }
    }

    fn save_rule_edit(&mut self) {
        let Some(edit) = self.rule_edit.clone() else {
            return;
        };
        let ssid = edit.ssid.trim().to_string();
        let account = edit.account.trim().to_string();
        if edit.match_type == 2 && ssid.is_empty() {
            self.set_notice(Severity::Warning, "指定 SSID 的规则需要填写 Wi-Fi 名称");
            return;
        }
        if account.is_empty() {
            self.set_notice(Severity::Warning, "规则需要填写学号");
            return;
        }
        if edit.match_type == 0 || edit.match_type == 1 {
            let conflict = self
                .settings
                .connection_rules
                .iter()
                .enumerate()
                .any(|(i, r)| Some(i) != edit.index && r.match_type == edit.match_type);
            if conflict {
                self.set_notice(Severity::Warning, "「有线」和「任意无线」各只能有一条规则");
                return;
            }
        }
        if edit.match_type == 2 {
            let conflict = self.settings.connection_rules.iter().enumerate().any(|(i, r)| {
                Some(i) != edit.index
                    && r.match_type == 2
                    && r.ssid.trim().eq_ignore_ascii_case(&ssid)
            });
            if conflict {
                self.set_notice(Severity::Warning, format!("已经有一条针对「{ssid}」的规则"));
                return;
            }
        }
        let (enabled, password_ref) = match edit.index.and_then(|i| self.settings.connection_rules.get(i)) {
            Some(r) => (r.enabled, r.password_ref.clone()),
            None => (true, String::new()),
        };
        let id = if edit.original_id.is_empty() {
            format!("rule-{}", now_ms())
        } else {
            edit.original_id.clone()
        };
        let rule = ConnectionRule {
            id,
            match_type: edit.match_type,
            ssid: if edit.match_type == 2 { ssid.clone() } else { String::new() },
            account,
            operator: edit.operator.min(3),
            enabled,
            password_ref,
        };
        if edit.password_cleared {
            if let Err(e) = config::delete_rule_password(&rule) {
                self.set_notice(Severity::Error, format!("清除规则密码失败：{e}"));
                return;
            }
        } else if !edit.password.is_empty() {
            if let Err(e) = config::save_rule_password(&rule, &edit.password) {
                self.set_notice(Severity::Error, format!("保存规则密码失败：{e}"));
                return;
            }
        }
        match edit.index {
            Some(i) if i < self.settings.connection_rules.len() => {
                self.settings.connection_rules[i] = rule;
            }
            _ => self.settings.connection_rules.push(rule),
        }
        self.settings.normalize();
        self.rule_edit = None;
        self.persist_and_apply();
        self.set_notice(Severity::Success, "已保存按网络切换账号规则");
    }

    fn delete_rule(&mut self, index: usize) {
        if index >= self.settings.connection_rules.len() {
            return;
        }
        let rule = self.settings.connection_rules.remove(index);
        let _ = config::delete_rule_password(&rule);
        match self.rule_edit.as_mut() {
            Some(e) if e.index == Some(index) => self.rule_edit = None,
            Some(e) => {
                if let Some(i) = e.index
                    && i > index
                {
                    e.index = Some(i - 1);
                }
            }
            None => {}
        }
        self.persist_and_apply();
        self.set_notice(Severity::Info, "已删除规则（它的独立密码也已清除）");
    }

    fn toggle_rule_enabled(&mut self, index: usize) {
        let mut now_on = false;
        if let Some(rule) = self.settings.connection_rules.get_mut(index) {
            rule.enabled = !rule.enabled;
            now_on = rule.enabled;
        }
        self.persist_and_apply();
        self.set_notice(
            Severity::Info,
            if now_on { "已启用这条规则" } else { "已停用这条规则" },
        );
    }

    // ────────────────────────── 显示辅助 ──────────────────────────

    fn close_menus(&mut self) {
        self.more_open = false;
        self.operator_open = false;
    }

    fn goto_page(&mut self, page: Page) {
        if self.page != page {
            self.page = page;
            self.page_epoch += 1;
        }
        self.nav_open = false;
        self.close_menus();
        self.notice = None;
        self.rule_edit = None;
    }

    fn state_view(&self) -> StateView {
        let s = &self.snapshot;
        if let Some(busy) = s.busy {
            return match busy {
                BusyKind::Connecting => StateView {
                    title: "正在认证",
                    subtitle: "正在向认证服务器提交账号信息…".into(),
                    glyph: "\u{E895}",
                    tone: ACCENT,
                    halo: 0.10,
                    busy: true,
                    online: false,
                },
                BusyKind::Checking => StateView {
                    title: "正在检测",
                    subtitle: "正在确认当前网络是否已经认证".into(),
                    glyph: "\u{E72C}",
                    tone: ACCENT,
                    halo: 0.10,
                    busy: true,
                    online: false,
                },
            };
        }
        match &s.state {
            ConnState::Starting => StateView {
                title: "准备就绪",
                subtitle: "正在读取本机状态…".into(),
                glyph: "\u{E7E8}",
                tone: NEUTRAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
            ConnState::Checking => StateView {
                title: "正在检测",
                subtitle: "正在确认当前网络是否已经认证".into(),
                glyph: "\u{E72C}",
                tone: ACCENT,
                halo: 0.10,
                busy: true,
                online: false,
            },
            ConnState::Connecting => StateView {
                title: "正在认证",
                subtitle: "正在向认证服务器提交账号信息…".into(),
                glyph: "\u{E895}",
                tone: ACCENT,
                halo: 0.10,
                busy: true,
                online: false,
            },
            ConnState::Online(_) => StateView {
                title: "已连接",
                subtitle: if self.settings.auto_reconnect {
                    "校园网正常，正在自动保持在线".into()
                } else {
                    "校园网正常".into()
                },
                glyph: "\u{E73E}",
                tone: SUCCESS,
                halo: 0.14,
                busy: false,
                online: true,
            },
            ConnState::Offline if s.portal_down => StateView {
                title: "未接入校园网",
                subtitle: "请先连接校园 Wi-Fi 或网线".into(),
                glyph: "\u{E774}",
                tone: NEUTRAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
            ConnState::Offline => StateView {
                title: "未连接",
                subtitle: "点下面的按钮登录校园网".into(),
                glyph: "\u{E7BA}",
                tone: CAUTION,
                halo: 0.10,
                busy: false,
                online: false,
            },
            ConnState::CaptchaRequired(msg) => StateView {
                title: "正在认证",
                subtitle: if msg.trim().is_empty() {
                    "需要输入图片验证码才能继续".into()
                } else {
                    msg.clone()
                },
                glyph: "\u{E8D7}",
                tone: CAUTION,
                halo: 0.10,
                busy: false,
                online: false,
            },
            ConnState::Failed(msg) => StateView {
                title: "认证失败",
                subtitle: if msg.is_empty() || msg == "未认证" {
                    "账号或密码可能不对".into()
                } else {
                    msg.clone()
                },
                glyph: "\u{E783}",
                tone: CRITICAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
        }
    }

    fn display_account(&self) -> String {
        if let Some(info) = self.snapshot.online()
            && let Some(acc) = info.account.as_deref()
            && !acc.trim().is_empty()
        {
            return short_account(acc);
        }
        if !self.snapshot.effective_account.trim().is_empty() {
            return short_account(&self.snapshot.effective_account);
        }
        if self.settings.account.trim().is_empty() {
            "未设置".to_string()
        } else {
            short_account(&self.settings.account)
        }
    }

    fn display_operator(&self) -> &'static str {
        if let Some(info) = self.snapshot.online()
            && let Some(acc) = info.account.as_deref()
        {
            let op = operator_from_account(acc, self.snapshot.effective_operator);
            return operator_name(op);
        }
        operator_name(self.snapshot.effective_operator)
    }

    fn countdown_text(&self) -> String {
        if !self.snapshot.paused_reason.is_empty() && self.snapshot.busy.is_none() {
            return "已暂停".to_string();
        }
        countdown_from(self.snapshot.next_check_ms)
    }

    fn logs_text(&self) -> String {
        let mut out = String::new();
        for e in self.logs.iter().rev() {
            out.push_str(&e.time);
            out.push_str("  ");
            out.push_str(&e.text);
            out.push('\n');
        }
        out
    }

    fn on_main_click(&mut self) {
        if self.snapshot.busy.is_some() {
            return;
        }
        match &self.snapshot.state {
            ConnState::Online(_) => {
                self.engine.send(Command::LoginNow { force: true });
            }
            ConnState::CaptchaRequired(_) => {
                self.submit_captcha();
            }
            ConnState::Offline if self.snapshot.portal_down => {
                self.engine.send(Command::ProbeNow);
            }
            _ => {
                self.engine.send(Command::LoginNow { force: false });
            }
        }
    }

    // ────────────────────────── 通用控件 ──────────────────────────

    fn accent_button(
        &self,
        id: &'static str,
        glyph: &'static str,
        label: impl Into<SharedString>,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        let label: SharedString = label.into();
        let base = div()
            .id(id)
            .flex_1()
            .h(px(32.))
            .flex()
            .items_center()
            .justify_center()
            .gap(px(8.))
            .rounded(px(6.))
            .text_size(px(14.))
            .font_weight(FontWeight::MEDIUM)
            .bg(if enabled { rgb(ACCENT) } else { rgb(0x9DBFE3).opacity(0.55) })
            .when(enabled, |el| {
                el.shadow(vec![
                    BoxShadow::new(px(0.), px(4.), rgb(ACCENT).opacity(0.28).into()).blur_radius(px(12.))
                ])
            })
            .text_color(rgb(0xFFFFFF))
            .child(icon(glyph, 12., 0xFFFFFF))
            .child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(rgb(ACCENT_HOVER)))
                .active(|s| s.opacity(0.86))
                .on_click(handler)
        } else {
            base
        }
    }

    fn primary_button(
        &self,
        id: &'static str,
        label: &'static str,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        let base = div()
            .id(id)
            .flex_none()
            .h(px(28.))
            .px(px(14.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(6.))
            .text_size(px(12.))
            .font_weight(FontWeight::MEDIUM)
            .bg(if enabled { rgb(ACCENT) } else { rgb(0x9DBFE3).opacity(0.55) })
            .when(enabled, |el| {
                el.shadow(vec![
                    BoxShadow::new(px(0.), px(3.), rgb(ACCENT).opacity(0.26).into()).blur_radius(px(10.))
                ])
            })
            .text_color(rgb(0xFFFFFF))
            .child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(rgb(ACCENT_HOVER)))
                .active(|s| s.opacity(0.86))
                .on_click(handler)
        } else {
            base
        }
    }

    fn small_button(
        &self,
        id: impl Into<ElementId>,
        label: impl Into<SharedString>,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        let base = div()
            .id(id)
            .flex_none()
            .h(px(28.))
            .px(px(10.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(6.))
            .bg(glass_fill())
            .border_1()
            .border_color(ink_a(0.12))
            .text_size(px(12.))
            .text_color(rgb(if enabled { TEXT } else { TEXT_3 }))
            .child(label.into());
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(white_a(0.80)))
                .active(|s| s.bg(white_a(0.62)))
                .on_click(handler)
        } else {
            base.opacity(0.6)
        }
    }

    /// 开关：轨道颜色与滑块位置都用弹簧过渡。
    fn toggle(
        &self,
        id: impl Into<String>,
        checked: bool,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> impl IntoElement {
        let id: String = id.into();
        let base = div()
            .id(id.clone())
            .relative()
            .flex_none()
            .w(px(40.))
            .h(px(20.))
            .rounded_full();
        let base = if enabled {
            base.cursor_pointer().on_click(handler)
        } else {
            base.opacity(0.6)
        };
        let target = if checked { 1.0f32 } else { 0.0f32 };
        base.with_spring(
            format!("toggle-anim-{id}"),
            SpringAnimation::new(spring_toggle()).to(target),
            move |el, v| {
                let v = v.clamp(0.0, 1.0);
                // 关：半透墨色玻璃轨道 + 白滑块；开：强调色实心轨道
                let track = lerp_color(0xC9D0DA, ACCENT, v);
                let track_alpha = if enabled { 0.42 + 0.58 * v } else { 0.30 + 0.25 * v };
                let border = lerp_color(0x8792A0, ACCENT, v);
                let knob_size = 12.0 + 2.0 * v;
                let knob_left = 3.0 + v * 18.0;
                let knob_top = (18.0 - knob_size) * 0.5;
                let knob_color = if enabled { 0xFFFFFF } else { 0xF1F3F6 };
                el.bg(rgb(track).opacity(track_alpha))
                    .border_1()
                    .border_color(rgb(border).opacity(0.30 + 0.50 * v))
                    .child(
                        div()
                            .absolute()
                            .left(px(knob_left))
                            .top(px(knob_top))
                            .size(px(knob_size))
                            .rounded_full()
                            .bg(rgb(knob_color))
                            .shadow(vec![
                                BoxShadow::new(px(0.), px(1.), rgb(0x0B1B33).opacity(0.28).into())
                                    .blur_radius(px(3.))
                            ]),
                    )
            },
        )
    }

    fn text_field(
        &self,
        window: &Window,
        field: Field,
        id: &'static str,
        width: Option<f32>,
        placeholder: &'static str,
        masked: bool,
        cx: &mut Context<Self>,
    ) -> Stateful<Div> {
        let focused = self.focus_of(field).is_focused(window);
        let value = self.field_value(field);
        let empty = value.is_empty();
        let display: String = if masked {
            "•".repeat(value.chars().count().min(32))
        } else {
            value.to_string()
        };
        let mut el = div()
            .id(id)
            .h(px(32.))
            .px(px(10.))
            .flex()
            .items_center()
            .gap(px(2.))
            .bg(glass_fill())
            .rounded(px(6.))
            .border_1()
            .border_color(if focused { rgb(ACCENT) } else { ink_a(0.12) })
            .cursor(CursorStyle::IBeam)
            .hover(move |s| s.border_color(if focused { rgb(ACCENT) } else { ink_a(0.26) }))
            .track_focus(self.focus_of(field))
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(move |this, _ev: &MouseDownEvent, window, cx| {
                    window.focus(this.focus_of(field), cx);
                    cx.notify();
                }),
            )
            .on_key_down(cx.listener(move |this, ev: &KeyDownEvent, _window, cx| {
                this.handle_field_key(field, ev, cx);
            }));
        el = match width {
            Some(w) => el.w(px(w)).min_w(px(96.)),
            None => el.w_full(),
        };
        if empty && !focused {
            el = el.child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .truncate()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT_3))
                    .child(placeholder),
            );
        } else if !display.is_empty() {
            el = el.child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .truncate()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(display),
            );
        } else {
            el = el.child(div().flex_1());
        }
        if focused {
            el = el.child(
                div()
                    .flex_none()
                    .w(px(1.5))
                    .h(px(16.))
                    .bg(rgb(ACCENT))
                    .with_animation(
                        ("caret", field as usize),
                        Animation::new(Duration::from_millis(1000)).repeat(),
                        |el, t| el.opacity(if t < 0.55 { 1.0 } else { 0.0 }),
                    ),
            );
        }
        el
    }

    fn password_field(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let field = self.text_field(
            window,
            Field::Password,
            "set-password",
            Some(240.),
            "输入密码",
            !self.show_password,
            cx,
        );
        let eye = div()
            .id("set-password-eye")
            .absolute()
            .right(px(4.))
            .top(px(4.))
            .size(px(24.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .cursor_pointer()
            .occlude()
            .hover(|s| s.bg(white_a(0.45)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_password = !this.show_password;
                cx.notify();
            }))
            .child(icon(
                if self.show_password { "\u{E7B3}" } else { "\u{E890}" },
                14.,
                TEXT_2,
            ));
        div()
            .relative()
            .flex_none()
            .w(px(240.))
            .min_w(px(96.))
            .h(px(32.))
            .child(field.size_full())
            .child(eye)
    }

    fn slider(&self, cx: &mut Context<Self>) -> Stateful<Div> {
        let frac = ((self.settings.check_interval_seconds.clamp(4, 120) - 4) as f32) / 116.0;
        let store = self.slider_geom.clone();
        let overlay = canvas(
            move |bounds, _window, _cx| {
                *store.borrow_mut() = Some((
                    bounds.origin.x.as_f32(),
                    bounds.size.width.as_f32().max(1.0),
                ));
            },
            |_bounds, _, _window, _cx| {},
        )
        .absolute()
        .top(px(0.))
        .left(px(0.))
        .size_full();
        div()
            .id("interval-slider")
            .relative()
            .flex_1()
            .min_w(px(80.))
            .h(px(28.))
            .flex()
            .items_center()
            .cursor_pointer()
            .child(
                div()
                    .relative()
                    .w_full()
                    .h(px(4.))
                    .rounded_full()
                    .bg(ink_a(0.12))
                    .child(
                        div()
                            .relative()
                            .w(relative(frac))
                            .h_full()
                            .rounded_full()
                            .bg(rgb(ACCENT))
                            .child(
                                div()
                                    .absolute()
                                    .right(px(-10.))
                                    .top(px(-8.))
                                    .size(px(20.))
                                    .rounded_full()
                                    .bg(rgb(0xFFFFFF))
                                    .border_1()
                                    .border_color(rgb(ACCENT))
                                    .flex()
                                    .items_center()
                                    .justify_center()
                                    .child(div().size(px(8.)).rounded_full().bg(rgb(ACCENT))),
                            ),
                    ),
            )
            .child(overlay)
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(|this, ev: &MouseDownEvent, _window, cx| {
                    if this.set_interval_from_x(ev.position.x.as_f32()) {
                        cx.notify();
                    }
                }),
            )
            .on_mouse_move(
                cx.listener(|this, ev: &MouseMoveEvent, _window, cx| {
                    if ev.pressed_button == Some(MouseButton::Left)
                        && this.set_interval_from_x(ev.position.x.as_f32())
                    {
                        cx.notify();
                    }
                }),
            )
    }

    fn menu_item(
        &self,
        id: &'static str,
        glyph: Option<&'static str>,
        label: &'static str,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        let mut base = div()
            .id(id)
            .h(px(32.))
            .px(px(12.))
            .flex()
            .items_center()
            .gap(px(12.))
            .rounded(px(4.))
            .text_size(px(14.))
            .text_color(rgb(if enabled { TEXT } else { TEXT_3 }));
        if let Some(g) = glyph {
            base = base.child(icon(g, 12., if enabled { TEXT_2 } else { TEXT_3 }));
        }
        base = base.child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(ink_a(0.06)))
                .on_click(handler)
        } else {
            base
        }
    }

    fn inline_link(
        &self,
        id: &'static str,
        label: &'static str,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        div()
            .id(id)
            .flex_none()
            .text_size(px(12.))
            .text_color(rgb(ACCENT))
            .cursor_pointer()
            .hover(|s| s.underline())
            .on_click(handler)
            .child(label)
    }

    fn menu_panel(&self) -> Div {
        div()
            .flex()
            .flex_col()
            .p(px(4.))
            .bg(glass_raised_bg())
            .border_1()
            .border_color(white_a(0.75))
            .rounded(px(10.))
            .shadow(vec![
                BoxShadow::new(px(0.), px(10.), rgb(0x0B1B33).opacity(0.20).into()).blur_radius(px(30.)),
                BoxShadow::new(px(0.), px(1.), rgb(0x0B1B33).opacity(0.10).into()).blur_radius(px(3.)),
            ])
            .occlude()
    }

    fn toggle_card(
        &self,
        id: &'static str,
        glyph: &'static str,
        title: &'static str,
        desc: Option<&'static str>,
        checked: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Div {
        let mut col = div()
            .flex_1()
            .min_w(px(0.))
            .flex()
            .flex_col()
            .gap(px(2.))
            .child(
                div()
                    .text_size(px(14.))
                    .line_height(px(19.))
                    .text_color(rgb(TEXT))
                    .truncate()
                    .child(title),
            );
        if let Some(d) = desc {
            col = col.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(16.))
                    .text_color(rgb(TEXT_2))
                    .child(d),
            );
        }
        settings_card()
            .child(icon(glyph, 20., TEXT_2))
            .child(col)
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .child(if checked { "开" } else { "关" }),
                    )
                    .child(self.toggle(id, checked, true, handler)),
            )
    }

    // ────────────────────────── 外壳：标题栏 / 导航 ──────────────────────────

    fn render_titlebar(&self) -> Div {
        let caption = |id: &'static str, glyph: &'static str, area: WindowControlArea| {
            div()
                .id(id)
                .w(px(46.))
                .h_full()
                .flex()
                .items_center()
                .justify_center()
                .window_control_area(area)
                .rounded(px(6.))
                .hover(|s| s.bg(white_a(0.36)))
                .child(icon(glyph, 10., TEXT))
        };
        div()
            .h(px(32.))
            .flex_none()
            .w_full()
            .flex()
            .items_center()
            .child(
                div()
                    .id("titlebar-drag")
                    .flex_1()
                    .h_full()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .pl(px(12.))
                    .window_control_area(WindowControlArea::Drag)
                    .child(img(self.title_icon.clone()).w(px(16.)).h(px(16.)))
                    .child(
                        div()
                            .text_size(px(12.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(TEXT))
                            .child("SNNU 校园网助手"),
                    )
                    .child(
                        div()
                            .ml(px(2.))
                            .px(px(6.))
                            .h(px(16.))
                            .flex()
                            .items_center()
                            .rounded(px(8.))
                            .bg(rgb(ACCENT).opacity(0.10))
                            .text_size(px(10.))
                            .text_color(rgb(ACCENT))
                            .child("Rust 实验版"),
                    )
                    .when(
                        !self.snapshot.paused_reason.is_empty() && self.snapshot.busy.is_none(),
                        |el| {
                            el.child(
                                div()
                                    .px(px(6.))
                                    .h(px(16.))
                                    .flex()
                                    .items_center()
                                    .rounded(px(8.))
                                    .bg(rgb(CAUTION).opacity(0.12))
                                    .text_size(px(10.))
                                    .text_color(rgb(CAUTION))
                                    .child(format!("巡检暂停：{}", self.snapshot.paused_reason)),
                            )
                        },
                    ),
            )
            .child(caption("cap-min", "\u{E921}", WindowControlArea::Min))
            .child(caption("cap-max", "\u{E922}", WindowControlArea::Max))
            .child(caption("cap-close", "\u{E8BB}", WindowControlArea::Close))
    }

    fn nav_item(
        &self,
        key: &'static str,
        glyph: &'static str,
        page: Page,
        cx: &mut Context<Self>,
    ) -> Stateful<Div> {
        let selected = self.page == page;
        let mut item = div()
            .id(key)
            .relative()
            .w(px(48.))
            .h(px(36.))
            .flex_none()
            .flex()
            .items_center()
            .justify_center()
            .cursor_pointer()
            .on_click(cx.listener(move |this, _, _, cx| {
                this.goto_page(page);
                cx.notify();
            }))
            .child(
                div()
                    .w(px(40.))
                    .h(px(32.))
                    .rounded(px(8.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .when(selected, |el| {
                        el.bg(white_a(0.58)).shadow(vec![
                            BoxShadow::new(px(0.), px(1.), rgb(0x0B1B33).opacity(0.08).into())
                                .blur_radius(px(4.))
                        ])
                    })
                    .hover(|s| s.bg(white_a(0.34)))
                    .child(icon(glyph, 16., if selected { ACCENT } else { 0x2E2E2E })),
            );
        let key_sel = page as usize;
        let indicator = div()
            .absolute()
            .left(px(3.))
            .w(px(3.))
            .rounded_full()
            .bg(rgb(ACCENT))
            .with_spring(
                ("nav-indicator", key_sel),
                SpringAnimation::new(spring_pop()).to(if selected { 1.0f32 } else { 0.0f32 }),
                |el, v| {
                    let v = v.clamp(0.0, 1.0);
                    el.h(px(16.0 * v)).top(px(18.0 - 8.0 * v)).opacity(v)
                },
            );
        item = item.child(indicator);
        item
    }

    fn render_nav(&self, cx: &mut Context<Self>) -> Div {
        div()
            .w(px(48.))
            .flex_none()
            .h_full()
            .flex()
            .flex_col()
            .items_center()
            .pt(px(6.))
            .pb(px(10.))
            .child(
                div()
                    .id("nav-hamburger")
                    .w(px(48.))
                    .h(px(36.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .cursor_pointer()
                    .rounded(px(8.))
                    .hover(|s| s.bg(white_a(0.34)))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.nav_open = !this.nav_open;
                        if this.nav_open {
                            this.nav_epoch += 1;
                            this.close_menus();
                        }
                        cx.notify();
                    }))
                    .child(icon("\u{E700}", 16., TEXT)),
            )
            .child(self.nav_item("nav-home", "\u{E80F}", Page::Home, cx))
            .child(self.nav_item("nav-settings", "\u{E713}", Page::Settings, cx))
            .child(self.nav_item("nav-advanced", "\u{E9E9}", Page::Advanced, cx))
            .child(div().flex_1())
            .child(self.nav_item("nav-about", "\u{E946}", Page::About, cx))
    }

    fn render_nav_pane(&self, cx: &mut Context<Self>) -> Div {
        let rows: [(&'static str, &'static str, Page); 4] = [
            ("\u{E80F}", "主页", Page::Home),
            ("\u{E713}", "设置", Page::Settings),
            ("\u{E9E9}", "高级设置", Page::Advanced),
            ("\u{E946}", "关于", Page::About),
        ];
        let mut pane = div()
            .flex()
            .flex_col()
            .gap(px(2.))
            .py(px(8.))
            .child(
                div()
                    .px(px(16.))
                    .pb(px(8.))
                    .text_size(px(14.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .child("导航"),
            );
        for (idx, (glyph, label, page)) in rows.into_iter().enumerate() {
            let selected = self.page == page;
            pane = pane.child(
                div()
                    .id(("nav-pane-item", idx))
                    .relative()
                    .h(px(40.))
                    .mx(px(4.))
                    .px(px(12.))
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .rounded(px(8.))
                    .cursor_pointer()
                    .hover(|s| s.bg(ink_a(0.05)))
                    .when(selected, |el| el.bg(rgb(ACCENT).opacity(0.14)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.goto_page(page);
                        cx.notify();
                    }))
                    .child(icon(glyph, 16., if selected { ACCENT } else { TEXT }))
                    .child(
                        div()
                            .text_size(px(14.))
                            .text_color(rgb(if selected { ACCENT } else { TEXT }))
                            .child(label),
                    )
                    .when(selected, |el| {
                        el.child(
                            div()
                                .absolute()
                                .left(px(0.))
                                .top(px(12.))
                                .w(px(3.))
                                .h(px(16.))
                                .rounded_full()
                                .bg(rgb(ACCENT)),
                        )
                    }),
            );
            if idx == 2 {
                pane = pane.child(div().h(px(8.)));
            }
        }
        pane.children([div().flex_1().h(px(0.)), div().h(px(8.))])
    }

    // ────────────────────────── 信息条 ──────────────────────────

    fn render_infobar(&self, notice: &Notice, cx: &mut Context<Self>) -> impl IntoElement {
        let (bg, border, glyph, tone) = match notice.severity {
            Severity::Info => (0xF7F7F7, 0xE5E5E5, "\u{E946}", TEXT_2),
            Severity::Success => (0xDFF6DD, 0xD5EBD3, "\u{E73E}", SUCCESS),
            Severity::Warning => (0xFFF4CE, 0xF5E6B8, "\u{E7BA}", CAUTION),
            Severity::Error => (0xFDE7E9, 0xF3D5D8, "\u{E783}", CRITICAL),
        };
        div()
            .w_full()
            .mb(px(8.))
            .p(px(12.))
            .flex()
            .items_center()
            .gap(px(12.))
            .bg(rgb(bg).opacity(0.72))
            .border_1()
            .border_color(rgb(border).opacity(0.9))
            .rounded(px(8.))
            .child(icon(glyph, 16., tone))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(13.))
                    .line_height(px(18.))
                    .text_color(rgb(TEXT))
                    .child(notice.message.clone()),
            )
            .child(
                div()
                    .id("notice-close")
                    .size(px(24.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .rounded(px(4.))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(0x000000).opacity(0.06)))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.notice = None;
                        cx.notify();
                    }))
                    .child(icon("\u{E711}", 10., TEXT_2)),
            )
            .with_animation(("infobar", self.notice_seq), anim_in(220), |el, t| {
                el.opacity(t).mt(px(4.0 * (1.0 - t)))
            })
    }

    // ────────────────────────── 页面：主页 ──────────────────────────

    fn render_status_card(&self, _window: &Window, cx: &mut Context<Self>) -> Div {
        let view = self.state_view();
        let account = self.display_account();
        let operator = self.display_operator();

        let halo: AnyElement = if view.busy {
            div()
                .size(px(44.))
                .flex_none()
                .flex()
                .items_center()
                .justify_center()
                .child(spinner_el("status-spin", 30., view.tone, 0xDCE8F5))
                .into_any_element()
        } else {
            let glyph = view.glyph;
            let tone = view.tone;
            let pop_epoch = self.pop_epoch;
            let pop = div()
                .size(px(44.))
                .flex()
                .items_center()
                .justify_center()
                .with_spring(
                    ("status-pop", pop_epoch),
                    SpringAnimation::new(spring_pop()).to(1.0f32).from(0.55f32),
                    move |el, v| {
                        let k = v.max(0.25);
                        el.child(icon(glyph, 18.0 * k, tone))
                    },
                );
            let halo_bg = div()
                .size(px(44.))
                .flex_none()
                .rounded_full()
                .flex()
                .items_center()
                .justify_center();
            if view.online {
                let base = view.halo;
                halo_bg
                    .with_animation(
                        "halo-breathe",
                        Animation::new(Duration::from_millis(2800)).repeat(),
                        move |el, t| {
                            let breath = 0.5 - 0.5 * (t * std::f32::consts::TAU).cos();
                            el.bg(rgb(tone).opacity(base + 0.07 * breath))
                        },
                    )
                    .child(pop)
                    .into_any_element()
            } else {
                halo_bg
                    .bg(rgb(tone).opacity(view.halo))
                    .child(pop)
                    .into_any_element()
            }
        };

        let mut text_col = div()
            .flex_1()
            .min_w(px(0.))
            .flex()
            .flex_col()
            .gap(px(2.))
            .child(
                div()
                    .text_size(px(18.))
                    .line_height(px(24.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(TEXT))
                    .child(view.title),
            )
            .child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child(view.subtitle.clone()),
            );

        let mut tags: Vec<AnyElement> = Vec::new();
        if !self.snapshot.paused_reason.is_empty() && self.snapshot.busy.is_none() {
            tags.push(
                pill(
                    "\u{E769}",
                    &format!("自动巡检已暂停：{}", self.snapshot.paused_reason),
                    CAUTION,
                    0xFFF4CE,
                )
                .into_any_element(),
            );
        }
        if let Some(ok) = self.snapshot.external_ok {
            if ok {
                tags.push(pill("\u{E73E}", "外网正常", SUCCESS, 0xE3F1E3).into_any_element());
            } else {
                tags.push(pill("\u{E783}", "外网不可达", CAUTION, 0xFFF4CE).into_any_element());
            }
        }
        if !tags.is_empty() {
            let mut row = div().mt(px(6.)).flex().flex_wrap().gap(px(6.));
            for t in tags {
                row = row.child(t);
            }
            text_col = text_col.child(row);
        }

        let mut body = card()
            .mb(px(24.))
            .p(px(16.))
            .flex()
            .flex_col()
            .child(div().flex().items_start().gap(px(14.)).child(halo).child(text_col));

        let mut meta1 = div()
            .mt(px(16.))
            .flex()
            .gap(px(16.))
            .child(meta_cell("当前账号", account))
            .child(meta_cell("出口", operator.to_string()));
        if let Some(rule) = self
            .snapshot
            .effective_rule
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            meta1 = meta1.child(meta_cell("匹配规则", rule.to_string()));
        }
        body = body.child(meta1);

        if self.snapshot.online().is_some() {
            let info: OnlineInfo = self.snapshot.online().cloned().unwrap();
            let mut row = div().mt(px(16.)).flex().gap(px(16.));
            row = match info.ip.clone().filter(|s| !s.is_empty()) {
                Some(ip) => row.child(meta_cell("本机 IP", ip)),
                None => row.child(div().flex_1()),
            };
            row = match info.login_time.as_deref().and_then(duration_text) {
                Some(d) => row.child(meta_cell("已连接时长", d)),
                None => row.child(div().flex_1()),
            };
            row = row.child(meta_cell("下次检查", self.countdown_text()));
            if let Some(na) = self.snapshot.next_reauth_ms {
                row = row.child(meta_cell("定时重登", countdown_long(na)));
            }
            body = body.child(row);
        } else {
            let net = self
                .snapshot
                .ssid
                .clone()
                .unwrap_or_else(|| "有线 / 未检测到无线".to_string());
            let port = self
                .snapshot
                .port
                .map(|p| p.to_string())
                .unwrap_or_else(|| "—".to_string());
            body = body.child(
                div()
                    .mt(px(16.))
                    .flex()
                    .gap(px(16.))
                    .child(meta_cell("当前网络", net))
                    .child(meta_cell("认证端口", port))
                    .child(meta_cell("下次检查", self.countdown_text())),
            );
        }

        let busy = self.snapshot.busy.is_some();
        let (label, glyph) = if busy {
            match self.snapshot.busy {
                Some(BusyKind::Connecting) => ("正在认证…", "\u{E895}"),
                _ => ("正在检测…", "\u{E72C}"),
            }
        } else {
            match &self.snapshot.state {
                ConnState::CaptchaRequired(_) => ("提交验证码", "\u{E8D7}"),
                ConnState::Offline if self.snapshot.portal_down => ("重新检测", "\u{E72C}"),
                ConnState::Online(_) => ("重新登录", "\u{E72C}"),
                ConnState::Failed(_) => ("重试连接", "\u{E7E8}"),
                _ => ("立即连接", "\u{E7E8}"),
            }
        };
        let enabled = if busy {
            false
        } else if matches!(self.snapshot.state, ConnState::CaptchaRequired(_)) {
            !self.captcha_buf.trim().is_empty()
        } else {
            true
        };

        let mut more_wrap = div().relative().flex_none().size(px(32.));
        let more_btn = div()
            .id("more-btn")
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(6.))
            .bg(glass_fill())
            .border_1()
            .border_color(ink_a(0.12))
            .text_color(rgb(TEXT))
            .cursor_pointer()
            .hover(|s| s.bg(white_a(0.80)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.more_open = !this.more_open;
                this.operator_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(icon("\u{E712}", 14., TEXT));
        more_wrap = more_wrap.child(more_btn);
        if self.more_open {
            more_wrap = more_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(-172.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(self.render_more_menu(cx)),
                )
                .priority(1),
            );
        }

        let main_btn = self.accent_button(
            "main-action",
            glyph,
            label,
            enabled,
            cx.listener(|this, _, _, cx| {
                this.on_main_click();
                cx.notify();
            }),
        );

        body.child(
            div()
                .mt(px(16.))
                .flex()
                .items_center()
                .gap(px(8.))
                .child(main_btn)
                .child(more_wrap),
        )
    }

    fn render_more_menu(&self, cx: &mut Context<Self>) -> impl IntoElement {
        self.menu_panel()
            .w(px(204.))
            .with_animation(("menu-pop", self.menu_epoch), anim_in(140), |el, t| {
                el.opacity(t).mt(px(-4.0 * (1.0 - t)))
            })
            .child(self.menu_item(
                "more-refresh",
                Some("\u{E72C}"),
                "刷新状态",
                self.snapshot.busy.is_none(),
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.engine.send(Command::ProbeNow);
                    cx.notify();
                }),
            ))
            .child(self.menu_item(
                "more-switch-outlet",
                None,
                "切换出口运营商",
                self.snapshot.busy.is_none(),
                cx.listener(|this, _, _, cx| {
                    let next = (this.settings.operator + 1) % 4;
                    this.switch_operator(next);
                    this.close_menus();
                    cx.notify();
                }),
            ))
            .child(self.menu_item(
                "more-reload",
                None,
                "重新读取配置",
                true,
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.reload_config();
                    cx.notify();
                }),
            ))
            .child(div().my(px(4.)).h(px(1.)).bg(ink_a(0.08)))
            .child(self.menu_item(
                "more-disconnect",
                None,
                "断开本机连接",
                self.snapshot.online().is_some() && self.snapshot.busy.is_none(),
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.engine.send(Command::Disconnect);
                    this.set_notice(Severity::Info, "正在断开本机连接…");
                    cx.notify();
                }),
            ))
            .child(self.menu_item(
                "more-exit",
                None,
                "退出",
                true,
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.allow_close = true;
                    this.engine.send(Command::Shutdown);
                    cx.quit();
                }),
            ))
    }

    fn render_operator_menu(&self, width: f32, source: OpSource, cx: &mut Context<Self>) -> Div {
        let current = match source {
            OpSource::Rule => self.rule_edit.as_ref().map(|e| e.operator).unwrap_or(0),
            _ => self.settings.operator,
        };
        let ids: [&'static str; 4] = ["op-0", "op-1", "op-2", "op-3"];
        let mut menu = self.menu_panel().w(px(width));
        for idx in 0..4u8 {
            let selected = current == idx;
            let id = ids[idx as usize];
            menu = menu.child(
                div()
                    .id(id)
                    .h(px(32.))
                    .px(px(10.))
                    .flex()
                    .items_center()
                    .gap(px(6.))
                    .rounded(px(6.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .when(selected, |el| el.bg(rgb(ACCENT).opacity(0.14)))
                    .cursor_pointer()
                    .hover(|s| s.bg(ink_a(0.06)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        match source {
                            OpSource::Rule => {
                                if let Some(e) = this.rule_edit.as_mut() {
                                    e.operator = idx;
                                }
                            }
                            _ => this.switch_operator(idx),
                        }
                        this.operator_open = false;
                        cx.notify();
                    }))
                    .child(div().flex_1().child(operator_name(idx)))
                    .when(selected, |el| el.child(icon("\u{E73E}", 12., ACCENT))),
            );
        }
        menu
    }

    fn render_captcha_panel(&self, window: &Window, cx: &mut Context<Self>) -> Option<Div> {
        let message = match &self.snapshot.state {
            ConnState::CaptchaRequired(m) => m.clone(),
            _ => return None,
        };
        let mut panel = card()
            .w_full()
            .mb(px(24.))
            .p(px(16.))
            .flex()
            .flex_col()
            .gap(px(10.));
        panel = panel.child(
            div()
                .flex()
                .items_center()
                .gap(px(8.))
                .child(icon("\u{E8D7}", 18., CAUTION))
                .child(
                    div()
                        .text_size(px(14.))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(rgb(TEXT))
                        .child("输入图片验证码"),
                )
                .child(div().flex_1())
                .child(self.inline_link(
                    "captcha-refresh",
                    "换一张",
                    cx.listener(|this, _, _, cx| {
                        this.engine.send(Command::RefreshCaptcha);
                        this.captcha_buf.clear();
                        cx.notify();
                    }),
                ))
                .child(self.inline_link(
                    "captcha-cancel",
                    "取消",
                    cx.listener(|this, _, _, cx| {
                        this.engine.send(Command::CancelCaptcha);
                        this.captcha_buf.clear();
                        cx.notify();
                    }),
                )),
        );
        if !message.trim().is_empty() {
            panel = panel.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child(message),
            );
        }
        let image_el: AnyElement = match (&self.captcha_img, &self.captcha_error) {
            (Some(image), _) => div()
                .w(px(112.))
                .h(px(40.))
                .flex_none()
                .rounded(px(6.))
                .overflow_hidden()
                .border_1()
                .border_color(ink_a(0.10))
                .bg(white_a(0.80))
                .child(img(image.clone()).w(px(112.)).h(px(40.)))
                .with_animation(("captcha-img", self.captcha_id as usize), anim_in(220), |el, t| {
                    el.opacity(t)
                })
                .into_any_element(),
            (None, Some(_)) => div()
                .w(px(112.))
                .h(px(40.))
                .flex_none()
                .rounded(px(6.))
                .bg(ink_a(0.05))
                .flex()
                .items_center()
                .justify_center()
                .text_size(px(11.))
                .text_color(rgb(CRITICAL))
                .child("图片加载失败")
                .into_any_element(),
            _ => div()
                .size(px(40.))
                .flex_none()
                .flex()
                .items_center()
                .justify_center()
                .child(spinner_el("captcha-spin", 20., TEXT_3, 0xDDDDDD))
                .into_any_element(),
        };
        let submit_ok = self.snapshot.busy.is_none() && !self.captcha_buf.trim().is_empty();
        panel = panel.child(
            div()
                .flex()
                .items_center()
                .gap(px(10.))
                .child(image_el)
                .child(self.text_field(window, Field::Captcha, "captcha-input", Some(124.), "验证码", false, cx))
                .child(self.primary_button(
                    "captcha-submit",
                    "提交",
                    submit_ok,
                    cx.listener(|this, _, _, cx| {
                        this.submit_captcha();
                        cx.notify();
                    }),
                )),
        );
        if self.captcha_img.is_none()
            && let Some(err) = &self.captcha_error
        {
            panel = panel.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(CRITICAL))
                    .child(format!("验证码图片加载失败：{err}（点「换一张」重试）")),
            );
        }
        panel = panel.child(
            div()
                .text_size(px(11.))
                .line_height(px(15.))
                .text_color(rgb(TEXT_3))
                .child("验证码看不清就点「换一张」；输入后按回车或点「提交」。"),
        );
        Some(panel)
    }

    fn render_quick_settings(&self, cx: &mut Context<Self>) -> Div {
        let account_desc = if let Some(rule) = self
            .snapshot
            .effective_rule
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            format!("{} · 规则：{}", self.display_account(), rule)
        } else if self.settings.account.trim().is_empty() && self.snapshot.effective_account.trim().is_empty() {
            "还没填学号".to_string()
        } else {
            self.display_account()
        };

        let account_card = settings_card()
            .child(icon("\u{E77B}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .child(div().text_size(px(14.)).text_color(rgb(TEXT)).child("账号"))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .truncate()
                            .child(account_desc),
                    ),
            )
            .child(self.small_button(
                "quick-edit-account",
                "修改",
                true,
                cx.listener(|this, _, window, cx| {
                    this.goto_page(Page::Settings);
                    window.focus(&this.fields.account, cx);
                    cx.notify();
                }),
            ));

        let mut combo_wrap = div().relative().flex_none().w(px(132.)).h(px(32.));
        let combo = div()
            .id("quick-operator")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(6.))
            .bg(glass_fill())
            .border_1()
            .border_color(ink_a(0.12))
            .cursor_pointer()
            .hover(|s| s.bg(white_a(0.80)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.operator_source = OpSource::Quick;
                this.more_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(
                div()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(operator_name(self.settings.operator)),
            )
            .child(icon("\u{E70D}", 12., TEXT_2));
        combo_wrap = combo_wrap.child(combo);
        if self.operator_open && self.operator_source == OpSource::Quick {
            combo_wrap = combo_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(
                            self.render_operator_menu(132., OpSource::Quick, cx).with_animation(
                                ("menu-pop", self.menu_epoch),
                                anim_in(140),
                                |el, t| el.opacity(t).mt(px(-4.0 * (1.0 - t))),
                            ),
                        ),
                )
                .priority(1),
            );
        }
        let operator_card = settings_card()
            .child(icon("\u{E774}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child("出口运营商"),
            )
            .child(combo_wrap);

        div()
            .flex()
            .flex_col()
            .gap(px(4.))
            .mb(px(24.))
            .child(account_card)
            .child(operator_card)
            .child(self.toggle_card(
                "quick-autostart",
                "\u{E7E8}",
                "开机自动启动",
                Some("登录 Windows 后在托盘自动运行"),
                self.autostart,
                cx.listener(|this, _, _, cx| {
                    this.on_toggle_autostart();
                    cx.notify();
                }),
            ))
            .child(self.toggle_card(
                "quick-reconnect",
                "\u{E895}",
                "掉线自动重连",
                None,
                self.settings.auto_reconnect,
                cx.listener(|this, _, _, cx| {
                    this.toggle_auto_reconnect();
                    cx.notify();
                }),
            ))
    }

    fn render_devices(&self, cx: &mut Context<Self>) -> Div {
        let d = &self.snapshot.devices;
        let title = if d.loading && d.devices.is_empty() {
            "在线设备：正在读取…".to_string()
        } else if let Some(err) = &d.error
            && d.devices.is_empty()
        {
            format!("在线设备：读取失败（{err}）")
        } else if d.loaded || !d.devices.is_empty() {
            format!("在线设备：{} 台", d.devices.len())
        } else {
            "在线设备：尚未读取".to_string()
        };
        let online = self.snapshot.online().is_some();
        let loading = d.loading;
        let header = div()
            .id("devices-header")
            .w_full()
            .min_h(px(68.))
            .px(px(16.))
            .py(px(12.))
            .flex()
            .items_center()
            .gap(px(12.))
            .rounded(px(8.))
            .cursor_pointer()
            .hover(|s| s.bg(ink_a(0.035)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_devices = !this.show_devices;
                if this.show_devices
                    && !this.snapshot.devices.loaded
                    && !this.snapshot.devices.loading
                    && this.snapshot.online().is_some()
                {
                    this.engine.send(Command::RefreshDevices);
                }
                cx.notify();
            }))
            .child(if loading && d.devices.is_empty() {
                spinner_el("devices-spin", 20., ACCENT, 0xDCE8F5).into_any_element()
            } else {
                icon("\u{E977}", 20., TEXT_2).into_any_element()
            })
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .truncate()
                    .child(title),
            )
            .child(self.small_button(
                "devices-refresh",
                "刷新",
                !loading,
                cx.listener(|this, _, _, cx| {
                    cx.stop_propagation();
                    this.engine.send(Command::RefreshDevices);
                    cx.notify();
                }),
            ))
            .child(icon(
                if self.show_devices { "\u{E70E}" } else { "\u{E70D}" },
                12.,
                TEXT_2,
            ));

        let mut el = card().w_full().mb(px(24.)).flex().flex_col().child(header);
        if self.show_devices {
            let mut body = div()
                .w_full()
                .px(px(16.))
                .pb(px(12.))
                .pt(px(8.))
                .border_t_1()
                .border_color(ink_a(0.08))
                .flex()
                .flex_col();
            if !online && d.devices.is_empty() && d.error.is_none() {
                body = body.child(
                    div()
                        .py(px(6.))
                        .text_size(px(12.))
                        .line_height(px(18.))
                        .text_color(rgb(TEXT_2))
                        .child("登录校园网后，点「刷新」查看当前账号的在线设备；其他设备可以在这里直接下线。"),
                );
            }
            if let Some(err) = &d.error {
                body = body.child(
                    div()
                        .py(px(6.))
                        .flex()
                        .items_start()
                        .gap(px(8.))
                        .child(icon("\u{E783}", 12., CRITICAL))
                        .child(
                            div()
                                .flex_1()
                                .text_size(px(12.))
                                .line_height(px(17.))
                                .text_color(rgb(CRITICAL))
                                .child(err.clone()),
                        ),
                );
            }
            if loading && d.devices.is_empty() {
                body = body.child(
                    div()
                        .py(px(10.))
                        .flex()
                        .items_center()
                        .gap(px(8.))
                        .child(spinner_el("devices-row-spin", 16., ACCENT, 0xDCE8F5))
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(TEXT_2))
                                .child("正在向认证服务器查询在线设备…"),
                        ),
                );
            } else if d.loaded && d.devices.is_empty() && d.error.is_none() {
                body = body.child(
                    div()
                        .py(px(6.))
                        .text_size(px(12.))
                        .text_color(rgb(TEXT_2))
                        .child("当前没有在线设备。"),
                );
            }
            for (i, dev) in d.devices.iter().enumerate() {
                let mut name_row = div().flex().items_center().gap(px(6.)).child(
                    div()
                        .text_size(px(13.))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(rgb(TEXT))
                        .truncate()
                        .child(if dev.device_name.trim().is_empty() {
                            "未知设备".to_string()
                        } else {
                            dev.device_name.clone()
                        }),
                );
                if dev.is_current {
                    name_row = name_row.child(pill("\u{E73E}", "本机", SUCCESS, 0xE3F1E3));
                }
                let mut sub_parts: Vec<String> = Vec::new();
                if !dev.ip.is_empty() {
                    sub_parts.push(dev.ip.clone());
                }
                if !dev.mac.is_empty() {
                    sub_parts.push(dev.mac.clone());
                }
                let mut info_col = div()
                    .flex_1()
                    .min_w(px(0.))
                    .flex()
                    .flex_col()
                    .gap(px(1.))
                    .child(name_row)
                    .child(
                        div()
                            .text_size(px(11.))
                            .line_height(px(15.))
                            .text_color(rgb(TEXT_2))
                            .truncate()
                            .child(sub_parts.join(" · ")),
                    );
                let mut third: Vec<String> = Vec::new();
                if !dev.login_time.is_empty() {
                    third.push(format!("上线 {}", dev.login_time));
                }
                if !dev.location.is_empty() {
                    third.push(dev.location.clone());
                }
                if !third.is_empty() {
                    info_col = info_col.child(
                        div()
                            .text_size(px(11.))
                            .line_height(px(15.))
                            .text_color(rgb(TEXT_3))
                            .truncate()
                            .child(third.join(" · ")),
                    );
                }
                let mut row = div()
                    .py(px(8.))
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .when(i > 0, |el| el.border_t_1().border_color(ink_a(0.06)))
                    .child(
                        div()
                            .flex_none()
                            .size(px(30.))
                            .rounded_full()
                            .bg(if dev.is_current { rgb(SUCCESS).opacity(0.14) } else { ink_a(0.06) })
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(icon(
                                device_glyph(&dev.device_name),
                                14.,
                                if dev.is_current { SUCCESS } else { TEXT_2 },
                            )),
                    )
                    .child(info_col);
                if !dev.is_current
                    && let Some(sid) = dev.session_id.clone()
                {
                    let frame_url = d.frame_url.clone();
                    row = row.child(self.small_button(
                        format!("devices-kick-{i}"),
                        "强制下线",
                        !loading,
                        cx.listener(move |this, _, _, cx| {
                            this.engine.send(Command::ForceOffline {
                                frame_url: frame_url.clone(),
                                session_id: sid.clone(),
                            });
                            this.set_notice(Severity::Info, "正在将该设备强制下线…");
                            cx.notify();
                        }),
                    ));
                }
                body = body.child(row);
            }
            if let Some(ms) = d.fetched_at_ms {
                let port_txt = if d.port != 0 {
                    format!(" · 端口 {}", d.port)
                } else {
                    String::new()
                };
                body = body.child(
                    div()
                        .pt(px(8.))
                        .text_size(px(11.))
                        .text_color(rgb(TEXT_3))
                        .child(format!("更新于 {}{}", ago_text(ms), port_txt)),
                );
            }
            el = el.child(body.with_animation("devices-body-open", anim_in(200), |el, t| {
                el.opacity(t).pt(px(4.0 * (1.0 - t)))
            }));
        }
        el
    }

    fn render_logs(&self, cx: &mut Context<Self>) -> Div {
        let badge = if self.logs.is_empty() {
            "暂无".to_string()
        } else {
            format!("{} 条", self.logs.len())
        };
        let header = div()
            .id("logs-header")
            .w_full()
            .min_h(px(68.))
            .px(px(16.))
            .py(px(12.))
            .flex()
            .items_center()
            .gap(px(8.))
            .rounded(px(8.))
            .cursor_pointer()
            .hover(|s| s.bg(ink_a(0.035)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_logs = !this.show_logs;
                cx.notify();
            }))
            .child(icon("\u{E8FD}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child("最近事件"),
            )
            .child(
                div()
                    .text_size(px(12.))
                    .text_color(rgb(TEXT_2))
                    .child(badge),
            )
            .child(icon(
                if self.show_logs { "\u{E70E}" } else { "\u{E70D}" },
                12.,
                TEXT_2,
            ));

        let mut el = card().w_full().mb(px(24.)).flex().flex_col().child(header);

        if self.show_logs {
            let copy_text = self.logs_text();
            let copied = self.copied_at.is_some();
            let mut body = div()
                .w_full()
                .px(px(16.))
                .pb(px(8.))
                .border_t_1()
                .border_color(ink_a(0.08))
                .flex()
                .flex_col()
                .gap(px(6.))
                .child(
                    div()
                        .flex()
                        .justify_end()
                        .items_center()
                        .gap(px(12.))
                        .pt(px(8.))
                        .child(self.inline_link(
                            "logs-copy",
                            if copied { "已复制" } else { "复制" },
                            cx.listener(move |this, _, _, cx| {
                                cx.write_to_clipboard(ClipboardItem::new_string(copy_text.clone()));
                                this.copied_at = Some(Instant::now());
                                cx.notify();
                            }),
                        ))
                        .child(self.inline_link(
                            "logs-clear",
                            "清空",
                            cx.listener(|this, _, _, cx| {
                                this.logs.clear();
                                cx.notify();
                            }),
                        )),
                );
            if self.logs.is_empty() {
                body = body.child(
                    div()
                        .text_size(px(12.))
                        .line_height(px(18.))
                        .text_color(rgb(TEXT_2))
                        .child("掉线、重连、失败都会记录在这里，同时写入数据目录的 logs/app.log"),
                );
            } else {
                let mut list = div()
                    .id("log-list")
                    .relative()
                    .w_full()
                    .max_h(px(210.))
                    .overflow_y_scroll()
                    .flex()
                    .flex_col();
                for (idx, entry) in self.logs.iter().take(40).enumerate() {
                    let time = entry.time.chars().take(5).collect::<String>();
                    let time_color = match entry.level {
                        Level::Info => TEXT_3,
                        Level::Ok => SUCCESS,
                        Level::Warn => CAUTION,
                        Level::Err => CRITICAL,
                    };
                    let row = div()
                        .flex()
                        .items_start()
                        .gap(px(8.))
                        .py(px(6.))
                        .child(
                            div()
                                .flex_none()
                                .w(px(50.))
                                .text_size(px(11.))
                                .text_color(rgb(time_color))
                                .child(time),
                        )
                        .child(
                            div()
                                .flex_1()
                                .min_w(px(0.))
                                .text_size(px(12.))
                                .line_height(px(17.))
                                .text_color(rgb(TEXT))
                                .child(entry.text.clone()),
                        );
                    let row: AnyElement = if idx < 3 {
                        row.with_animation(("log-in", idx), anim_in(220), |el, t| {
                            el.opacity(t).mt(px(4.0 * (1.0 - t)))
                        })
                        .into_any_element()
                    } else {
                        row.into_any_element()
                    };
                    list = list.child(row);
                }
                body = body.child(list);
            }
            el = el.child(body.with_animation("logs-body-open", anim_in(200), |el, t| {
                el.opacity(t).pt(px(4.0 * (1.0 - t)))
            }));
        }
        el
    }

    fn render_home(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root = root.child(self.render_status_card(window, cx));
        if let Some(panel) = self.render_captcha_panel(window, cx) {
            root = root.child(panel);
        }
        root.child(self.render_quick_settings(cx))
            .child(self.render_devices(cx))
            .child(self.render_logs(cx))
    }

    // ────────────────────────── 页面：设置 ──────────────────────────

    fn settings_operator_combo(&self, cx: &mut Context<Self>) -> Div {
        let mut wrap = div()
            .relative()
            .flex_none()
            .w(px(240.))
            .min_w(px(96.))
            .h(px(32.));
        let combo = div()
            .id("settings-operator")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(6.))
            .bg(glass_fill())
            .border_1()
            .border_color(ink_a(0.12))
            .cursor_pointer()
            .hover(|s| s.bg(white_a(0.80)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.operator_source = OpSource::Settings;
                this.more_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(
                div()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(operator_name(self.settings.operator)),
            )
            .child(icon("\u{E70D}", 12., TEXT_2));
        wrap = wrap.child(combo);
        if self.operator_open && self.operator_source == OpSource::Settings {
            wrap = wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(
                            self.render_operator_menu(240., OpSource::Settings, cx).with_animation(
                                ("menu-pop", self.menu_epoch),
                                anim_in(140),
                                |el, t| el.opacity(t).mt(px(-4.0 * (1.0 - t))),
                            ),
                        ),
                )
                .priority(1),
            );
        }
        wrap
    }

    fn render_settings(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("设置"));
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root = root.child(group_header("账号与出口", true));

        root = root.child(
            settings_card()
                .mb(px(4.))
                .child(icon("\u{E77B}", 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(72.))
                        .flex()
                        .flex_col()
                        .gap(px(2.))
                        .child(
                            div()
                                .text_size(px(14.))
                                .text_color(rgb(TEXT))
                                .child("学号"),
                        )
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(TEXT_2))
                                .child("没有匹配规则时使用"),
                        ),
                )
                .child(self.text_field(window, Field::Account, "set-account", Some(205.), "输入学号", false, cx)),
        );

        root = root.child(
            settings_card()
                .mb(px(4.))
                .child(icon("\u{E72E}", 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(72.))
                        .flex()
                        .flex_col()
                        .gap(px(2.))
                        .child(
                            div()
                                .text_size(px(14.))
                                .text_color(rgb(TEXT))
                                .child("密码"),
                        )
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(TEXT_2))
                                .child("DPAPI 加密保存"),
                        ),
                )
                .child(self.password_field(window, cx)),
        );

        root = root.child(
            settings_card()
                .mb(px(4.))
                .child(icon("\u{E774}", 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(72.))
                        .text_size(px(14.))
                        .text_color(rgb(TEXT))
                        .child("出口运营商"),
                )
                .child(self.settings_operator_combo(cx)),
        );

        root = root.child(group_header("自动连接与重连", false));
        root = root.child(
            self.toggle_card(
                "set-reconnect",
                "\u{E895}",
                "掉线自动重连",
                Some("检测到未连接时自动帮你登录"),
                self.settings.auto_reconnect,
                cx.listener(|this, _, _, cx| {
                    this.toggle_auto_reconnect();
                    cx.notify();
                }),
            )
            .mb(px(4.)),
        );
        root = root
            .child(
                self.toggle_card(
                    "set-autostart",
                    "\u{E7E8}",
                    "开机自动启动",
                    Some("登录 Windows 后在托盘后台运行"),
                    self.autostart,
                    cx.listener(|this, _, _, cx| {
                        this.on_toggle_autostart();
                        cx.notify();
                    }),
                )
                .mb(px(4.)),
            )
            .child(
                self.toggle_card(
                    "set-lockscreen",
                    "\u{E72E}",
                    "锁屏时保持在线",
                    Some("锁屏、息屏或待机时保持在线，不暂停自动巡检"),
                    self.settings.keep_alive_on_lock,
                    cx.listener(|this, _, _, cx| {
                        this.settings.keep_alive_on_lock = !this.settings.keep_alive_on_lock;
                        this.persist_and_apply();
                        this.set_notice(
                            Severity::Info,
                            if this.settings.keep_alive_on_lock {
                                "已开启：锁屏时保持在线"
                            } else {
                                "已关闭：锁屏时自动巡检会暂停"
                            },
                        );
                        cx.notify();
                    }),
                )
                .mb(px(4.)),
            )
            .child(self.toggle_card(
                "set-tray",
                "\u{E73F}",
                "关闭窗口时最小化到托盘",
                Some("关闭按钮会把窗口藏到托盘；退出请用托盘菜单"),
                self.settings.minimize_to_tray,
                cx.listener(|this, _, _, cx| {
                    this.settings.minimize_to_tray = !this.settings.minimize_to_tray;
                    this.persist_and_apply();
                    this.set_notice(
                        Severity::Info,
                        if this.settings.minimize_to_tray {
                            "已开启：关闭窗口时最小化到托盘"
                        } else {
                            "已关闭：关闭窗口时直接退出"
                        },
                    );
                    cx.notify();
                }),
            ));

        root = root.child(
            div()
                .mt(px(20.))
                .ml(px(2.))
                .flex()
                .flex_col()
                .gap(px(2.))
                .child(
                    div()
                        .text_size(px(12.))
                        .text_color(rgb(TEXT_2))
                        .child(format!("配置目录：{}", config::data_dir().display())),
                )
                .child(
                    div()
                        .text_size(px(11.))
                        .text_color(rgb(TEXT_3))
                        .child("实验版只读写自己的目录，不会改动原版 WinUI 版的设置与凭据；首次启动时会从原版只读导入一次。"),
                ),
        );
        root
    }

    // ────────────────────────── 页面：高级设置 ──────────────────────────

    fn render_interval_card(&self, cx: &mut Context<Self>) -> Div {
        let secs = self.settings.check_interval_seconds;
        card()
            .mb(px(4.))
            .p(px(16.))
            .flex()
            .items_center()
            .gap(px(12.))
            .child(icon("\u{E823}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .flex()
                    .flex_col()
                    .gap(px(8.))
                    .child(
                        div()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("在线检查间隔"),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(12.))
                            .child(self.slider(cx))
                            .child(
                                div()
                                    .flex_none()
                                    .min_w(px(52.))
                                    .text_size(px(14.))
                                    .text_color(rgb(TEXT))
                                    .child(format!("{secs} 秒")),
                            ),
                    ),
            )
    }

    fn render_reauth_section(&self, cx: &mut Context<Self>) -> Div {
        let hours = self.settings.reauthenticate_interval_hours;
        let checked = hours > 0;
        let mut sec = div().flex().flex_col();
        sec = sec.child(
            self.toggle_card(
                "adv-scheduled",
                "\u{E823}",
                "定时重新认证",
                Some("按固定间隔重新登录，期间可能短暂断网"),
                checked,
                cx.listener(|this, _, _, cx| {
                    let now_on = this.settings.reauthenticate_interval_hours == 0;
                    this.settings.reauthenticate_interval_hours = if now_on { 24 } else { 0 };
                    this.persist_and_apply();
                    this.set_notice(
                        Severity::Info,
                        if now_on {
                            "已开启定时重新认证：每 24 小时一次"
                        } else {
                            "已关闭定时重新认证"
                        },
                    );
                    cx.notify();
                }),
            )
            .mb(px(4.)),
        );
        if checked {
            sec = sec.child(
                detail_box()
                    .child(detail_row(
                        "重新认证间隔",
                        Some("到点后重新登录一次，成功后重新计时"),
                        self.stepper(
                            "adv-reauth-hours",
                            hours,
                            "小时",
                            1,
                            1,
                            8760,
                            |this, v| this.settings.reauthenticate_interval_hours = v,
                            cx,
                        ),
                    ))
                    .with_animation("reauth-details", anim_in(180), |el, t| {
                        el.opacity(t).mt(px(2.0 * (1.0 - t)))
                    }),
            );
        }
        sec
    }

    fn render_port_section(&self, cx: &mut Context<Self>) -> Div {
        settings_card()
            .mb(px(4.))
            .child(icon("\u{E774}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .child(
                        div()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("默认认证端口"),
                    )
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .child("自动发现失败时使用（原版默认 8603）"),
                    ),
            )
            .child(self.stepper(
                "adv-default-port",
                self.settings.default_port as u64,
                "端口",
                1,
                1,
                65535,
                |this, v| this.settings.default_port = v as u16,
                cx,
            ))
    }

    fn render_guard_section(&self, _window: &Window, cx: &mut Context<Self>) -> Div {
        let enabled = self.settings.device_guard_enabled;
        let mut sec = div().flex().flex_col();
        sec = sec.child(
            self.toggle_card(
                "adv-guard",
                "\u{E977}",
                "同时在线设备监测",
                Some("设备数超过阈值且连续三轮外网探测失败时重新登录"),
                enabled,
                cx.listener(|this, _, _, cx| {
                    this.settings.device_guard_enabled = !this.settings.device_guard_enabled;
                    this.persist_and_apply();
                    this.set_notice(
                        Severity::Info,
                        if this.settings.device_guard_enabled {
                            "已开启同时在线设备监测"
                        } else {
                            "已关闭同时在线设备监测"
                        },
                    );
                    cx.notify();
                }),
            )
            .mb(px(4.)),
        );
        if enabled {
            let proxy = self.settings.device_guard_probe_use_proxy_fallback;
            let box_el = detail_box()
                .child(detail_row(
                    "触发阈值",
                    Some("在线设备超过这个数量才开始探测外网"),
                    self.stepper(
                        "guard-threshold",
                        self.settings.device_guard_threshold,
                        "台",
                        1,
                        1,
                        20,
                        |this, v| this.settings.device_guard_threshold = v,
                        cx,
                    ),
                ))
                .child(detail_row(
                    "探测超时",
                    Some("单次探测等待的最长时间"),
                    self.stepper(
                        "guard-timeout",
                        self.settings.device_guard_probe_timeout_seconds,
                        "秒",
                        1,
                        1,
                        30,
                        |this, v| this.settings.device_guard_probe_timeout_seconds = v,
                        cx,
                    ),
                ))
                .child(detail_row(
                    "探测代理兜底",
                    Some("直连探测失败时尝试系统代理"),
                    self.toggle(
                        "guard-proxy",
                        proxy,
                        true,
                        cx.listener(|this, _, _, cx| {
                            this.settings.device_guard_probe_use_proxy_fallback =
                                !this.settings.device_guard_probe_use_proxy_fallback;
                            this.persist_and_apply();
                            cx.notify();
                        }),
                    ),
                ));
            sec = sec.child(box_el.with_animation("guard-details", anim_in(180), |el, t| {
                el.opacity(t).mt(px(2.0 * (1.0 - t)))
            }));
        }
        sec
    }

    fn render_failover_section(&self, cx: &mut Context<Self>) -> Div {
        let enabled = self.settings.wifi_failover_enabled;
        let mut sec = div().flex().flex_col();
        sec = sec.child(
            self.toggle_card(
                "adv-wifi-failover",
                "\u{E701}",
                "断网自动换 Wi-Fi",
                Some("连续多轮外网不可达时先重登当前 Wi-Fi，无效再按规则顺序切换"),
                enabled,
                cx.listener(|this, _, _, cx| {
                    this.settings.wifi_failover_enabled = !this.settings.wifi_failover_enabled;
                    this.persist_and_apply();
                    this.set_notice(
                        Severity::Info,
                        if this.settings.wifi_failover_enabled {
                            "已开启断网自动换 Wi-Fi"
                        } else {
                            "已关闭断网自动换 Wi-Fi"
                        },
                    );
                    cx.notify();
                }),
            )
            .mb(px(4.)),
        );
        if enabled {
            let keep = self.settings.wifi_failover_keep_fallback;
            let box_el = detail_box()
                .child(detail_row(
                    "连续失败轮数",
                    Some("连续多少轮外网不可达才触发换网"),
                    self.stepper(
                        "fo-rounds",
                        self.settings.wifi_failover_rounds,
                        "轮",
                        1,
                        2,
                        10,
                        |this, v| this.settings.wifi_failover_rounds = v,
                        cx,
                    ),
                ))
                .child(detail_row(
                    "换网冷却",
                    Some("一轮切换全部失败后，多久内不再尝试"),
                    self.stepper(
                        "fo-cooldown",
                        self.settings.wifi_failover_cooldown_minutes,
                        "分钟",
                        1,
                        1,
                        60,
                        |this, v| this.settings.wifi_failover_cooldown_minutes = v,
                        cx,
                    ),
                ))
                .child(detail_row(
                    "单次切换等待",
                    Some("切到新 Wi-Fi 后等待连上并发起探测"),
                    self.stepper(
                        "fo-settle",
                        self.settings.wifi_failover_settle_timeout_seconds,
                        "秒",
                        5,
                        15,
                        120,
                        |this, v| this.settings.wifi_failover_settle_timeout_seconds = v,
                        cx,
                    ),
                ))
                .child(detail_row(
                    "停留在备用 Wi-Fi",
                    Some("切换成功后不主动切回原来的 Wi-Fi"),
                    self.toggle(
                        "fo-keep",
                        keep,
                        true,
                        cx.listener(|this, _, _, cx| {
                            this.settings.wifi_failover_keep_fallback =
                                !this.settings.wifi_failover_keep_fallback;
                            this.persist_and_apply();
                            cx.notify();
                        }),
                    ),
                ))
                .child(
                    div()
                        .text_size(px(11.))
                        .line_height(px(16.))
                        .text_color(rgb(TEXT_3))
                        .child("候选网络来自下面的「按网络切换账号」里已启用的「指定 SSID」规则。"),
                );
            sec = sec.child(box_el.with_animation("failover-details", anim_in(180), |el, t| {
                el.opacity(t).mt(px(2.0 * (1.0 - t)))
            }));
        }
        sec
    }

    fn render_probe_section(&self, window: &Window, cx: &mut Context<Self>) -> impl IntoElement {
        card()
            .w_full()
            .mb(px(4.))
            .p(px(16.))
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(labeled_row(
                "校内探测目标",
                self.text_field(
                    window,
                    Field::ProbeTarget,
                    "adv-probe-target",
                    None,
                    "www.snnu.edu.cn",
                    false,
                    cx,
                ),
            ))
            .child(labeled_row(
                "外网探测目标",
                self.text_field(
                    window,
                    Field::ExternalTarget,
                    "adv-external-target",
                    None,
                    "www.baidu.com",
                    false,
                    cx,
                ),
            ))
            .child(labeled_row(
                "备用外网探测目标（逗号分隔，最多 5 个）",
                self.text_field(
                    window,
                    Field::FallbackTargets,
                    "adv-fallback-targets",
                    None,
                    "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204",
                    false,
                    cx,
                ),
            ))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(self.small_button(
                        "adv-test-conn",
                        "立即检测",
                        self.snapshot.busy.is_none(),
                        cx.listener(|this, _, _, cx| {
                            this.engine.send(Command::TestConnectivity);
                            this.set_notice(Severity::Info, "正在检测网络连通性，结果会写入最近事件");
                            cx.notify();
                        }),
                    ))
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .text_size(px(11.))
                            .line_height(px(15.))
                            .text_color(rgb(TEXT_3))
                            .child("依次检测门户、校内、外网、备用目标和系统代理，结果写入最近事件"),
                    ),
            )
            .with_animation("probe-section", anim_in(180), |el, t| el.opacity(t))
    }

    fn render_rule_editor(&self, window: &Window, cx: &mut Context<Self>) -> Option<AnyElement> {
        let edit = self.rule_edit.as_ref()?;
        let mut panel = div()
            .w_full()
            .mb(px(4.))
            .p(px(12.))
            .bg(ink_a(0.04))
            .border_1()
            .border_color(ink_a(0.08))
            .rounded(px(8.))
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(
                div()
                    .text_size(px(12.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(TEXT_2))
                    .child(if edit.index.is_some() { "编辑规则" } else { "添加规则" }),
            );
        let mut seg = div().flex().items_center().gap(px(6.));
        for (mt, label) in [(0u8, "有线"), (1, "任意无线"), (2, "指定 SSID")] {
            let selected = edit.match_type == mt;
            seg = seg.child(
                div()
                    .id(format!("rule-mt-{mt}"))
                    .h(px(28.))
                    .px(px(10.))
                    .flex()
                    .items_center()
                    .rounded(px(4.))
                    .cursor_pointer()
                    .border_1()
                    .border_color(if selected { rgb(ACCENT) } else { ink_a(0.12) })
                    .bg(if selected { rgb(ACCENT).opacity(0.14) } else { glass_fill() })
                    .text_size(px(12.))
                    .text_color(rgb(if selected { ACCENT } else { TEXT }))
                    .hover(|s| s.bg(white_a(0.72)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        if let Some(e) = this.rule_edit.as_mut() {
                            e.match_type = mt;
                            if mt != 2 {
                                e.ssid.clear();
                            }
                        }
                        cx.notify();
                    }))
                    .child(label),
            );
        }
        panel = panel.child(labeled_row("匹配方式", seg));

        if edit.match_type == 2 {
            panel = panel.child(labeled_row(
                "Wi-Fi 名称（SSID）",
                self.text_field(window, Field::RuleSsid, "rule-ssid", None, "输入 Wi-Fi 名称", false, cx),
            ));
        }
        panel = panel.child(labeled_row(
            "学号",
            self.text_field(window, Field::RuleAccount, "rule-account", None, "输入学号", false, cx),
        ));
        let mut op_wrap = div().relative().flex_none().w(px(200.)).h(px(32.));
        let op_combo = div()
            .id("rule-operator")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(6.))
            .bg(glass_fill())
            .border_1()
            .border_color(ink_a(0.12))
            .cursor_pointer()
            .hover(|s| s.bg(white_a(0.80)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.operator_source = OpSource::Rule;
                this.more_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(
                div()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(operator_name(edit.operator)),
            )
            .child(icon("\u{E70D}", 12., TEXT_2));
        op_wrap = op_wrap.child(op_combo);
        if self.operator_open && self.operator_source == OpSource::Rule {
            op_wrap = op_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(
                            self.render_operator_menu(200., OpSource::Rule, cx).with_animation(
                                ("menu-pop", self.menu_epoch),
                                anim_in(140),
                                |el, t| el.opacity(t).mt(px(-4.0 * (1.0 - t))),
                            ),
                        ),
                )
                .priority(1),
            );
        }
        panel = panel.child(labeled_row("出口运营商", op_wrap));

        let placeholder: &'static str = if edit.password_cleared {
            "留空则使用全局密码"
        } else if edit.has_saved_password {
            "已单独保存，留空则保持不变"
        } else {
            "留空则使用全局密码"
        };
        panel = panel.child(labeled_row(
            "独立密码（可选）",
            self.text_field(window, Field::RulePassword, "rule-password", None, placeholder, false, cx),
        ));
        if edit.has_saved_password && !edit.password_cleared {
            panel = panel.child(
                div().flex().items_center().gap(px(8.)).child(self.inline_link(
                    "rule-clear-password",
                    "清除这条规则的独立密码",
                    cx.listener(|this, _, _, cx| {
                        if let Some(e) = this.rule_edit.as_mut() {
                            e.password_cleared = true;
                            e.password.clear();
                        }
                        cx.notify();
                    }),
                )),
            );
        } else if edit.password_cleared {
            panel = panel.child(
                div()
                    .text_size(px(11.))
                    .text_color(rgb(CAUTION))
                    .child("保存后将删除这条规则的独立密码，改用全局密码。"),
            );
        }

        panel = panel.child(
            div()
                .flex()
                .items_center()
                .gap(px(8.))
                .child(self.primary_button(
                    "rule-save",
                    "保存规则",
                    true,
                    cx.listener(|this, _, _, cx| {
                        this.save_rule_edit();
                        cx.notify();
                    }),
                ))
                .child(self.small_button(
                    "rule-cancel",
                    "取消",
                    true,
                    cx.listener(|this, _, _, cx| {
                        this.rule_edit = None;
                        cx.notify();
                    }),
                )),
        );
        Some(
            panel
                .with_animation(("rule-edit", self.rule_epoch), anim_in(180), |el, t| {
                    el.opacity(t).mt(px(2.0 * (1.0 - t)))
                })
                .into_any_element(),
        )
    }

    fn render_rules_section(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let mut sec = div().flex().flex_col();
        sec = sec.child(
            div()
                .flex()
                .items_center()
                .gap(px(8.))
                .mt(px(24.))
                .mb(px(8.))
                .child(
                    div()
                        .flex_1()
                        .ml(px(2.))
                        .text_size(px(14.))
                        .line_height(px(19.))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(rgb(TEXT))
                        .child("按网络切换账号"),
                )
                .child(self.inline_link(
                    "rule-add",
                    "添加规则",
                    cx.listener(|this, _, _, cx| {
                        this.begin_new_rule();
                        cx.notify();
                    }),
                )),
        );
        if self.settings.connection_rules.is_empty() && self.rule_edit.is_none() {
            sec = sec.child(
                div()
                    .ml(px(2.))
                    .text_size(px(12.))
                    .line_height(px(18.))
                    .text_color(rgb(TEXT_2))
                    .child("还没有规则。连到不同的 Wi-Fi 或插上网线时，会按匹配到的规则自动选择学号和出口；都不匹配时用上面的全局账号。"),
            );
        }
        let rules = self.settings.connection_rules.clone();
        for (i, rule) in rules.iter().enumerate() {
            let has_pw = config::rule_has_password(rule);
            let glyph = match rule.match_type {
                2 => "\u{E701}",
                1 => "\u{E774}",
                _ => "\u{E839}",
            };
            let subtitle = format!(
                "出口：{} · {}",
                operator_name(rule.operator),
                if has_pw { "独立密码" } else { "使用全局密码" }
            );
            let row = settings_card()
                .mb(px(4.))
                .opacity(if rule.enabled { 1.0 } else { 0.62 })
                .child(icon(glyph, 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(0.))
                        .flex()
                        .flex_col()
                        .gap(px(2.))
                        .child(
                            div()
                                .text_size(px(14.))
                                .text_color(rgb(TEXT))
                                .truncate()
                                .child(format!(
                                    "{} · {}",
                                    rule.match_label(),
                                    if rule.account.trim().is_empty() {
                                        "未填学号".to_string()
                                    } else {
                                        short_account(&rule.account)
                                    }
                                )),
                        )
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(TEXT_2))
                                .truncate()
                                .child(subtitle),
                        ),
                )
                .child(self.small_button(
                    format!("rule-edit-{i}"),
                    "编辑",
                    true,
                    cx.listener(move |this, _, _, cx| {
                        this.begin_edit_rule(i);
                        cx.notify();
                    }),
                ))
                .child(self.small_button(
                    format!("rule-del-{i}"),
                    "删除",
                    true,
                    cx.listener(move |this, _, _, cx| {
                        this.delete_rule(i);
                        cx.notify();
                    }),
                ))
                .child(self.toggle(
                    format!("rule-toggle-{i}"),
                    rule.enabled,
                    true,
                    cx.listener(move |this, _, _, cx| {
                        this.toggle_rule_enabled(i);
                        cx.notify();
                    }),
                ));
            sec = sec.child(row);
            if self.rule_edit.as_ref().and_then(|e| e.index) == Some(i)
                && let Some(editor) = self.render_rule_editor(window, cx)
            {
                sec = sec.child(editor);
            }
        }
        if self.rule_edit.as_ref().is_some_and(|e| e.index.is_none())
            && let Some(editor) = self.render_rule_editor(window, cx)
        {
            sec = sec.child(editor);
        }
        sec
    }

    fn render_advanced(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("高级设置"));
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root = root.child(group_header("连接", true));
        root = root.child(self.render_interval_card(cx));
        root = root.child(self.render_reauth_section(cx));
        root = root.child(self.render_port_section(cx));
        root = root.child(group_header("同时在线设备", false));
        root = root.child(self.render_guard_section(window, cx));
        root = root.child(group_header("断网自动换 Wi-Fi", false));
        root = root.child(self.render_failover_section(cx));
        root = root.child(group_header("网络连通性检测", false));
        root = root.child(self.render_probe_section(window, cx));
        root = root.child(self.render_rules_section(window, cx));
        root
    }

    // ────────────────────────── 页面：关于 ──────────────────────────

    fn render_about(&self, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("关于"));

        root = root.child(
            settings_card()
                .mb(px(4.))
                .py(px(14.))
                .child(img(self.logo.clone()).w(px(64.)).h(px(64.)))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(0.))
                        .flex()
                        .flex_col()
                        .gap(px(2.))
                        .child(
                            div()
                                .text_size(px(16.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(TEXT))
                                .child("SNNU 校园网助手"),
                        )
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(TEXT_2))
                                .child(format!("版本 {} · Rust + GPUI 实验版", APP_VERSION)),
                        ),
                ),
        );

        root = root
            .child(
                settings_card()
                    .mb(px(4.))
                    .child(
                        div()
                            .flex_1()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("认证门户"),
                    )
                    .child(self.inline_link(
                        "link-portal",
                        "202.117.144.205",
                        cx.listener(|_, _, _, cx| cx.open_url("http://202.117.144.205/")),
                    )),
            )
            .child(
                settings_card()
                    .mb(px(4.))
                    .child(
                        div()
                            .flex_1()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("源代码"),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(10.))
                            .child(self.inline_link(
                                "link-gh",
                                "GitHub",
                                cx.listener(|_, _, _, cx| {
                                    cx.open_url("https://github.com/mzh2077/SNNUAutoLogin-GUI")
                                }),
                            ))
                            .child(self.inline_link(
                                "link-gitee",
                                "Gitee",
                                cx.listener(|_, _, _, cx| {
                                    cx.open_url("https://gitee.com/marike_86/SNNUAutoLogin-GUI")
                                }),
                            )),
                    ),
            )
            .child(
                settings_card()
                    .mb(px(4.))
                    .child(
                        div()
                            .flex_1()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("问题反馈"),
                    )
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(10.))
                            .child(self.inline_link(
                                "link-gh-issues",
                                "GitHub Issues",
                                cx.listener(|_, _, _, cx| {
                                    cx.open_url("https://github.com/mzh2077/SNNUAutoLogin-GUI/issues")
                                }),
                            ))
                            .child(self.inline_link(
                                "link-gitee-issues",
                                "Gitee Issues",
                                cx.listener(|_, _, _, cx| {
                                    cx.open_url("https://gitee.com/marike_86/SNNUAutoLogin-GUI/issues")
                                }),
                            )),
                    ),
            )
            .child(
                settings_card()
                    .mb(px(4.))
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(
                                div()
                                    .text_size(px(14.))
                                    .text_color(rgb(TEXT))
                                    .child("实验版数据目录"),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_2))
                                    .truncate()
                                    .child(config::data_dir().display().to_string()),
                            ),
                    )
                    .child(
                        div()
                            .flex_none()
                            .text_size(px(11.))
                            .text_color(rgb(TEXT_3))
                            .child("与原版互不影响"),
                    ),
            )
            .child(
                settings_card()
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(
                                div()
                                    .text_size(px(14.))
                                    .text_color(rgb(TEXT))
                                    .child("开源许可"),
                            )
                            .child(
                                div()
                                    .text_size(px(11.))
                                    .text_color(rgb(TEXT_3))
                                    .child("图标来自 Microsoft Fluent System Icons"),
                            ),
                    )
                    .child(
                        div()
                            .flex_none()
                            .max_w(px(210.))
                            .text_size(px(12.))
                            .line_height(px(17.))
                            .text_color(rgb(TEXT_2))
                            .text_right()
                            .child("PolyForm Noncommercial 1.0 + NO CLAUDE"),
                    ),
            );
        root
    }

    // ────────────────────────── 页面容器 ──────────────────────────

    fn render_page(&self, window: &Window, cx: &mut Context<Self>) -> Stateful<Div> {
        let inner = match self.page {
            Page::Home => self.render_home(window, cx),
            Page::Settings => self.render_settings(window, cx),
            Page::Advanced => self.render_advanced(window, cx),
            Page::About => self.render_about(cx),
        };
        div()
            .id("page-scroll")
            .size_full()
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .items_center()
            .px(px(16.))
            .pt(px(12.))
            .pb(px(16.))
            .child(
                inner.with_animation(("page-fade", self.page_epoch), anim_in(190), |el, t| {
                    el.opacity(t).mt(px(6.0 * (1.0 - t)))
                }),
            )
    }
}

impl Render for AppView {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        if !self.close_guard_installed {
            self.close_guard_installed = true;
            let weak = cx.entity().downgrade();
            window.on_window_should_close(cx, move |_window, cx| {
                let Some(entity) = weak.upgrade() else {
                    return true;
                };
                let (minimize, allow) = {
                    let v = entity.read(cx);
                    (v.settings.minimize_to_tray, v.allow_close)
                };
                if minimize && !allow {
                    platform::hide_main_window();
                    false
                } else {
                    let _ = entity.update(cx, |v, _| {
                        v.engine.send(Command::Shutdown);
                    });
                    true
                }
            });
        }

        let menu_open = self.more_open || self.operator_open;

        let mut body = div()
            .relative()
            .flex()
            .flex_1()
            .min_h(px(0.))
            .w_full()
            .child(self.render_nav(cx))
            .child(
                div().h_full().flex_1().min_w(px(0.)).pl(px(8.)).child(
                    div()
                        .size_full()
                        .bg(glass_pane_bg())
                        .border_1()
                        .border_color(white_a(0.55))
                        .rounded_tl(px(12.))
                        .overflow_hidden()
                        .child(self.render_page(&*window, cx)),
                ),
            );

        if menu_open {
            body = body.child(
                div()
                    .id("menu-backdrop")
                    .absolute()
                    .top(px(0.))
                    .left(px(0.))
                    .w_full()
                    .h_full()
                    .occlude()
                    .on_mouse_down(
                        MouseButton::Left,
                        cx.listener(|this, _: &MouseDownEvent, _, cx| {
                            this.close_menus();
                            cx.notify();
                        }),
                    ),
            );
        }

        if self.nav_open {
            body = body
                .child(
                    div()
                        .id("nav-backdrop")
                        .absolute()
                        .top(px(0.))
                        .left(px(0.))
                        .w_full()
                        .h_full()
                        .occlude()
                        .on_mouse_down(
                            MouseButton::Left,
                            cx.listener(|this, _: &MouseDownEvent, _, cx| {
                                this.nav_open = false;
                                cx.notify();
                            }),
                        )
                        .with_animation(("nav-backdrop", self.nav_epoch), anim_in(160), |el, t| {
                            el.opacity(t)
                        }),
                )
                .child(
                    div()
                        .id("nav-pane")
                        .absolute()
                        .top(px(0.))
                        .left(px(0.))
                        .h_full()
                        .w(px(200.))
                        .occlude()
                        .bg(glass_drawer_bg())
                        .border_r_1()
                        .border_color(ink_a(0.08))
                        .shadow(vec![
                            BoxShadow::new(px(4.), px(0.), gpui::black().opacity(0.10))
                                .blur_radius(px(16.))
                        ])
                        .child(self.render_nav_pane(cx))
                        .with_animation(("nav-pane", self.nav_epoch), anim_in(200), |el, t| {
                            el.left(px(-200.0 + 200.0 * t))
                        }),
                );
        }

        div()
            .id("root")
            .font_family(FONT)
            .text_size(px(14.))
            .text_color(rgb(TEXT))
            .bg(self.root_background())
            .size_full()
            .flex()
            .flex_col()
            .child(self.render_titlebar())
            .child(body)
    }
}
