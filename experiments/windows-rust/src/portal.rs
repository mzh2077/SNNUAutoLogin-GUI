//! 陕西师范大学校园网 Portal 客户端（纯 HTTP）。
//! 协议要点与 `Shared/Services/PortalClient.cs` 一致：
//!   - 门户根 `http://202.117.144.205/` 会按接入线路分配端口（8601/8602/8603...）
//!   - 登录页 `/snnuportal/login`，表单字段 account / password / yys（mobile/unicom/telecom，空=校园网）
//!   - 状态页 `/snnuportal/userstatus.jsp`，页面 GB2312/GB18030 编码，含「当前登录账号」即在线
//!   - 在线设备在 userstatus.jsp 内嵌的 iframe（auth_my_state.php）里，强制下线走 type=dm
//!   - 断开本机走 `/snnuportal/logoff`
//!
//! 每个端口一个独立的 cookie 会话（ureq Agent），端口之间互不串味。

use std::collections::HashMap;
use std::io::Read as _;
use std::sync::LazyLock;
use std::time::Duration;

use regex::Regex;

pub const PORTAL_HOST: &str = "202.117.144.205";
pub const KNOWN_PORTS: [u16; 11] = [8603, 8601, 8602, 8605, 8609, 8604, 8606, 8607, 8608, 8610, 8600];

const UA: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OnlineInfo {
    pub account: Option<String>,
    pub ip: Option<String>,
    pub login_time: Option<String>,
}

#[derive(Debug, Clone)]
pub enum ProbeResult {
    Online(OnlineInfo),
    Offline,
    Unreachable(String),
}

#[derive(Debug, Clone)]
pub enum LoginOutcome {
    Success { already_online: bool, info: OnlineInfo },
    NeedCaptcha(String),
    Failed(String),
}

#[derive(Debug, Clone)]
pub struct CaptchaImage {
    pub bytes: Vec<u8>,
    #[allow(dead_code)]
    pub content_type: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OnlineDevice {
    pub ip: String,
    pub mac: String,
    pub login_time: String,
    pub device_name: String,
    pub location: String,
    pub session_id: Option<String>,
    pub is_current: bool,
}

#[derive(Debug, Clone)]
pub struct DeviceListResult {
    pub devices: Vec<OnlineDevice>,
    pub frame_url: String,
    pub port: u16,
}

pub struct PortalClient {
    agents: HashMap<u16, ureq::Agent>,
    discover_agent: ureq::Agent,
    /// 每个端口最近一次解析到的登录页（验证码提交要与取图落在同一个会话）
    pages: HashMap<u16, ParsedLoginPage>,
}

struct RawResponse {
    status: u16,
    content_type: String,
    body: Vec<u8>,
}

fn build_agent() -> ureq::Agent {
    ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(4))
        .timeout_read(Duration::from_secs(8))
        .timeout_write(Duration::from_secs(8))
        .redirects(0)
        .user_agent(UA)
        .build()
}

impl PortalClient {
    pub fn new() -> Self {
        Self {
            agents: HashMap::new(),
            discover_agent: build_agent(),
            pages: HashMap::new(),
        }
    }

    fn agent(&mut self, port: u16) -> ureq::Agent {
        self.agents.entry(port).or_insert_with(build_agent).clone()
    }

