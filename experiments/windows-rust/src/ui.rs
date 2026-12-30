//! GPUI 界面：按原版 Windows 11 / WinUI 3 版式还原，并接入后台引擎。
//!
//! 网络、登录、设备、探测都在 `engine` 线程里跑；这里只负责画界面和把用户操作翻译成 `Command`。
//! 动效全部走 GPUI 的 `with_animation`（一次性过渡 / 循环旋转）与 `with_spring`（开关、图标弹跳）。

use std::cell::RefCell;
use std::collections::VecDeque;
use std::rc::Rc;
use std::sync::Arc;
use std::time::{Duration, Instant};

use base64::Engine as _;
use gpui::prelude::*;
use gpui::{
    Anchor, AnyElement, Animation, AnimationExt, BoxShadow, ClickEvent, ClipboardItem, Context,
    CursorStyle, Div, ElementId, FocusHandle, FontWeight, Image, ImageFormat, KeyDownEvent,
    MouseButton, MouseDownEvent, MouseMoveEvent, PathBuilder, Rgba, SharedString, SpringAnimation,
    SpringConfig, Stateful, Window, WindowControlArea, anchored, canvas, deferred, div, img,
    point, px, relative, rgb,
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

/// SolidBackgroundFillColorBase：系统不支持 Mica（Win10）时的兜底底色，跟原版
/// WinUI 的 ApplyBackdropFallbackBackground 一样退回纯色。
const BG: u32 = 0xF3F3F3;
const TEXT: u32 = 0x1A1A1A;
const TEXT_2: u32 = 0x5C5C5C;
const TEXT_3: u32 = 0x8A8A8A;
const ACCENT: u32 = 0x0067C0;
/// AccentFillColorSecondary / Tertiary：90% / 80% 的强调色叠在浅色底上
const ACCENT_HOVER: u32 = 0x1975C5;
const ACCENT_PRESSED: u32 = 0x3183CA;
const SUCCESS: u32 = 0x0F7B0F;
const CAUTION: u32 = 0x9D5D00;
const CRITICAL: u32 = 0xC42B1C;
const NEUTRAL: u32 = 0x5C5C5C;

// WinUI 3 浅色主题的画刷：界面所有表面都是半透明白 / 黑叠在窗口的 Mica 上，
// 颜色值照抄 WinUI 的 ThemeResource（斜杠后面是资源名）。
fn white_a(a: f32) -> Rgba {
    rgb(0xFFFFFF).opacity(a)
}

fn ink_a(a: f32) -> Rgba {
    rgb(0x000000).opacity(a)
}

/// CardBackgroundFillColorDefault（#B3FFFFFF）
fn card_bg() -> Rgba {
    white_a(0.70)
}

/// ControlFillColorDefault（#B3FFFFFF）：输入框、按钮、下拉框的底
fn control_bg() -> Rgba {
    white_a(0.70)
}

/// ControlFillColorSecondary（#80FFFFFF）：悬停
fn control_hover() -> Rgba {
    white_a(0.50)
}

/// ControlFillColorTertiary（#4DFFFFFF）：按下
fn control_pressed() -> Rgba {
    white_a(0.30)
}

/// ControlStrokeColorDefault（#0F000000）
fn stroke() -> Rgba {
    ink_a(0.06)
}

/// ControlStrokeColorSecondary（#29000000）
fn stroke_strong() -> Rgba {
    ink_a(0.16)
}

/// DividerStrokeColorDefault（#0F000000）
fn divider() -> Rgba {
    ink_a(0.06)
}

/// SubtleFillColorSecondary（#09000000）：导航项、菜单项悬停
fn subtle_hover() -> Rgba {
    ink_a(0.035)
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
    Guide,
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
    GuideAccount,
    GuidePassword,
}

impl Field {
    fn max_len(self) -> usize {
        match self {
            Field::Account => 64,
            Field::Password => 64,
            Field::GuideAccount => 64,
            Field::GuidePassword => 64,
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
    password_cleared: bool,
}

#[derive(Clone)]
struct Notice {
    severity: Severity,
    message: String,
}

struct LogEntry {
    time: String,
    text: String,
    count: u32,
    at: Instant,
}

/// 把一行内部日志翻译成人话；返回 None 表示只进原始日志，不往「最近事件」里放。
/// 规则与原版 LogsViewModel.DescribeEvent 一致，覆盖实验引擎实际会写的文案。
fn describe_event(raw: &str) -> Option<String> {
    if raw.is_empty() {
        return None;
    }
    if raw.starts_with("登录成功") || raw.starts_with("自动登录成功") {
        return Some("已连接校园网".to_string());
    }
    if raw.starts_with("检测到未认证") {
        return Some("检测到掉线，正在自动重连".to_string());
    }
    if let Some(rest) = raw.strip_prefix("登录失败：") {
        return Some(format!("登录失败：{rest}"));
    }
    if raw.starts_with("验证码未通过") {
        return Some("验证码不对，请重新输入".to_string());
    }
    if raw.contains("需要输入图片验证码") || raw.contains("要求输入验证码") || raw.contains("验证码已过期")
    {
        return Some("需要输入验证码".to_string());
    }
    if raw.contains("认证门户不可达") || raw.contains("门户不可达") || raw.contains("不在校园网") {
        return Some("当前不在校园网，自动登录已暂停".to_string());
    }
    if raw.starts_with("定时重新认证到期")
        || raw.starts_with("收到重新认证请求")
        || raw.starts_with("到达定时重新认证时间")
    {
        return Some("按计划重新认证".to_string());
    }
    if raw.starts_with("本机连接已断开") || raw.starts_with("已断开本机当前连接") {
        return Some("已断开连接，稍后会自动重连".to_string());
    }
    if raw.starts_with("断开原连接失败") || raw.starts_with("断开连接失败") {
        return Some("断开旧连接失败，这次没有继续".to_string());
    }
    if raw.contains("网络状态变化") || raw.contains("网络已切换") || raw.contains("网络发生变化") {
        return Some("网络发生变化，正在重新认证".to_string());
    }
    if raw.starts_with("刷新失败") || raw.starts_with("刷新超时") {
        return Some("刷新状态失败，请稍后再试".to_string());
    }
    None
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
        .bg(card_bg())
        .border_1()
        .border_color(stroke())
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
/// 原版展开项里的一行（图标 + 标题/说明 + 右侧控件）。
fn adv_row(
    glyph: &'static str,
    title: &'static str,
    desc: Option<&'static str>,
    sep: bool,
    control: impl IntoElement,
) -> Div {
    let mut text = div()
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
                .child(title),
        );
    if let Some(d) = desc {
        text = text.child(
            div()
                .text_size(px(12.))
                .line_height(px(16.))
                .text_color(rgb(TEXT_2))
                .child(d),
        );
    }
    div()
        .min_h(px(52.))
        .py(px(6.))
        .flex()
        .items_center()
        .gap(px(12.))
        .when(sep, |el| el.border_t_1().border_color(divider()))
        .child(icon(glyph, 20., TEXT_2))
        .child(text)
        .child(control)
}

/// 规则列表里的匹配方式文案，跟原版 RuleItem.MatchText 一致。
fn rule_match_text(rule: &ConnectionRule) -> String {
    match rule.match_type {
        2 => format!(
            "无线（指定 SSID）· SSID：{}",
            if rule.ssid.trim().is_empty() { "（未填 SSID）" } else { rule.ssid.trim() }
        ),
        1 => "无线（任意 SSID）".to_string(),
        _ => "有线".to_string(),
    }
}

// ────────────────────────── 连接规则剪贴板同步（与原版同一格式） ──────────────────────────
//
// 原版 Shared/ConnectionRuleSync.cs：`SNNU-RULES-V1:` + Base64(UTF-8 JSON)
// { version: 1, rules: [ { matchType, ssid, account, operator, enabled, password? } ] }
// 枚举按名字序列化（Wired / WirelessAny / WirelessSsid；Campus / Mobile / Unicom / Telecom）。

const RULE_SYNC_PREFIX: &str = "SNNU-RULES-V1:";

struct SyncedRule {
    match_type: u8,
    ssid: String,
    account: String,
    operator: u8,
    enabled: bool,
    password: Option<String>,
}

fn rule_match_type_name(mt: u8) -> &'static str {
    match mt {
        0 => "Wired",
        1 => "WirelessAny",
        _ => "WirelessSsid",
    }
}

fn rule_operator_name(op: u8) -> &'static str {
    match op {
        0 => "Campus",
        1 => "Mobile",
        2 => "Unicom",
        _ => "Telecom",
    }
}

fn export_rules_token(rules: &[ConnectionRule]) -> String {
    let mut items = Vec::with_capacity(rules.len());
    for r in rules {
        let mut obj = serde_json::Map::new();
        obj.insert("matchType".into(), serde_json::Value::String(rule_match_type_name(r.match_type).into()));
        obj.insert(
            "ssid".into(),
            serde_json::Value::String(if r.match_type == 2 { r.ssid.trim().to_string() } else { String::new() }),
        );
        obj.insert("account".into(), serde_json::Value::String(r.account.trim().to_string()));
        obj.insert("operator".into(), serde_json::Value::String(rule_operator_name(r.operator).into()));
        obj.insert("enabled".into(), serde_json::Value::Bool(r.enabled));
        if let Some(pw) = config::load_rule_password(r).filter(|p| !p.is_empty()) {
            obj.insert("password".into(), serde_json::Value::String(pw));
        }
        items.push(serde_json::Value::Object(obj));
    }
    let payload = serde_json::json!({ "version": 1, "rules": items });
    let bytes = serde_json::to_vec(&payload).unwrap_or_default();
    format!("{RULE_SYNC_PREFIX}{}", base64::engine::general_purpose::STANDARD.encode(bytes))
}

fn parse_rule_enum(v: &serde_json::Value, names: &[&str]) -> Option<u8> {
    if let Some(n) = v.as_u64() {
        return (n < names.len() as u64).then_some(n as u8);
    }
    let s = v.as_str()?.trim();
    if let Some(i) = names.iter().position(|name| name.eq_ignore_ascii_case(s)) {
        return Some(i as u8);
    }
    s.parse::<u8>().ok().filter(|n| (*n as usize) < names.len())
}

fn parse_rules_token(raw: &str) -> Result<Vec<SyncedRule>, String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("请先粘贴连接规则文本".into());
    }
    let json_text: String = if trimmed.starts_with('{') {
        trimmed.to_string()
    } else if trimmed
        .get(..RULE_SYNC_PREFIX.len())
        .is_some_and(|p| p.eq_ignore_ascii_case(RULE_SYNC_PREFIX))
    {
        let body: String = trimmed[RULE_SYNC_PREFIX.len()..].chars().filter(|c| !c.is_whitespace()).collect();
        if body.is_empty() {
            return Err("规则文本内容为空".into());
        }
        let bytes = base64::engine::general_purpose::STANDARD
            .decode(body.as_bytes())
            .map_err(|_| "规则文本格式损坏（Base64 解码失败）".to_string())?;
        String::from_utf8(bytes).map_err(|_| "规则文本格式损坏（不是 UTF-8 文本）".to_string())?
    } else {
        return Err(format!("格式不正确：请粘贴以 {RULE_SYNC_PREFIX} 开头的规则文本"));
    };
    let root: serde_json::Value =
        serde_json::from_str(&json_text).map_err(|_| "规则内容解析失败（JSON 格式无效）".to_string())?;
    let Some(obj) = root.as_object() else {
        return Err("规则数据必须是 JSON 对象".into());
    };
    let get = |name: &str| {
        obj.iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v)
    };
    let version = get("version")
        .and_then(|v| {
            v.as_i64()
                .or_else(|| v.as_str().and_then(|s| s.trim().parse::<i64>().ok()))
        })
        .ok_or_else(|| "缺少规则版本号".to_string())?;
    if version != 1 {
        return Err(format!("不支持的规则版本（v{version}），请更新程序后再同步"));
    }
    let Some(rules) = get("rules").and_then(|v| v.as_array()) else {
        return Err("规则列表格式无效".into());
    };
    let mut accepted: Vec<SyncedRule> = Vec::new();
    for item in rules {
        let Some(o) = item.as_object() else {
            continue;
        };
        let g = |name: &str| {
            o.iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v)
        };
        let Some(match_type) = g("matchType").and_then(|v| parse_rule_enum(v, &["Wired", "WirelessAny", "WirelessSsid"])) else {
            continue;
        };
        let mut operator = 1u8; // 原版默认 Operator.Mobile
        if let Some(v) = g("operator") {
            match parse_rule_enum(v, &["Campus", "Mobile", "Unicom", "Telecom"]) {
                Some(op) => operator = op,
                None => continue,
            }
        }
        let ssid = g("ssid").and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
        let account = g("account").and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
        let enabled = !matches!(g("enabled"), Some(serde_json::Value::Bool(false)));
        let password = g("password")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .map(|s| s.to_string());

        // 逐条校验，规则同原版 ConnectionRuleSet.Validate（不合格的只丢这一条）
        if match_type == 2 {
            if ssid.is_empty() || ssid.chars().count() > 32 {
                continue;
            }
        } else if !ssid.is_empty() {
            continue;
        }
        if account.is_empty() || account.chars().count() > 64 {
            continue;
        }
        let dup = accepted.iter().any(|r| {
            r.match_type == match_type
                && (match_type != 2 || r.ssid.eq_ignore_ascii_case(&ssid))
        });
        if dup {
            continue;
        }
        if accepted.len() >= 20 {
            break;
        }
        accepted.push(SyncedRule {
            match_type,
            ssid,
            account,
            operator,
            enabled,
            password,
        });
    }
    if accepted.is_empty() {
        return Err("该规则文本中没有包含任何连接规则".into());
    }
    Ok(accepted)
}

