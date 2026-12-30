//! 门户登录页 / 状态页的解析（对应 `PortalClient.ParseLoginPage` 等内部解析函数）。
//!
//! 只做纯文本解析，不碰网络和 Cookie，方便单测，也方便换学校时改。

use regex::Regex;
use serde::Serialize;
use std::collections::BTreeMap;
use std::sync::OnceLock;

use crate::html;

#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ParsedLoginPage {
    pub form_action: Option<String>,
    pub has_password_field: bool,
    pub captcha_field: Option<String>,
    pub captcha_image_url: Option<String>,
    pub hidden: BTreeMap<String, String>,
}

#[derive(Debug, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct OnlineFields {
    pub account: Option<String>,
    pub ip: Option<String>,
    pub time: Option<String>,
}

fn tag_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)<(input|img|form)\b[^>]*>").unwrap())
}

fn iframe_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)<iframe\b[^>]*>").unwrap())
}

fn is_name_start(b: u8) -> bool {
    b.is_ascii_alphabetic() || b == b'_' || b == b':'
}

fn is_name_char(b: u8) -> bool {
    b.is_ascii_alphanumeric() || matches!(b, b'_' | b':' | b'.' | b'-')
}

/// 解析一个开标签里的属性（名字转小写，值做 HTML 解码，重复属性后者覆盖前者）。
fn parse_attributes(tag: &str) -> BTreeMap<String, String> {
    let bytes = tag.as_bytes();
    let mut attrs = BTreeMap::new();
    let mut i = 0usize;

    // 跳过 `<` 和标签名
    while i < bytes.len() && bytes[i] != b' ' && bytes[i] != b'\t' && bytes[i] != b'\r' && bytes[i] != b'\n' && bytes[i] != b'>' {
        i += 1;
    }

    while i < bytes.len() {
        while i < bytes.len() && (bytes[i] as char).is_whitespace() {
            i += 1;
        }
        if i >= bytes.len() || bytes[i] == b'>' || bytes[i] == b'/' {
            break;
        }
        if !is_name_start(bytes[i]) {
            i += 1;
            continue;
        }

        let name_start = i;
        i += 1;
        while i < bytes.len() && is_name_char(bytes[i]) {
            i += 1;
        }
        let name = tag[name_start..i].to_ascii_lowercase();

        while i < bytes.len() && (bytes[i] as char).is_whitespace() {
            i += 1;
        }
        if i >= bytes.len() || bytes[i] != b'=' {
            continue;
        }
        i += 1;
        while i < bytes.len() && (bytes[i] as char).is_whitespace() {
            i += 1;
        }
        if i >= bytes.len() {
            break;
        }

        let value = if bytes[i] == b'"' || bytes[i] == b'\'' {
            let quote = bytes[i];
            i += 1;
            let start = i;
            while i < bytes.len() && bytes[i] != quote {
                i += 1;
            }
            let raw = &tag[start..i];
            if i < bytes.len() {
                i += 1;
            }
            raw
        } else {
            let start = i;
            while i < bytes.len()
                && !(bytes[i] as char).is_whitespace()
                && bytes[i] != b'"'
                && bytes[i] != b'\''
                && bytes[i] != b'>'
            {
                i += 1;
            }
            &tag[start..i]
        };

        attrs.insert(name, html::decode(value));
    }

    attrs
}

fn looks_like_captcha(text: &str) -> bool {
    let s = text.to_ascii_lowercase();
    s.contains("checkcode")
        || s.contains("captcha")
        || s.contains("verifycode")
        || s.contains("vcode")
        || s.contains("authcode")
        || s.contains("randcode")
        || s.contains("/code")
        || s.contains("code=")
        || s.contains("validatecode")
}

/// 把相对地址按 baseUri 转成绝对地址，规则与 C# 版 `Absolute` 一致。
fn absolute(base_uri: Option<&str>, url: Option<&str>) -> Option<String> {
    let raw = url?.trim();
    if raw.is_empty() {
        return None;
    }

    if !raw.starts_with('/') {
        if let Some((scheme, _)) = raw.split_once("://") {
            let lower = scheme.to_ascii_lowercase();
            if lower == "http" || lower == "https" {
                return Some(raw.to_string());
            }
            return None;
        }
    }

    let Some(base) = base_uri.map(str::trim).filter(|b| !b.is_empty()) else {
        return Some(raw.to_string());
    };

    if raw.starts_with('/') {
        // 取 base 的 scheme://authority
        if let Some((scheme, rest)) = base.split_once("://") {
            let authority_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
            return Some(format!("{scheme}://{}{raw}", &rest[..authority_end]));
        }
        return Some(raw.to_string());
    }

    // 相对路径：按 base 的目录部分拼接
    let base_no_frag = base.split('#').next().unwrap_or(base);
    let base_no_query = base_no_frag.split('?').next().unwrap_or(base_no_frag);
    let dir_end = base_no_query.rfind('/').map(|i| i + 1).unwrap_or(base_no_query.len());
    let mut joined = String::from(&base_no_query[..dir_end]);
    if raw.starts_with("//") {
        // 协议相对地址
        if let Some((scheme, _)) = base.split_once("://") {
            joined = format!("{scheme}:");
        }
    }
    joined.push_str(raw);
    Some(normalize_dot_segments(&joined))
}