    /// 门户根（不带端口）返回的 JS 里带服务端临时分配的端口。
    pub fn discover_port(&mut self) -> Option<u16> {
        static RE: LazyLock<Regex> = LazyLock::new(|| {
            Regex::new(&format!(r"{}:(\d{{2,5}})", regex::escape(PORTAL_HOST))).unwrap()
        });
        static RE2: LazyLock<Regex> =
            LazyLock::new(|| Regex::new(r#"(?i)location\s*=\s*['"][^'"]*:(\d{2,5})"#).unwrap());
        let resp = get_with(&self.discover_agent, &format!("http://{PORTAL_HOST}/")).ok()?;
        let html = decode_body(&resp.body, &resp.content_type);
        for cap in RE.captures_iter(&html) {
            if let Ok(port) = cap[1].parse::<u16>()
                && KNOWN_PORTS.contains(&port)
            {
                return Some(port);
            }
        }
        for cap in RE2.captures_iter(&html) {
            if let Ok(port) = cap[1].parse::<u16>()
                && KNOWN_PORTS.contains(&port)
            {
                return Some(port);
            }
        }
        None
    }

    pub fn status(&mut self, port: u16) -> ProbeResult {
        let url = format!("{}userstatus.jsp", root(port));
        let agent = self.agent(port);
        let resp = match get_with(&agent, &url) {
            Ok(r) => r,
            Err(e) => return ProbeResult::Unreachable(e),
        };
        if resp.status >= 400 {
            return ProbeResult::Unreachable(format!("状态页返回 HTTP {}", resp.status));
        }
        let html = decode_body(&resp.body, &resp.content_type);
        match extract_online(&html) {
            Some(info) => ProbeResult::Online(info),
            None => ProbeResult::Offline,
        }
    }

    /// 登录。`force` 为真时跳过「已在线就直接返回」的快捷路径；
    /// `captcha` 为 Some 时带上用户填写的验证码并复用取图时的登录页会话。
    pub fn login(
        &mut self,
        port: u16,
        account: &str,
        operator: u8,
        password: &str,
        captcha: Option<&str>,
        force: bool,
    ) -> LoginOutcome {
        let account = account.trim();
        if account.is_empty() {
            return LoginOutcome::Failed("账号不能为空".into());
        }
        if password.is_empty() {
            return LoginOutcome::Failed("密码不能为空".into());
        }
        let captcha = captcha.map(str::trim).filter(|c| !c.is_empty());

        let (base_account, op) = resolve_account(account, operator);
        let yys = match op {
            1 => "mobile",
            2 => "unicom",
            3 => "telecom",
            _ => "",
        };

        // 已在线就不重复提交
        if !force
            && captcha.is_none()
            && let ProbeResult::Online(info) = self.status(port)
        {
            return LoginOutcome::Success { already_online: true, info };
        }

        let page = match (captcha, self.pages.get(&port).cloned()) {
            (Some(_), Some(cached)) if cached.captcha_field.is_some() => cached,
            _ => match self.load_login_page(port) {
                Ok(Some(page)) => page,
                Ok(None) => {
                    return LoginOutcome::Failed("无法解析登录页（Portal 可能已改版）".into());
                }
                Err(e) => return LoginOutcome::Failed(e),
            },
        };
        if let Some(info) = page.already_online {
            return LoginOutcome::Success { already_online: true, info };
        }
        if !page.has_password && page.captcha_field.is_none() {
            return LoginOutcome::Failed("登录页里没有密码输入框（Portal 可能已改版）".into());
        }
        if page.captcha_field.is_some() && captcha.is_none() {
            return LoginOutcome::NeedCaptcha("本次登录需要输入图片验证码".into());
        }

        let mut form: Vec<(String, String)> = page
            .hidden
            .iter()
            .filter(|(k, _)| {
                let kl = k.to_ascii_lowercase();
                !(kl == "account"
                    || kl == "password"
                    || kl == "checkcode"
                    || kl == "yys"
                    || Some(k.as_str()) == page.captcha_field.as_deref())
            })
            .cloned()
            .collect();
        form.push(("account".into(), base_account));
        form.push(("password".into(), password.into()));
        if !yys.is_empty() {
            form.push(("yys".into(), yys.into()));
        }
        if let (Some(field), Some(code)) = (&page.captcha_field, captcha) {
            form.push((field.clone(), code.to_string()));
        }
        let body = form_encode(&form);

        let mut endpoints = Vec::new();
        if let Some(action) = &page.form_action {
            let abs = absolute_url(port, action);
            if abs.starts_with(&format!("http://{PORTAL_HOST}")) {
                endpoints.push(abs);
            }
        }
        for fallback in [root(port) + "login", root(port) + "login.jsp"] {
            if !endpoints.contains(&fallback) {
                endpoints.push(fallback);
            }
        }

        let agent = self.agent(port);
        let mut last_error = "登录失败".to_string();
        for url in endpoints {
            let resp = match post_form_with(&agent, &url, &body) {
                Ok(r) => r,
                Err(e) => {
                    last_error = e;
                    continue;
                }
            };
            let html = decode_body(&resp.body, &resp.content_type);
            if let Some(info) = extract_online(&html) {
                self.pages.remove(&port);
                return LoginOutcome::Success { already_online: false, info };
            }
            let extracted = extract_error(&html);
            if let Some(err) = &extracted {
                last_error = err.clone();
            }
            let again = parse_login_page(&html, port);
            if again.captcha_field.is_some() {
                let message = if extracted.as_deref().is_some_and(|e| e.contains("验证码")) {
                    "验证码不正确，已刷新，请重新输入".to_string()
                } else {
                    extracted.unwrap_or_else(|| last_error.clone())
                };
                self.pages.insert(port, again);
                return LoginOutcome::NeedCaptcha(message);
            }
            if extracted.is_some() {
                break; // 门户已明确返回认证错误，不再往备用端点重复提交
            }
            if !again.has_password {
                break;
            }
        }

        // 有的实现登录成功但页面跳转慢，最后按状态页再确认一次
        if let ProbeResult::Online(info) = self.status(port) {
            self.pages.remove(&port);
            return LoginOutcome::Success { already_online: false, info };
        }
        LoginOutcome::Failed(last_error)
    }

    /// 取一张验证码图片：重新拉一遍登录页，保证「图片 → 提交」落在同一个会话里。
    pub fn fetch_captcha(&mut self, port: u16) -> Result<CaptchaImage, String> {
        let page = match self.load_login_page(port)? {
            Some(p) => p,
            None => return Err("无法解析登录页".into()),
        };
        if page.already_online.is_some() {
            return Err("当前已在线，不需要验证码".into());
        }
        let Some(url) = page.captcha_image_url.clone() else {
            return Err("登录页里没有找到验证码图片地址".into());
        };
        let agent = self.agent(port);
        let resp = get_with(&agent, &url)?;
        if resp.status >= 400 {
            return Err(format!("验证码图片返回 HTTP {}", resp.status));
        }
        let looks_image = resp.content_type.starts_with("image/")
            || resp.body.starts_with(&[0x89, 0x50, 0x4E, 0x47])
            || resp.body.starts_with(&[0xFF, 0xD8, 0xFF])
            || resp.body.starts_with(b"GIF8")
            || resp.body.starts_with(b"BM");
        if resp.body.len() < 32 || !looks_image {
            return Err("门户返回的不是验证码图片（会话可能已失效）".into());
        }
        Ok(CaptchaImage {
            bytes: resp.body,
            content_type: resp.content_type,
        })
    }

    fn load_login_page(&mut self, port: u16) -> Result<Option<ParsedLoginPage>, String> {
        let url = format!("{}login", root(port));
        let agent = self.agent(port);
        let resp = get_with(&agent, &url)?;
        let html = decode_body(&resp.body, &resp.content_type);
        if let Some(info) = extract_online(&html) {
            let page = ParsedLoginPage {
                already_online: Some(info),
                ..Default::default()
            };
            self.pages.insert(port, page.clone());
            return Ok(Some(page));
        }
        let page = parse_login_page(&html, port);
        if page.captcha_image_url.is_none() {
            // 有的页面验证码图片地址写在 JS 里
            if let Some(m) = find_captcha_img_in_js(&html) {
                let mut p = page.clone();
                p.captcha_image_url = Some(absolute_url(port, &m));
                self.pages.insert(port, p.clone());
                return Ok(Some(p));
            }
        }
        self.pages.insert(port, page.clone());
        Ok(Some(page))
    }

    /// 拉取账号下的在线设备列表（userstatus.jsp 的 iframe 表格）。
    pub fn online_devices(
        &mut self,
        port: u16,
        auth_port: Option<u16>,
    ) -> Result<DeviceListResult, String> {
        let mut tried = Vec::new();
        let mut order = vec![port];
        if let Some(p) = auth_port {
            order.push(p);
        }
        if let Some(p) = self.discover_port() {
            order.push(p);
        }
        order.extend([8603, 8601, 8602]);

        let mut last_err = "未认证，无法获取在线设备".to_string();
        for p in order {
            if tried.contains(&p) {
                continue;
            }
            tried.push(p);
            match self.try_devices_on_port(p) {
                Ok(res) => return Ok(res),
                Err(DevicesError::Authoritative(msg)) => return Err(msg),
                Err(DevicesError::Retry(msg)) => last_err = msg,
            }
        }
        Err(last_err)
    }

    fn try_devices_on_port(&mut self, port: u16) -> Result<DeviceListResult, DevicesError> {
        let agent = self.agent(port);
        let status_url = format!("{}userstatus.jsp", root(port));
        let resp = match get_with(&agent, &status_url) {
            Ok(r) => r,
            Err(e) => return Err(DevicesError::Retry(e)),
        };
        let html = decode_body(&resp.body, &resp.content_type);
        let mut current_ip = match_regex(&html, r"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
        let mut frame_url = extract_device_frame_url(&html);

        // 已有外网认证（BRAS IP 绑定）时直接打 userstatus 可能缺 iframe，访问一次 login 恢复会话
        if frame_url.is_none() {
            if let Ok(login_resp) = get_with(&agent, &format!("{}login", root(port))) {
                let login_html = decode_body(&login_resp.body, &login_resp.content_type);
                frame_url = extract_device_frame_url(&login_html);
                if current_ip.is_none() {
                    current_ip = match_regex(&login_html, r"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
                }
                if frame_url.is_none() && login_html.contains("当前登录账号") {
                    if let Ok(retry) = get_with(&agent, &status_url) {
                        let retry_html = decode_body(&retry.body, &retry.content_type);
                        frame_url = extract_device_frame_url(&retry_html);
                        if current_ip.is_none() {
                            current_ip = match_regex(&retry_html, r"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})");
                        }
                    }
                }
            }
        }

        let Some(raw_frame) = frame_url else {
            return Err(DevicesError::Retry("未认证，无法获取在线设备".into()));
        };
        let frame_abs = absolute_url(port, &html_decode(raw_frame.trim()));
        if !frame_abs.starts_with(&format!("http://{PORTAL_HOST}"))
            && !frame_abs.starts_with(&format!("http://{PORTAL_HOST}:"))
        {
            return Err(DevicesError::Authoritative("设备列表地址无效或不属于认证门户".into()));
        }
        let frame_resp = match get_with(&agent, &frame_abs) {
            Ok(r) => r,
            Err(e) => return Err(DevicesError::Retry(e)),
        };
        if frame_resp.status >= 400 {
            return Err(DevicesError::Authoritative(format!(
                "设备列表页返回 HTTP {}",
                frame_resp.status
            )));
        }
        let frame_html = decode_body_prefer_utf8(&frame_resp.body, &frame_resp.content_type);
        let devices = parse_device_list(&frame_html, current_ip.as_deref());
        Ok(DeviceListResult {
            devices,
            frame_url: frame_abs,
            port,
        })
    }

    /// 强制下线别的会话。
    pub fn force_offline(
        &mut self,
        port: u16,
        frame_url: &str,
        session_id: &str,
    ) -> Result<(), String> {
        let url = build_force_offline_url(frame_url, session_id);
        let agent = self.agent(port);
        let resp = get_with(&agent, &url)?;
        if resp.status >= 400 {
            return Err(format!("强制下线返回 HTTP {}", resp.status));
        }
        Ok(())
    }

    /// 断开本机当前这条连接（userstatus.jsp 底部的 logoff）。
    pub fn disconnect(&mut self, port: u16) -> Result<(), String> {
        let url = format!("{}logoff", root(port));
        let agent = self.agent(port);
        let resp = get_with(&agent, &url)?;
        if resp.status >= 400 {
            return Err(format!("断开连接返回 HTTP {}", resp.status));
        }
        Ok(())
    }
}

enum DevicesError {
    /// 该端口拿到了明确结论（比如返回了非门户地址），不用再试别的端口
    Authoritative(String),
    /// 这个端口不行，换下一个端口试试
    Retry(String),
}

pub fn root(port: u16) -> String {
    format!("http://{PORTAL_HOST}:{port}/snnuportal/")
}

fn get_with(agent: &ureq::Agent, url: &str) -> Result<RawResponse, String> {
    let res = agent.get(url).call();
    read_response(res)
}

fn post_form_with(agent: &ureq::Agent, url: &str, body: &str) -> Result<RawResponse, String> {
    let res = agent
        .post(url)
        .set("Content-Type", "application/x-www-form-urlencoded")
        .send_string(body);
    read_response(res)
}

fn read_response(res: Result<ureq::Response, ureq::Error>) -> Result<RawResponse, String> {
    let resp = match res {
        Ok(r) => r,
        Err(ureq::Error::Status(_, r)) => r,
        Err(ureq::Error::Transport(t)) => {
            return Err(format!("无法连接门户（检查是否已接入校园网）：{t}"));
        }
    };
    let status = resp.status();
    let content_type = resp.header("content-type").unwrap_or("").to_ascii_lowercase();
    let mut body = Vec::new();
    resp.into_reader()
        .take(2 * 1024 * 1024)
        .read_to_end(&mut body)
        .map_err(|e| format!("读取门户响应失败：{e}"))?;
    Ok(RawResponse { status, content_type, body })
}

fn decode_body(bytes: &[u8], content_type: &str) -> String {
    let charset = content_type
        .split(';')
        .find_map(|part| part.trim().strip_prefix("charset="))
        .map(|s| s.trim_matches('"').to_ascii_lowercase());
    let wants_gb = matches!(charset.as_deref(), Some("gb2312" | "gbk" | "gb18030"));
    if !wants_gb
        && let Ok(text) = std::str::from_utf8(bytes)
    {
        return text.to_string();
    }
    let (text, _, _) = encoding_rs::GB18030.decode(bytes);
    text.into_owned()
}

fn decode_body_prefer_utf8(bytes: &[u8], content_type: &str) -> String {
    let charset = content_type
        .split(';')
        .find_map(|part| part.trim().strip_prefix("charset="))
        .map(|s| s.trim_matches('"').to_ascii_lowercase());
    if matches!(charset.as_deref(), Some("gb2312" | "gbk" | "gb18030")) {
        let (text, _, _) = encoding_rs::GB18030.decode(bytes);
        return text.into_owned();
    }
    match std::str::from_utf8(bytes) {
        Ok(t) => t.to_string(),
        Err(_) => {
            let (text, _, _) = encoding_rs::GB18030.decode(bytes);
            text.into_owned()
        }
    }
}

/// 账号带 @mobile/@unicom/@telecom/@campus 后缀时剥离后缀并覆盖出口设置。
fn resolve_account(account: &str, fallback: u8) -> (String, u8) {
    if let Some((base, suffix)) = account.rsplit_once('@')
        && !base.is_empty()
    {
        let op = match suffix.to_ascii_lowercase().as_str() {
            "mobile" => Some(1),
            "unicom" => Some(2),
            "telecom" => Some(3),
            "campus" | "edu" => Some(0),
            _ => None,
        };
        if let Some(op) = op {
            return (base.to_string(), op);
        }
    }
    (account.to_string(), fallback)
}

fn form_encode(pairs: &[(String, String)]) -> String {
    let mut out = String::new();
    for (k, v) in pairs {
        if !out.is_empty() {
            out.push('&');
        }
        percent_encode(k, &mut out);
        out.push('=');
        percent_encode(v, &mut out);
    }
    out
}

fn percent_encode(text: &str, out: &mut String) {
    for b in text.bytes() {
        match b {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => out.push(b as char),
            b' ' => out.push('+'),
            _ => {
                out.push('%');
                out.push_str(&format!("{b:02X}"));
            }
        }
    }
}

fn absolute_url(port: u16, url: &str) -> String {
    let url = url.trim();
    if url.starts_with("http://") || url.starts_with("https://") {
        return url.to_string();
    }
    if let Some(rest) = url.strip_prefix('/') {
        return format!("http://{PORTAL_HOST}:{port}/{rest}");
    }
    root(port) + url.trim_start_matches("./")
}

fn match_regex(html: &str, pattern: &str) -> Option<String> {
    let re = Regex::new(pattern).ok()?;
    let cap = re.captures(html)?;
    let s = html_decode(cap[1].trim());
    if s.is_empty() { None } else { Some(s) }
}

pub fn extract_online(html: &str) -> Option<OnlineInfo> {
    if !html.contains("当前登录账号") {
        return None;
    }
    static ACCOUNT: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"当前登录账号[：:]\s*(?:<[^>]+>\s*)*([^<\s]+)").unwrap()
    });
    static IP: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})").unwrap()
    });
    static TIME: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"登录时间[：:]\s*(?:<[^>]+>\s*)*([0-9]{4}-[0-9]{2}-[0-9]{2}\s+[0-9]{2}:[0-9]{2}:[0-9]{2})")
            .unwrap()
    });
    let pick = |re: &Regex| -> Option<String> {
        re.captures(html)
            .map(|c| html_decode(c[1].trim()))
            .filter(|s| !s.is_empty())
    };
    Some(OnlineInfo {
        account: pick(&ACCOUNT),
        ip: pick(&IP),
        login_time: pick(&TIME),
    })
}

