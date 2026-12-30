//! SNNUAutoLogin Rust 后端入口。
//!
//! 通过 C ABI 暴露纯后端函数，由 `Shared/RustBackend.cs` 里的 C# 门面调用。
//! 所有返回字符串的接口都返回 UTF-8 JSON（或空串），调用方用完必须调用
//! `snnu_core_free` 释放；入参出现空指针时按空串处理，不会解引用空指针。

mod device_list;
mod html;
mod portal_parse;
mod rules;

use std::ffi::{c_char, CStr, CString};
use std::panic;

/// 读取 C 字符串参数；空指针按空串处理。
unsafe fn arg(ptr: *const c_char) -> &'static str {
    if ptr.is_null() {
        return "";
    }
    let bytes = CStr::from_ptr(ptr).to_bytes();
    std::str::from_utf8(bytes).unwrap_or("")
}

fn opt_arg(ptr: *const c_char) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    let value = unsafe { arg(ptr) };
    if value.is_empty() {
        None
    } else {
        Some(value.to_string())
    }
}

fn to_c_string(value: String) -> *mut c_char {
    let cleaned = value.replace('\0', "");
    CString::new(cleaned)
        .unwrap_or_else(|_| CString::new("").expect("empty CString"))
        .into_raw()
}

fn guarded(fallback: &str, body: impl FnOnce() -> String + panic::UnwindSafe) -> *mut c_char {
    match panic::catch_unwind(body) {
        Ok(value) => to_c_string(value),
        Err(_) => to_c_string(fallback.to_string()),
    }
}

/// 释放本库返回的字符串指针。
#[no_mangle]
pub extern "C" fn snnu_core_free(ptr: *mut c_char) {
    if ptr.is_null() {
        return;
    }
    unsafe {
        drop(CString::from_raw(ptr));
    }
}

/// 后端核心版本号。
#[no_mangle]
pub extern "C" fn snnu_core_version() -> *mut c_char {
    to_c_string(env!("CARGO_PKG_VERSION").to_string())
}

/// 解析在线设备表格页，返回 `OnlineDevice[]` 的 JSON。
#[no_mangle]
pub extern "C" fn snnu_parse_device_list(
    page_html: *const c_char,
    current_ip: *const c_char,
) -> *mut c_char {
    guarded("[]", || {
        let html = unsafe { arg(page_html) };
        let current = opt_arg(current_ip);
        let devices = device_list::parse_device_list(html, current.as_deref());
        serde_json::to_string(&devices).unwrap_or_else(|_| "[]".to_string())
    })
}

/// 拼出强制下线地址。
#[no_mangle]
pub extern "C" fn snnu_build_force_offline_url(
    frame_url: *const c_char,
    session_id: *const c_char,
) -> *mut c_char {
    guarded("", || {
        let frame = unsafe { arg(frame_url) };
        let session = unsafe { arg(session_id) };
        device_list::build_force_offline_url(frame, session)
    })
}

/// 拼出「断开本机连接」地址。
#[no_mangle]
pub extern "C" fn snnu_build_disconnect_url(portal_root: *const c_char) -> *mut c_char {
    guarded("", || {
        let root = unsafe { arg(portal_root) };
        device_list::build_disconnect_url(root)
    })
}

/// 解析门户登录页，返回 `ParsedLoginPage` 的 JSON。
#[no_mangle]
pub extern "C" fn snnu_parse_login_page(
    page_html: *const c_char,
    base_uri: *const c_char,
) -> *mut c_char {
    guarded("{}", || {
        let html = unsafe { arg(page_html) };
        let base = opt_arg(base_uri);
        let parsed = portal_parse::parse_login_page(html, base.as_deref());
        serde_json::to_string(&parsed).unwrap_or_else(|_| "{}".to_string())
    })
}

/// 提取状态页里的设备 iframe 地址；没有时返回空串。
#[no_mangle]
pub extern "C" fn snnu_extract_device_frame_url(page_html: *const c_char) -> *mut c_char {
    guarded("", || {
        let html = unsafe { arg(page_html) };
        portal_parse::extract_device_frame_url(html).unwrap_or_default()
    })
}

/// 提取状态页里的当前账号 / 当前 IP / 登录时间，返回 JSON。
#[no_mangle]
pub extern "C" fn snnu_extract_online_fields(page_html: *const c_char) -> *mut c_char {
    guarded(r#"{"account":null,"ip":null,"time":null}"#, || {
        let html = unsafe { arg(page_html) };
        let fields = portal_parse::extract_online_fields(html);
        serde_json::to_string(&fields)
            .unwrap_or_else(|_| r#"{"account":null,"ip":null,"time":null}"#.to_string())
    })
}

/// 从门户响应页提取人话错误；没有时返回空串。
#[no_mangle]
pub extern "C" fn snnu_extract_error(page_html: *const c_char) -> *mut c_char {
    guarded("", || {
        let html = unsafe { arg(page_html) };
        portal_parse::extract_error(html).unwrap_or_default()
    })
}

/// 校验单条连接规则；入参是规则 JSON 与「已接受规则列表」JSON，
/// 返回 `{"ok":true,"error":""}` 或 `{"ok":false,"error":"原因"}`。
#[no_mangle]
pub extern "C" fn snnu_validate_rule(rule_json: *const c_char, all_json: *const c_char) -> *mut c_char {
    guarded(r#"{"ok":true,"error":""}"#, || {
        let rule_text = unsafe { arg(rule_json) };
        let all_text = unsafe { arg(all_json) };
        let rule: Result<rules::Rule, _> = serde_json::from_str(rule_text);
        let all: Result<Vec<rules::Rule>, _> = serde_json::from_str(if all_text.is_empty() { "[]" } else { all_text });
        match (rule, all) {
            (Ok(rule), Ok(all)) => {
                let outcome = rules::validate_rule(Some(&rule), &all);
                serde_json::to_string(&outcome).unwrap_or_else(|_| r#"{"ok":false,"error":"规则校验失败"}"#.to_string())
            }
            (Err(_), _) | (_, Err(_)) => r#"{"ok":false,"error":"规则数据格式无效"}"#.to_string(),
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read(ptr: *mut c_char) -> String {
        let value = unsafe { CStr::from_ptr(ptr) }.to_string_lossy().into_owned();
        snnu_core_free(ptr);
        value
    }

    #[test]
    fn null_pointers_are_safe() {
        let empty_devices = read(snnu_parse_device_list(std::ptr::null(), std::ptr::null()));
        assert_eq!(empty_devices, "[]");

        let url = read(snnu_build_disconnect_url(std::ptr::null()));
        assert_eq!(url, "/logoff");

        let fields = read(snnu_extract_online_fields(std::ptr::null()));
        assert!(fields.contains("\"account\":null"));
    }

    #[test]
    fn version_is_non_empty() {
        let version = read(snnu_core_version());
        assert!(!version.is_empty());
    }
}
