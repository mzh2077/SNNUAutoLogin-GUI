//! GPUI 界面：按原版 Windows 11 / WinUI 3 版式还原。
//!
//! 对应 `Windows/MainWindow/MainWindow.xaml`：
//!   · 自绘 32px 标题栏（应用图标 + 12px 标题），右侧系统窗口按钮
//!   · 左侧 48px 紧凑导航栏（主页 / 设置 / 高级设置 / 关于），选中项带强调色指示条
//!   · 内容区 #F9F9F9 圆角面板，页面内容单列 MaxWidth 640 居中，左右留 16
//!   · 卡片 #FDFDFD、1px #EAEAEA 描边、圆角 8、内边距 16；分组间距 24、卡片间距 4
//!   · 状态卡：44px 圆底图标 + 18px 状态标题 + 12px 副标题、两列信息、三列元数据、
//!     32px 强调色主按钮 + 32px 更多按钮
//!   · 快捷设置：账号 / 出口运营商 / 开机自动启动 / 掉线自动重连
//!   · 在线设备、最近事件两个 Expander
//!
//! 网络和 Wi-Fi 读取放在后台执行器上，不阻塞 UI 线程。

use std::collections::VecDeque;
use std::sync::Arc;
use std::time::{Duration, Instant};

use gpui::prelude::*;
use gpui::{
    Anchor, BoxShadow, ClickEvent, ClipboardItem, Context, Div, FontWeight, Image, ImageFormat,
    MouseButton, MouseDownEvent, SharedString, Stateful, Window, WindowControlArea, anchored, deferred, div,
    img, point, px, relative, rgb,
};

use crate::config::{self, Settings};
use crate::portal::{LoginOutcome, OnlineInfo, Portal, ProbeResult};
use crate::wifi;

// ────────────────────────── Fluent 浅色主题色板 ──────────────────────────

const FONT: &str = "Microsoft YaHei UI";
const ICON_FONT: &str = "Segoe Fluent Icons";

const BG: u32 = 0xF3F3F3;
const PANE: u32 = 0xF9F9F9;
const PANE_BORDER: u32 = 0xE5E5E5;
const CARD: u32 = 0xFDFDFD;
const CARD_BORDER: u32 = 0xEAEAEA;
const DIVIDER: u32 = 0xE5E5E5;
const TEXT: u32 = 0x1A1A1A;
const TEXT_2: u32 = 0x5C5C5C;
const TEXT_3: u32 = 0x8A8A8A;
const ACCENT: u32 = 0x0067C0;
const ACCENT_HOVER: u32 = 0x1975C5;
const SUCCESS: u32 = 0x0F7B0F;
const CAUTION: u32 = 0x9D5D00;
const CRITICAL: u32 = 0xC42B1C;
const NEUTRAL: u32 = 0x5C5C5C;
const CONTROL_BORDER: u32 = 0xD9D9D9;
const CONTROL_BG: u32 = 0xFEFEFE;

// ────────────────────────── 状态与数据 ──────────────────────────