#[derive(Debug, Default, Clone)]
struct ParsedLoginPage {
    form_action: Option<String>,
    hidden: Vec<(String, String)>,
    captcha_field: Option<String>,
    captcha_image_url: Option<String>,
    has_password: bool,
    already_online: Option<OnlineInfo>,
}

fn parse_login_page(html: &str, port: u16) -> ParsedLoginPage {
    static TAGS: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"(?i)<(input|img|form)\b[^>]*>").unwrap());

    let mut page = ParsedLoginPage::default();
    for tag_match in TAGS.find_iter(html) {
        let tag = tag_match.as_str();
        let lower = tag[1..].to_ascii_lowercase();
        let tag_name = if lower.starts_with("form") {
            "form"
        } else if lower.starts_with("img") {
            "img"
        } else {
            "input"
        };
        let attrs = parse_attrs(tag);
        let get = |name: &str| -> Option<&str> {
            attrs
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.as_str())
        };

        if tag_name == "form" {
            if page.form_action.is_none()
                && let Some(action) = get("action")
                && !action.trim().is_empty()
            {
                page.form_action = Some(action.trim().to_string());
            }
            continue;
        }
        if tag_name == "img" {
            if page.captcha_image_url.is_none()
                && let Some(src) = get("src")
                && !src.trim().is_empty()
                && looks_like_captcha(src)
            {
                page.captcha_image_url = Some(absolute_url(port, src.trim()));
            }
            continue;
        }

        let name = get("name").unwrap_or("");
        let ty = get("type").unwrap_or("");
        if ty.eq_ignore_ascii_case("hidden") {
            if !name.is_empty() {
                page.hidden
                    .push((name.to_string(), get("value").unwrap_or("").to_string()));
            }
            continue;
        }
        if name.eq_ignore_ascii_case("password") || ty.eq_ignore_ascii_case("password") {
            page.has_password = true;
        }
        if page.captcha_field.is_none() && looks_like_captcha(name) {
            page.captcha_field = Some(name.to_string());
        }
    }
    page
}

