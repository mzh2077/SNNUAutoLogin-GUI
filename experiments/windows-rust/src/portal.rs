//! 陕西师范大学校园网 Portal 的最小 HTTP 客户端（纯 HTTP，不涉及 HTTPS）。
//! 协议要点与 `Shared/Services/PortalClient.cs` 一致：
//!   - 门户根 `http://202.117.144.205/` 会按接入线路分配端口（8601/8602/8603...）
//!   - 登录页 `/snnuportal/login`，表单字段 account / password / yys（mobile/unicom/telecom，空=校园网）
//!   - 状态页 `/snnuportal/userstatus.jsp`，页面 GB2312/GB18030 编码，含「当前登录账号」即在线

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

pub struct Portal {
    agent: ureq::Agent,
}

struct RawResponse {
    status: u16,
    content_type: String,
    body: Vec<u8>,
}

impl Portal {
    pub fn new() -> Self {
        let agent = ureq::AgentBuilder::new()
            .timeout_connect(Duration::from_secs(4))
            .timeout_read(Duration::from_secs(8))
            .timeout_write(Duration::from_secs(8))
            .redirects(0)
            .user_agent(UA)
            .build();
        Self { agent }
    }

    /// 门户根（不带端口）返回的 JS 里带服务端临时分配的端口。
    pub fn discover_port(&self) -> Option<u16> {
        static RE: LazyLock<Regex> =
            LazyLock::new(|| Regex::new(&format!(r"{}:(\d{{2,5}})", regex::escape(PORTAL_HOST))).unwrap());
        let resp = self.get(&format!("http://{PORTAL_HOST}/")).ok()?;
        let html = decode_body(&resp.body, &resp.content_type);
        for cap in RE.captures_iter(&html) {
            if let Ok(port) = cap[1].parse::<u16>()
                && KNOWN_PORTS.contains(&port)
            {
                return Some(port);
            }
        }
        None
    }

    pub fn status(&self, port: u16) -> ProbeResult {
        let url = format!("{}userstatus.jsp", root(port));
        let resp = match self.get(&url) {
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

    pub fn login(&self, port: u16, account: &str, operator: u8, password: &str) -> LoginOutcome {
        let account = account.trim();
        if account.is_empty() {
            return LoginOutcome::Failed("账号不能为空".into());
        }
        if password.is_empty() {
            return LoginOutcome::Failed("密码不能为空".into());
        }

        let (base_account, op) = resolve_account(account, operator);
        let yys = match op {
            1 => "mobile",
            2 => "unicom",
            3 => "telecom",
            _ => "",
        };

        // 已在线就不重复提交
        if let ProbeResult::Online(info) = self.status(port) {
            return LoginOutcome::Success { already_online: true, info };
        }

        let login_url = root(port) + "login";
        let resp = match self.get(&login_url) {
            Ok(r) => r,
            Err(e) => return LoginOutcome::Failed(e),
        };
        let html = decode_body(&resp.body, &resp.content_type);
        if let Some(info) = extract_online(&html) {
            return LoginOutcome::Success { already_online: true, info };
        }

        let page = parse_login_page(&html);
        if page.captcha_field.is_some() {
            return LoginOutcome::NeedCaptcha("本次登录需要图片验证码，实验版暂不支持".into());
        }
        if !page.has_password {
            return LoginOutcome::Failed("登录页里没有密码输入框（Portal 可能已改版）".into());
        }

        // 隐藏域原样带上，但账号密码/出口/验证码由我们自己填
        let mut form: Vec<(String, String)> = page
            .hidden
            .iter()
            .filter(|(k, _)| {
                !matches!(
                    k.to_ascii_lowercase().as_str(),
                    "account" | "password" | "checkcode" | "yys"
                )
            })
            .cloned()
            .collect();
        form.push(("account".into(), base_account));
        form.push(("password".into(), password.into()));
        if !yys.is_empty() {
            form.push(("yys".into(), yys.into()));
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

        let mut last_error = "登录失败".to_string();
        for url in endpoints {
            let resp = match self.post_form(&url, &body) {
                Ok(r) => r,
                Err(e) => {
                    last_error = e;
                    continue;
                }
            };
            let html = decode_body(&resp.body, &resp.content_type);
            if let Some(info) = extract_online(&html) {
                return LoginOutcome::Success { already_online: false, info };
            }
            let again = parse_login_page(&html);
            if again.captcha_field.is_some() {
                return LoginOutcome::NeedCaptcha(
                    if last_error.contains("验证码") {
                        "验证码不正确，实验版暂不支持重新输入".into()
                    } else {
                        "门户要求图片验证码，实验版暂不支持".into()
                    },
                );
            }
            if let Some(err) = extract_error(&html) {
                last_error = err;
                break; // 门户已明确返回认证错误，不再往备用端点重复提交
            }
            if !again.has_password {
                break;
            }
        }

        // 有的实现登录成功但页面跳转慢，最后按状态页再确认一次
        if let ProbeResult::Online(info) = self.status(port) {
            return LoginOutcome::Success { already_online: false, info };
        }
        LoginOutcome::Failed(last_error)
    }

    fn get(&self, url: &str) -> Result<RawResponse, String> {
        let res = self.agent.get(url).call();
        read_response(res)
    }

    fn post_form(&self, url: &str, body: &str) -> Result<RawResponse, String> {
        let res = self
            .agent
            .post(url)
            .set("Content-Type", "application/x-www-form-urlencoded")
            .send_string(body);
        read_response(res)
    }
}

pub fn root(port: u16) -> String {
    format!("http://{PORTAL_HOST}:{port}/snnuportal/")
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

#[derive(Debug, Default)]
struct ParsedLoginPage {
    form_action: Option<String>,
    hidden: Vec<(String, String)>,
    captcha_field: Option<String>,
    has_password: bool,
}

fn parse_login_page(html: &str) -> ParsedLoginPage {
    static TAGS: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"(?i)<(input|form)\b[^>]*>").unwrap());

    let mut page = ParsedLoginPage::default();
    for tag_match in TAGS.find_iter(html) {
        let tag = tag_match.as_str();
        let tag_name = if tag[1..].to_ascii_lowercase().starts_with("form") {
            "form"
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
    ["checkcode", "captcha", "verifycode", "vcode", "authcode", "randcode", "/code", "code=", "validatecode"]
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
        let page = parse_login_page(html);
        assert!(page.has_password);
        assert_eq!(page.captcha_field.as_deref(), Some("checkcode"));
        assert_eq!(
            page.form_action.as_deref(),
            Some("/snnuportal/login.jsp?wlanacname=NAS01")
        );
        let hidden: Vec<(&str, &str)> = page
            .hidden
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        assert_eq!(hidden, vec![("wlanacname", "NAS01"), ("wlanuserip", "10.138.21.131")]);

        let plain = r#"<form action="/snnuportal/login"><input type="password" name="password"></form>"#;
        let page = parse_login_page(plain);
        assert!(page.has_password);
        assert!(page.captcha_field.is_none());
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
}
