//! 在线设备列表页（门户 iframe）的解析与下线 / 断开地址构造。
//!
//! 对应 C# `Shared/Services/DeviceListParser.cs`，正则、清洗顺序和边界条件保持一致。

use regex::Regex;
use serde::Serialize;
use std::sync::OnceLock;

use crate::html;

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct OnlineDevice {
    pub ip: String,
    pub mac: String,
    pub login_time: String,
    pub device_name: String,
    pub location: String,
    pub session_id: Option<String>,
    pub is_current: bool,
}

fn body_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r#"(?is)<tbody[^>]*\bid\s*=\s*["']?ec_table_body\b["']?[^>]*>(.*?)</tbody>"#).unwrap()
    })
}

fn row_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?is)<tr[^>]*>(.*?)</tr>").unwrap())
}

fn cell_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?is)<td[^>]*>(.*?)</td>").unwrap())
}

fn session_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r#"(?i)dm\(\s*["']([^"']+)["']\s*\)"#).unwrap())
}

fn script_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?is)<script[\s\S]*?</script>").unwrap())
}

fn tag_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"<[^>]+>").unwrap())
}

fn nbsp_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)&nbsp;").unwrap())
}

fn ws_re() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\s+").unwrap())
}

fn clean_cell(cell_html: &str) -> String {
    if cell_html.is_empty() {
        return String::new();
    }
    let text = script_re().replace_all(cell_html, " ");
    let text = tag_re().replace_all(&text, " ");
    let text = nbsp_re().replace_all(&text, " ");
    let text = html::decode(&text);
    ws_re().replace_all(&text, " ").trim().to_string()
}

/// 解析在线控制页，取出账号下的在线设备。
pub fn parse_device_list(page_html: &str, current_ip: Option<&str>) -> Vec<OnlineDevice> {
    let mut list = Vec::new();
    if page_html.is_empty() {
        return list;
    }

    let Some(body) = body_re().captures(page_html) else {
        return list;
    };
    let Some(body_html) = body.get(1) else {
        return list;
    };

    for row in row_re().captures_iter(body_html.as_str()) {
        let Some(row_html) = row.get(1) else { continue };
        let cells: Vec<&str> = cell_re()
            .captures_iter(row_html.as_str())
            .filter_map(|c| c.get(1).map(|m| m.as_str()))
            .collect();
        if cells.len() < 5 {
            continue;
        }

        let values: Vec<String> = cells.iter().map(|c| clean_cell(c)).collect();
        let ip = values[0].clone();
        if ip.trim().is_empty() {
            continue;
        }

        let session_id = session_re()
            .captures(cells[cells.len() - 1])
            .and_then(|c| c.get(1))
            .map(|m| m.as_str().to_string());

        let current = current_ip.is_some_and(|cur| !cur.is_empty() && cur == ip);
        list.push(OnlineDevice {
            ip,
            mac: values[1].clone(),
            login_time: values[2].clone(),
            device_name: values[3].clone(),
            location: values[4].clone(),
            session_id,
            is_current: current,
        });
    }

    list
}

/// 拼出强制下线地址：保留原在线控制页的全部查询参数，再补 `type=dm&sessionid=...`。
pub fn build_force_offline_url(frame_url: &str, session_id: &str) -> String {
    let (path, query) = match frame_url.find('?') {
        Some(q) => (&frame_url[..q], &frame_url[q + 1..]),
        None => (frame_url, ""),
    };

    let mut out = String::with_capacity(frame_url.len() + 48);
    out.push_str(path);
    out.push_str("?type=dm&sessionid=");
    out.push_str(&escape_data_string(session_id));
    if !query.is_empty() {
        out.push('&');
        out.push_str(query);
    }
    out
}

/// 断开本机当前连接的地址：门户根地址 + `/logoff`。
pub fn build_disconnect_url(portal_root: &str) -> String {
    format!("{}/logoff", portal_root.trim_end_matches('/'))
}