fn find_captcha_img_in_js(html: &str) -> Option<String> {
    static RE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?i)["']([^"']*(?:checkcode|captcha|verifycode|vcode|randcode|/code\?|code\.jsp|code\.do)[^"']*)["']"#)
            .unwrap()
    });
    for cap in RE.captures_iter(html) {
        let s = cap[1].trim();
        if s.starts_with("http://") || s.starts_with('/') || s.ends_with(".jsp") || s.contains("code") {
            return Some(s.to_string());
        }
    }
    None
}

fn parse_attrs(tag: &str) -> Vec<(String, String)> {
    static ATTRS: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?i)([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))"#)
            .unwrap()
    });
    let mut attrs = Vec::new();
    for cap in ATTRS.captures_iter(tag) {
        let key = cap[1].to_string();
        let value = cap
            .get(2)
            .or_else(|| cap.get(3))
            .or_else(|| cap.get(4))
            .map(|m| html_decode(m.as_str()))
            .unwrap_or_default();
        attrs.push((key, value));
    }
    attrs
}

fn looks_like_captcha(text: &str) -> bool {
    let s = text.to_ascii_lowercase();
    [
        "checkcode",
        "captcha",
        "verifycode",
        "vcode",
        "authcode",
        "randcode",
        "/code",
        "code=",
        "validatecode",
    ]
    .iter()
    .any(|k| s.contains(k))
}