#[derive(Clone, Copy, PartialEq, Eq)]
enum Page {
    Home,
    Settings,
    Advanced,
    About,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Busy {
    Login { auto: bool },
    Probe,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Level {
    Info,
    Ok,
    Warn,
    Err,
}

#[derive(Clone, Copy, PartialEq, Eq)]
#[allow(dead_code)]
enum Severity {
    Info,
    Success,
    Warning,
    Error,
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

#[derive(Clone)]
enum UiStatus {
    Starting,
    Online(OnlineInfo),
    Offline,
    Unreachable(String),
    NeedCaptcha(String),
    LoginFailed(String),
}

impl UiStatus {
    fn key(&self) -> String {
        match self {
            UiStatus::Starting => "starting".into(),
            UiStatus::Online(info) => format!("online:{:?}", info),
            UiStatus::Offline => "offline".into(),
            UiStatus::Unreachable(e) => format!("unreachable:{e}"),
            UiStatus::NeedCaptcha(m) => format!("captcha:{m}"),
            UiStatus::LoginFailed(m) => format!("failed:{m}"),
        }
    }
}

struct ProbeOutcome {
    port: u16,
    ssid: Result<String, String>,
    result: ProbeResult,
}

/// 原版 `DescribeState` 的对应物。
struct StateView {
    title: &'static str,
    subtitle: String,
    glyph: &'static str,
    tone: u32,
    halo: f32,
    busy: bool,
    online: bool,
}

fn now_time() -> String {
    jiff::Zoned::now().strftime("%H:%M:%S").to_string()
}

fn run_probe(fallback_port: u16) -> ProbeOutcome {
    let ssid = wifi::current_ssid();
    let portal = Portal::new();
    let port = portal.discover_port().unwrap_or(fallback_port);
    let result = portal.status(port);
    ProbeOutcome { port, ssid, result }
}

fn operator_name(op: u8) -> &'static str {
    match op {
        1 => "中国移动",
        2 => "中国联通",
        3 => "中国电信",
        _ => "校园网直连",
    }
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

/// Howard Hinnant 的 days-from-civil。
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

/// 对应原版 `FormatDuration`。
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
        .bg(rgb(CARD))
        .border_1()
        .border_color(rgb(CARD_BORDER))
        .rounded(px(8.))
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

fn field_box(text: String, muted: bool) -> Div {
    div()
        .w(px(240.))
        .min_w(px(96.))
        .h(px(32.))
        .px(px(10.))
        .flex()
        .items_center()
        .bg(rgb(CONTROL_BG))
        .border_1()
        .border_color(rgb(CONTROL_BORDER))
        .rounded(px(4.))
        .text_size(px(14.))
        .text_color(rgb(if muted { TEXT_3 } else { TEXT }))
        .truncate()
        .child(text)
}

fn slider(fraction: f32) -> Div {
    let fraction = fraction.clamp(0.02, 1.0);
    div()
        .flex_1()
        .h(px(20.))
        .flex()
        .items_center()
        .child(
            div()
                .relative()
                .w_full()
                .h(px(4.))
                .rounded_full()
                .bg(rgb(0xE3E3E3))
                .child(
                    div()
                        .relative()
                        .w(relative(fraction))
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
}

// ────────────────────────── 视图 ──────────────────────────

pub struct AppView {
    settings: Settings,
    settings_error: Option<String>,
    password: String,
    password_error: Option<String>,
    ssid: Option<String>,
    port: Option<u16>,
    status: UiStatus,
    busy: Option<Busy>,
    last_checked: Option<String>,
    next_check_at: Option<Instant>,
    logs: VecDeque<LogEntry>,
    last_logged_key: String,
    last_auto_login: Option<Instant>,
    auto_failures: u32,
    page: Page,
    more_open: bool,
    operator_open: bool,
    nav_open: bool,
    show_devices: bool,
    show_logs: bool,
    notice: Option<Notice>,
    title_icon: Arc<Image>,
    logo: Arc<Image>,
}

impl AppView {
    pub fn new(cx: &mut Context<Self>) -> Self {
        let (settings, settings_error) = match config::load_settings() {
            Ok(s) => (s, None),
            Err(e) => (Settings::default(), Some(e)),
        };
        let (password, password_error) = match config::load_password() {
            Ok(p) => (p, None),
            Err(e) => (String::new(), Some(e)),
        };

        let mut view = Self {
            settings,
            settings_error,
            password,
            password_error,
            ssid: None,
            port: None,
            status: UiStatus::Starting,
            busy: None,
            last_checked: None,
            next_check_at: None,
            logs: VecDeque::new(),
            last_logged_key: String::new(),
            last_auto_login: None,
            auto_failures: 0,
            page: Page::Home,
            more_open: false,
            operator_open: false,
            nav_open: false,
            show_devices: false,
            show_logs: false,
            notice: None,
            title_icon: Arc::new(Image::from_bytes(
                ImageFormat::Png,
                include_bytes!("../assets/app-icon.png").to_vec(),
            )),
            logo: Arc::new(Image::from_bytes(
                ImageFormat::Png,
                include_bytes!("../assets/app-logo.png").to_vec(),
            )),
        };

        if let Some(err) = view.settings_error.clone() {
            view.push_log(Level::Err, &err);
        } else {
            view.push_log(
                Level::Info,
                &format!(
                    "已读取 Windows 版设置：账号 {}，出口 {}，巡检间隔 {} 秒",
                    if view.settings.account.is_empty() { "（空）" } else { &view.settings.account },
                    operator_name(view.settings.operator),
                    view.settings.check_interval_seconds
                ),
            );
        }
        if let Some(err) = view.password_error.clone() {
            view.push_log(Level::Err, &err);
        } else if view.password.is_empty() {
            view.push_log(Level::Warn, "没有找到已保存的密码（secrets.json 为空）");
        } else {
            view.push_log(
                Level::Ok,
                &format!(
                    "已用 DPAPI 解出保存的密码（{} 位），与 Windows 版共用凭据",
                    view.password.chars().count()
                ),
            );
        }

        view.start_polling(cx);
        view.start_clock(cx);
        view
    }

    fn push_log(&mut self, level: Level, text: &str) {
        eprintln!("[{}] {}", now_time(), text);
        self.logs.push_front(LogEntry {
            time: now_time(),
            level,
            text: text.to_string(),
        });
        while self.logs.len() > 80 {
            self.logs.pop_back();
        }
    }

    fn set_notice(&mut self, severity: Severity, message: impl Into<String>) {
        self.notice = Some(Notice {
            severity,
            message: message.into(),
        });
    }

    fn close_menus(&mut self) {
        self.more_open = false;
        self.operator_open = false;
    }

    fn start_clock(&mut self, cx: &mut Context<Self>) {
        cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor()
                    .timer(Duration::from_secs(1))
                    .await;
                if this.update(cx, |_, cx| cx.notify()).is_err() {
                    break;
                }
            }
        })
        .detach();
    }

    fn start_polling(&mut self, cx: &mut Context<Self>) {
        cx.spawn(async move |this, cx| {
            loop {
                let idle = this.update(cx, |this, _| this.busy.is_none()).unwrap_or(false);
                if idle {
                    let fallback = this
                        .update(cx, |this, _| this.port.unwrap_or(this.settings.default_port))
                        .unwrap_or(8603);
                    let outcome = cx
                        .background_executor()
                        .spawn(async move { run_probe(fallback) })
                        .await;
                    let updated = this.update(cx, |this, cx| {
                        this.apply_probe(outcome, cx);
                        cx.notify();
                    });
                    if updated.is_err() {
                        break;
                    }
                }
                let interval = this
                    .update(cx, |this, _| this.settings.check_interval_seconds)
                    .unwrap_or(15);
                cx.background_executor()
                    .timer(Duration::from_secs(interval))
                    .await;
                if this.update(cx, |_, _| ()).is_err() {
                    break;
                }
            }
        })
        .detach();
    }

    fn apply_probe(&mut self, outcome: ProbeOutcome, cx: &mut Context<Self>) {
        let first_port = self.port.is_none();
        let port_changed = self.port != Some(outcome.port);
        self.port = Some(outcome.port);
        if port_changed {
            let msg = if first_port {
                format!("门户端口：{}（由门户根跳转分配）", outcome.port)
            } else {
                format!("门户端口变为 {}", outcome.port)
            };
            self.push_log(Level::Info, &msg);
        }

        if let Ok(ssid) = outcome.ssid {
            self.ssid = Some(ssid);
        }

        self.last_checked = Some(now_time());
        self.next_check_at = Some(
            Instant::now()
                + Duration::from_secs(self.settings.check_interval_seconds.max(5)),
        );
        let key = match outcome.result {
            ProbeResult::Online(info) => {
                self.auto_failures = 0;
                self.status = UiStatus::Online(info);
                self.status.key()
            }
            ProbeResult::Offline => {
                self.status = UiStatus::Offline;
                self.status.key()
            }
            ProbeResult::Unreachable(e) => {
                self.status = UiStatus::Unreachable(e);
                self.status.key()
            }
        };
        if key != self.last_logged_key {
            let (level, text) = match &self.status {
                UiStatus::Online(_) => (Level::Ok, "状态：已在线".to_string()),
                UiStatus::Offline => (Level::Warn, "状态：未认证，门户可达".to_string()),
                UiStatus::Unreachable(e) => (Level::Err, format!("状态：连不上门户，{e}")),
                UiStatus::Starting => (Level::Info, "正在检测…".to_string()),
                UiStatus::NeedCaptcha(m) => (Level::Warn, m.clone()),
                UiStatus::LoginFailed(m) => (Level::Err, m.clone()),
            };
            self.push_log(level, &text);
            self.last_logged_key = key;
        }

        self.maybe_auto_login(cx);
    }

    fn maybe_auto_login(&mut self, cx: &mut Context<Self>) {
        if self.busy.is_some()
            || !self.settings.auto_reconnect
            || self.password.is_empty()
            || self.settings.account.trim().is_empty()
            || !matches!(self.status, UiStatus::Offline)
            || self.auto_failures >= 3
        {
            return;
        }
        if let Some(last) = self.last_auto_login
            && last.elapsed() < Duration::from_secs(60)
        {
            return;
        }
        self.last_auto_login = Some(Instant::now());
        self.push_log(Level::Info, "检测到未认证，按 Windows 版的自动重连设置提交登录");
        self.start_login(cx, true);
    }

    fn on_main_click(&mut self, cx: &mut Context<Self>) {
        if self.busy.is_some() {
            return;
        }
        let portal_down = matches!(self.status, UiStatus::Unreachable(_));
        if portal_down {
            self.manual_probe(cx);
        } else {
            self.start_login(cx, false);
        }
    }

    fn start_login(&mut self, cx: &mut Context<Self>, auto: bool) {
        if self.busy.is_some() {
            return;
        }
        let account = self.settings.account.clone();
        let operator = self.settings.operator;
        let password = self.password.clone();
        let port = self.port.unwrap_or(self.settings.default_port);

        if account.trim().is_empty() {
            self.set_notice(Severity::Warning, "没有账号，无法登录");
            self.push_log(Level::Err, "没有账号，无法登录");
            cx.notify();
            return;
        }
        if password.is_empty() {
            self.set_notice(Severity::Warning, "没有可用的密码（DPAPI 解密为空），无法登录");
            self.push_log(Level::Err, "没有可用的密码（DPAPI 解密为空），无法登录");
            cx.notify();
            return;
        }

        self.busy = Some(Busy::Login { auto });
        self.notice = None;
        self.push_log(
            Level::Info,
            &format!(
                "提交登录：账号 {}，出口 {}，端口 {}",
                account,
                operator_name(operator),
                port
            ),
        );
        cx.notify();

        cx.spawn(async move |this, cx| {
            let outcome = cx
                .background_executor()
                .spawn(async move { Portal::new().login(port, &account, operator, &password) })
                .await;
            let _ = this.update(cx, |this, cx| {
                this.apply_login(outcome, auto);
                cx.notify();
            });
        })
        .detach();
    }

    fn apply_login(&mut self, outcome: LoginOutcome, auto: bool) {
        self.busy = None;
        self.last_checked = Some(now_time());
        self.next_check_at = Some(
            Instant::now()
                + Duration::from_secs(self.settings.check_interval_seconds.max(5)),
        );
        match outcome {
            LoginOutcome::Success {
                already_online,
                info,
            } => {
                self.auto_failures = 0;
                self.status = UiStatus::Online(info);
                if already_online {
                    self.push_log(Level::Ok, "门户显示本机已在线，没有重复提交账号密码");
                } else {
                    self.push_log(Level::Ok, "登录成功：已连接校园网");
                }
            }
            LoginOutcome::NeedCaptcha(msg) => {
                self.auto_failures = 3;
                self.push_log(Level::Warn, &format!("{msg}；自动重连已暂停，等待手动处理"));
                self.set_notice(Severity::Warning, format!("{msg}，实验版暂未提供验证码输入界面"));
                self.status = UiStatus::NeedCaptcha(msg);
            }
            LoginOutcome::Failed(msg) => {
                if auto {
                    self.auto_failures += 1;
                }
                self.push_log(
                    Level::Err,
                    &format!("登录失败：{msg}（连续失败 {} 次）", self.auto_failures),
                );
                self.status = UiStatus::LoginFailed(msg);
            }
        }
        self.last_logged_key = self.status.key();
    }

    fn manual_probe(&mut self, cx: &mut Context<Self>) {
        if self.busy.is_some() {
            return;
        }
        self.busy = Some(Busy::Probe);
        self.close_menus();
        self.push_log(Level::Info, "手动重新检测网络状态…");
        cx.notify();
        let fallback = self.port.unwrap_or(self.settings.default_port);
        cx.spawn(async move |this, cx| {
            let outcome = cx
                .background_executor()
                .spawn(async move { run_probe(fallback) })
                .await;
            let _ = this.update(cx, |this, cx| {
                this.busy = None;
                this.apply_probe(outcome, cx);
                cx.notify();
            });
        })
        .detach();
    }

    fn toggle_auto_reconnect(&mut self, cx: &mut Context<Self>) {
        self.settings.auto_reconnect = !self.settings.auto_reconnect;
        if self.settings.auto_reconnect {
            self.auto_failures = 0;
            self.last_auto_login = None;
        }
        let state = if self.settings.auto_reconnect { "开启" } else { "关闭" };
        self.push_log(Level::Info, &format!("掉线自动重连已{state}（仅本次运行，不写回 settings.json）"));
        self.notice = None;
        cx.notify();
    }

    fn reload_config(&mut self, cx: &mut Context<Self>) {
        self.close_menus();
        match config::load_settings() {
            Ok(s) => {
                self.settings.check_interval_seconds = s.check_interval_seconds;
                self.settings.default_port = s.default_port;
                self.settings.operator = s.operator;
                self.settings.account = s.account;
                self.settings.auto_reconnect = s.auto_reconnect;
                self.settings_error = None;
                self.push_log(Level::Ok, "已重新读取 settings.json");
                self.set_notice(Severity::Success, "已重新读取配置");
            }
            Err(e) => self.push_log(Level::Err, &e),
        }
        match config::load_password() {
            Ok(p) => {
                let len = p.chars().count();
                self.password = p;
                self.auto_failures = 0;
                self.last_auto_login = None;
                if len == 0 {
                    self.push_log(Level::Warn, "secrets.json 里没有全局密码");
                } else {
                    self.push_log(Level::Ok, &format!("已重新解密凭据（{len} 位）"));
                }
            }
            Err(e) => self.push_log(Level::Err, &e),
        }
        cx.notify();
    }

    fn not_implemented(&mut self, what: &str, cx: &mut Context<Self>) {
        self.set_notice(
            Severity::Info,
            format!("实验版暂未接入「{what}」；这里只做原版 WinUI 界面的还原演示。"),
        );
        cx.notify();
    }

    fn state_view(&self) -> StateView {
        if let Some(busy) = self.busy {
            return match busy {
                Busy::Login { .. } => StateView {
                    title: "正在认证",
                    subtitle: "正在向认证服务器提交账号信息…".into(),
                    glyph: "\u{E895}",
                    tone: ACCENT,
                    halo: 0.10,
                    busy: true,
                    online: false,
                },
                Busy::Probe => StateView {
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
        let portal_down = matches!(self.status, UiStatus::Unreachable(_));
        match &self.status {
            UiStatus::Starting => StateView {
                title: "准备就绪",
                subtitle: "正在读取本机状态…".into(),
                glyph: "\u{E7E8}",
                tone: NEUTRAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
            UiStatus::Online(_) => StateView {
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
            UiStatus::Offline if portal_down => StateView {
                title: "未接入校园网",
                subtitle: "请先连接校园 Wi-Fi 或网线".into(),
                glyph: "\u{E774}",
                tone: NEUTRAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
            UiStatus::Offline => StateView {
                title: "未连接",
                subtitle: "点下面的按钮登录校园网".into(),
                glyph: "\u{E7BA}",
                tone: CAUTION,
                halo: 0.10,
                busy: false,
                online: false,
            },
            UiStatus::Unreachable(_) => StateView {
                title: "未接入校园网",
                subtitle: "请先连接校园 Wi-Fi 或网线".into(),
                glyph: "\u{E774}",
                tone: NEUTRAL,
                halo: 0.10,
                busy: false,
                online: false,
            },
            UiStatus::NeedCaptcha(_) => StateView {
                title: "正在认证",
                subtitle: "需要输入图片验证码才能继续".into(),
                glyph: "\u{E8D7}",
                tone: CAUTION,
                halo: 0.10,
                busy: false,
                online: false,
            },
            UiStatus::LoginFailed(msg) => StateView {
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
        if let UiStatus::Online(info) = &self.status
            && let Some(acc) = info.account.as_deref()
            && !acc.trim().is_empty()
        {
            return short_account(acc);
        }
        if self.settings.account.trim().is_empty() {
            "未设置".to_string()
        } else {
            short_account(&self.settings.account)
        }
    }

    fn display_operator(&self) -> &'static str {
        if let UiStatus::Online(info) = &self.status
            && let Some(acc) = info.account.as_deref()
        {
            let op = operator_from_account(acc, self.settings.operator);
            return operator_name(op);
        }
        operator_name(self.settings.operator)
    }

    fn countdown_text(&self) -> String {
        match self.next_check_at {
            Some(t) => {
                let now = Instant::now();
                let secs = if t > now {
                    (t - now).as_secs_f64().ceil() as u64
                } else {
                    1
                };
                format!("{} 秒后", secs.max(1))
            }
            None => "—".to_string(),
        }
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
            .rounded(px(4.))
            .text_size(px(14.))
            .font_weight(FontWeight::MEDIUM)
            .bg(rgb(if enabled { ACCENT } else { 0xBFD5EA }))
            .text_color(rgb(0xFFFFFF))
            .child(icon(glyph, 12., 0xFFFFFF))
            .child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(rgb(ACCENT_HOVER)))
                .on_click(handler)
        } else {
            base
        }
    }

    fn small_button(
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
            .px(px(10.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .bg(rgb(CONTROL_BG))
            .border_1()
            .border_color(rgb(CONTROL_BORDER))
            .text_size(px(12.))
            .text_color(rgb(if enabled { TEXT } else { TEXT_3 }))
            .child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(rgb(0xF3F3F3)))
                .on_click(handler)
        } else {
            base.opacity(0.6)
        }
    }

    fn toggle(
        &self,
        id: &'static str,
        checked: bool,
        enabled: bool,
        handler: impl Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    ) -> Stateful<Div> {
        let base = div()
            .id(id)
            .flex_none()
            .w(px(40.))
            .h(px(20.))
            .rounded_full()
            .flex()
            .items_center()
            .px(px(3.))
            .when(checked, |el| el.bg(rgb(ACCENT)).justify_end())
            .when(!checked, |el| {
                el.bg(rgb(0xFAFAFA))
                    .border_1()
                    .border_color(rgb(if enabled { 0x8A8A8A } else { 0xB8B8B8 }))
                    .justify_start()
            })
            .child(
                div()
                    .size(px(if checked { 14. } else { 12. }))
                    .rounded_full()
                    .bg(rgb(if checked {
                        0xFFFFFF
                    } else if enabled {
                        0x5C5C5C
                    } else {
                        0xA6A6A6
                    })),
            );
        if enabled {
            base.cursor_pointer().on_click(handler)
        } else {
            base.opacity(0.65)
        }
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
                .hover(|s| s.bg(rgb(0xF3F3F3)))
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
            .bg(rgb(0xFCFCFC))
            .border_1()
            .border_color(rgb(0xE5E5E5))
            .rounded(px(8.))
            .shadow(vec![
                BoxShadow::new(px(0.), px(8.), gpui::black().opacity(0.16)).blur_radius(px(24.))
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
                .hover(|s| s.bg(rgb(0xE9E9E9)))
                .child(icon(glyph, 10., TEXT))
        };
        div()
            .h(px(32.))
            .flex_none()
            .w_full()
            .flex()
            .items_center()
            .bg(rgb(BG))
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
                this.page = page;
                this.nav_open = false;
                this.close_menus();
                this.notice = None;
                cx.notify();
            }))
            .child(
                div()
                    .w(px(40.))
                    .h(px(32.))
                    .rounded(px(4.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .when(selected, |el| el.bg(rgb(0xEAEAEA)))
                    .hover(|s| s.bg(rgb(0xEAEAEA)))
                    .child(icon(glyph, 16., if selected { TEXT } else { 0x2E2E2E })),
            );
        if selected {
            item = item.child(
                div()
                    .absolute()
                    .left(px(3.))
                    .top(px(10.))
                    .w(px(3.))
                    .h(px(16.))
                    .rounded_full()
                    .bg(rgb(ACCENT)),
            );
        }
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
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.nav_open = !this.nav_open;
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
                    .rounded(px(4.))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(0xEDEDED)))
                    .when(selected, |el| el.bg(rgb(0xEAEAEA)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.page = page;
                        this.nav_open = false;
                        this.close_menus();
                        this.notice = None;
                        cx.notify();
                    }))
                    .child(icon(glyph, 16., TEXT))
                    .child(div().text_size(px(14.)).text_color(rgb(TEXT)).child(label))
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

    fn render_infobar(&self, notice: &Notice, cx: &mut Context<Self>) -> Div {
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
            .bg(rgb(bg))
            .border_1()
            .border_color(rgb(border))
            .rounded(px(4.))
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
    }

    // ────────────────────────── 页面：主页 ──────────────────────────

    fn render_status_card(&self, cx: &mut Context<Self>) -> Div {
        let view = self.state_view();
        let account = self.display_account();
        let operator = self.display_operator();

        let halo = if view.busy {
            div()
                .size(px(44.))
                .flex_none()
                .flex()
                .items_center()
                .justify_center()
                .child(icon(view.glyph, 22., view.tone))
        } else {
            div()
                .size(px(44.))
                .flex_none()
                .rounded_full()
                .flex()
                .items_center()
                .justify_center()
                .bg(rgb(view.tone).opacity(view.halo))
                .child(icon(view.glyph, 18., view.tone))
        };

        let mut body = card()
            .mb(px(24.))
            .p(px(16.))
            .flex()
            .flex_col()
            .child(
                div()
                    .flex()
                    .items_start()
                    .gap(px(14.))
                    .child(halo)
                    .child(
                        div()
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
                            ),
                    ),
            );

        // 当前账号 / 出口
        body = body.child(
            div()
                .mt(px(16.))
                .flex()
                .gap(px(16.))
                .child(meta_cell("当前账号", account))
                .child(meta_cell("出口", operator.to_string())),
        );

        // 本机 IP / 已连接时长 / 下次检查（只在已连接时出现）
        if view.online
            && let UiStatus::Online(info) = &self.status
        {
            let ip_cell = match info.ip.as_deref().filter(|s| !s.is_empty()) {
                Some(ip) => meta_cell("本机 IP", ip.to_string()),
                None => div().flex_1(),
            };
            let duration_cell = match info.login_time.as_deref().and_then(duration_text) {
                Some(d) => meta_cell("已连接时长", d),
                None => div().flex_1(),
            };
            body = body.child(
                div()
                    .mt(px(16.))
                    .flex()
                    .gap(px(16.))
                    .child(ip_cell)
                    .child(duration_cell)
                    .child(meta_cell("下次检查", self.countdown_text())),
            );
        }

        // 主操作按钮 + 更多
        let busy = self.busy.is_some();
        let portal_down = matches!(self.status, UiStatus::Unreachable(_));
        let (label, glyph) = if matches!(self.busy, Some(Busy::Login { .. })) {
            ("正在认证…", "\u{E895}")
        } else if portal_down {
            ("重新检测", "\u{E72C}")
        } else if matches!(self.status, UiStatus::Online(_)) {
            ("重新登录", "\u{E72C}")
        } else {
            ("立即连接", "\u{E7E8}")
        };

        let mut more_wrap = div().relative().flex_none().size(px(32.));
        let more_btn = div()
            .id("more-btn")
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .bg(rgb(CONTROL_BG))
            .border_1()
            .border_color(rgb(CONTROL_BORDER))
            .text_color(rgb(TEXT))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(0xF3F3F3)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.more_open = !this.more_open;
                this.operator_open = false;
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
            !busy,
            cx.listener(|this, _, _, cx| this.on_main_click(cx)),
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

    fn render_more_menu(&self, cx: &mut Context<Self>) -> Div {
        self.menu_panel()
            .w(px(204.))
            .child(self.menu_item(
                "more-refresh",
                Some("\u{E72C}"),
                "刷新状态",
                true,
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.manual_probe(cx);
                }),
            ))
            .child(self.menu_item(
                "more-switch-outlet",
                None,
                "切换出口运营商",
                true,
                cx.listener(|this, _, _, cx| {
                    let next = (this.settings.operator + 1) % 4;
                    this.settings.operator = next;
                    this.close_menus();
                    this.push_log(
                        Level::Info,
                        &format!("切换出口为 {}（仅本次运行）", operator_name(next)),
                    );
                    cx.notify();
                }),
            ))
            .child(self.menu_item(
                "more-reload",
                None,
                "重新读取配置",
                true,
                cx.listener(|this, _, _, cx| this.reload_config(cx)),
            ))
            .child(div().my(px(4.)).h(px(1.)).bg(rgb(DIVIDER)))
            .child(self.menu_item(
                "more-disconnect",
                None,
                "断开本机连接",
                true,
                cx.listener(|this, _, _, cx| {
                    this.close_menus();
                    this.not_implemented("断开本机连接", cx);
                }),
            ))
    }

    fn render_operator_menu(&self, width: f32, cx: &mut Context<Self>) -> Div {
        let mut menu = self.menu_panel().w(px(width));
        for idx in 0..4u8 {
            let id: &'static str = match idx {
                0 => "op-0",
                1 => "op-1",
                2 => "op-2",
                _ => "op-3",
            };
            let selected = self.settings.operator == idx;
            menu = menu.child(
                div()
                    .id(id)
                    .h(px(32.))
                    .px(px(10.))
                    .flex()
                    .items_center()
                    .rounded(px(4.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .when(selected, |el| el.bg(rgb(0xF0F0F0)))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(0xF3F3F3)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.settings.operator = idx;
                        this.close_menus();
                        this.push_log(
                            Level::Info,
                            &format!("切换出口为 {}（仅本次运行）", operator_name(idx)),
                        );
                        cx.notify();
                    }))
                    .child(operator_name(idx)),
            );
        }
        menu
    }

    fn render_quick_settings(&self, cx: &mut Context<Self>) -> Div {
        let account_desc = if self.settings.account.trim().is_empty() {
            "还没填学号".to_string()
        } else {
            short_account(&self.settings.account)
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
                cx.listener(|this, _, _, cx| {
                    this.page = Page::Settings;
                    this.notice = None;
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
            .rounded(px(4.))
            .bg(rgb(CONTROL_BG))
            .border_1()
            .border_color(rgb(CONTROL_BORDER))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(0xF9F9F9)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.more_open = false;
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
        if self.operator_open {
            combo_wrap = combo_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(self.render_operator_menu(132., cx)),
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
                None,
                false,
                cx.listener(|this, _, _, cx| this.not_implemented("开机自动启动", cx)),
            ))
            .child(self.toggle_card(
                "quick-reconnect",
                "\u{E895}",
                "掉线自动重连",
                None,
                self.settings.auto_reconnect,
                cx.listener(|this, _, _, cx| this.toggle_auto_reconnect(cx)),
            ))
    }

    fn render_devices(&self, cx: &mut Context<Self>) -> Div {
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
            .hover(|s| s.bg(rgb(0xFAFAFA)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_devices = !this.show_devices;
                cx.notify();
            }))
            .child(icon("\u{E977}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .truncate()
                    .child("在线设备：尚未读取"),
            )
            .child(self.small_button(
                "devices-refresh",
                "刷新",
                true,
                cx.listener(|this, _, _, cx| {
                    cx.stop_propagation();
                    this.not_implemented("在线设备查询", cx);
                }),
            ))
            .child(icon(
                if self.show_devices { "\u{E70E}" } else { "\u{E70D}" },
                12.,
                TEXT_2,
            ));

        let mut el = card().w_full().mb(px(24.)).flex().flex_col().child(header);
        if self.show_devices {
            el = el.child(
                div()
                    .w_full()
                    .px(px(16.))
                    .pb(px(10.))
                    .pt(px(8.))
                    .border_t_1()
                    .border_color(rgb(DIVIDER))
                    .text_size(px(12.))
                    .line_height(px(18.))
                    .text_color(rgb(TEXT_2))
                    .child("实验版尚未接入在线设备查询。原版在这里列出当前账号的在线设备，并支持把其他设备下线。"),
            );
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
            .hover(|s| s.bg(rgb(0xFAFAFA)))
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
            let mut body = div()
                .w_full()
                .px(px(16.))
                .pb(px(8.))
                .border_t_1()
                .border_color(rgb(DIVIDER))
                .flex()
                .flex_col()
                .gap(px(6.))
                .child(
                    div()
                        .flex()
                        .justify_end()
                        .gap(px(12.))
                        .pt(px(8.))
                        .child(self.inline_link(
                            "logs-copy",
                            "复制",
                            cx.listener(move |this, _, _, cx| {
                                cx.write_to_clipboard(ClipboardItem::new_string(
                                    copy_text.clone(),
                                ));
                                this.push_log(Level::Info, "日志已复制到剪贴板");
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
                        .child("掉线、重连、失败会记录在这里"),
                );
            } else {
                let mut list = div()
                    .id("log-list")
                    .w_full()
                    .max_h(px(200.))
                    .overflow_y_scroll()
                    .flex()
                    .flex_col();
                for entry in self.logs.iter().take(12) {
                    let time = entry.time.chars().take(5).collect::<String>();
                    let time_color = match entry.level {
                        Level::Info => TEXT_3,
                        Level::Ok => SUCCESS,
                        Level::Warn => CAUTION,
                        Level::Err => CRITICAL,
                    };
                    list = list.child(
                        div()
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
                            ),
                    );
                }
                body = body.child(list);
            }
            el = el.child(body);
        }
        el
    }

    fn render_home(&self, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root.child(self.render_status_card(cx))
            .child(self.render_quick_settings(cx))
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
            .rounded(px(4.))
            .bg(rgb(CONTROL_BG))
            .border_1()
            .border_color(rgb(CONTROL_BORDER))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(0xF9F9F9)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.more_open = false;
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
        if self.operator_open {
            wrap = wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(self.render_operator_menu(240., cx)),
                )
                .priority(1),
            );
        }
        wrap
    }

    fn readonly_field_card(
        &self,
        id: &'static str,
        glyph: &'static str,
        title: &'static str,
        desc: Option<&'static str>,
        field: Div,
        cx: &mut Context<Self>,
    ) -> Div {
        let mut col = div()
            .flex_1()
            .min_w(px(96.))
            .flex()
            .flex_col()
            .gap(px(2.))
            .child(div().text_size(px(14.)).text_color(rgb(TEXT)).child(title));
        if let Some(d) = desc {
            col = col.child(div().text_size(px(12.)).text_color(rgb(TEXT_2)).child(d));
        }
        let _ = id;
        settings_card()
            .mb(px(4.))
            .child(icon(glyph, 20., TEXT_2))
            .child(col)
            .child(
                field
                    .id(id)
                    .cursor_pointer()
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.not_implemented("修改账号与密码", cx);
                    })),
            )
    }

