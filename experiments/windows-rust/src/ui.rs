//! GPUI 界面：一个窗口、状态卡、操作按钮、信息卡、运行日志。
//! 网络和 Wi-Fi 读取放在后台执行器上，不阻塞 UI 线程。

use std::collections::VecDeque;
use std::time::{Duration, Instant};

use gpui::prelude::*;
use gpui::{
    ClickEvent, Context, Div, FontWeight, Stateful, Window, div, px, rgb,
};

use crate::config::{self, Settings};
use crate::portal::{LoginOutcome, OnlineInfo, Portal, ProbeResult};
use crate::wifi;

const BG: u32 = 0xF3F3F3;
const CARD: u32 = 0xFFFFFF;
const CARD_BORDER: u32 = 0xE1E1E1;
const TEXT: u32 = 0x1B1B1B;
const TEXT_2: u32 = 0x5C5C5C;
const TEXT_3: u32 = 0x8A8A8A;
const ACCENT: u32 = 0x0F6CBD;
const ACCENT_HOVER: u32 = 0x115EA3;
const ACCENT_SOFT: u32 = 0xE8F1FB;
const SUCCESS: u32 = 0x0F7B0F;
const WARN: u32 = 0x9D5D00;
const ERROR: u32 = 0xC42B1C;

const FONT: &str = "Microsoft YaHei UI";

#[derive(Clone, Copy, PartialEq, Eq)]
enum Level {
    Info,
    Ok,
    Warn,
    Err,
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
    fn tone(&self) -> u32 {
        match self {
            UiStatus::Starting => TEXT_3,
            UiStatus::Online(_) => SUCCESS,
            UiStatus::Offline => WARN,
            UiStatus::Unreachable(_) => ERROR,
            UiStatus::NeedCaptcha(_) => WARN,
            UiStatus::LoginFailed(_) => ERROR,
        }
    }

    fn title(&self) -> &'static str {
        match self {
            UiStatus::Starting => "正在检测…",
            UiStatus::Online(_) => "已在线",
            UiStatus::Offline => "未认证",
            UiStatus::Unreachable(_) => "不在校园网",
            UiStatus::NeedCaptcha(_) => "需要图片验证码",
            UiStatus::LoginFailed(_) => "登录失败",
        }
    }

    fn detail(&self) -> String {
        match self {
            UiStatus::Starting => "正在探测门户地址与登录状态".to_string(),
            UiStatus::Online(info) => {
                let mut parts = Vec::new();
                if let Some(acc) = &info.account {
                    parts.push(format!("账号 {acc}"));
                }
                if let Some(ip) = &info.ip {
                    parts.push(format!("IP {ip}"));
                }
                if let Some(t) = &info.login_time {
                    parts.push(format!("登录时间 {t}"));
                }
                if parts.is_empty() {
                    "门户显示本机已认证".to_string()
                } else {
                    parts.join(" · ")
                }
            }
            UiStatus::Offline => "门户可达，但本机还没登录。点「立即登录」提交保存的账号密码。".to_string(),
            UiStatus::Unreachable(e) => e.clone(),
            UiStatus::NeedCaptcha(msg) => msg.clone(),
            UiStatus::LoginFailed(msg) => msg.clone(),
        }
    }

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