/// 原版默认的「合并更新」：同网络规则覆盖，保留其余规则；带密码的顺带写入。
fn merge_pasted_rules(existing: &mut Vec<ConnectionRule>, incoming: Vec<SyncedRule>) -> (usize, usize) {
    let mut added = 0usize;
    let mut updated = 0usize;
    for inc in incoming {
        let same_network = |r: &ConnectionRule| {
            r.match_type == inc.match_type
                && (inc.match_type != 2 || r.ssid.trim().eq_ignore_ascii_case(inc.ssid.trim()))
        };
        if let Some(pos) = existing.iter().position(|r| same_network(r)) {
            {
                let target = &mut existing[pos];
                target.account = inc.account.clone();
                target.operator = inc.operator.min(3);
                target.enabled = inc.enabled;
                if inc.match_type == 2 {
                    target.ssid = inc.ssid.clone();
                }
            }
            if let Some(pw) = inc.password.as_deref() {
                let _ = config::save_rule_password(&existing[pos], pw);
            }
            updated += 1;
        } else {
            if existing.len() >= 20 {
                continue;
            }
            let rule = ConnectionRule {
                id: format!("rule-paste-{}-{}", now_ms(), existing.len()),
                match_type: inc.match_type,
                ssid: if inc.match_type == 2 { inc.ssid.clone() } else { String::new() },
                account: inc.account.clone(),
                operator: inc.operator.min(3),
                enabled: inc.enabled,
                password_ref: String::new(),
            };
            if let Some(pw) = inc.password.as_deref() {
                let _ = config::save_rule_password(&rule, pw);
            }
            existing.push(rule);
            added += 1;
        }
    }
    (added, updated)
}

fn raw_log_path() -> std::path::PathBuf {
    config::data_dir().join("logs").join("app.log")
}

fn load_raw_log_lines() -> Vec<String> {
    let Ok(text) = std::fs::read_to_string(raw_log_path()) else {
        return Vec::new();
    };
    let all: Vec<String> = text.lines().map(|l| l.to_string()).collect();
    let start = all.len().saturating_sub(2000);
    all[start..].to_vec()
}

fn split_raw_log_line(line: &str) -> (String, String) {
    if let Some(rest) = line.strip_prefix('[')
        && let Some(end) = rest.find(']')
    {
        let time = rest[..end].to_string();
        let mut body = rest[end + 1..].trim_start();
        if let Some(r) = body.strip_prefix('[')
            && let Some(e) = r.find(']')
        {
            body = r[e + 1..].trim_start();
        }
        return (time, body.to_string());
    }
    (String::new(), line.to_string())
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
    adv_reauth_open: bool,
    adv_guard_open: bool,
    adv_failover_open: bool,
    adv_probe_open: bool,
    adv_rules_open: bool,
    adv_raw_open: bool,
    raw_lines: Vec<String>,
    reauth_unit_day: bool,
    reauth_unit_open: bool,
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
    rule_error: Option<String>,
    rule_mt_open: bool,
    show_rule_password: bool,
    rule_epoch: usize,
    // 首次使用引导卡（原版 GuideCard）：账号为空时出现在主页顶部
    guide_account: String,
    guide_password: String,
    guide_error: Option<String>,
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
    /// 系统 Mica 是否可用；不可用时根背景退回实色（原版 WinUI 在不支持 Mica 时也是纯色）
    mica: bool,
}

impl AppView {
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

        let reauth_unit_day = settings.reauthenticate_interval_hours > 0
            && settings.reauthenticate_interval_hours % 24 == 0;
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

        let reauth_open_init = settings.reauthenticate_interval_hours > 0;
        let guard_open_init = settings.device_guard_enabled;
        let failover_open_init = settings.wifi_failover_enabled;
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
            rule_error: None,
            rule_mt_open: false,
            show_rule_password: false,
            rule_epoch: 0,
            guide_account: String::new(),
            guide_password: String::new(),
            guide_error: None,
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
            // 原版 SetExpanderExpandable：开关开着时展开器默认就是展开的
            adv_reauth_open: reauth_open_init,
            adv_guard_open: guard_open_init,
            adv_failover_open: failover_open_init,
            adv_probe_open: false,
            adv_rules_open: false,
            adv_raw_open: false,
            raw_lines: Vec::new(),
            reauth_unit_day,
            reauth_unit_open: false,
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
            mica: platform::mica_enabled(),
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