    fn render_settings(&self, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("设置"));
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root = root.child(group_header("账号与出口", true));

        let account_text = if self.settings.account.trim().is_empty() {
            "学号".to_string()
        } else {
            self.settings.account.clone()
        };
        root = root.child(self.readonly_field_card(
            "set-account",
            "\u{E77B}",
            "学号",
            None,
            field_box(account_text, self.settings.account.trim().is_empty()),
            cx,
        ));

        let pwd_text = if self.password.is_empty() {
            "密码".to_string()
        } else {
            "•".repeat(self.password.chars().count().min(16))
        };
        root = root.child(self.readonly_field_card(
            "set-password",
            "\u{E72E}",
            "密码",
            Some("仅保存在本机"),
            field_box(pwd_text, self.password.is_empty()),
            cx,
        ));

        root = root.child(
            settings_card()
                .mb(px(4.))
                .child(icon("\u{E774}", 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(96.))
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
                None,
                self.settings.auto_reconnect,
                cx.listener(|this, _, _, cx| this.toggle_auto_reconnect(cx)),
            )
            .mb(px(4.)),
        );
        root = root
            .child(
                self.toggle_card(
                    "set-autostart",
                    "\u{E7E8}",
                    "开机自动启动",
                    None,
                    false,
                    cx.listener(|this, _, _, cx| this.not_implemented("开机自动启动", cx)),
                )
                .mb(px(4.)),
            )
            .child(
                self.toggle_card(
                    "set-lockscreen",
                    "\u{E72E}",
                    "锁屏时保持在线",
                    None,
                    false,
                    cx.listener(|this, _, _, cx| this.not_implemented("锁屏时保持在线", cx)),
                )
                .mb(px(4.)),
            )
            .child(self.toggle_card(
                "set-tray",
                "\u{E73F}",
                "关闭窗口时最小化到托盘",
                None,
                false,
                cx.listener(|this, _, _, cx| this.not_implemented("关闭窗口时最小化到托盘", cx)),
            ));
        root
    }

    // ────────────────────────── 页面：高级设置 ──────────────────────────

    fn render_advanced(&self, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("高级设置"));
        if let Some(notice) = &self.notice {
            root = root.child(self.render_infobar(notice, cx));
        }
        root = root.child(group_header("连接", true));

        let fraction = ((self.settings.check_interval_seconds.clamp(5, 300) - 5) as f32) / 295.0;
        let interval_card = card()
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
                    .child(div().text_size(px(14.)).text_color(rgb(TEXT)).child("在线检查间隔"))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(12.))
                            .child(slider(fraction))
                            .child(
                                div()
                                    .flex_none()
                                    .text_size(px(14.))
                                    .text_color(rgb(TEXT))
                                    .child(format!("{} 秒", self.settings.check_interval_seconds)),
                            ),
                    ),
            );
        root = root.child(interval_card);

        root = root
            .child(
                self.toggle_card(
                    "adv-scheduled",
                    "\u{E823}",
                    "定时重新认证",
                    Some("按固定间隔重新登录，期间可能短暂断网"),
                    false,
                    cx.listener(|this, _, _, cx| this.not_implemented("定时重新认证", cx)),
                )
                .mb(px(4.)),
            )
            .child(group_header("同时在线设备", false))
            .child(
                self.toggle_card(
                    "adv-guard",
                    "\u{E977}",
                    "同时在线设备监测",
                    Some("设备超限且连续三轮网络不通时重新登录"),
                    false,
                    cx.listener(|this, _, _, cx| this.not_implemented("同时在线设备监测", cx)),
                )
                .mb(px(4.)),
            )
            .child(
                self.toggle_card(
                    "adv-wifi-failover",
                    "\u{E701}",
                    "断网自动换 Wi-Fi",
                    Some("连续多轮外网不可达时先重登当前 Wi-Fi，无效再按规则顺序切换"),
                    false,
                    cx.listener(|this, _, _, cx| this.not_implemented("断网自动换 Wi-Fi", cx)),
                )
                .mb(px(4.)),
            )
            .child(
                settings_card()
                    .id("adv-probe")
                    .mb(px(4.))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(0xFAFAFA)))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.not_implemented("网络连通性检测设置", cx)
                    }))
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
                                    .child("网络连通性检测"),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_2))
                                    .child("同时用于设备监测与断网自动换 Wi-Fi"),
                            ),
                    )
                    .child(icon("\u{E70D}", 12., TEXT_2)),
            )
            .child(
                div()
                    .mt(px(12.))
                    .px(px(2.))
                    .text_size(px(12.))
                    .line_height(px(18.))
                    .text_color(rgb(TEXT_2))
                    .child("实验版只还原了高级设置的主要界面；规则编辑、Wi-Fi 切换等完整能力仍由原版 WinUI 承担。"),
            );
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
                                .child("版本 0.1.0 · Rust + GPUI 实验版"),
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
                settings_card().child(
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

    fn render_page(&self, cx: &mut Context<Self>) -> Stateful<Div> {
        let mut scroll = div()
            .id("page-scroll")
            .size_full()
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .items_center()
            .px(px(16.))
            .pt(px(12.))
            .pb(px(16.));
        scroll = match self.page {
            Page::Home => scroll.child(self.render_home(cx)),
            Page::Settings => scroll.child(self.render_settings(cx)),
            Page::Advanced => scroll.child(self.render_advanced(cx)),
            Page::About => scroll.child(self.render_about(cx)),
        };
        scroll
    }
}

impl Render for AppView {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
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
                        .bg(rgb(PANE))
                        .border_1()
                        .border_color(rgb(PANE_BORDER))
                        .rounded_tl(px(8.))
                        .overflow_hidden()
                        .child(self.render_page(cx)),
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
                        ),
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
                        .bg(rgb(0xFCFCFC))
                        .border_r_1()
                        .border_color(rgb(PANE_BORDER))
                        .shadow(vec![
                            BoxShadow::new(px(4.), px(0.), gpui::black().opacity(0.10))
                                .blur_radius(px(16.))
                        ])
                        .child(self.render_nav_pane(cx)),
                );
        }

        div()
            .id("root")
            .font_family(FONT)
            .text_size(px(14.))
            .text_color(rgb(TEXT))
            .bg(rgb(BG))
            .size_full()
            .flex()
            .flex_col()
            .child(self.render_titlebar())
            .child(body)
    }
}