/// 等价于 .NET `Uri.EscapeDataString`（RFC 3986 unreserved 之外的字节全部转义）。
fn escape_data_string(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.as_bytes() {
        let b = *byte;
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~') {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{b:02X}"));
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    const SYNTHETIC: &str = r##"<html><body>
<table id="ec_table">
  <tbody id="ec_table_body">
  <tr bgcolor="#e8e8e8" class="zhenwen">
    <th>上网IP</th><th>MAC地址</th><th>上网时间</th><th>上网设备</th><th>上网位置</th><th>&nbsp;</th>
  </tr>
  <tr>
    <td class="zhengwen1">10.139.31.240</td>
    <td class="zhengwen1">06:3b:96:c0:c4:4a</td>
    <td class="zhengwen1">2026-10-30 17:36:39</td>
    <td class="zhengwen1">Android手机</td>
    <td class="zhengwen1">雁塔校区无线用户</td>
    <td class="zhengwen1">
        <input type="button" value="强制下线" onclick="dm('YT-ME6001201050000000ba052aAAANNG')"/>
    </td>
  </tr>
  <tr>
    <td class="zhengwen1">10.148.3.65</td>
    <td class="zhengwen1">70:a6:cc:cc:73:65</td>
    <td class="zhengwen1">2026-10-30 09:58:58</td>
    <td class="zhengwen1">&nbsp;</td>
    <td class="zhengwen1">办公区某楼</td>
    <td class="zhengwen1">&nbsp;&nbsp;</td>
  </tr>
  </tbody>
</table>
</body></html>"##;

    #[test]
    fn parses_synthetic_table() {
        let devices = parse_device_list(SYNTHETIC, Some("10.148.3.65"));
        assert_eq!(devices.len(), 2);

        let phone = &devices[0];
        assert_eq!(phone.ip, "10.139.31.240");
        assert_eq!(phone.mac, "06:3b:96:c0:c4:4a");
        assert_eq!(phone.login_time, "2026-10-30 17:36:39");
        assert_eq!(phone.device_name, "Android手机");
        assert_eq!(phone.location, "雁塔校区无线用户");
        assert_eq!(phone.session_id.as_deref(), Some("YT-ME6001201050000000ba052aAAANNG"));
        assert!(!phone.is_current);

        let own = &devices[1];
        assert_eq!(own.device_name, "");
        assert_eq!(own.session_id, None);
        assert!(own.is_current);
    }

    #[test]
    fn tolerates_unquoted_tbody_and_junk_pages() {
        let html = r#"<table><tbody id=ec_table_body><tr><td>10.0.0.2</td><td>aa:bb:cc:dd:ee:ff</td><td>2026-12-01 10:00:00</td><td>手机</td><td>宿舍</td><td>&nbsp;</td></tr></tbody></table>"#;
        let devices = parse_device_list(html, Some("10.0.0.2"));
        assert_eq!(devices.len(), 1);
        assert!(devices[0].is_current);
        assert_eq!(devices[0].session_id, None);

        assert!(parse_device_list("", None).is_empty());
        assert!(parse_device_list("<html><body>hi</body></html>", None).is_empty());
        assert!(parse_device_list(
            r#"<tbody id="ec_table_body"><tr><td>1.2.3.4</td></tr></tbody>"#,
            None
        )
        .is_empty());
    }

    #[test]
    fn builds_urls_like_original() {
        assert_eq!(
            build_force_offline_url(
                "http://202.117.144.205:80/zili/auth_my_state.php?vloginid=20263436&ts=1&id=1",
                "YT-ME6001201050000000ba052aAAANNG"
            ),
            "http://202.117.144.205:80/zili/auth_my_state.php?type=dm&sessionid=YT-ME6001201050000000ba052aAAANNG&vloginid=20263436&ts=1&id=1"
        );
        assert_eq!(
            build_force_offline_url("http://host/zili/auth.php", "a b+c"),
            "http://host/zili/auth.php?type=dm&sessionid=a%20b%2Bc"
        );
        assert_eq!(
            build_disconnect_url("http://202.117.144.205:8603/snnuportal/"),
            "http://202.117.144.205:8603/snnuportal/logoff"
        );
        assert_eq!(
            build_disconnect_url("http://202.117.144.205:8603/snnuportal"),
            "http://202.117.144.205:8603/snnuportal/logoff"
        );
    }
}