fn extract_error(html: &str) -> Option<String> {
    static ALERT: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r#"(?i)alert\s*\(\s*["']([^"']{2,80})["']"#).unwrap());
    if let Some(cap) = ALERT.captures(html) {
        return Some(cap[1].trim().to_string());
    }
    static SCRIPT: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"(?is)<script[\s\S]*?</script>").unwrap());
    static TAG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"<[^>]+>").unwrap());
    static WS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s+").unwrap());
    let plain = SCRIPT.replace_all(html, " ");
    let plain = TAG.replace_all(&plain, " ");
    let plain = html_decode(&plain);
    let plain = WS.replace_all(plain.trim(), " ");
    let known = [
        "密码错误", "密码不正确", "账号不存在", "用户名不存在", "账号或密码", "已欠费", "余额不足",
        "已达到", "超过", "停机", "被锁定", "验证码错误", "认证失败", "登录失败", "该账号",
        "不在服务范围", "绑定",
    ];
    for k in known {
        if let Some(i) = plain.find(k) {
            let start = plain[..i].char_indices().rev().nth(19).map(|(idx, _)| idx).unwrap_or(0);
            let end = (i + k.len() + 40).min(plain.len());
            let mut end = end;
            while !plain.is_char_boundary(end) {
                end -= 1;
            }
            return Some(plain[start..end].trim().to_string());
        }
    }
    None
}

