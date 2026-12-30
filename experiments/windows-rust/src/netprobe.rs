//! 网络连通性探测：IP 字面量走 ICMP，域名 / URL 走 HTTP；https 用 TCP 443 判断。
//! 另附系统代理读取（HKCU\...\Internet Settings），用于公网探测失败时的代理兜底。

use std::net::{Ipv4Addr, TcpStream, ToSocketAddrs};
use std::os::windows::ffi::OsStrExt;
use std::time::Duration;

pub fn probe_target(target: &str, timeout_secs: u64, proxy_fallback: bool) -> bool {
    let target = target.trim();
    if target.is_empty() {
        return false;
    }
    let timeout = Duration::from_secs(timeout_secs.clamp(1, 30));
    if let Ok(ip) = target.parse::<Ipv4Addr>() {
        return icmp_ping(ip, timeout);
    }
    let url = if target.starts_with("http://") || target.starts_with("https://") {
        target.to_string()
    } else {
        format!("http://{target}/")
    };
    if url.starts_with("https://") {
        return tcp_reachable(&url, timeout);
    }
    if http_ok(&url, timeout, None) {
        return true;
    }
    if proxy_fallback
        && let Some(proxy) = system_proxy()
        && http_ok(&url, timeout, Some(&proxy))
    {
        return true;
    }
    false
}

fn host_port(url: &str, default_port: u16) -> Option<(String, u16)> {
    let rest = url.split_once("://")?.1;
    let hostport = rest.split('/').next()?;
    let (host, port) = match hostport.rsplit_once(':') {
        Some((h, p)) => (h.to_string(), p.parse::<u16>().ok()?),
        None => (hostport.to_string(), default_port),
    };
    if host.is_empty() { None } else { Some((host, port)) }
}

fn tcp_reachable(url: &str, timeout: Duration) -> bool {
    let Some((host, port)) = host_port(url, 443) else {
        return false;
    };
    let Ok(addrs) = (host.as_str(), port).to_socket_addrs() else {
        return false;
    };
    for addr in addrs {
        if TcpStream::connect_timeout(&addr, timeout).is_ok() {
            return true;
        }
    }
    false
}

fn http_ok(url: &str, timeout: Duration, proxy: Option<&str>) -> bool {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(timeout)
        .timeout_read(timeout)
        .timeout_write(timeout)
        .redirects(0)
        .user_agent("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SNNUAutoLogin");
    if let Some(p) = proxy
        && let Ok(proxy) = ureq::Proxy::new(p)
    {
        builder = builder.proxy(proxy);
    }
    let agent = builder.build();
    match agent.get(url).call() {
        Ok(resp) => resp.status() >= 200 && resp.status() < 300,
        Err(ureq::Error::Status(code, resp)) => {
            // 3xx 如果跳去校园网门户，说明被认证劫持了，不算外网可用
            if (300..400).contains(&code) {
                let loc = resp.header("location").unwrap_or("");
                !(loc.contains("202.117.144.205") || loc.to_ascii_lowercase().contains("snnuportal"))
            } else {
                false
            }
        }
        Err(_) => false,
    }
}

/// 读取 IE/系统代理设置（ProxyEnable + ProxyServer），返回 http://host:port。
pub fn system_proxy() -> Option<String> {
    use std::os::windows::ffi::OsStrExt;
    let key_path: Vec<u16> = std::ffi::OsStr::new("Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings")
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    unsafe {
        let mut key: usize = 0;
        let code = RegOpenKeyExW(0x8000_0001usize, key_path.as_ptr(), 0, 0x20019, &mut key);
        if code != 0 {
            return None;
        }
        let enabled = reg_query_dword(key, "ProxyEnable").unwrap_or(0);
        let server = reg_query_string(key, "ProxyServer").unwrap_or_default();
        RegCloseKey(key);
        if enabled == 0 || server.trim().is_empty() {
            return None;
        }
        let pick = server
            .split(';')
            .find_map(|part| part.trim().strip_prefix("http=").map(|s| s.to_string()))
            .unwrap_or_else(|| server.split(';').next().unwrap_or("").to_string());
        let pick = pick.trim();
        if pick.is_empty() {
            None
        } else if pick.contains("://") {
            Some(pick.to_string())
        } else {
            Some(format!("http://{pick}"))
        }
    }
}