/// 简单的路径 `./`、`../` 归一化，避免 `new Uri(base, rel)` 与字符串拼接结果不一致。
fn normalize_dot_segments(url: &str) -> String {
    let Some((scheme, rest)) = url.split_once("://") else {
        return url.to_string();
    };
    let Some(slash) = rest.find('/') else {
        return url.to_string();
    };
    let authority = &rest[..slash];
    let path_and_tail = &rest[slash..];

    let (path, tail) = match path_and_tail.find(['?', '#']) {
        Some(i) => (&path_and_tail[..i], &path_and_tail[i..]),
        None => (path_and_tail, ""),
    };

    let mut out: Vec<&str> = Vec::new();
    let segments: Vec<&str> = path.split('/').collect();
    for (idx, seg) in segments.iter().enumerate() {
        match *seg {
            "." => {
                if idx == segments.len() - 1 {
                    out.push("");
                }
            }
            ".." => {
                if out.len() > 1 {
                    out.pop();
                }
                if idx == segments.len() - 1 {
                    out.push("");
                }
            }
            other => out.push(other),
        }
    }
    format!("{scheme}://{authority}{}{tail}", out.join("/"))
}

pub fn parse_login_page(page_html: &str, base_uri: Option<&str>) -> ParsedLoginPage {
    let mut form_action: Option<String> = None;
    let mut has_password = false;
    let mut captcha_field: Option<String> = None;
    let mut captcha_img: Option<String> = None;

    for caps in tag_re().captures_iter(page_html) {
        let Some(full) = caps.get(0) else { continue };
        let tag_name = caps.get(1).map(|m| m.as_str().to_ascii_lowercase()).unwrap_or_default();
        let attrs = parse_attributes(full.as_str());

        if tag_name == "form" {
            if form_action.is_none() {
                if let Some(action) = attrs.get("action") {
                    if !action.trim().is_empty() {
                        form_action = Some(action.clone());
                    }
                }
            }
            continue;
        }

        if tag_name == "input" {
            let name = attrs.get("name").map(String::as_str);
            let input_type = attrs.get("type").map(String::as_str);

            if input_type.is_some_and(|t| t.eq_ignore_ascii_case("hidden")) {
                continue;
            }

            if name.is_some_and(|n| n.eq_ignore_ascii_case("password"))
                || input_type.is_some_and(|t| t.eq_ignore_ascii_case("password"))
            {
                has_password = true;
            }

            if captcha_field.is_none() {
                if let Some(n) = name.filter(|n| !n.trim().is_empty()) {
                    if looks_like_captcha(n) {
                        captcha_field = Some(n.to_string());
                    }
                }
            }
            continue;
        }

        if tag_name == "img" && captcha_img.is_none() {
            if let Some(src) = attrs.get("src").filter(|s| !s.trim().is_empty()) {
                if looks_like_captcha(src) {
                    captcha_img = absolute(base_uri, Some(src));
                }
            }
        }
    }

    let mut hidden = BTreeMap::new();
    for caps in tag_re().captures_iter(page_html) {
        let Some(full) = caps.get(0) else { continue };
        if !caps.get(1).is_some_and(|m| m.as_str().eq_ignore_ascii_case("input")) {
            continue;
        }
        let attrs = parse_attributes(full.as_str());
        if !attrs.get("type").is_some_and(|t| t.eq_ignore_ascii_case("hidden")) {
            continue;
        }
        let Some(name) = attrs.get("name").filter(|n| !n.trim().is_empty()) else {
            continue;
        };
        let value = attrs.get("value").cloned().unwrap_or_default();
        hidden.insert(name.clone(), value);
    }

    ParsedLoginPage {
        form_action: absolute(base_uri, form_action.as_deref()),
        has_password_field: has_password,
        captcha_field,
        captcha_image_url: captcha_img,
        hidden,
    }
}