fn html_decode(text: &str) -> String {
    static NUM: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"&#(x?)([0-9a-fA-F]+);").unwrap());
    let s = text
        .replace("&nbsp;", " ")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&amp;", "&");
    NUM.replace_all(&s, |caps: &regex::Captures| {
        let radix = if &caps[1] == "x" { 16 } else { 10 };
        u32::from_str_radix(&caps[2], radix)
            .ok()
            .and_then(char::from_u32)
            .map(|c| c.to_string())
            .unwrap_or_default()
    })
    .into_owned()
}

// ────────────────────────── 在线设备解析 ──────────────────────────

fn extract_device_frame_url(html: &str) -> Option<String> {
    static IFRAME: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?i)<iframe\b[^>]*>").unwrap());
    let mut first_candidate: Option<String> = None;
    for m in IFRAME.find_iter(html) {
        let attrs = parse_attrs(m.as_str());
        let Some((_, src)) = attrs.iter().find(|(k, _)| k.eq_ignore_ascii_case("src")) else {
            continue;
        };
        let src = src.trim();
        if src.is_empty()
            || src.to_ascii_lowercase().starts_with("about:blank")
            || src.to_ascii_lowercase().starts_with("javascript:")
        {
            continue;
        }
        let lower = src.to_ascii_lowercase();
        if lower.contains("auth_my_state") || lower.contains("/zili/") {
            return Some(src.to_string());
        }
        if first_candidate.is_none() {
            first_candidate = Some(src.to_string());
        }
    }
    first_candidate
}