unsafe fn reg_query_dword(key: usize, name: &str) -> Option<u32> {
    let name: Vec<u16> = std::ffi::OsStr::new(name)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let mut data = 0u32;
    let mut len = 4u32;
    let code = unsafe {
        RegQueryValueExW(key, name.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut(), &mut data as *mut u32 as *mut u8, &mut len)
    };
    if code == 0 && len == 4 { Some(data) } else { None }
}

unsafe fn reg_query_string(key: usize, name: &str) -> Option<String> {
    let name: Vec<u16> = std::ffi::OsStr::new(name)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let mut len = 0u32;
    let code = unsafe {
        RegQueryValueExW(key, name.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut(), &mut len)
    };
    if code != 0 || len == 0 {
        return None;
    }
    let mut buf = vec![0u8; len as usize + 2];
    let mut size = len;
    let code = unsafe { RegQueryValueExW(key, name.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut(), buf.as_mut_ptr(), &mut size) };
    if code != 0 {
        return None;
    }
    let units: Vec<u16> = buf.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
    let end = units.iter().position(|&u| u == 0).unwrap_or(units.len());
    Some(String::from_utf16_lossy(&units[..end]))
}

// ────────────────────────── ICMP ──────────────────────────

#[repr(C)]
struct IpOptionInformation {
    ttl: u8,
    tos: u8,
    flags: u8,
    options_size: u8,
    options_data: *mut core::ffi::c_void,
}

fn icmp_ping(ip: Ipv4Addr, timeout: Duration) -> bool {
    unsafe {
        let handle = IcmpCreateFile();
        if handle == usize::MAX || handle == 0 {
            return false;
        }
        let mut payload = *b"snnuauto";
        let mut reply = [0u8; 128];
        let dest = u32::from_ne_bytes(ip.octets());
        let count = IcmpSendEcho(
            handle,
            dest,
            &mut payload as *mut u8 as *mut core::ffi::c_void,
            payload.len() as u16,
            std::ptr::null_mut(),
            reply.as_mut_ptr() as *mut core::ffi::c_void,
            reply.len() as u32,
            timeout.as_millis().min(u32::MAX as u128) as u32,
        );
        IcmpCloseHandle(handle);
        count > 0
    }
}

#[link(name = "iphlpapi")]
unsafe extern "system" {
    fn IcmpCreateFile() -> usize;
    fn IcmpSendEcho(
        icmp_handle: usize,
        destination_address: u32,
        request_data: *mut core::ffi::c_void,
        request_size: u16,
        request_options: *mut IpOptionInformation,
        reply_buffer: *mut core::ffi::c_void,
        reply_size: u32,
        timeout: u32,
    ) -> u32;
    fn IcmpCloseHandle(icmp_handle: usize) -> i32;
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn RegOpenKeyExW(
        hkey: usize,
        sub_key: *const u16,
        options: u32,
        sam_desired: u32,
        result: *mut usize,
    ) -> i32;
    fn RegQueryValueExW(
        hkey: usize,
        value_name: *const u16,
        reserved: *mut u32,
        ty: *mut u32,
        data: *mut u8,
        data_size: *mut u32,
    ) -> i32;
    fn RegCloseKey(hkey: usize) -> i32;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn host_port_parsing() {
        assert_eq!(host_port("http://www.baidu.com/", 80), Some(("www.baidu.com".into(), 80)));
        assert_eq!(host_port("https://a.b:8443/x", 443), Some(("a.b".into(), 8443)));
        assert_eq!(host_port("no-scheme", 80), None);
    }

    #[test]
    fn empty_target_is_unreachable() {
        assert!(!probe_target("", 1, false));
    }
}