/// 从状态页里找在线设备 iframe 的地址（优先 `auth_my_state` / `/zili/`，否则第一个候选）。
pub fn extract_device_frame_url(page_html: &str) -> Option<String> {
    if page_html.is_empty() {
        return None;
    }

    let mut first_candidate: Option<String> = None;
    for caps in iframe_re().captures_iter(page_html) {
        let Some(full) = caps.get(0) else { continue };
        let attrs = parse_attributes(full.as_str());
        let Some(src) = attrs.get("src") else { continue };
        let src = src.trim();
        if src.is_empty()
            || src.to_ascii_lowercase().starts_with("about:blank")
            || src.to_ascii_lowercase().starts_with("javascript:")
        {
            continue;
        }

        if src.to_ascii_lowercase().contains("auth_my_state") || src.contains("/zili/") {
            return Some(src.to_string());
        }
        if first_candidate.is_none() {
            first_candidate = Some(src.to_string());
        }
    }
    first_candidate
}

fn match_html_field(page_html: &str, pattern: &str) -> Option<String> {
    let re = Regex::new(pattern).ok()?;
    let m = re.captures(page_html)?;
    let raw = m.get(1)?.as_str().trim();
    Some(html::decode(raw))
}

/// 当前登录账号 / 当前 IP / 登录时间。
pub fn extract_online_fields(page_html: &str) -> OnlineFields {
    OnlineFields {
        account: match_html_field(
            page_html,
            r"(?i)当前登录账号[：:]\s*(?:<[^>]+>\s*)*([^<\s]+)",
        ),
        ip: match_html_field(
            page_html,
            r"(?i)当前IP[：:]\s*(?:<[^>]+>\s*)*([0-9]{1,3}(?:\.[0-9]{1,3}){3})",
        ),
        time: match_html_field(
            page_html,
            r"(?i)登录时间[：:]\s*(?:<[^>]+>\s*)*([0-9]{4}-[0-9]{2}-[0-9]{2}\s+[0-9]{2}:[0-9]{2}:[0-9]{2})",
        ),
    }
}