    fn push_log(&mut self, _level: Level, text: &str) {
        let Some(human) = describe_event(text) else {
            return;
        };
        let time = now_time();
        if let Some(last) = self.logs.front_mut()
            && last.text == human
            && last.at.elapsed() < std::time::Duration::from_secs(600)
        {
            last.count += 1;
            last.time = time;
            return;
        }
        self.logs.push_front(LogEntry {
            time,
            text: human,
            count: 1,
            at: Instant::now(),
        });
        while self.logs.len() > 12 {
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
            Field::GuideAccount => &self.fields.account,
            Field::GuidePassword => &self.fields.password,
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
            Field::GuideAccount => &self.guide_account,
            Field::GuidePassword => &self.guide_password,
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
            Field::GuideAccount => Some(&mut self.guide_account),
            Field::GuidePassword => Some(&mut self.guide_password),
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
            Field::GuideAccount | Field::GuidePassword => {
                self.guide_error = None;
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
            Field::GuidePassword => self.save_guide(),
            Field::GuideAccount => {}
        }
    }

    /// 原版 GuideSaveBtn：校验学号/密码非空，写进配置并立刻发起连接
    fn save_guide(&mut self) {
        let account = self.guide_account.trim().to_string();
        if account.is_empty() {
            self.guide_error = Some("先填一下学号。".into());
            return;
        }
        if self.guide_password.is_empty() {
            self.guide_error = Some("再填一下密码。".into());
            return;
        }
        self.guide_error = None;
        self.account_buf = account.clone();
        self.password_buf = self.guide_password.clone();
        self.settings.account = account;
        self.persist_and_apply();
        match config::save_password(&self.password_buf) {
            Ok(()) => self.engine.send(Command::SetPassword(self.password_buf.clone())),
            Err(e) => self.set_notice(Severity::Error, format!("保存密码失败：{e}")),
        }
        self.on_main_click();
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

    /// WinUI NumberBox 的样子：圆角 4 描边盒，右侧上下两个小箭头（Compact 模式）。
    fn stepper(
        &self,
        id: &'static str,
        value: u64,
        width: f32,
        step: u64,
        min: u64,
        max: u64,
        apply: impl Fn(&mut AppView, u64) + Copy + 'static,
        cx: &mut Context<Self>,
    ) -> Div {
        let minus_ok = value > min;
        let plus_ok = value < max;
        let up = div()
            .id(format!("{id}-plus"))
            .flex_1()
            .flex()
            .items_center()
            .justify_center()
            .child(icon("\u{E70E}", 8., if plus_ok { TEXT_2 } else { TEXT_3 }));
        let up = if plus_ok {
            up.cursor_pointer()
                .hover(|s| s.bg(ink_a(0.06)))
                .on_click(cx.listener(move |this, _, _, cx| {
                    let next = value.saturating_add(step).min(max);
                    if next != value {
                        apply(this, next);
                        this.persist_and_apply();
                        cx.notify();
                    }
                }))
        } else {
            up.opacity(0.45)
        };
        let down = div()
            .id(format!("{id}-minus"))
            .flex_1()
            .flex()
            .items_center()
            .justify_center()
            .child(icon("\u{E70D}", 8., if minus_ok { TEXT_2 } else { TEXT_3 }));
        let down = if minus_ok {
            down.cursor_pointer()
                .hover(|s| s.bg(ink_a(0.06)))
                .on_click(cx.listener(move |this, _, _, cx| {
                    let next = value.saturating_sub(step).max(min);
                    if next != value {
                        apply(this, next);
                        this.persist_and_apply();
                        cx.notify();
                    }
                }))
        } else {
            down.opacity(0.45)
        };
        div()
            .flex_none()
            .h(px(32.))
            .w(px(width))
            .flex()
            .items_center()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .hover(|s| s.border_color(stroke_strong()))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .pl(px(10.))
                    .text_size(px(13.))
                    .text_color(rgb(TEXT))
                    .child(value.to_string()),
            )
            .child(
                div()
                    .flex_none()
                    .w(px(26.))
                    .h_full()
                    .flex()
                    .flex_col()
                    .child(up)
                    .child(down),
            )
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
            password_cleared: false,
        });
        self.rule_error = None;
        self.rule_mt_open = false;
        self.show_rule_password = false;
        self.rule_epoch += 1;
        self.close_menus();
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
                password_cleared: false,
            });
            self.rule_error = None;
            self.rule_mt_open = false;
            self.show_rule_password = false;
            self.rule_epoch += 1;
            self.close_menus();
        }
    }

    fn save_rule_edit(&mut self) {
        let Some(edit) = self.rule_edit.clone() else {
            return;
        };
        self.rule_error = None;
        let ssid = edit.ssid.trim().to_string();
        let account = edit.account.trim().to_string();
        // 校验顺序与文案对齐原版 ConnectionRuleSet.Validate 与规则对话框
        if edit.index.is_none() && self.settings.connection_rules.len() >= 20 {
            self.rule_error = Some("最多只能配置 20 条连接规则".into());
            return;
        }
        if edit.match_type == 2 {
            if ssid.is_empty() {
                self.rule_error = Some("指定 SSID 的规则必须填写 SSID".into());
                return;
            }
            if ssid.chars().count() > 32 {
                self.rule_error = Some("SSID 不能超过 32 个字符".into());
                return;
            }
        }
        if account.is_empty() {
            self.rule_error = Some("账号不能为空".into());
            return;
        }
        if account.chars().count() > 64 {
            self.rule_error = Some("账号不能超过 64 个字符".into());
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
                self.rule_error = Some(
                    if edit.match_type == 0 {
                        "有线只能配置一条规则"
                    } else {
                        "无线（任意 SSID）只能配置一条规则"
                    }
                    .into(),
                );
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
                self.rule_error = Some(format!("SSID「{ssid}」已经有一条规则了"));
                return;
            }
        }
        if edit.index.is_none() && edit.password.is_empty() {
            // 新建时密码必填：编辑留空是「不改」，新建留空是「没填」
            self.rule_error = Some("请填写密码".into());
            return;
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
                self.rule_error = Some(format!("清除规则密码失败：{e}"));
                return;
            }
        } else if !edit.password.is_empty() {
            if let Err(e) = config::save_rule_password(&rule, &edit.password) {
                self.rule_error = Some(format!("保存规则密码失败：{e}"));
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
        self.rule_error = None;
        self.rule_mt_open = false;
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
    // ────────────────────────── 显示辅助 ──────────────────────────

    fn close_menus(&mut self) {
        self.more_open = false;
        self.operator_open = false;
        self.reauth_unit_open = false;
        self.rule_mt_open = false;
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
        if self.logs.is_empty() {
            return "（暂无事件）\n".to_string();
        }
        let mut out = String::new();
        for e in self.logs.iter().rev() {
            out.push_str(&e.time);
            out.push_str("  ");
            out.push_str(&e.text);
            if e.count > 1 {
                out.push_str(&format!("（×{}）", e.count));
            }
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
            .rounded(px(4.))
            .text_size(px(14.))
            .font_weight(FontWeight::MEDIUM)
            .bg(if enabled { rgb(ACCENT) } else { ink_a(0.215) })
            .text_color(if enabled { rgb(0xFFFFFF) } else { white_a(0.60) })
            .when(!glyph.is_empty(), |el| {
                el.child(icon(glyph, 12., if enabled { 0xFFFFFF } else { 0xE6E6E6 }))
            })
            .child(label);
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(rgb(ACCENT_HOVER)))
                .active(|s| s.bg(rgb(ACCENT_PRESSED)))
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
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .text_size(px(12.))
            .text_color(rgb(if enabled { TEXT } else { TEXT_3 }))
            .child(label.into());
        if enabled {
            base.cursor_pointer()
                .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
                .active(|s| s.bg(control_pressed()))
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
            base.cursor_pointer().on_click(move |ev, window, cx| {
                cx.stop_propagation();
                handler(ev, window, cx);
            })
        } else {
            base.opacity(0.6)
        };
        let target = if checked { 1.0f32 } else { 0.0f32 };
        base.with_spring(
            format!("toggle-anim-{id}"),
            SpringAnimation::new(spring_toggle()).to(target),
            move |el, v| {
                let v = v.clamp(0.0, 1.0);
                // WinUI ToggleSwitch：关 = 透明底 + 45% 黑描边 + 深灰滑块；开 = 强调色底 + 白滑块
                let border = lerp_color(0x000000, ACCENT, v);
                let knob_size = 12.0 + 2.0 * v;
                let knob_left = 3.0 + v * 18.0;
                let knob_top = (18.0 - knob_size) * 0.5;
                let knob_color = lerp_color(0x5C5C5C, 0xFFFFFF, v);
                el.bg(rgb(ACCENT).opacity(v))
                    .border_1()
                    .border_color(rgb(border).opacity(0.45 + 0.55 * v))
                    .child(
                        div()
                            .absolute()
                            .left(px(knob_left))
                            .top(px(knob_top))
                            .size(px(knob_size))
                            .rounded_full()
                            .bg(rgb(knob_color)),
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
            .bg(control_bg())
            .rounded(px(4.))
            .border_1()
            .border_color(if focused { rgb(ACCENT) } else { stroke() })
            .cursor(CursorStyle::IBeam)
            .hover(move |s| s.border_color(if focused { rgb(ACCENT) } else { stroke_strong() }))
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
            "密码",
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
            .hover(|s| s.bg(ink_a(0.06)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_password = !this.show_password;
                cx.notify();
            }))
            .child(icon(
                if self.show_password { "\u{ED1A}" } else { "\u{E890}" },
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
                    .bg(ink_a(0.36))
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
                .hover(|s| s.bg(subtle_hover()))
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
            .bg(rgb(0xF9F9F9))
            .border_1()
            .border_color(stroke())
            .rounded(px(8.))
            .shadow(vec![
                BoxShadow::new(px(0.), px(8.), gpui::black().opacity(0.14)).blur_radius(px(24.)),
                BoxShadow::new(px(0.), px(1.), gpui::black().opacity(0.08)).blur_radius(px(3.)),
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
        // Win11 标题栏按钮：46×32，悬停浅灰，关闭按钮悬停红底白字
        let caption = |id: &'static str, glyph: &'static str, area: WindowControlArea| {
            div()
                .id(id)
                .w(px(46.))
                .h_full()
                .flex()
                .items_center()
                .justify_center()
                .window_control_area(area)
                .hover(|s| s.bg(ink_a(0.06)))
                .active(|s| s.bg(ink_a(0.04)))
                .child(icon(glyph, 10., TEXT))
        };
        let close_caption = div()
            .id("cap-close")
            .group("cap-close")
            .w(px(46.))
            .h_full()
            .flex()
            .items_center()
            .justify_center()
            .window_control_area(WindowControlArea::Close)
            .hover(|s| s.bg(rgb(CRITICAL)))
            .active(|s| s.bg(rgb(0xB22A1C)))
            .child(
                div()
                    .font_family(ICON_FONT)
                    .text_size(px(10.))
                    .line_height(px(11.5))
                    .text_color(rgb(TEXT))
                    .group_hover("cap-close", |s| s.text_color(rgb(0xFFFFFF)))
                    .child("\u{E8BB}"),
            );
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
                    ),
            )
            .child(caption("cap-min", "\u{E921}", WindowControlArea::Min))
            .child(caption("cap-max", "\u{E922}", WindowControlArea::Max))
            .child(close_caption)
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
                    .rounded(px(4.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .when(selected, |el| el.bg(ink_a(0.045)))
                    .hover(|s| s.bg(subtle_hover()))
                    .child(icon(glyph, 16., TEXT)),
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
                    .hover(|s| s.bg(subtle_hover()))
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
            .h_full()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(2.))
            .py(px(4.))
            .child(
                div()
                    .id("nav-pane-close")
                    .ml(px(4.))
                    .w(px(40.))
                    .h(px(36.))
                    .flex()
                    .items_center()
                    .justify_center()
                    .rounded(px(4.))
                    .cursor_pointer()
                    .hover(|s| s.bg(subtle_hover()))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.nav_open = false;
                        cx.notify();
                    }))
                    .child(icon("\u{E700}", 16., TEXT)),
            );
        for (idx, (glyph, label, page)) in rows.into_iter().enumerate() {
            if idx == 3 {
                pane = pane.child(div().flex_1().min_h(px(0.)));
            }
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
                    .hover(|s| s.bg(subtle_hover()))
                    .when(selected, |el| el.bg(ink_a(0.045)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.goto_page(page);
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
        }
        pane
    }

    // ────────────────────────── 信息条 ──────────────────────────

    /// 原版没有「信息条」这种组件：主页的提示走状态卡里的 StatusNotice（HintStyle 小字）。
    /// 设置页 / 高级页没有提示位，这里也只落一行 12px 灰字，不做底色、图标和关闭按钮。
    fn render_infobar(&self, notice: &Notice, _cx: &mut Context<Self>) -> impl IntoElement {
        let tone = if matches!(notice.severity, Severity::Error) {
            CRITICAL
        } else {
            TEXT_2
        };
        div()
            .w_full()
            .mb(px(4.))
            .text_size(px(12.))
            .line_height(px(17.))
            .text_color(rgb(tone))
            .child(notice.message.clone())
            .with_animation(("infobar", self.notice_seq), anim_in(220), |el, t| {
                el.opacity(t)
            })
    }

    // ────────────────────────── 页面：主页 ──────────────────────────

    fn render_status_card(&self, window: &Window, cx: &mut Context<Self>) -> Div {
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
                .child(spinner_el("status-spin", 24., view.tone, 0xDCE8F5))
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

        let text_col = div()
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

        let mut body = card()
            .mb(px(24.))
            .p(px(16.))
            .flex()
            .flex_col()
            .child(div().flex().items_start().gap(px(14.)).child(halo).child(text_col));

        body = body.child(
            div()
                .mt(px(16.))
                .flex()
                .gap(px(16.))
                .child(meta_cell("当前账号", account))
                .child(meta_cell("出口", operator.to_string())),
        );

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
            body = body.child(row);
        }

        // 验证码面板长在状态卡里（原版 CaptchaPanel 位置：元信息与主按钮之间）
        if let ConnState::CaptchaRequired(message) = self.snapshot.state.clone() {
            body = body.child(self.render_captcha_inline(window, cx, &message));
        }

        let busy = self.snapshot.busy.is_some();
        // 跟原版 LoginActionLabelFor 的映射一致
        let (label, glyph) = if self.snapshot.portal_down {
            ("重新检测", "\u{E72C}")
        } else if matches!(self.snapshot.state, ConnState::Online(_)) {
            ("重新登录", "\u{E72C}")
        } else if matches!(self.snapshot.busy, Some(BusyKind::Connecting)) {
            ("正在认证…", "\u{E895}")
        } else {
            ("立即连接", "\u{E7E8}")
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
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .text_color(rgb(TEXT))
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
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

        let mut out = body.child(
            div()
                .mt(px(16.))
                .flex()
                .items_center()
                .gap(px(8.))
                .child(main_btn)
                .child(more_wrap),
        );
        // 原版 StatusNotice：卡片内、主按钮下方 8px 的一行 12px 提示
        if let Some(notice) = &self.notice {
            out = out.child(
                div()
                    .mt(px(8.))
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child(notice.message.clone()),
            );
        }
        out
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
            .child(div().my(px(4.)).h(px(1.)).bg(divider()))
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
                    .rounded(px(4.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .when(selected, |el| el.bg(ink_a(0.045)))
                    .cursor_pointer()
                    .hover(|s| s.bg(subtle_hover()))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        match source {
                            OpSource::Rule => {
                                if let Some(e) = this.rule_edit.as_mut() {
                                    e.operator = idx;
                                }
                            }
                            OpSource::Guide => this.settings.operator = idx,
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

    /// 状态卡里的验证码区，版式对齐原版 CaptchaPanel：
    /// 分隔线 → 「需要验证码 / 按图输入后按回车」+「换一张」→ 图 + 输入框 + 「验证并登录」。
    fn render_captcha_inline(
        &self,
        window: &Window,
        cx: &mut Context<Self>,
        message: &str,
    ) -> Div {
        let hint: SharedString = if message.trim().is_empty() {
            "按图输入后按回车".into()
        } else {
            message.trim().to_string().into()
        };
        let image_el: AnyElement = match (&self.captcha_img, &self.captcha_error) {
            (Some(image), _) => img(image.clone())
                .w(px(98.))
                .h(px(32.))
                .with_animation(("captcha-img", self.captcha_id as usize), anim_in(220), |el, t| {
                    el.opacity(t)
                })
                .into_any_element(),
            (None, Some(_)) => div()
                .text_size(px(10.))
                .text_color(rgb(CRITICAL))
                .child("图片加载失败")
                .into_any_element(),
            _ => div()
                .size(px(24.))
                .flex()
                .items_center()
                .justify_center()
                .child(spinner_el("captcha-spin", 18., TEXT_3, 0xDDDDDD))
                .into_any_element(),
        };
        let submit_ok = self.snapshot.busy.is_none() && !self.captcha_buf.trim().is_empty();
        let submit = div()
            .id("captcha-submit")
            .flex_none()
            .h(px(32.))
            .px(px(16.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .text_size(px(14.))
            .text_color(if submit_ok { rgb(0xFFFFFF) } else { white_a(0.60) })
            .bg(if submit_ok { rgb(ACCENT) } else { ink_a(0.215) })
            .when(submit_ok, |el| {
                el.cursor_pointer()
                    .hover(|s| s.bg(rgb(ACCENT_HOVER)))
                    .active(|s| s.bg(rgb(ACCENT_PRESSED)))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.submit_captcha();
                        cx.notify();
                    }))
            })
            .child("验证并登录");
        let mut wrap = div()
            .mt(px(12.))
            .flex()
            .flex_col()
            .gap(px(8.))
            .child(div().h(px(1.)).w_full().bg(divider()).mb(px(2.)))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .flex()
                            .flex_col()
                            .gap(px(1.))
                            .child(
                                div()
                                    .text_size(px(14.))
                                    .line_height(px(19.))
                                    .text_color(rgb(TEXT))
                                    .child("需要验证码"),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .line_height(px(16.))
                                    .text_color(rgb(TEXT_2))
                                    .child(hint),
                            ),
                    )
                    .child(self.small_button(
                        "captcha-refresh",
                        "换一张",
                        true,
                        cx.listener(|this, _, _, cx| {
                            this.engine.send(Command::RefreshCaptcha);
                            this.captcha_buf.clear();
                            cx.notify();
                        }),
                    ))
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        div()
                            .flex_none()
                            .w(px(104.))
                            .h(px(38.))
                            .p(px(3.))
                            .flex()
                            .items_center()
                            .justify_center()
                            .bg(control_bg())
                            .border_1()
                            .border_color(stroke())
                            .rounded(px(4.))
                            .child(image_el),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .child(self.text_field(
                                window,
                                Field::Captcha,
                                "captcha-input",
                                None,
                                "输入图片中的字符",
                                false,
                                cx,
                            )),
                    )
                    .child(submit),
            );
        if self.captcha_img.is_none()
            && let Some(err) = &self.captcha_error
        {
            wrap = wrap.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(CRITICAL))
                    .child(format!("验证码图片加载失败：{err}（点「换一张」重试）")),
            );
        }
        wrap
    }

    fn render_quick_settings(&self, cx: &mut Context<Self>) -> Div {
        let account_desc = if self.settings.account.trim().is_empty()
            && self.snapshot.effective_account.trim().is_empty()
        {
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
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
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
                None,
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
        let count = d.devices.len();
        let loading = d.loading;
        let guard_on = self.settings.device_guard_enabled;
        let threshold = self.settings.device_guard_threshold;
        // 摘要文案跟原版 DeviceSummaryViewModel.Describe 一致
        let title = if loading && count == 0 {
            "在线设备：正在读取…".to_string()
        } else if d.error.is_some() && count == 0 {
            "在线设备暂时读不到".to_string()
        } else if count == 0 {
            if d.loaded {
                "在线设备：当前没有设备".to_string()
            } else {
                "在线设备：尚未读取".to_string()
            }
        } else if guard_on {
            format!("当前 {} 台设备在线 · 守卫阈值 {} 台", count, threshold)
        } else {
            format!("当前 {} 台设备在线", count)
        };
        let mut header = div()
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
            .hover(|s| s.bg(ink_a(0.03)))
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
            .child(icon("\u{E977}", 20., TEXT_2))
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .truncate()
                    .child(title),
            );
        if loading {
            header = header.child(spinner_el("devices-spin", 16., ACCENT, 0xDCE8F5));
        }
        header = header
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

        let mut el = card().w_full().mb(px(24.)).flex().flex_col().child(if self.show_devices {
            header
                .min_h(px(67.))
                .rounded_tl(px(8.))
                .rounded_tr(px(8.))
                .border_b_1()
                .border_color(divider())
        } else {
            header
        });
        if self.show_devices {
            let mut body = div()
                .w_full()
                .px(px(16.))
                .pb(px(8.))
                .pt(px(4.))
                .flex()
                .flex_col();
            let failed = d.error.is_some();
            if !loading && count == 0 && !failed {
                body = body.child(
                    div()
                        .pt(px(4.))
                        .text_size(px(12.))
                        .line_height(px(18.))
                        .text_color(rgb(TEXT_2))
                        .child(if d.loaded {
                            "认证门户当前没有返回在线设备。"
                        } else {
                            "尚未读取，点击刷新查看在线设备。"
                        }),
                );
            }
            if let Some(err) = &d.error {
                let retry = self.inline_link(
                    "devices-retry",
                    "重试",
                    cx.listener(|this, _, _, cx| {
                        this.engine.send(Command::RefreshDevices);
                        cx.notify();
                    }),
                );
                body = body.child(
                    div()
                        .mt(px(4.))
                        .flex()
                        .items_center()
                        .gap(px(8.))
                        .child(
                            div()
                                .flex_1()
                                .min_w(px(0.))
                                .text_size(px(12.))
                                .line_height(px(17.))
                                .text_color(rgb(TEXT_2))
                                .child(format!("设备读取失败：{err}")),
                        )
                        .child(retry),
                );
            }
            for (i, dev) in d.devices.iter().enumerate() {
                let name = if dev.device_name.trim().is_empty() {
                    if dev.mac.trim().is_empty() {
                        "未知设备".to_string()
                    } else {
                        dev.mac.clone()
                    }
                } else {
                    dev.device_name.clone()
                };
                let mut detail_parts: Vec<String> = Vec::new();
                if !dev.mac.trim().is_empty() {
                    detail_parts.push(dev.mac.clone());
                }
                if !dev.location.trim().is_empty() {
                    detail_parts.push(dev.location.clone());
                }
                if !dev.login_time.trim().is_empty() {
                    detail_parts.push(format!("上线时间 {}", dev.login_time));
                }
                let detail = detail_parts.join(" · ");
                let mut info_col = div()
                    .flex_1()
                    .min_w(px(0.))
                    .flex()
                    .flex_col()
                    .gap(px(1.))
                    .child(
                        div()
                            .text_size(px(13.))
                            .text_color(rgb(TEXT))
                            .truncate()
                            .child(name),
                    );
                if !dev.ip.trim().is_empty() {
                    info_col = info_col.child(
                        div()
                            .text_size(px(11.))
                            .line_height(px(15.))
                            .text_color(rgb(TEXT_3))
                            .truncate()
                            .child(dev.ip.clone()),
                    );
                }
                if !detail.is_empty() {
                    info_col = info_col.child(
                        div()
                            .text_size(px(11.))
                            .line_height(px(15.))
                            .text_color(rgb(TEXT_3))
                            .child(detail),
                    );
                }
                let mut row = div()
                    .py(px(8.))
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .border_t_1()
                    .border_color(divider())
                    .child(info_col)
                    .child(
                        div()
                            .flex_none()
                            .text_size(px(11.))
                            .text_color(rgb(TEXT_2))
                            .child("在线"),
                    );
                if !dev.is_current && dev.session_id.is_some() {
                    let frame_url = d.frame_url.clone();
                    let sid = dev.session_id.clone().unwrap_or_default();
                    row = row.child(self.small_button(
                        format!("devices-kick-{i}"),
                        "下线",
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
                } else if dev.is_current {
                    row = row.child(
                        div()
                            .flex_none()
                            .text_size(px(11.))
                            .text_color(rgb(TEXT_3))
                            .child("本机"),
                    );
                }
                body = body.child(row);
            }
            el = el.child(body.with_animation("devices-body-open", anim_in(200), |el, t| {
                el.opacity(t)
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
            .hover(|s| s.bg(ink_a(0.03)))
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

        let mut el = card().w_full().mb(px(24.)).flex().flex_col().child(if self.show_logs {
            header
                .min_h(px(67.))
                .rounded_tl(px(8.))
                .rounded_tr(px(8.))
                .border_b_1()
                .border_color(divider())
        } else {
            header
        });

        if self.show_logs {
            let copy_text = self.logs_text();
            let copied = self.copied_at.is_some();
            let mut body = div()
                .w_full()
                .px(px(16.))
                .pb(px(8.))
                .pt(px(8.))
                .flex()
                .flex_col()
                .gap(px(4.))
                .child(
                    div()
                        .flex()
                        .justify_end()
                        .items_center()
                        .gap(px(12.))
                        .mb(px(4.))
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
                        .child("掉线、重连、失败会记录在这里"),
                );
            } else {
                let rows: Vec<&LogEntry> = self.logs.iter().rev().collect();
                let total = rows.len();
                let mut list = div()
                    .id("log-list")
                    .relative()
                    .w_full()
                    .max_h(px(200.))
                    .overflow_y_scroll()
                    .flex()
                    .flex_col();
                for (idx, entry) in rows.into_iter().enumerate() {
                    let mut text_col = div()
                        .flex_1()
                        .min_w(px(0.))
                        .flex()
                        .flex_col()
                        .gap(px(1.))
                        .child(
                            div()
                                .text_size(px(12.))
                                .line_height(px(17.))
                                .text_color(rgb(TEXT))
                                .child(entry.text.clone()),
                        );
                    if entry.count > 1 {
                        text_col = text_col.child(
                            div()
                                .text_size(px(11.))
                                .text_color(rgb(TEXT_3))
                                .child(format!("重复 {} 次", entry.count)),
                        );
                    }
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
                                .text_color(rgb(TEXT_3))
                                .child(entry.time.clone()),
                        )
                        .child(text_col);
                    let row: AnyElement = if idx + 3 >= total {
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

    fn render_guide_card(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let field_label = |text: &'static str| -> Div {
            div().text_size(px(12.)).line_height(px(16.)).text_color(rgb(TEXT_2)).child(text)
        };
        let pw_field = self.text_field(
            window,
            Field::GuidePassword,
            "guide-password",
            None,
            "校园网密码",
            !self.show_password,
            cx,
        );
        let pw_eye = div()
            .id("guide-password-eye")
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
            .hover(|s| s.bg(ink_a(0.06)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_password = !this.show_password;
                cx.notify();
            }))
            .child(icon(
                if self.show_password { "\u{ED1A}" } else { "\u{E890}" },
                14.,
                TEXT_2,
            ));
        let pw_wrap = div()
            .relative()
            .w_full()
            .h(px(32.))
            .child(pw_field.size_full())
            .child(pw_eye);

        // 出口运营商：整行宽 ComboBox
        let mut op_wrap = div().relative().w_full().h(px(32.));
        let op_combo = div()
            .id("guide-operator")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(if self.operator_open && self.operator_source == OpSource::Guide {
                rgb(ACCENT)
            } else {
                stroke()
            })
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.operator_source = OpSource::Guide;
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
        op_wrap = op_wrap.child(op_combo);
        if self.operator_open && self.operator_source == OpSource::Guide {
            op_wrap = op_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(
                            self.render_operator_menu(300., OpSource::Guide, cx).with_animation(
                                ("menu-pop", self.menu_epoch),
                                anim_in(140),
                                |el, t| el.opacity(t).mt(px(-4.0 * (1.0 - t))),
                            ),
                        ),
                )
                .priority(1),
            );
        }

        let save_btn = div()
            .id("guide-save")
            .w_full()
            .h(px(32.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .bg(rgb(ACCENT))
            .text_size(px(14.))
            .font_weight(FontWeight::MEDIUM)
            .text_color(rgb(0xFFFFFF))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(ACCENT_HOVER)))
            .active(|s| s.bg(rgb(ACCENT_PRESSED)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.save_guide();
                cx.notify();
            }))
            .child("保存并连接");

        let mut card_el = card()
            .mb(px(8.))
            .p(px(16.))
            .flex()
            .flex_col()
            .gap(px(12.))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .child(
                        div()
                            .text_size(px(16.))
                            .line_height(px(22.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(TEXT))
                            .child("先填一下校园网账号"),
                    )
                    .child(
                        div()
                            .text_size(px(12.))
                            .line_height(px(17.))
                            .text_color(rgb(TEXT_2))
                            .child("填好点下面的按钮，连上以后就不用管了。"),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(4.))
                    .child(field_label("学号"))
                    .child(self.text_field(
                        window,
                        Field::GuideAccount,
                        "guide-account",
                        None,
                        "请输入学号",
                        false,
                        cx,
                    )),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(4.))
                    .child(field_label("密码"))
                    .child(pw_wrap),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(4.))
                    .child(field_label("出口运营商"))
                    .child(op_wrap),
            )
            .child(save_btn);
        if let Some(err) = &self.guide_error {
            card_el = card_el.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(CRITICAL))
                    .child(err.clone()),
            );
        }
        card_el
    }

    fn render_home(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        // 原版 GuideCard：还没填学号时，主页顶部先给一张登录引导卡
        if self.settings.account.trim().is_empty() {
            root = root.child(self.render_guide_card(window, cx));
        }
        root = root.child(self.render_status_card(window, cx));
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
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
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
                .gap(px(16.))
                .mb(px(4.))
                .child(icon("\u{E77B}", 20., TEXT_2))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(96.))
                        .text_size(px(14.))
                        .text_color(rgb(TEXT))
                        .child("学号"),
                )
                .child(self.text_field(window, Field::Account, "set-account", Some(240.), "学号", false, cx)),
        );

        root = root.child(
            settings_card()
                .gap(px(16.))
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
                                .truncate()
                                .child("仅保存在本机"),
                        ),
                )
                .child(self.password_field(window, cx)),
        );

        root = root.child(
            settings_card()
                .gap(px(16.))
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
                None,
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
                    None,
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
                    "\u{E945}",
                    "锁屏时保持在线",
                    Some("开启后阻止系统睡眠，关闭后息屏即暂停检测"),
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
                None,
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

        root
    }

    // ────────────────────────── 页面：高级设置 ──────────────────────────

    /// 原版 SettingsExpanderStyle 的卡片：头行（图标 + 标题/说明 + 右侧控件 + 展开箭头）,
    /// 展开区在同一张卡片里：头行底部一条通栏 1px 线，内容区上方 4px 后是内缩 16px 的 1px 线。
    fn expander_card(
        &self,
        cx: &mut Context<Self>,
        id: &'static str,
        glyph: &'static str,
        title: &'static str,
        desc: Option<&'static str>,
        expandable: bool,
        open: bool,
        flip: impl Fn(&mut AppView) + 'static,
        trailing: Option<AnyElement>,
        body: Option<Div>,
    ) -> Div {
        let open = open && expandable;
        let mut header = div()
            .id(id)
            .w_full()
            .min_h(px(68.))
            .px(px(16.))
            .py(px(12.))
            .flex()
            .items_center()
            .gap(px(12.))
            .when(expandable, |el| {
                el.cursor_pointer()
                    .hover(|s| s.bg(ink_a(0.03)))
                    .on_click(cx.listener(move |this, _, _, cx| {
                        flip(this);
                        cx.notify();
                    }))
            })
            .when(open, |el| {
                el.min_h(px(67.))
                    .rounded_tl(px(8.))
                    .rounded_tr(px(8.))
                    .border_b_1()
                    .border_color(divider())
            })
            .when(!open, |el| el.rounded(px(8.)))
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
                            .line_height(px(19.))
                            .text_color(rgb(TEXT))
                            .truncate()
                            .child(title),
                    )
                    .when_some(desc, |el, d| {
                        el.child(
                            div()
                                .text_size(px(12.))
                                .line_height(px(16.))
                                .text_color(rgb(TEXT_2))
                                .child(d),
                        )
                    }),
            );
        if let Some(t) = trailing {
            header = header.child(
                div()
                    .id(SharedString::from(format!("{id}-trail")))
                    .flex_none()
                    .flex()
                    .items_center()
                    .on_click(|_, _, cx| cx.stop_propagation())
                    .child(t),
            );
        }
        if expandable {
            header = header.child(icon(
                if open { "\u{E70E}" } else { "\u{E70D}" },
                12.,
                TEXT_2,
            ));
        }
        let mut el = card().w_full().mb(px(4.)).flex().flex_col().child(header);
        if open && let Some(b) = body {
            el = el.child(
                b.pt(px(4.))
                    .with_animation(id, anim_in(180), |el, t| el.opacity(t)),
            );
        }
        el
    }


    fn toggle_label(&self, checked: bool) -> Div {
        div()
            .text_size(px(12.))
            .text_color(rgb(TEXT_2))
            .child(if checked { "开" } else { "关" })
    }

    fn render_interval_card(&self, cx: &mut Context<Self>) -> Div {
        let secs = self.settings.check_interval_seconds;
        card()
            .mb(px(4.))
            .p(px(16.))
            .flex()
            .items_center()
            .gap(px(12.))
            .child(icon("\u{E916}", 20., TEXT_2))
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
                            .gap(px(10.))
                            .child(self.slider(cx))
                            .child(
                                div()
                                    .flex_none()
                                    .min_w(px(44.))
                                    .text_size(px(13.))
                                    .text_color(rgb(TEXT))
                                    .text_right()
                                    .child(format!("{secs} 秒")),
                            ),
                    ),
            )
    }

    fn reauth_unit_combo(&self, cx: &mut Context<Self>) -> Div {
        let day = self.reauth_unit_day;
        let mut wrap = div().relative().flex_none().w(px(80.)).h(px(32.));
        let combo = div()
            .id("reauth-unit")
            .size_full()
            .px(px(10.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
            .on_click(cx.listener(|this, _, _, cx| {
                this.reauth_unit_open = !this.reauth_unit_open;
                this.more_open = false;
                this.operator_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(
                div()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(if day { "天" } else { "小时" }),
            )
            .child(icon("\u{E70D}", 12., TEXT_2));
        wrap = wrap.child(combo);
        if self.reauth_unit_open {
            let hours = self.settings.reauthenticate_interval_hours;
            let mut item_hour = div()
                .id("reauth-unit-hour")
                .w_full()
                .px(px(10.))
                .py(px(6.))
                .rounded(px(4.))
                .flex()
                .items_center()
                .cursor_pointer()
                .hover(|s| s.bg(ink_a(0.05)))
                .child(div().text_size(px(13.)).text_color(rgb(TEXT)).child("小时"));
            if !day {
                item_hour = item_hour.bg(ink_a(0.04));
            }
            let mut item_day = div()
                .id("reauth-unit-day")
                .w_full()
                .px(px(10.))
                .py(px(6.))
                .rounded(px(4.))
                .flex()
                .items_center()
                .cursor_pointer()
                .hover(|s| s.bg(ink_a(0.05)))
                .child(div().text_size(px(13.)).text_color(rgb(TEXT)).child("天"));
            if day {
                item_day = item_day.bg(ink_a(0.04));
            }
            let menu = self.menu_panel()
                .w(px(80.))
                .flex()
                .flex_col()
                .child(item_hour.on_click(cx.listener(|this, _, _, cx| {
                    this.reauth_unit_open = false;
                    this.reauth_unit_day = false;
                    cx.notify();
                })))
                .child(item_day.on_click(cx.listener(move |this, _, _, cx| {
                    this.reauth_unit_open = false;
                    this.reauth_unit_day = true;
                    if hours > 0 && hours % 24 != 0 {
                        let days = ((hours + 12) / 24).max(1);
                        this.settings.reauthenticate_interval_hours = days * 24;
                        this.persist_and_apply();
                    }
                    cx.notify();
                })));
            wrap = wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(
                            menu.with_animation(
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

    fn render_reauth_section(&self, cx: &mut Context<Self>) -> Div {
        let hours = self.settings.reauthenticate_interval_hours;
        let checked = hours > 0;
        let open = self.adv_reauth_open && checked;
        let trailing = div()
            .flex()
            .items_center()
            .gap(px(8.))
            .child(self.toggle_label(checked))
            .child(self.toggle(
                "adv-scheduled",
                checked,
                true,
                cx.listener(|this, _, _, cx| {
                    let now_on = this.settings.reauthenticate_interval_hours == 0;
                    this.settings.reauthenticate_interval_hours = if now_on { 24 } else { 0 };
                    this.reauth_unit_open = false;
                    if now_on {
                        this.reauth_unit_day = false;
                        this.adv_reauth_open = true;
                    } else {
                        this.adv_reauth_open = false;
                    }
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
            ))
            .into_any_element();
        let day = self.reauth_unit_day;
        let shown = if hours == 0 {
            24
        } else if day {
            (hours / 24).max(1)
        } else {
            hours
        };
        let max = if day { 365 } else { 8760 };
        let body = div()
            .w_full()
            .px(px(16.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .child(div().h(px(1.)).w_full().bg(divider()))
            .child(adv_row(
                "\u{E9F3}",
                "重新认证间隔",
                None,
                false,
                div()
                    .flex()
                    .items_center()
                    .gap(px(6.))
                    .child(self.stepper(
                        "adv-reauth-hours",
                        shown,
                        72.,
                        1,
                        1,
                        max,
                        |this, v| {
                            this.settings.reauthenticate_interval_hours =
                                if this.reauth_unit_day { v * 24 } else { v };
                        },
                        cx,
                    ))
                    .child(self.reauth_unit_combo(cx)),
            ));
        self.expander_card(
            cx,
            "adv-reauth-card",
            "\u{E823}",
            "定时重新认证",
            Some("按固定间隔重新登录，期间可能短暂断网"),
            checked,
            open,
            |this| this.adv_reauth_open = !this.adv_reauth_open,
            Some(trailing),
            Some(body),
        )
    }


    fn render_guard_section(&self, cx: &mut Context<Self>) -> Div {
        let enabled = self.settings.device_guard_enabled;
        let open = self.adv_guard_open && enabled;
        let trailing = div()
            .flex()
            .items_center()
            .gap(px(8.))
            .child(self.toggle_label(enabled))
            .child(self.toggle(
                "adv-guard",
                enabled,
                true,
                cx.listener(|this, _, _, cx| {
                    this.settings.device_guard_enabled = !this.settings.device_guard_enabled;
                    this.adv_guard_open = this.settings.device_guard_enabled;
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
            ))
            .into_any_element();
        let body = div()
            .w_full()
            .px(px(16.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .child(div().h(px(1.)).w_full().bg(divider()))
            .child(adv_row(
                "\u{E8EF}",
                "设备数上限",
                Some("包含本机"),
                false,
                self.stepper(
                    "guard-threshold",
                    self.settings.device_guard_threshold,
                    96.,
                    1,
                    1,
                    50,
                    |this, v| this.settings.device_guard_threshold = v,
                    cx,
                ),
            ))
            .child(adv_row(
                "\u{E9D9}",
                "上次检测",
                None,
                true,
                div()
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .child("尚未检测"),
                    )
                    .child(self.small_button(
                        "guard-probe-now",
                        "立即检测",
                        self.snapshot.busy.is_none(),
                        cx.listener(|this, _, _, cx| {
                            this.engine.send(Command::TestConnectivity);
                            this.set_notice(Severity::Info, "正在检测网络连通性，结果会写入最近事件");
                            cx.notify();
                        }),
                    )),
            ));
        self.expander_card(
            cx,
            "adv-guard-card",
            "\u{E977}",
            "同时在线设备监测",
            Some("设备超限且连续三轮网络不通时重新登录"),
            enabled,
            open,
            |this| this.adv_guard_open = !this.adv_guard_open,
            Some(trailing),
            Some(body),
        )
    }

    fn render_failover_section(&self, cx: &mut Context<Self>) -> Div {
        let enabled = self.settings.wifi_failover_enabled;
        let open = self.adv_failover_open && enabled;
        let trailing = div()
            .flex()
            .items_center()
            .gap(px(8.))
            .child(self.toggle_label(enabled))
            .child(self.toggle(
                "adv-wifi-failover",
                enabled,
                true,
                cx.listener(|this, _, _, cx| {
                    this.settings.wifi_failover_enabled = !this.settings.wifi_failover_enabled;
                    this.adv_failover_open = this.settings.wifi_failover_enabled;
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
            ))
            .into_any_element();
        let keep = self.settings.wifi_failover_keep_fallback;
        let body = div()
            .w_full()
            .px(px(16.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .child(div().h(px(1.)).w_full().bg(divider()))
            .child(adv_row(
                "\u{E895}",
                "连续不可达轮数",
                Some("按「连接规则」中指定 SSID 规则的先后顺序轮换"),
                false,
                self.stepper(
                    "fo-rounds",
                    self.settings.wifi_failover_rounds,
                    96.,
                    1,
                    2,
                    10,
                    |this, v| this.settings.wifi_failover_rounds = v,
                    cx,
                ),
            ))
            .child(adv_row(
                "\u{E823}",
                "全失败冷却（分钟）",
                Some("本圈规则 Wi-Fi 均不可用后的等待时长"),
                true,
                self.stepper(
                    "fo-cooldown",
                    self.settings.wifi_failover_cooldown_minutes,
                    96.,
                    1,
                    1,
                    60,
                    |this, v| this.settings.wifi_failover_cooldown_minutes = v,
                    cx,
                ),
            ))
            .child(adv_row(
                "\u{E916}",
                "单次认证等待（秒）",
                Some("重登或切换 Wi-Fi 后等待恢复外网的超时"),
                true,
                self.stepper(
                    "fo-settle",
                    self.settings.wifi_failover_settle_timeout_seconds,
                    96.,
                    5,
                    15,
                    120,
                    |this, v| this.settings.wifi_failover_settle_timeout_seconds = v,
                    cx,
                ),
            ))
            .child(adv_row(
                "\u{E840}",
                "恢复后保持当前 Wi-Fi",
                Some("关闭则允许自动重连切回排在前面的高优先级 Wi-Fi"),
                true,
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(self.toggle_label(keep))
                    .child(self.toggle(
                        "fo-keep",
                        keep,
                        true,
                        cx.listener(|this, _, _, cx| {
                            this.settings.wifi_failover_keep_fallback =
                                !this.settings.wifi_failover_keep_fallback;
                            this.persist_and_apply();
                            cx.notify();
                        }),
                    )),
            ))
            .child(adv_row(
                "\u{E9D9}",
                "当前状态",
                None,
                true,
                div()
                    .text_size(px(12.))
                    .text_color(rgb(TEXT_2))
                    .child("尚未检测"),
            ))
            .child(
                div()
                    .pt(px(2.))
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child("需要至少 2 条启用的「无线（指定 SSID）」规则才能生效"),
            );
        self.expander_card(
            cx,
            "adv-failover-card",
            "\u{E701}",
            "断网自动换 Wi-Fi",
            Some("连续多轮外网不可达时先重登当前 Wi-Fi，无效再按规则顺序切换"),
            enabled,
            open,
            |this| this.adv_failover_open = !this.adv_failover_open,
            Some(trailing),
            Some(body),
        )
    }

    fn render_probe_section(&self, window: &Window, cx: &mut Context<Self>) -> Div {
        let open = self.adv_probe_open;
        let proxy = self.settings.device_guard_probe_use_proxy_fallback;
        let port_text = self
            .snapshot
            .port
            .map(|p| p.to_string())
            .unwrap_or_else(|| "—".to_string());
        let body = div()
            .w_full()
            .px(px(16.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .child(div().h(px(1.)).w_full().bg(divider()))
            .child(adv_row(
                "\u{E968}",
                "校内网址",
                Some("留空用默认地址"),
                false,
                div().flex_none().w(px(240.)).child(self.text_field(
                    window,
                    Field::ProbeTarget,
                    "adv-probe-target",
                    Some(240.),
                    "留空使用默认",
                    false,
                    cx,
                )),
            ))
            .child(adv_row(
                "\u{E839}",
                "外网网址",
                Some("判断是否真的断网"),
                true,
                div().flex_none().w(px(240.)).child(self.text_field(
                    window,
                    Field::ExternalTarget,
                    "adv-external-target",
                    Some(240.),
                    "用来判断是否真的断网",
                    false,
                    cx,
                )),
            ))
            .child(adv_row(
                "\u{E774}",
                "备用外网网址",
                Some("主外网失败时补测（逗号分隔，留空关闭）"),
                true,
                div().flex_none().w(px(240.)).child(self.text_field(
                    window,
                    Field::FallbackTargets,
                    "adv-fallback-targets",
                    Some(240.),
                    "逗号分隔，留空关闭备用",
                    false,
                    cx,
                )),
            ))
            .child(adv_row(
                "\u{E968}",
                "公网探测允许代理兜底",
                Some("直连失败时尝试系统代理，避免开代理时误报断网"),
                true,
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(self.toggle_label(proxy))
                    .child(self.toggle(
                        "guard-proxy",
                        proxy,
                        true,
                        cx.listener(|this, _, _, cx| {
                            this.settings.device_guard_probe_use_proxy_fallback =
                                !this.settings.device_guard_probe_use_proxy_fallback;
                            this.persist_and_apply();
                            cx.notify();
                        }),
                    )),
            ))
            .child(adv_row(
                "\u{E8EF}",
                "超时",
                Some("单次探测等待秒数"),
                true,
                div()
                    .flex()
                    .flex_none()
                    .items_center()
                    .gap(px(6.))
                    .child(self.stepper(
                        "guard-timeout",
                        self.settings.device_guard_probe_timeout_seconds,
                        96.,
                        1,
                        1,
                        30,
                        |this, v| this.settings.device_guard_probe_timeout_seconds = v,
                        cx,
                    ))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .child("秒"),
                    ),
            ))
            .child(
                div()
                    .pt(px(4.))
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child(format!("当前连接入口 {port_text}")),
            );
        self.expander_card(
            cx,
            "adv-probe-card",
            "\u{E774}",
            "网络连通性检测",
            Some("同时用于设备监测与断网自动换 Wi-Fi"),
            true,
            open,
            |this| this.adv_probe_open = !this.adv_probe_open,
            None,
            Some(body),
        )
    }

    fn render_raw_log_section(&self, cx: &mut Context<Self>) -> Div {
        let open = self.adv_raw_open;
        let path = raw_log_path();
        let path_text = path.display().to_string();
        let copy_text = self.raw_lines.join("\n");
        let mut body = div()
            .w_full()
            .px(px(16.))
            .pb(px(12.))
            .flex()
            .flex_col()
            .gap(px(8.))
            .child(div().h(px(1.)).w_full().bg(divider()));
        let mut list = div()
            .id("raw-log-list")
            .w_full()
            .max_h(px(220.))
            .overflow_y_scroll()
            .flex()
            .flex_col();
        if self.raw_lines.is_empty() {
            list = list.child(
                div()
                    .py(px(4.))
                    .text_size(px(12.))
                    .text_color(rgb(TEXT_2))
                    .child("还没有原始日志"),
            );
        } else {
            let start = self.raw_lines.len().saturating_sub(400);
            for line in &self.raw_lines[start..] {
                let (time, text) = split_raw_log_line(line);
                list = list.child(
                    div()
                        .py(px(3.))
                        .flex()
                        .items_start()
                        .gap(px(8.))
                        .child(
                            div()
                                .flex_none()
                                .w(px(144.))
                                .text_size(px(11.))
                                .text_color(rgb(TEXT_3))
                                .child(time),
                        )
                        .child(
                            div()
                                .flex_1()
                                .min_w(px(0.))
                                .text_size(px(11.5))
                                .line_height(px(16.))
                                .text_color(rgb(TEXT_2))
                                .child(text),
                        ),
                );
            }
        }
        body = body.child(list).child(
            div()
                .flex()
                .flex_col()
                .items_start()
                .gap(px(4.))
                .child(self.inline_link(
                    "raw-copy",
                    "复制全部",
                    cx.listener(move |this, _, _, cx| {
                        cx.write_to_clipboard(ClipboardItem::new_string(copy_text.clone()));
                        this.set_notice(Severity::Info, "原始日志已复制到剪贴板");
                        cx.notify();
                    }),
                ))
                .child(self.inline_link(
                    "raw-open",
                    "打开完整日志文件",
                    cx.listener(move |_, _, _, cx| {
                        cx.open_url(&path_text);
                    }),
                )),
        );
        self.expander_card(
            cx,
            "adv-raw-card",
            "\u{E8A5}",
            "原始日志",
            Some("最近 2000 条逐条记录，含请求、响应、耗时和异常详情"),
            true,
            open,
            |this| {
                this.adv_raw_open = !this.adv_raw_open;
                if this.adv_raw_open {
                    this.raw_lines = load_raw_log_lines();
                }
            },
            None,
            Some(body),
        )
    }

    fn render_rules_section(&self, _window: &Window, cx: &mut Context<Self>) -> Div {
        let open = self.adv_rules_open;
        let trailing = self
            .small_button(
                "rule-add",
                "添加规则",
                true,
                cx.listener(|this, _, _, cx| {
                    this.adv_rules_open = true;
                    this.begin_new_rule();
                    cx.notify();
                }),
            )
            .into_any_element();
        let rules = self.settings.connection_rules.clone();
        let current_link = match self.snapshot.ssid.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => format!("无线 · SSID『{s}』"),
            None => "有线".to_string(),
        };
        let active_rule = self.snapshot.effective_rule.as_deref().and_then(|label| {
            self.settings
                .connection_rules
                .iter()
                .find(|r| format!("{}规则", r.match_label()) == label && !r.account.trim().is_empty())
        });
        let source = match active_rule {
            Some(r) => match r.match_type {
                1 => "无线（任意 SSID）".to_string(),
                2 => format!("无线（指定 SSID『{}』）", r.ssid.trim()),
                _ => "有线".to_string(),
            },
            None => "默认账号".to_string(),
        };
        let active_text = format!(
            "当前使用：{source} · {}",
            operator_name(self.snapshot.effective_operator)
        );
        let mut body = div()
            .w_full()
            .px(px(16.))
            .pb(px(8.))
            .flex()
            .flex_col()
            .child(div().h(px(1.)).w_full().bg(divider()))
            .child(
                div()
                    .min_h(px(48.))
                    .py(px(6.))
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .child(
                        div()
                            .flex_1()
                            .text_size(px(14.))
                            .text_color(rgb(TEXT))
                            .child("当前接入"),
                    )
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(rgb(TEXT_2))
                            .child(current_link),
                    ),
            )
            .child(
                div()
                    .pt(px(4.))
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(TEXT_2))
                    .child(active_text),
            )
            .child(
                div()
                    .mt(px(8.))
                    .mb(px(2.))
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(self.small_button(
                        "rules-copy",
                        "复制规则",
                        !rules.is_empty(),
                        cx.listener(|this, _, _, cx| {
                            let token = export_rules_token(&this.settings.connection_rules);
                            cx.write_to_clipboard(ClipboardItem::new_string(token));
                            this.set_notice(Severity::Info, "规则已复制到剪贴板");
                            cx.notify();
                        }),
                    ))
                    .child(self.small_button(
                        "rules-paste",
                        "粘贴同步",
                        true,
                        cx.listener(|this, _, _, cx| {
                            let Some(text) = cx.read_from_clipboard().and_then(|c| c.text()) else {
                                this.set_notice(Severity::Warning, "剪贴板里没有文本");
                                cx.notify();
                                return;
                            };
                            match parse_rules_token(&text) {
                                Ok(incoming) => {
                                    let (added, updated) =
                                        merge_pasted_rules(&mut this.settings.connection_rules, incoming);
                                    this.settings.normalize();
                                    this.persist_and_apply();
                                    this.set_notice(
                                        Severity::Success,
                                        format!("已粘贴同步规则：新增 {added} 条，更新 {updated} 条"),
                                    );
                                }
                                Err(e) => this.set_notice(Severity::Error, e),
                            }
                            cx.notify();
                        }),
                    )),
            );
        if rules.is_empty() {
            body = body.child(
                div()
                    .mt(px(8.))
                    .text_size(px(12.))
                    .line_height(px(18.))
                    .text_color(rgb(TEXT_2))
                    .child("比如宿舍和教学楼用不同账号。"),
            );
        }
        let mut list = div().mt(px(4.)).flex().flex_col();
        for (i, rule) in rules.iter().enumerate() {
            let has_pw = config::rule_has_password(rule);
            let active_label = format!("{}规则", rule.match_label());
            let is_active = self.snapshot.effective_rule.as_deref() == Some(active_label.as_str());
            let detail = format!(
                "账号 {} · 出口 {} · 密码{}{}",
                if rule.account.trim().is_empty() {
                    "（未填）".to_string()
                } else {
                    rule.account.clone()
                },
                operator_name(rule.operator),
                if has_pw { "已设置" } else { "未设置" },
                if rule.enabled { "" } else { " · 已停用" },
            );
            let mut title_row = div()
                .flex()
                .items_center()
                .gap(px(6.))
                .child(
                    div()
                        .text_size(px(13.))
                        .text_color(rgb(TEXT))
                        .truncate()
                        .child(rule_match_text(rule)),
                );
            if is_active {
                title_row = title_row.child(
                    div()
                        .flex_none()
                        .px(px(5.))
                        .py(px(1.))
                        .rounded(px(3.))
                        .bg(rgb(0xDFF6DD))
                        .text_size(px(10.))
                        .text_color(rgb(SUCCESS))
                        .child("使用中"),
                );
            }
            let row = div()
                .py(px(8.))
                .flex()
                .items_center()
                .gap(px(8.))
                .border_t_1()
                .border_color(divider())
                .child(
                    div()
                        .flex_1()
                        .min_w(px(0.))
                        .flex()
                        .flex_col()
                        .gap(px(1.))
                        .when(!rule.enabled, |el| el.opacity(0.62))
                        .child(title_row)
                        .child(
                            div()
                                .text_size(px(11.))
                                .line_height(px(15.))
                                .text_color(rgb(TEXT_3))
                                .child(detail),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(2.))
                        .child(self.small_button(
                            format!("rule-up-{i}"),
                            "↑",
                            i > 0,
                            cx.listener(move |this, _, _, cx| {
                                if i > 0 && i < this.settings.connection_rules.len() {
                                    this.settings.connection_rules.swap(i, i - 1);
                                    if let Some(e) = this.rule_edit.as_mut() {
                                        if e.index == Some(i) {
                                            e.index = Some(i - 1);
                                        } else if e.index == Some(i - 1) {
                                            e.index = Some(i);
                                        }
                                    }
                                    this.persist_and_apply();
                                    cx.notify();
                                }
                            }),
                        ))
                        .child(self.small_button(
                            format!("rule-down-{i}"),
                            "↓",
                            i + 1 < rules.len(),
                            cx.listener(move |this, _, _, cx| {
                                if i + 1 < this.settings.connection_rules.len() {
                                    this.settings.connection_rules.swap(i, i + 1);
                                    if let Some(e) = this.rule_edit.as_mut() {
                                        if e.index == Some(i) {
                                            e.index = Some(i + 1);
                                        } else if e.index == Some(i + 1) {
                                            e.index = Some(i);
                                        }
                                    }
                                    this.persist_and_apply();
                                    cx.notify();
                                }
                            }),
                        ))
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
                        )),
                );
            list = list.child(row);
        }
        if !rules.is_empty() {
            body = body
                .child(list)
                .child(
                    div()
                        .pt(px(4.))
                        .text_size(px(12.))
                        .line_height(px(18.))
                        .text_color(rgb(TEXT_2))
                        .child("按从上到下顺序优先检索并连接可用 Wi-Fi；没命中任何规则时，用上面的默认账号。"),
                );
        }
        self.expander_card(
            cx,
            "adv-rules-card",
            "\u{E8F1}",
            "按网络选账号",
            None,
            true,
            open,
            |this| this.adv_rules_open = !this.adv_rules_open,
            Some(trailing),
            Some(body),
        )
    }

    fn render_rule_editor(&self, window: &Window, cx: &mut Context<Self>) -> Option<AnyElement> {
        let edit = self.rule_edit.as_ref()?;
        let dialog_row = |label: &'static str, desc: &'static str, control: AnyElement| -> Div {
            div()
                .flex()
                .flex_col()
                .gap(px(4.))
                .child(
                    div()
                        .text_size(px(14.))
                        .line_height(px(19.))
                        .text_color(rgb(TEXT))
                        .child(label),
                )
                .child(
                    div()
                        .text_size(px(12.))
                        .line_height(px(16.))
                        .text_color(rgb(TEXT_2))
                        .child(desc),
                )
                .child(control)
        };
        let mut panel = div()
            .w(px(368.))
            .p(px(24.))
            // ContentDialog 的底色是不透明的 SolidBackgroundFillColorBase，不能沿用半透明卡片底
            .bg(rgb(0xF9F9F9))
            .border_1()
            .border_color(stroke())
            .rounded(px(8.))
            .shadow(vec![
                BoxShadow::new(px(0.), px(8.), gpui::black().opacity(0.16)).blur_radius(px(24.)),
                BoxShadow::new(px(0.), px(1.), gpui::black().opacity(0.06)).blur_radius(px(3.)),
            ])
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(
                div()
                    .mb(px(6.))
                    .text_size(px(20.))
                    .line_height(px(28.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(TEXT))
                    .child(if edit.index.is_some() { "编辑连接规则" } else { "添加连接规则" }),
            );

        // 匹配方式：原版是 ComboBox（有线 / 无线（任意 SSID）/ 无线（指定 SSID））
        let mt_labels = ["有线", "无线（任意 SSID）", "无线（指定 SSID）"];
        let mut mt_wrap = div().relative().w_full().h(px(32.));
        let mt_combo = div()
            .id("rule-mt")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(if self.rule_mt_open { rgb(ACCENT) } else { stroke() })
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
            .on_click(cx.listener(|this, _, _, cx| {
                this.rule_mt_open = !this.rule_mt_open;
                this.operator_open = false;
                this.more_open = false;
                this.menu_epoch += 1;
                cx.notify();
            }))
            .child(
                div()
                    .text_size(px(14.))
                    .text_color(rgb(TEXT))
                    .child(mt_labels[edit.match_type.min(2) as usize]),
            )
            .child(icon("\u{E70D}", 12., TEXT_2));
        mt_wrap = mt_wrap.child(mt_combo);
        if self.rule_mt_open {
            let mut menu = self.menu_panel().w(px(320.));
            for mt in 0..3u8 {
                let selected = edit.match_type == mt;
                let id = match mt {
                    0 => "rule-mt-0",
                    1 => "rule-mt-1",
                    _ => "rule-mt-2",
                };
                menu = menu.child(
                    div()
                        .id(id)
                        .h(px(32.))
                        .px(px(10.))
                        .flex()
                        .items_center()
                        .gap(px(6.))
                        .rounded(px(4.))
                        .text_size(px(14.))
                        .text_color(rgb(TEXT))
                        .when(selected, |el| el.bg(ink_a(0.045)))
                        .cursor_pointer()
                        .hover(|s| s.bg(subtle_hover()))
                        .on_click(cx.listener(move |this, _, _, cx| {
                            if let Some(e) = this.rule_edit.as_mut() {
                                e.match_type = mt;
                                if mt != 2 {
                                    e.ssid.clear();
                                }
                            }
                            this.rule_mt_open = false;
                            this.rule_error = None;
                            cx.notify();
                        }))
                        .child(div().flex_1().child(mt_labels[mt as usize]))
                        .when(selected, |el| el.child(icon("\u{E73E}", 12., ACCENT))),
                );
            }
            mt_wrap = mt_wrap.child(
                deferred(
                    anchored()
                        .anchor(Anchor::TopLeft)
                        .offset(point(px(0.), px(36.)))
                        .snap_to_window_with_margin(px(8.))
                        .child(menu.with_animation(("menu-pop", self.menu_epoch), anim_in(140), |el, t| {
                            el.opacity(t).mt(px(-4.0 * (1.0 - t)))
                        })),
                )
                .priority(1),
            );
        }
        panel = panel.child(dialog_row(
            "匹配方式",
            "按当前接入方式决定这条规则何时生效",
            mt_wrap.into_any_element(),
        ));

        // SSID：原版一直显示，只在「无线（指定 SSID）」时可填
        let ssid_control: AnyElement = if edit.match_type == 2 {
            self.text_field(window, Field::RuleSsid, "rule-ssid", None, "例如：校园网", false, cx)
                .into_any_element()
        } else {
            div()
                .w_full()
                .h(px(32.))
                .px(px(10.))
                .flex()
                .items_center()
                .rounded(px(4.))
                .bg(ink_a(0.03))
                .border_1()
                .border_color(ink_a(0.08))
                .occlude()
                .child(
                    div()
                        .text_size(px(14.))
                        .text_color(rgb(TEXT_3))
                        .child("例如：校园网"),
                )
                .into_any_element()
        };
        panel = panel.child(dialog_row(
            "SSID",
            "无线网络的名称，只在「无线（指定 SSID）」时生效",
            ssid_control,
        ));

        panel = panel.child(dialog_row(
            "账号",
            "登录校园网用的学号",
            self.text_field(window, Field::RuleAccount, "rule-account", None, "学号", false, cx)
                .into_any_element(),
        ));

        // 密码：原版是 PasswordBox（带小眼睛、默认只显示圆点），新建必填，编辑留空不改
        let pw_placeholder: &'static str = if edit.index.is_some() {
            "留空表示不修改"
        } else {
            "校园网密码"
        };
        let pw_field = self.text_field(
            window,
            Field::RulePassword,
            "rule-password",
            None,
            pw_placeholder,
            !self.show_rule_password,
            cx,
        );
        let pw_eye = div()
            .id("rule-password-eye")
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
            .hover(|s| s.bg(ink_a(0.06)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.show_rule_password = !this.show_rule_password;
                cx.notify();
            }))
            .child(icon(
                if self.show_rule_password { "\u{ED1A}" } else { "\u{E890}" },
                14.,
                TEXT_2,
            ));
        let pw_control = div()
            .relative()
            .w_full()
            .h(px(32.))
            .child(pw_field.size_full())
            .child(pw_eye);
        panel = panel.child(dialog_row(
            "密码",
            "该学号对应的密码，编辑时留空表示不修改",
            pw_control.into_any_element(),
        ));

        let mut op_wrap = div().relative().flex_none().w_full().h(px(32.));
        let op_combo = div()
            .id("rule-operator")
            .size_full()
            .px(px(11.))
            .flex()
            .items_center()
            .justify_between()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(if self.operator_open && self.operator_source == OpSource::Rule {
                rgb(ACCENT)
            } else {
                stroke()
            })
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
            .on_click(cx.listener(|this, _, _, cx| {
                this.operator_open = !this.operator_open;
                this.operator_source = OpSource::Rule;
                this.rule_mt_open = false;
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
                            self.render_operator_menu(320., OpSource::Rule, cx).with_animation(
                                ("menu-pop", self.menu_epoch),
                                anim_in(140),
                                |el, t| el.opacity(t).mt(px(-4.0 * (1.0 - t))),
                            ),
                        ),
                )
                .priority(1),
            );
        }
        panel = panel.child(dialog_row(
            "出口",
            "运营商出口，决定这段流量从哪条链路出去",
            op_wrap.into_any_element(),
        ));

        // 原版 ContentDialog 的 ErrorTextStyle：校验没过不关对话框，错误贴在表单末尾
        if let Some(err) = &self.rule_error {
            panel = panel.child(
                div()
                    .text_size(px(12.))
                    .line_height(px(17.))
                    .text_color(rgb(CRITICAL))
                    .child(err.clone()),
            );
        }

        let save_btn = div()
            .id("rule-save")
            .h(px(32.))
            .px(px(16.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .bg(rgb(ACCENT))
            .text_size(px(14.))
            .text_color(rgb(0xFFFFFF))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(ACCENT_HOVER)))
            .active(|s| s.bg(rgb(ACCENT_PRESSED)))
            .on_click(cx.listener(|this, _, _, cx| {
                this.save_rule_edit();
                cx.notify();
            }))
            .child("保存");
        let cancel_btn = div()
            .id("rule-cancel")
            .h(px(32.))
            .px(px(16.))
            .flex()
            .items_center()
            .justify_center()
            .rounded(px(4.))
            .bg(control_bg())
            .border_1()
            .border_color(stroke())
            .text_size(px(14.))
            .text_color(rgb(TEXT))
            .cursor_pointer()
            .hover(|s| s.bg(control_hover()).border_color(stroke_strong()))
            .on_click(cx.listener(|this, _, _, cx| {
                this.rule_edit = None;
                this.rule_error = None;
                this.rule_mt_open = false;
                cx.notify();
            }))
            .child("取消");
        panel = panel.child(
            div()
                .mt(px(4.))
                .flex()
                .items_center()
                .justify_end()
                .gap(px(8.))
                .child(save_btn)
                .child(cancel_btn),
        );

        Some(
            panel
                .with_animation(("rule-edit", self.rule_epoch), anim_in(160), |el, t| {
                    el.opacity(t).mt(px(6.0 * (1.0 - t)))
                })
                .into_any_element(),
        )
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
        root = root.child(group_header("同时在线设备", false));
        root = root.child(self.render_guard_section(cx));
        root = root.child(self.render_failover_section(cx));
        root = root.child(self.render_probe_section(window, cx));
        root = root.child(group_header("连接规则", false));
        root = root.child(self.render_rules_section(window, cx));
        root = root.child(group_header("调试", false));
        root = root.child(self.render_raw_log_section(cx));
        root
    }

    // ────────────────────────── 页面：关于 ──────────────────────────

    fn render_about(&self, cx: &mut Context<Self>) -> Div {
        let mut root = div().w_full().max_w(px(640.)).flex().flex_col();
        root = root.child(page_title("关于"));

        root = root.child(
            settings_card()
                .mb(px(4.))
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
                                .child(format!("版本 {}", APP_VERSION)),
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

        let menu_open =
            self.more_open || self.operator_open || self.reauth_unit_open || self.rule_mt_open;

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
                        .bg(white_a(0.80))
                        .border_l_1()
                        .border_t_1()
                        .border_color(ink_a(0.08))
                        .rounded_tl(px(8.))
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
                        .bg(rgb(0xF9F9F9))
                        .border_r_1()
                        .border_color(stroke())
                        .shadow(vec![
                            BoxShadow::new(px(4.), px(0.), gpui::black().opacity(0.12))
                                .blur_radius(px(16.))
                        ])
                        .child(self.render_nav_pane(cx))
                        .with_animation(("nav-pane", self.nav_epoch), anim_in(200), |el, t| {
                            el.left(px(-200.0 + 200.0 * t))
                        }),
                );
        }

        // 规则编辑：原版是 ContentDialog（遮罩 + 居中白卡），盖在标题栏以下的整个内容区
        if self.rule_edit.is_some() {
            let dialog = self.render_rule_editor(&*window, cx);
            body = body.child(
                div()
                    .id("dialog-layer")
                    .absolute()
                    .top(px(0.))
                    .left(px(0.))
                    .w_full()
                    .h_full()
                    .occlude()
                    .flex()
                    .items_center()
                    .justify_center()
                    .bg(gpui::black().opacity(0.30))
                    .on_mouse_down(
                        MouseButton::Left,
                        cx.listener(|this, _: &MouseDownEvent, _, cx| {
                            this.close_menus();
                            cx.notify();
                        }),
                    )
                    .child(dialog.unwrap_or_else(|| div().into_any_element())),
            );
        }

        div()
            .id("root")
            .font_family(FONT)
            .text_size(px(14.))
            .text_color(rgb(TEXT))
            .when(!self.mica, |el| el.bg(rgb(BG)))
            .size_full()
            .flex()
            .flex_col()
            .child(self.render_titlebar())
            .child(body)
    }
}