/// 解析在线控制页（iframe 页面）的设备表格。
/// 每行五列：上网IP / MAC地址 / 上网时间 / 上网设备 / 上网位置，操作列 onclick 里有会话标识。
pub fn parse_device_list(html: &str, current_ip: Option<&str>) -> Vec<OnlineDevice> {
    static BODY: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?i)<tbody[^>]*\bid\s*=\s*["']?ec_table_body\b["']?[^>]*>([\s\S]*?)</tbody>"#).unwrap()
    });
    static ROW: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?i)<tr[^>]*>([\s\S]*?)</tr>").unwrap());
    static CELL: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?i)<td[^>]*>([\s\S]*?)</td>").unwrap());
    static SESSION: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r#"(?i)dm\(\s*["']([^"']+)["']\s*\)"#).unwrap());
    static SCRIPT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?is)<script[\s\S]*?</script>").unwrap());
    static TAG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"<[^>]+>").unwrap());
    static WS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s+").unwrap());

    let mut list = Vec::new();
    let Some(body) = BODY.captures(html) else {
        return list;
    };
    for row in ROW.captures_iter(&body[1]) {
        let cells: Vec<String> = CELL.captures_iter(&row[1]).map(|c| c[1].to_string()).collect();
        if cells.len() < 5 {
            continue;
        }
        let clean = |cell: &str| -> String {
            let t = SCRIPT.replace_all(cell, " ");
            let t = TAG.replace_all(&t, " ");
            let t = html_decode(&t);
            WS.replace_all(t.trim(), " ").into_owned()
        };
        let values: Vec<String> = cells.iter().map(|c| clean(c)).collect();
        let ip = values[0].clone();
        if ip.is_empty() {
            continue;
        }
        let session_id = SESSION
            .captures(&cells[cells.len() - 1])
            .map(|c| c[1].to_string());
        list.push(OnlineDevice {
            ip: ip.clone(),
            mac: values[1].clone(),
            login_time: values[2].clone(),
            device_name: values[3].clone(),
            location: values[4].clone(),
            session_id,
            is_current: current_ip.is_some_and(|cip| !cip.is_empty() && cip == ip),
        });
    }
    list
}