/// 从门户返回的页面里提取人话错误信息，对应 C# 版 `ExtractError`。
pub fn extract_error(page_html: &str) -> Option<String> {
    if page_html.is_empty() {
        return None;
    }

    static ALERT_RE: OnceLock<Regex> = OnceLock::new();
    let alert_re = ALERT_RE
        .get_or_init(|| Regex::new(r#"(?i)alert\s*\(\s*["']([^"']{2,80})["']"#).unwrap());
    if let Some(caps) = alert_re.captures(page_html) {
        if let Some(m) = caps.get(1) {
            return Some(m.as_str().to_string());
        }
    }

    const KNOWN: [&str; 17] = [
        "密码错误",
        "密码不正确",
        "账号不存在",
        "用户名不存在",
        "账号或密码",
        "已欠费",
        "余额不足",
        "已达到",
        "超过",
        "停机",
        "被锁定",
        "验证码错误",
        "认证失败",
        "登录失败",
        "该账号",
        "不在服务范围",
        "绑定",
    ];

    static SCRIPT_RE: OnceLock<Regex> = OnceLock::new();
    static TAG_RE: OnceLock<Regex> = OnceLock::new();
    static WS_RE: OnceLock<Regex> = OnceLock::new();
    let script_re = SCRIPT_RE.get_or_init(|| Regex::new(r"(?is)<script[\s\S]*?</script>").unwrap());
    let tag_re = TAG_RE.get_or_init(|| Regex::new(r"<[^>]+>").unwrap());
    let ws_re = WS_RE.get_or_init(|| Regex::new(r"\s+").unwrap());

    let plain = script_re.replace_all(page_html, " ");
    let plain = tag_re.replace_all(&plain, " ");
    let plain = html::decode(&plain);
    let plain = ws_re.replace_all(&plain, " ").trim().to_string();

    let chars: Vec<char> = plain.chars().collect();
    for key in KNOWN {
        let key_chars: Vec<char> = key.chars().collect();
        if let Some(pos) = find_chars(&chars, &key_chars) {
            let start = pos.saturating_sub(20);
            let len = (chars.len() - start).min(60);
            let snippet: String = chars[start..start + len].iter().collect();
            return Some(snippet.trim().to_string());
        }
    }
    None
}

fn find_chars(haystack: &[char], needle: &[char]) -> Option<usize> {
    if needle.is_empty() || needle.len() > haystack.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|w| w == needle)
}

#[cfg(test)]
mod tests {
    use super::*;

    const BASE: &str = "http://202.117.144.205:8603/snnuportal/login";

    #[test]
    fn parses_jsp_form_hidden_fields_and_checkcode_image() {
        let page = parse_login_page(
            r#"<html><body>
            <form name="login" action="/snnuportal/login" method="post">
              <input type="hidden" name="wlanuserip" value="10.138.47.56">
              <input type="hidden" name="nasip" value="202.117.144.205">
              <input type="text" name="account" value="">
              <input type="password" name="password" value="">
              <input type="text" name="checkcode" maxlength="4">
              <img src="checkcode.jsp?r=0.123" onclick="this.src='checkcode.jsp?r='+Math.random()">
            </form></body></html>"#,
            Some(BASE),
        );
        assert_eq!(page.form_action.as_deref(), Some("http://202.117.144.205:8603/snnuportal/login"));
        assert!(page.has_password_field);
        assert_eq!(page.captcha_field.as_deref(), Some("checkcode"));
        assert_eq!(
            page.captcha_image_url.as_deref(),
            Some("http://202.117.144.205:8603/snnuportal/checkcode.jsp?r=0.123")
        );
        assert_eq!(page.hidden.len(), 2);
    }

    #[test]
    fn parses_relative_action_single_quotes_and_randcode() {
        let page = parse_login_page(
            r#"<form id='f' action='login.jsp?wlanuserip=10.1.2.3'>
              <input type=hidden name=nasname value='snnu-nas-01'>
              <input name=user type=text>
              <input name=pwd type=password>
              <input name=randcode>
              <img id='cap' src='/snnuportal/image/randcode?t=998'>
            </form>"#,
            Some(BASE),
        );
        assert_eq!(
            page.form_action.as_deref(),
            Some("http://202.117.144.205:8603/snnuportal/login.jsp?wlanuserip=10.1.2.3")
        );
        assert!(page.has_password_field);
        assert_eq!(page.captcha_field.as_deref(), Some("randcode"));
        assert_eq!(
            page.captcha_image_url.as_deref(),
            Some("http://202.117.144.205:8603/snnuportal/image/randcode?t=998")
        );
        assert_eq!(page.hidden.get("nasname").map(String::as_str), Some("snnu-nas-01"));
    }

    #[test]
    fn does_not_false_positive_captcha_when_absent() {
        let page = parse_login_page(
            r#"<form action="http://202.117.144.205:8603/snnuportal/login" method="post">
              <input type="hidden" name="wlanacname" value="AC-01">
              <input type="text" name="account">
              <input type="password" name="password">
            </form>"#,
            Some(BASE),
        );
        assert_eq!(page.form_action.as_deref(), Some("http://202.117.144.205:8603/snnuportal/login"));
        assert!(page.has_password_field);
        assert_eq!(page.captcha_field, None);
        assert_eq!(page.captcha_image_url, None);
    }

    #[test]
    fn extracts_iframe_url_and_online_fields() {
        let status = r#"<html><body>
            <iframe src="about:blank"></iframe>
            <iframe src="http://202.117.144.205:80/zili/auth_my_state.php?vloginid=1&amp;ts=2"></iframe>
            <div>当前登录账号：<span>42662134@mobile</span></div>
            <div>当前IP：<b>10.138.21.131</b></div>
            <div>登录时间：2026-12-30 18:25:46</div>
        </body></html>"#;
        assert_eq!(
            extract_device_frame_url(status).as_deref(),
            Some("http://202.117.144.205:80/zili/auth_my_state.php?vloginid=1&ts=2")
        );
        let fields = extract_online_fields(status);
        assert_eq!(fields.account.as_deref(), Some("42662134@mobile"));
        assert_eq!(fields.ip.as_deref(), Some("10.138.21.131"));
        assert_eq!(fields.time.as_deref(), Some("2026-12-30 18:25:46"));
    }

    #[test]
    fn extracts_alert_and_known_error_text() {
        assert_eq!(
            extract_error(r#"<script>alert('密码错误，请重新输入');</script>"#).as_deref(),
            Some("密码错误，请重新输入")
        );
        let plain = r#"<html><body><p>登录失败：该账号已欠费，请到营业厅处理。</p></body></html>"#;
        let err = extract_error(plain).unwrap_or_default();
        assert!(err.contains("已欠费"), "unexpected error: {err}");
        assert_eq!(extract_error("<html><body>ok</body></html>"), None);
    }
}