pub struct AppView {
    settings: Settings,
    settings_error: Option<String>,
    password: String,
    password_error: Option<String>,
    ssid: Option<String>,
    port: Option<u16>,
    status: UiStatus,
    busy: Option<&'static str>,
    last_checked: Option<String>,
    logs: VecDeque<LogEntry>,
    last_logged_key: String,
    last_auto_login: Option<Instant>,
    auto_failures: u32,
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
            logs: VecDeque::new(),
            last_logged_key: String::new(),
            last_auto_login: None,
            auto_failures: 0,
        };

        if let Some(err) = view.settings_error.clone() {
            view.push_log(Level::Err, &err);
        } else {
            view.push_log(
                Level::Info,
                &format!(
                    "已读取 Windows 版设置：账号 {}，出口 {}，巡检间隔 {} 秒",
                    if view.settings.account.is_empty() { "（空）" } else { &view.settings.account },
                    view.settings.operator_label(),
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
                UiStatus::Online(_) => (Level::Ok, format!("状态：已在线（{}）", self.status.detail())),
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

    fn start_login(&mut self, cx: &mut Context<Self>, auto: bool) {
        if self.busy.is_some() {
            return;
        }
        let account = self.settings.account.clone();
        let operator = self.settings.operator;
        let password = self.password.clone();
        let port = self.port.unwrap_or(self.settings.default_port);

        if account.trim().is_empty() {
            self.push_log(Level::Err, "没有账号，无法登录");
            return;
        }
        if password.is_empty() {
            self.push_log(Level::Err, "没有可用的密码（DPAPI 解密为空），无法登录");
            return;
        }

        self.busy = Some(if auto { "正在自动重连" } else { "正在登录" });
        self.push_log(
            Level::Info,
            &format!(
                "提交登录：账号 {}，出口 {}，端口 {}",
                account,
                self.settings.operator_label(),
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
                    let detail = self.status.detail();
                    self.push_log(Level::Ok, &format!("登录成功：{detail}"));
                }
            }
            LoginOutcome::NeedCaptcha(msg) => {
                self.auto_failures = 3;
                self.push_log(Level::Warn, &format!("{msg}；自动重连已暂停，等待手动处理"));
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
        self.busy = Some("正在检测");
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

    fn reload_config(&mut self, cx: &mut Context<Self>) {
        match config::load_settings() {
            Ok(s) => {
                self.settings = s;
                self.settings_error = None;
                self.push_log(
                    Level::Ok,
                    &format!(
                        "已重新读取 settings.json：账号 {}，出口 {}",
                        if self.settings.account.is_empty() { "（空）" } else { &self.settings.account },
                        self.settings.operator_label()
                    ),
                );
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

    fn render_header(&self) -> impl IntoElement {
        div()
            .flex()
            .items_center()
            .justify_between()
            .px(px(22.))
            .py(px(16.))
            .bg(rgb(CARD))
            .border_b_1()
            .border_color(rgb(CARD_BORDER))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .child(
                        div()
                            .size(px(38.))
                            .rounded(px(9.))
                            .bg(rgb(ACCENT))
                            .flex()
                            .items_center()
                            .justify_center()
                            .text_color(rgb(0xFFFFFF))
                            .font_weight(FontWeight::BOLD)
                            .text_size(px(18.))
                            .child("网"),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(
                                div()
                                    .text_size(px(17.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child("SNNU 校园网助手"),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_2))
                                    .child("陕西师范大学校园网自动登录"),
                            ),
                    ),
            )
            .child(
                div()
                    .px(px(10.))
                    .py(px(4.))
                    .rounded(px(999.))
                    .bg(rgb(ACCENT_SOFT))
                    .text_color(rgb(ACCENT))
                    .text_size(px(11.5))
                    .font_weight(FontWeight::MEDIUM)
                    .child("Rust · GPUI 实验版"),
            )
    }

    fn render_status_card(&self) -> impl IntoElement {
        let tone = self.status.tone();
        let title = self.status.title();
        let detail = self.status.detail();
        let checked = self
            .last_checked
            .clone()
            .unwrap_or_else(|| "—".to_string());

        div()
            .flex()
            .flex_col()
            .gap(px(12.))
            .p(px(20.))
            .bg(rgb(CARD))
            .border_1()
            .border_color(rgb(CARD_BORDER))
            .rounded(px(12.))
            .child(
                div()
                    .flex()
                    .items_start()
                    .gap(px(14.))
                    .child(
                        div()
                            .mt(px(7.))
                            .size(px(14.))
                            .rounded_full()
                            .bg(rgb(tone)),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(7.))
                            .flex_1()
                            .child(
                                div()
                                    .flex()
                                    .items_center()
                                    .gap(px(10.))
                                    .child(
                                        div()
                                            .text_size(px(25.))
                                            .font_weight(FontWeight::SEMIBOLD)
                                            .text_color(rgb(tone))
                                            .child(title),
                                    ),
                            )
                            .child(
                                div()
                                    .text_size(px(13.5))
                                    .text_color(rgb(TEXT_2))
                                    .child(detail),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(TEXT_3))
                                    .child(format!("上次检测：{checked}")),
                            ),
                    ),
            )
            .when_some(self.busy, |el, label| {
                el.child(
                    div()
                        .text_size(px(12.5))
                        .text_color(rgb(ACCENT))
                        .child(format!("{label}…")),
                )
            })
    }

    fn kv_row(label: &'static str, value: String) -> impl IntoElement {
        div()
            .flex()
            .items_start()
            .gap(px(12.))
            .child(
                div()
                    .w(px(92.))
                    .flex_shrink_0()
                    .text_size(px(13.))
                    .text_color(rgb(TEXT_2))
                    .child(label),
            )
            .child(
                div()
                    .flex_1()
                    .text_size(px(13.))
                    .text_color(rgb(TEXT))
                    .child(value),
            )
    }

    fn render_info_card(&self) -> impl IntoElement {
        let ssid = match &self.ssid {
            Some(s) => s.clone(),
            None => "未连接无线网络".to_string(),
        };
        let port = match self.port {
            Some(p) => format!("{p}（由门户根跳转分配）"),
            None => "自动发现中…".to_string(),
        };
        let account = if self.settings.account.trim().is_empty() {
            "未设置".to_string()
        } else {
            format!("{} · 出口 {}", self.settings.account, self.settings.operator_label())
        };
        let credential = if self.password_error.is_some() {
            "读取失败".to_string()
        } else if self.password.is_empty() {
            "未找到已保存的密码".to_string()
        } else {
            format!(
                "已从 Windows 版 DPAPI 凭据解密（{} 位，不显示）",
                self.password.chars().count()
            )
        };
        let interval = format!(
            "每 {} 秒（读取自 settings.json）",
            self.settings.check_interval_seconds
        );

        div()
            .flex()
            .flex_col()
            .gap(px(11.))
            .p(px(18.))
            .bg(rgb(CARD))
            .border_1()
            .border_color(rgb(CARD_BORDER))
            .rounded(px(12.))
            .child(Self::kv_row("当前 Wi-Fi", ssid))
            .child(Self::kv_row("门户端口", port))
            .child(Self::kv_row("账号 / 出口", account))
            .child(Self::kv_row("凭据", credential))
            .child(Self::kv_row("巡检间隔", interval))
            .child(Self::kv_row(
                "自动重连",
                if self.settings.auto_reconnect {
                    "开启（未认证且门户可达时尝试）".to_string()
                } else {
                    "关闭".to_string()
                },
            ))
    }

    fn action_button<F>(
        &self,
        id: &'static str,
        label: &'static str,
        primary: bool,
        enabled: bool,
        handler: F,
    ) -> Stateful<Div>
    where
        F: Fn(&ClickEvent, &mut Window, &mut gpui::App) + 'static,
    {
        let base = div()
            .id(id)
            .h(px(36.))
            .px(px(16.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(6.))
            .border_1()
            .text_size(px(13.5))
            .font_weight(FontWeight::MEDIUM);

        let base = if primary {
            base.bg(rgb(if enabled { ACCENT } else { 0xA9C4DD }))
                .border_color(rgb(if enabled { ACCENT } else { 0xA9C4DD }))
                .text_color(rgb(0xFFFFFF))
        } else {
            base.bg(rgb(CARD))
                .border_color(rgb(if enabled { 0xCFCFCF } else { 0xE3E3E3 }))
                .text_color(rgb(if enabled { TEXT } else { TEXT_3 }))
        };

        if enabled {
            let base = if primary {
                base.hover(|s| s.bg(rgb(ACCENT_HOVER)))
            } else {
                base.hover(|s| s.bg(rgb(0xF0F0F0)))
            };
            base.cursor_pointer().on_click(handler).child(label)
        } else {
            base.opacity(0.75).child(label)
        }
    }

    fn render_actions(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let idle = self.busy.is_none();
        let mut row = div().flex().items_center().gap(px(10.)).child(self.action_button(
            "btn-login",
            "立即登录",
            true,
            idle,
            cx.listener(|this, _: &ClickEvent, _window, cx| this.start_login(cx, false)),
        ));
        row = row.child(self.action_button(
            "btn-probe",
            "重新检测",
            false,
            idle,
            cx.listener(|this, _: &ClickEvent, _window, cx| this.manual_probe(cx)),
        ));
        row = row.child(self.action_button(
            "btn-reload",
            "重载配置",
            false,
            idle,
            cx.listener(|this, _: &ClickEvent, _window, cx| this.reload_config(cx)),
        ));
        if let Some(label) = self.busy {
            row = row.child(
                div()
                    .ml_auto()
                    .text_size(px(12.5))
                    .text_color(rgb(ACCENT))
                    .child(format!("{label}…")),
            );
        }
        row
    }

    fn render_log_row(entry: &LogEntry) -> impl IntoElement {
        let (tag, color) = match entry.level {
            Level::Info => ("信息", TEXT_2),
            Level::Ok => ("成功", SUCCESS),
            Level::Warn => ("注意", WARN),
            Level::Err => ("失败", ERROR),
        };
        let text_color = if entry.level == Level::Err { ERROR } else { TEXT };
        div()
            .flex()
            .items_start()
            .gap(px(8.))
            .w_full()
            .child(
                div()
                    .flex_shrink_0()
                    .text_size(px(11.5))
                    .text_color(rgb(TEXT_3))
                    .child(entry.time.clone()),
            )
            .child(
                div()
                    .flex_shrink_0()
                    .w(px(32.))
                    .text_size(px(11.5))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(rgb(color))
                    .child(tag),
            )
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(12.5))
                    .text_color(rgb(text_color))
                    .child(entry.text.clone()),
            )
    }

    fn render_log_card(&self) -> impl IntoElement {
        div()
            .flex()
            .flex_col()
            .gap(px(8.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(
                        div()
                            .text_size(px(14.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .child("运行日志"),
                    )
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_3))
                            .child(format!("最新在上 · 共 {} 条", self.logs.len())),
                    ),
            )
            .child(
                div()
                    .id("log-list")
                    .flex()
                    .flex_col()
                    .gap(px(7.))
                    .p(px(13.))
                    .min_h(px(150.))
                    .max_h(px(260.))
                    .overflow_y_scroll()
                    .bg(rgb(CARD))
                    .border_1()
                    .border_color(rgb(CARD_BORDER))
                    .rounded(px(10.))
                    .children(self.logs.iter().map(Self::render_log_row)),
            )
    }
}

impl Render for AppView {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .id("root")
            .font_family(FONT)
            .text_size(px(14.))
            .text_color(rgb(TEXT))
            .bg(rgb(BG))
            .size_full()
            .flex()
            .flex_col()
            .child(self.render_header())
            .child(
                div()
                    .id("content")
                    .flex_1()
                    .overflow_y_scroll()
                    .flex()
                    .flex_col()
                    .gap(px(14.))
                    .p(px(20.))
                    .child(self.render_status_card())
                    .child(self.render_actions(cx))
                    .child(self.render_info_card())
                    .child(self.render_log_card()),
            )
    }
}