pub fn build_force_offline_url(frame_url: &str, session_id: &str) -> String {
    let (path, query) = match frame_url.split_once('?') {
        Some((p, q)) => (p, q),
        None => (frame_url, ""),
    };
    let mut encoded = String::new();
    percent_encode(session_id, &mut encoded);
    let mut url = format!("{path}?type=dm&sessionid={encoded}");
    if !query.is_empty() {
        url.push('&');
        url.push_str(query);
    }
    url
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn online_fields_are_parsed_from_gb2312_like_page() {
        let html = r#"
            <td>当前登录账号：</td><td><span>42662134@mobile</span></td>
            <td>当前IP：</td><td><b>10.138.21.131</b></td>
            <td>登录时间：</td><td>2026-12-29 22:35:22</td>
        "#;
        let info = extract_online(html).expect("should detect online page");
        assert_eq!(info.account.as_deref(), Some("42662134@mobile"));
        assert_eq!(info.ip.as_deref(), Some("10.138.21.131"));
        assert_eq!(info.login_time.as_deref(), Some("2026-12-29 22:35:22"));
        assert!(extract_online("<html>请输入账号密码</html>").is_none());
    }

    #[test]
    fn gb18030_bytes_are_decoded() {
        let (bytes, _, _) = encoding_rs::GB18030.encode("当前登录账号：42662134");
        let text = decode_body(&bytes, "text/html; charset=gb2312");
        assert!(text.contains("当前登录账号"));
        assert!(text.contains("42662134"));
    }

    #[test]
    fn login_page_hidden_fields_and_captcha_are_detected() {
        let html = r#"
            <form name="login" action="/snnuportal/login.jsp?wlanacname=NAS01" method="post">
              <input type="hidden" name="wlanacname" value="NAS01">
              <input type="hidden" name="wlanuserip" value="10.138.21.131">
              <input type="text" name="account" id="account">
              <input type="password" name="password" id="password">
              <input type="text" name="checkcode" id="checkcode">
              <select name="yys"></select>
              <img src="/snnuportal/code?r=123" id="codeimg">
            </form>
        "#;
        let page = parse_login_page(html, 8603);
        assert!(page.has_password);
        assert_eq!(page.captcha_field.as_deref(), Some("checkcode"));
        assert_eq!(
            page.form_action.as_deref(),
            Some("/snnuportal/login.jsp?wlanacname=NAS01")
        );
        assert_eq!(
            page.captcha_image_url.as_deref(),
            Some("http://202.117.144.205:8603/snnuportal/code?r=123")
        );
        let hidden: Vec<(&str, &str)> = page
            .hidden
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        assert_eq!(hidden, vec![("wlanacname", "NAS01"), ("wlanuserip", "10.138.21.131")]);

        let plain = r#"<form action="/snnuportal/login"><input type="password" name="password"></form>"#;
        let page = parse_login_page(plain, 8601);
        assert!(page.has_password);
        assert!(page.captcha_field.is_none());
        assert!(page.captcha_image_url.is_none());
    }

    #[test]
    fn account_suffix_overrides_operator() {
        assert_eq!(resolve_account("42662134@mobile", 0), ("42662134".to_string(), 1));
        assert_eq!(resolve_account("42662134@unicom", 1), ("42662134".to_string(), 2));
        assert_eq!(resolve_account("42662134@campus", 1), ("42662134".to_string(), 0));
        assert_eq!(resolve_account("42662134@example.com", 2), ("42662134@example.com".to_string(), 2));
        assert_eq!(resolve_account("42662134", 3), ("42662134".to_string(), 3));
    }

    #[test]
    fn form_body_percent_encodes_values() {
        let body = form_encode(&[
            ("account".into(), "42662134".into()),
            ("yys".into(), "mobile".into()),
            ("note".into(), "a b&c".into()),
            ("pass".into(), "中文@!".into()),
        ]);
        assert!(body.starts_with("account=42662134&yys=mobile&note=a+b%26c&pass="));
        assert!(body.ends_with("%E4%B8%AD%E6%96%87%40%21"));
    }

    #[test]
    fn portal_errors_are_extracted() {
        let html = r#"<script>alert('密码错误，请重新输入');location.href='login';</script>"#;
        assert_eq!(extract_error(html).as_deref(), Some("密码错误，请重新输入"));
        let html2 = "<script></script><p>您的账号已欠费，请尽快充值</p>";
        let err = extract_error(html2).unwrap_or_default();
        assert!(err.contains("已欠费"), "got: {err}");
    }

    #[test]
    fn device_list_and_frame_url_are_parsed() {
        let status_html = r#"<td>当前IP：</td><td>10.138.21.131</td>
            <iframe src="http://202.117.144.205/zili/auth_my_state.php?vloginid=abc&amp;ts=123&amp;id=9"></iframe>"#;
        let frame = extract_device_frame_url(status_html).expect("frame");
        assert!(frame.contains("auth_my_state.php"));
        let frame_abs = html_decode(frame.trim());
        assert!(frame_abs.contains("&ts=123"));

        let frame_html = r#"
            <table><tbody id="ec_table_body">
              <tr><td>10.138.21.131</td><td>AA-BB-CC</td><td>2026-12-29 22:00:00</td><td>my-laptop</td><td>图书馆</td><td></td></tr>
              <tr><td>10.138.21.140</td><td>DD-EE-FF</td><td>2026-12-29 21:00:00</td><td>phone&nbsp;x</td><td>宿舍</td>
                  <td><a onclick="dm('YT-ME6001ABC')">强制下线</a></td></tr>
            </tbody></table>"#;
        let devices = parse_device_list(frame_html, Some("10.138.21.131"));
        assert_eq!(devices.len(), 2);
        assert!(devices[0].is_current);
        assert!(devices[0].session_id.is_none());
        assert!(!devices[1].is_current);
        assert_eq!(devices[1].session_id.as_deref(), Some("YT-ME6001ABC"));
        assert_eq!(devices[1].device_name, "phone x");
    }

    #[test]
    fn force_offline_url_keeps_original_query() {
        let url = build_force_offline_url(
            "http://202.117.144.205/zili/auth_my_state.php?vloginid=a&ts=1&id=9",
            "YT-ME6001",
        );
        assert_eq!(
            url,
            "http://202.117.144.205/zili/auth_my_state.php?type=dm&sessionid=YT-ME6001&vloginid=a&ts=1&id=9"
        );
    }
}
