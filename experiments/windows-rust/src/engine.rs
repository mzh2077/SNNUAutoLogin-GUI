//! 后台引擎：巡检、登录、验证码、自动重连、设备守卫、断网换 Wi-Fi、定时重认证、锁屏暂停。
//!
//! 独立线程运行，UI 通过 `Command` 发指令、通过 `Event` 收快照与日志；引擎本身不碰任何界面状态。

use std::sync::Arc;
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::config::{self, ConnectionRule, Settings};
use crate::netprobe;
use crate::platform;
use crate::portal::{
    DeviceListResult, LoginOutcome, OnlineDevice, OnlineInfo, PortalClient, ProbeResult,
};
use crate::wifi;

pub const APP_VERSION: &str = env!("CARGO_PKG_VERSION");

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Level {
    Info,
    Ok,
    Warn,
    Err,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Severity {
    Info,
    Success,
    Warning,
    Error,
}

#[derive(Clone, Debug, PartialEq)]
pub enum ConnState {
    Starting,
    Checking,
    Connecting,
    Online(OnlineInfo),
    Offline,
    CaptchaRequired(String),
    Failed(String),
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum BusyKind {
    Connecting,
    Checking,
}

#[derive(Clone, Debug)]
pub struct CaptchaView {
    pub id: u64,
    pub message: String,
    pub image: Option<Arc<Vec<u8>>>,
    pub image_error: Option<String>,
}

#[derive(Clone, Debug, Default)]
pub struct DevicesView {
    pub loaded: bool,
    pub loading: bool,
    pub error: Option<String>,
    pub devices: Vec<OnlineDevice>,
    pub frame_url: String,
    pub port: u16,
    pub fetched_at_ms: Option<u64>,
}

#[derive(Clone)]
pub struct Snapshot {
    pub state: ConnState,
    pub portal_down: bool,
    pub busy: Option<BusyKind>,
    #[allow(dead_code)]
    pub last_message: Option<String>,
    pub port: Option<u16>,
    pub ssid: Option<String>,
    #[allow(dead_code)]
    pub last_checked_ms: Option<u64>,
    pub next_check_ms: Option<u64>,
    #[allow(dead_code)]
    pub auto_failures: u32,
    pub captcha: Option<CaptchaView>,
    pub devices: DevicesView,
    pub paused_reason: &'static str,
    pub next_reauth_ms: Option<u64>,
    pub effective_account: String,
    pub effective_operator: u8,
    pub effective_rule: Option<String>,
    pub external_ok: Option<bool>,
}

impl Snapshot {
    pub fn online(&self) -> Option<&OnlineInfo> {
        match &self.state {
            ConnState::Online(info) => Some(info),
            _ => None,
        }
    }

    pub fn state_key(&self) -> String {
        state_key(&self.state, self.portal_down)
    }
}

pub enum Event {
    Snapshot(Box<Snapshot>),
    Log { level: Level, text: String },
    Notice { severity: Severity, message: String },
}

pub enum Command {
    SetSettings(Box<Settings>),
    SetPassword(String),
    LoginNow { force: bool },
    ProbeNow,
    RefreshDevices,
    ForceOffline { frame_url: String, session_id: String },
    Disconnect,
    SubmitCaptcha(String),
    RefreshCaptcha,
    CancelCaptcha,
    TestConnectivity,
    Shutdown,
}

pub struct EngineHandle {
    cmd: Sender<Command>,
    events: Receiver<Event>,
}

impl EngineHandle {
    pub fn start(settings: Settings, password: String) -> Self {
        let (cmd_tx, cmd_rx) = mpsc::channel::<Command>();
        let (event_tx, event_rx) = mpsc::channel::<Event>();
        let engine = Engine {
            settings,
            password,
            portal: PortalClient::new(),
            port: None,
            auth_port: None,
            state: ConnState::Starting,
            portal_down: false,
            last_message: None,
            busy: None,
            next_probe_at: Instant::now(),
            last_checked_ms: None,
            next_check_ms: None,
            auto_failures: 0,
            last_auto_attempt: None,
            pending_captcha: None,
            captcha: None,
            captcha_seq: 0,
            devices: DevicesView::default(),
            next_reauth: None,
            guard_fail_rounds: 0,
            fo_fail_rounds: 0,
            external_ok: None,
            failover: FailoverState::default(),
            was_paused: false,
            ssid: None,
            events: event_tx,
        };
        std::thread::Builder::new()
            .name("snnu-engine".into())
            .spawn(move || engine.run(cmd_rx))
            .ok();
        Self { cmd: cmd_tx, events: event_rx }
    }

    pub fn send(&self, cmd: Command) {
        let _ = self.cmd.send(cmd);
    }

    pub fn try_recv(&self) -> Option<Event> {
        self.events.try_recv().ok()
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum FailoverPhase {
    Idle,
    Relogin,
    Switching,
}

struct FailoverState {
    active: bool,
    phase: FailoverPhase,
    candidates: Vec<String>,
    next_index: usize,
    settle_until: Option<Instant>,
    cooldown_until: Option<Instant>,
}

impl Default for FailoverState {
    fn default() -> Self {
        Self {
            active: false,
            phase: FailoverPhase::Idle,
            candidates: Vec::new(),
            next_index: 0,
            settle_until: None,
            cooldown_until: None,
        }
    }
}

struct PendingCaptcha {
    port: u16,
}

struct Engine {
    settings: Settings,
    password: String,
    portal: PortalClient,
    port: Option<u16>,
    auth_port: Option<u16>,
    state: ConnState,
    portal_down: bool,
    last_message: Option<String>,
    busy: Option<BusyKind>,
    next_probe_at: Instant,
    last_checked_ms: Option<u64>,
    next_check_ms: Option<u64>,
    auto_failures: u32,
    last_auto_attempt: Option<Instant>,
    pending_captcha: Option<PendingCaptcha>,
    captcha: Option<CaptchaView>,
    captcha_seq: u64,
    devices: DevicesView,
    next_reauth: Option<Instant>,
    guard_fail_rounds: u32,
    fo_fail_rounds: u32,
    external_ok: Option<bool>,
    failover: FailoverState,
    was_paused: bool,
    ssid: Option<String>,
    events: Sender<Event>,
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

fn hms() -> String {
    jiff::Zoned::now().strftime("%H:%M:%S").to_string()
}

fn state_key(state: &ConnState, portal_down: bool) -> String {
    match state {
        ConnState::Starting => "starting".into(),
        ConnState::Checking => "checking".into(),
        ConnState::Connecting => "connecting".into(),
        ConnState::Online(info) => format!("online:{:?}", info),
        ConnState::Offline => format!("offline:{portal_down}"),
        ConnState::CaptchaRequired(m) => format!("captcha:{m}"),
        ConnState::Failed(m) => format!("failed:{m}"),
    }
}

fn level_tag(level: Level) -> &'static str {
    match level {
        Level::Info => "信息",
        Level::Ok => "成功",
        Level::Warn => "警告",
        Level::Err => "错误",
    }
}

impl Engine {
    fn log(&mut self, level: Level, text: &str) {
        config::append_log(&format!("[{}] [{}] {}", hms(), level_tag(level), text));
        let _ = self.events.send(Event::Log {
            level,
            text: text.to_string(),
        });
    }

    fn notice(&self, severity: Severity, message: impl Into<String>) {
        let _ = self.events.send(Event::Notice {
            severity,
            message: message.into(),
        });
    }

    fn snapshot(&mut self) -> Snapshot {
        let (account, op, _pwd, rule_label, has_rule) = self.resolve_credentials();
        let paused_reason = if platform::session_paused() { platform::session_paused_reason() } else { "" };
        Snapshot {
            state: self.state.clone(),
            portal_down: self.portal_down,
            busy: self.busy,
            last_message: self.last_message.clone(),
            port: self.port,
            ssid: self.ssid.clone(),
            last_checked_ms: self.last_checked_ms,
            next_check_ms: self.next_check_ms,
            auto_failures: self.auto_failures,
            captcha: self.captcha.clone(),
            devices: self.devices.clone(),
            paused_reason,
            next_reauth_ms: self
                .next_reauth
                .map(|t| now_ms() + t.saturating_duration_since(Instant::now()).as_millis() as u64),
            effective_account: account,
            effective_operator: op,
            effective_rule: if has_rule { Some(rule_label) } else { None },
            external_ok: self.external_ok,
        }
    }

    fn emit(&mut self) {
        let snap = self.snapshot();
        let _ = self.events.send(Event::Snapshot(Box::new(snap)));
    }

    fn schedule_next(&mut self) {
        let s = self.settings.check_interval_seconds.max(4);
        self.next_probe_at = Instant::now() + Duration::from_secs(s);
        self.next_check_ms = Some(now_ms() + s * 1000);
    }

    /// (账号, 出口, 密码, 规则说明, 是否命中规则)
    fn resolve_credentials(&self) -> (String, u8, String, String, bool) {
        let rules = &self.settings.connection_rules;
        let ssid = self.ssid.as_deref().map(str::trim).filter(|s| !s.is_empty());
        let chosen: Option<&ConnectionRule> = if let Some(ssid) = ssid {
            rules
                .iter()
                .find(|r| r.enabled && r.match_type == 2 && r.ssid.trim().eq_ignore_ascii_case(ssid))
                .or_else(|| rules.iter().find(|r| r.enabled && r.match_type == 1))
        } else {
            rules.iter().find(|r| r.enabled && r.match_type == 0)
        };
        if let Some(r) = chosen {
            let pwd = config::load_rule_password(r).unwrap_or_else(|| self.password.clone());
            let label = if r.account.trim().is_empty() {
                format!("{}规则（未填账号）", r.match_label())
            } else {
                format!("{}规则", r.match_label())
            };
            (r.account.clone(), r.operator, pwd, label, true)
        } else {
            (
                self.settings.account.clone(),
                self.settings.operator,
                self.password.clone(),
                "默认设置".into(),
                false,
            )
        }
    }

    fn ensure_port(&mut self) -> u16 {
        if let Some(p) = self.portal.discover_port() {
            if self.port != Some(p) {
                let msg = if self.port.is_none() {
                    format!("门户端口：{p}（由门户根跳转分配）")
                } else {
                    format!("门户端口变为 {p}")
                };
                self.log(Level::Info, &msg);
            }
            self.port = Some(p);
            p
        } else {
            self.port.unwrap_or(self.settings.default_port)
        }
    }

    fn run(mut self, rx: Receiver<Command>) {
        self.log(
            Level::Info,
            &format!(
                "Rust 实验客户端 v{APP_VERSION} 已启动，数据目录：{}",
                config::data_dir().display()
            ),
        );
        if self.password.is_empty() {
            self.log(Level::Warn, "还没有可用的密码，自动重连不会触发");
        }
        loop {
            let paused = platform::session_paused();
            platform::set_awake(self.settings.keep_alive_on_lock && paused);
            if paused != self.was_paused {
                if paused {
                    self.log(
                        Level::Info,
                        &format!(
                            "{}，暂停自动巡检（锁屏保持在线：{}）",
                            platform::session_paused_reason(),
                            if self.settings.keep_alive_on_lock { "开" } else { "关" }
                        ),
                    );
                } else {
                    self.log(Level::Info, "已解锁 / 亮屏，立即补一次巡检");
                    self.next_probe_at = Instant::now();
                }
                self.was_paused = paused;
                self.emit();
            }

            if !paused
                && self.busy.is_none()
                && self.pending_captcha.is_none()
                && Instant::now() >= self.next_probe_at
            {
                self.do_probe(true);
            }

            // 定时重新认证
            if !paused
                && self.busy.is_none()
                && self.pending_captcha.is_none()
                && self.settings.reauthenticate_interval_hours > 0
                && matches!(self.state, ConnState::Online(_))
                && self.next_reauth.is_some_and(|t| Instant::now() >= t)
            {
                let hours = self.settings.reauthenticate_interval_hours;
                self.next_reauth = Some(Instant::now() + Duration::from_secs(hours * 3600));
                self.log(Level::Info, "到达定时重新认证时间，正在重新登录");
                self.do_login(false, true, None);
            }

            self.tick_failover(paused);

            let now = Instant::now();
            let mut deadline = now + Duration::from_millis(200);
            if !paused && self.busy.is_none() && self.pending_captcha.is_none() {
                deadline = deadline.min(self.next_probe_at);
            }
            if let Some(t) = self.failover.settle_until {
                deadline = deadline.min(t);
            }
            if let Some(t) = self.next_reauth {
                deadline = deadline.min(t);
            }
            let timeout = deadline
                .saturating_duration_since(now)
                .max(Duration::from_millis(10));

            let mut quit = false;
            match rx.recv_timeout(timeout) {
                Ok(cmd) => quit = self.handle_command(cmd),
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => break,
            }
            if !quit {
                while let Ok(cmd) = rx.try_recv() {
                    if self.handle_command(cmd) {
                        quit = true;
                        break;
                    }
                }
            }
            if quit {
                break;
            }
        }
        self.log(Level::Info, "实验客户端已退出");
    }

    /// 返回 true 表示退出。
    fn handle_command(&mut self, cmd: Command) -> bool {
        match cmd {
            Command::SetSettings(s) => {
                let old_interval = self.settings.check_interval_seconds;
                let old_reauth = self.settings.reauthenticate_interval_hours;
                let old_guard = self.settings.device_guard_enabled;
                let old_failover = self.settings.wifi_failover_enabled;
                self.settings = *s;
                self.settings.normalize();
                if self.settings.check_interval_seconds != old_interval {
                    self.schedule_next();
                }
                if self.settings.reauthenticate_interval_hours != old_reauth {
                    self.next_reauth = if self.settings.reauthenticate_interval_hours > 0 {
                        Some(
                            Instant::now()
                                + Duration::from_secs(self.settings.reauthenticate_interval_hours * 3600),
                        )
                    } else {
                        None
                    };
                }
                if self.settings.device_guard_enabled && !old_guard {
                    self.guard_fail_rounds = 0;
                    self.devices.fetched_at_ms = None;
                }
                if self.settings.wifi_failover_enabled && !old_failover {
                    self.fo_fail_rounds = 0;
                }
                if !self.settings.wifi_failover_enabled {
                    self.failover.active = false;
                    self.failover.phase = FailoverPhase::Idle;
                    self.failover.settle_until = None;
                }
                self.emit();
            }
            Command::SetPassword(p) => {
                self.password = p;
                if self.auto_failures >= 3 {
                    self.auto_failures = 0;
                }
                self.emit();
            }
            Command::LoginNow { force } => {
                if self.busy.is_some() {
                    return false;
                }
                if self.auto_failures >= 3 && !force {
                    self.auto_failures = 0;
                } else {
                    self.auto_failures = 0;
                }
                self.do_login(false, force, None);
            }
            Command::ProbeNow => {
                if self.busy.is_some() {
                    return false;
                }
                if self.pending_captcha.is_some() {
                    self.pending_captcha = None;
                    self.captcha = None;
                }
                self.do_probe(true);
            }
            Command::RefreshDevices => {
                self.fetch_devices(false);
            }
            Command::ForceOffline { frame_url, session_id } => {
                let port = self.devices.port.max(1);
                match self.portal.force_offline(port, &frame_url, &session_id) {
                    Ok(()) => {
                        self.log(Level::Ok, "已强制下线该设备");
                        self.notice(Severity::Success, "已强制下线该设备");
                        self.fetch_devices(false);
                    }
                    Err(e) => {
                        self.log(Level::Err, &format!("强制下线失败：{e}"));
                        self.notice(Severity::Error, format!("强制下线失败：{e}"));
                    }
                }
            }
            Command::Disconnect => {
                let port = self.port.unwrap_or(self.settings.default_port);
                match self.portal.disconnect(port) {
                    Ok(()) => {
                        self.log(Level::Ok, "已断开本机当前连接");
                        self.notice(Severity::Success, "已断开本机当前连接");
                        self.auth_port = None;
                        self.devices = DevicesView::default();
                        self.pending_captcha = None;
                        self.captcha = None;
                        self.next_probe_at = Instant::now() + Duration::from_secs(1);
                        self.emit();
                    }
                    Err(e) => {
                        self.log(Level::Err, &format!("断开连接失败：{e}"));
                        self.notice(Severity::Error, format!("断开连接失败：{e}"));
                    }
                }
            }
            Command::SubmitCaptcha(code) => {
                let code = code.trim().to_string();
                if code.is_empty() {
                    self.notice(Severity::Warning, "请先输入验证码");
                    return false;
                }
                if self.pending_captcha.is_none() || self.busy.is_some() {
                    self.notice(Severity::Warning, "当前没有需要输入的验证码");
                    return false;
                }
                self.do_login(false, true, Some(code));
            }
            Command::RefreshCaptcha => {
                if let Some(p) = &self.pending_captcha {
                    let port = p.port;
                    let prev_msg = self
                        .captcha
                        .as_ref()
                        .map(|c| c.message.clone())
                        .unwrap_or_else(|| "本次登录需要输入图片验证码".into());
                    self.captcha_seq += 1;
                    let view = self.make_captcha_view(port, prev_msg);
                    self.captcha = Some(view);
                    self.log(Level::Info, "已刷新验证码图片");
                    self.emit();
                }
            }
            Command::CancelCaptcha => {
                if self.pending_captcha.take().is_some() || self.captcha.take().is_some() {
                    self.state = ConnState::Offline;
                    self.portal_down = false;
                    self.log(Level::Info, "已取消验证码输入");
                    self.emit();
                }
            }
            Command::TestConnectivity => {
                self.test_connectivity();
            }
            Command::Shutdown => {
                return true;
            }
        }
        false
    }

    fn make_captcha_view(&mut self, port: u16, message: String) -> CaptchaView {
        let id = self.captcha_seq;
        match self.portal.fetch_captcha(port) {
            Ok(img) => CaptchaView {
                id,
                message,
                image: Some(Arc::new(img.bytes)),
                image_error: None,
            },
            Err(e) => CaptchaView {
                id,
                message,
                image: None,
                image_error: Some(e),
            },
        }
    }

    fn do_probe(&mut self, manual: bool) {
        if self.busy.is_some() {
            return;
        }
        if manual {
            self.busy = Some(BusyKind::Checking);
            self.state = ConnState::Checking;
            self.emit();
        }
        match wifi::current_ssid() {
            Ok(s) => self.ssid = Some(s),
            Err(_) => self.ssid = None,
        }
        let discovered = self.portal.discover_port();
        if let Some(p) = discovered {
            if self.port != Some(p) {
                let msg = if self.port.is_none() {
                    format!("门户端口：{p}（由门户根跳转分配）")
                } else {
                    format!("门户端口变为 {p}")
                };
                self.log(Level::Info, &msg);
            }
            self.port = Some(p);
        }
        let port = self.port.unwrap_or(self.settings.default_port);
        let result = self.portal.status(port);
        if manual {
            self.busy = None;
        }
        self.last_checked_ms = Some(now_ms());
        let prev_key = state_key(&self.state, self.portal_down);

        match result {
            ProbeResult::Online(info) => {
                self.port = Some(port);
                self.auth_port = Some(port);
                self.state = ConnState::Online(info);
                self.portal_down = false;
                self.last_message = None;
                self.auto_failures = 0;
                self.pending_captcha = None;
                self.captcha = None;
                if self.settings.reauthenticate_interval_hours > 0 && self.next_reauth.is_none() {
                    self.next_reauth = Some(
                        Instant::now()
                            + Duration::from_secs(self.settings.reauthenticate_interval_hours * 3600),
                    );
                }
                if prev_key != state_key(&self.state, self.portal_down) {
                    self.log(Level::Ok, "状态：已在线");
                }
                if self.settings.device_guard_enabled {
                    self.maybe_refresh_devices_for_guard();
                }
                if self.settings.device_guard_enabled || self.settings.wifi_failover_enabled {
                    self.run_external_probe();
                }
            }
            ProbeResult::Offline => {
                self.state = ConnState::Offline;
                self.portal_down = false;
                self.last_message = None;
                if prev_key != state_key(&self.state, self.portal_down) {
                    self.log(Level::Warn, "状态：未认证，门户可达");
                }
            }
            ProbeResult::Unreachable(e) => {
                self.state = ConnState::Offline;
                self.portal_down = true;
                self.last_message = Some(e.clone());
                if prev_key != state_key(&self.state, self.portal_down) {
                    self.log(Level::Err, &format!("状态：连不上门户，{e}"));
                }
            }
        }

        self.schedule_next();
        self.maybe_auto_login();
        self.emit();
    }

    fn maybe_auto_login(&mut self) {
        if self.busy.is_some() || self.pending_captcha.is_some() {
            return;
        }
        if !self.settings.auto_reconnect
            || !matches!(self.state, ConnState::Offline)
            || self.portal_down
            || self.auto_failures >= 3
        {
            return;
        }
        let (account, _op, pwd, _label, _) = self.resolve_credentials();
        if account.trim().is_empty() || pwd.is_empty() {
            return;
        }
        if self
            .last_auto_attempt
            .is_some_and(|t| t.elapsed() < Duration::from_secs(60))
        {
            return;
        }
        self.last_auto_attempt = Some(Instant::now());
        self.log(Level::Info, "检测到未认证，按自动重连设置提交登录");
        self.do_login(true, false, None);
    }

    fn do_login(&mut self, auto: bool, force: bool, captcha: Option<String>) {
        if self.busy.is_some() {
            return;
        }
        let (account, op, pwd, _label, has_rule) = self.resolve_credentials();
        if account.trim().is_empty() {
            self.log(Level::Warn, "还没有填写账号，无法登录");
            self.notice(Severity::Warning, "还没有填写账号，请到「设置」页填写并保存");
            self.emit();
            return;
        }
        if pwd.is_empty() {
            self.log(Level::Warn, "还没有填写密码，无法登录");
            self.notice(Severity::Warning, "还没有填写密码，请到「设置」页填写并保存");
            self.emit();
            return;
        }
        if captcha.is_none() {
            self.pending_captcha = None;
            self.captcha = None;
        }
        let port = self.ensure_port();
        self.busy = Some(BusyKind::Connecting);
        self.state = ConnState::Connecting;
        self.emit();

        let outcome = self
            .portal
            .login(port, &account, op, &pwd, captcha.as_deref(), force);
        self.busy = None;
        self.last_checked_ms = Some(now_ms());

        match outcome {
            LoginOutcome::Success {
                already_online,
                info,
            } => {
                self.port = Some(port);
                self.auth_port = Some(port);
                self.auto_failures = 0;
                self.last_message = None;
                self.pending_captcha = None;
                self.captcha = None;
                self.state = ConnState::Online(info);
                self.portal_down = false;
                if already_online {
                    self.log(Level::Ok, "门户显示本机已在线，没有重复提交账号密码");
                } else if auto {
                    self.log(
                        Level::Ok,
                        &format!(
                            "自动登录成功：已连接校园网{}",
                            if has_rule { "（按连接规则）" } else { "" }
                        ),
                    );
                } else {
                    self.log(Level::Ok, "登录成功：已连接校园网");
                }
                if self.settings.reauthenticate_interval_hours > 0 && self.next_reauth.is_none() {
                    self.next_reauth = Some(
                        Instant::now()
                            + Duration::from_secs(self.settings.reauthenticate_interval_hours * 3600),
                    );
                }
                if self.settings.device_guard_enabled {
                    self.devices.fetched_at_ms = None;
                    self.maybe_refresh_devices_for_guard();
                }
            }
            LoginOutcome::NeedCaptcha(msg) => {
                if auto {
                    self.auto_failures = self.auto_failures.max(3);
                }
                self.log(
                    Level::Warn,
                    &format!("{msg}；自动重连已暂停，等待输入验证码"),
                );
                self.pending_captcha = Some(PendingCaptcha { port });
                self.captcha_seq += 1;
                let view = self.make_captcha_view(port, msg.clone());
                self.captcha = Some(view);
                self.state = ConnState::CaptchaRequired(msg);
                self.portal_down = false;
                self.notice(Severity::Warning, "需要输入图片验证码才能继续登录");
            }
            LoginOutcome::Failed(msg) => {
                if auto {
                    self.auto_failures += 1;
                }
                self.pending_captcha = None;
                self.captcha = None;
                self.log(
                    Level::Err,
                    &format!("登录失败：{msg}（连续失败 {} 次）", self.auto_failures),
                );
                self.last_message = Some(msg.clone());
                self.state = ConnState::Failed(msg);
                self.portal_down = false;
            }
        }
        self.schedule_next();
        self.emit();
    }

    fn fetch_devices(&mut self, silent: bool) {
        if self.devices.loading {
            return;
        }
        self.devices.loading = true;
        self.emit();
        let port = self.port.unwrap_or(self.settings.default_port);
        let res: Result<DeviceListResult, String> = self.portal.online_devices(port, self.auth_port);
        match res {
            Ok(r) => {
                self.devices.loaded = true;
                self.devices.error = None;
                self.devices.devices = r.devices;
                self.devices.frame_url = r.frame_url;
                self.devices.port = r.port;
                self.devices.fetched_at_ms = Some(now_ms());
                if self.auth_port.is_none() {
                    self.auth_port = Some(r.port);
                }
                if !silent {
                    self.log(
                        Level::Info,
                        &format!("已读取在线设备：{} 台", self.devices.devices.len()),
                    );
                }
            }
            Err(e) => {
                self.devices.loaded = true;
                self.devices.error = Some(e.clone());
                if !silent {
                    self.log(Level::Warn, &format!("读取在线设备失败：{e}"));
                }
            }
        }
        self.devices.loading = false;
        self.emit();
    }

    fn maybe_refresh_devices_for_guard(&mut self) {
        let due = self
            .devices
            .fetched_at_ms
            .map(|t| now_ms().saturating_sub(t) >= 30_000)
            .unwrap_or(true);
        if due {
            self.fetch_devices(true);
        }
    }

    fn external_reachable_now(&self) -> bool {
        let timeout = self.settings.device_guard_probe_timeout_seconds;
        let proxy = self.settings.device_guard_probe_use_proxy_fallback;
        if netprobe::probe_target(&self.settings.device_guard_external_probe_target, timeout, proxy) {
            return true;
        }
        for t in self.settings.fallback_external_targets() {
            if netprobe::probe_target(&t, timeout, proxy) {
                return true;
            }
        }
        false
    }

    fn run_external_probe(&mut self) {
        let ok = self.external_reachable_now();
        let was = self.external_ok;
        self.external_ok = Some(ok);
        if ok {
            self.guard_fail_rounds = 0;
            self.fo_fail_rounds = 0;
        } else {
            if self.settings.device_guard_enabled {
                self.guard_fail_rounds += 1;
            }
            if self.settings.wifi_failover_enabled {
                self.fo_fail_rounds += 1;
            }
        }
        if was != Some(ok) {
            if ok {
                self.log(Level::Ok, "外网连通性：正常");
            } else {
                self.log(Level::Warn, "外网连通性：不可达");
            }
        }
        if ok {
            return;
        }

        // 设备数守卫：设备超限 + 外网连续 3 轮不可达 => 重新登录清理会话
        if self.settings.device_guard_enabled && !self.failover.active {
            let count = self.devices.devices.len() as u64;
            if self.devices.loaded
                && self.devices.error.is_none()
                && count > self.settings.device_guard_threshold
                && self.guard_fail_rounds >= 3
            {
                self.guard_fail_rounds = 0;
                self.log(
                    Level::Warn,
                    &format!(
                        "在线设备 {count} 台超过阈值 {}，且外网连续 3 轮不可达，重新登录以清理会话",
                        self.settings.device_guard_threshold
                    ),
                );
                self.do_login(true, true, None);
                return;
            }
        }

        // 断网自动换 Wi-Fi
        if self.settings.wifi_failover_enabled
            && !self.failover.active
            && self.fo_fail_rounds >= self.settings.wifi_failover_rounds as u32
        {
            let cooled = self
                .failover
                .cooldown_until
                .map(|t| Instant::now() >= t)
                .unwrap_or(true);
            if cooled {
                self.start_failover();
            }
        }
    }

    fn start_failover(&mut self) {
        let current = self.ssid.clone().unwrap_or_default();
        let mut candidates: Vec<String> = Vec::new();
        for r in &self.settings.connection_rules {
            let ssid = r.ssid.trim();
            if r.enabled
                && r.match_type == 2
                && !ssid.is_empty()
                && !ssid.eq_ignore_ascii_case(current.trim())
                && !candidates.iter().any(|c| c.eq_ignore_ascii_case(ssid))
            {
                candidates.push(ssid.to_string());
            }
        }
        self.fo_fail_rounds = 0;
        if candidates.is_empty() {
            let cooldown = self.settings.wifi_failover_cooldown_minutes;
            self.failover.cooldown_until =
                Some(Instant::now() + Duration::from_secs(cooldown * 60));
            self.log(
                Level::Warn,
                "外网连续多轮不可达，但连接规则里没有可切换的备用 Wi-Fi",
            );
            return;
        }
        let settle = self.settings.wifi_failover_settle_timeout_seconds;
        self.log(
            Level::Warn,
            &format!(
                "外网连续 {} 轮不可达，先重登当前网络（{}）尝试恢复；不行再按规则切换 Wi-Fi",
                self.settings.wifi_failover_rounds,
                if current.trim().is_empty() { "未知" } else { current.trim() }
            ),
        );
        self.failover.active = true;
        self.failover.phase = FailoverPhase::Relogin;
        self.failover.candidates = candidates;
        self.failover.next_index = 0;
        self.failover.settle_until = Some(Instant::now() + Duration::from_secs(settle));
        self.do_login(true, true, None);
    }

    fn finish_failover_fail(&mut self) {
        let cooldown = self.settings.wifi_failover_cooldown_minutes;
        self.log(
            Level::Warn,
            &format!("候选 Wi-Fi 均未恢复外网，{cooldown} 分钟内不再自动切换"),
        );
        self.failover.active = false;
        self.failover.phase = FailoverPhase::Idle;
        self.failover.candidates.clear();
        self.failover.settle_until = None;
        self.failover.cooldown_until = Some(Instant::now() + Duration::from_secs(cooldown * 60));
        self.notice(Severity::Warning, "自动换 Wi-Fi 失败，已暂停并进入冷却");
    }

    fn tick_failover(&mut self, paused: bool) {
        if !self.failover.active || paused || self.busy.is_some() {
            return;
        }
        let Some(until) = self.failover.settle_until else {
            return;
        };
        if Instant::now() < until {
            return;
        }
        if self.external_reachable_now() {
            self.log(Level::Ok, "重登 / 换 Wi-Fi 后外网已恢复");
            self.notice(Severity::Success, "外网已恢复");
            self.failover.active = false;
            self.failover.phase = FailoverPhase::Idle;
            self.failover.candidates.clear();
            self.failover.settle_until = None;
            self.fo_fail_rounds = 0;
            self.external_ok = Some(true);
            self.guard_fail_rounds = 0;
            self.emit();
            return;
        }
        let settle = self.settings.wifi_failover_settle_timeout_seconds;
        match self.failover.phase {
            FailoverPhase::Relogin | FailoverPhase::Switching => {
                if self.failover.next_index >= self.failover.candidates.len() {
                    self.finish_failover_fail();
                    self.emit();
                    return;
                }
                let ssid = self.failover.candidates[self.failover.next_index].clone();
                self.failover.next_index += 1;
                self.log(Level::Info, &format!("正在切换到 Wi-Fi：{ssid}"));
                match wifi::connect(&ssid) {
                    Ok(()) => {
                        self.failover.phase = FailoverPhase::Switching;
                        self.failover.settle_until = Some(Instant::now() + Duration::from_secs(settle));
                        self.next_probe_at = Instant::now() + Duration::from_secs(4);
                        self.next_check_ms = Some(now_ms() + 4_000);
                    }
                    Err(e) => {
                        self.log(Level::Err, &format!("切换 Wi-Fi {ssid} 失败：{e}"));
                        self.failover.settle_until = Some(Instant::now());
                    }
                }
                self.emit();
            }
            FailoverPhase::Idle => {}
        }
    }

    fn test_connectivity(&mut self) {
        let timeout = self.settings.device_guard_probe_timeout_seconds;
        let proxy = self.settings.device_guard_probe_use_proxy_fallback;
        self.log(Level::Info, "开始检测网络连通性…");
        let portal_port = self.portal.discover_port();
        match portal_port {
            Some(p) => self.log(Level::Info, &format!("门户根（自动分配端口）：可达，端口 {p}")),
            None => self.log(Level::Warn, "门户根（自动分配端口）：不可达"),
        }
        let target = self.settings.device_guard_probe_target.clone();
        if netprobe::probe_target(&target, timeout, proxy) {
            self.log(Level::Ok, &format!("探测目标 {target}：可达"));
        } else {
            self.log(Level::Warn, &format!("探测目标 {target}：不可达"));
        }
        let ext = self.settings.device_guard_external_probe_target.clone();
        let ext_ok = netprobe::probe_target(&ext, timeout, proxy);
        if ext_ok {
            self.log(Level::Ok, &format!("外网目标 {ext}：可达"));
        } else {
            self.log(Level::Warn, &format!("外网目标 {ext}：不可达"));
        }
        for fb in self.settings.fallback_external_targets() {
            if netprobe::probe_target(&fb, timeout, proxy) {
                self.log(Level::Ok, &format!("备用外网目标 {fb}：可达"));
            } else {
                self.log(Level::Warn, &format!("备用外网目标 {fb}：不可达"));
            }
        }
        match proxy {
            true => self.log(Level::Info, "公网探测代理兜底：已开启"),
            false => self.log(Level::Info, "公网探测代理兜底：已关闭"),
        }
        let summary = if portal_port.is_some() && ext_ok {
            "网络连通性检测完成：门户与外网均可达"
        } else if portal_port.is_some() {
            "网络连通性检测完成：门户可达，外网不可达"
        } else {
            "网络连通性检测完成：门户不可达（可能不在校园网）"
        };
        self.log(Level::Info, summary);
        self.notice(Severity::Info, summary);
    }
}

