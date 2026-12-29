//! 读取 Windows 版现有的配置与凭据（%LOCALAPPDATA%\SNNUAutoLogin）。
//! 不改写原程序的任何文件，只读。

use std::path::PathBuf;

use base64::Engine as _;
use windows::Win32::Foundation::LocalFree;
use windows::Win32::Security::Cryptography::{CRYPT_INTEGER_BLOB, CryptUnprotectData};

/// 与 `Windows/Services/CredentialStore.cs` 里的 Entropy 保持一致。
const DPAPI_ENTROPY: &[u8] = b"SNNU.AutoLogin.v1";

#[derive(Debug, Clone)]
pub struct Settings {
    pub account: String,
    /// 0 校园网直连 / 1 移动 / 2 联通 / 3 电信（与 C# 的 Operator 枚举一致）
    pub operator: u8,
    pub check_interval_seconds: u64,
    pub default_port: u16,
    pub auto_reconnect: bool,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            account: String::new(),
            operator: 0,
            check_interval_seconds: 15,
            default_port: 8603,
            auto_reconnect: true,
        }
    }
}

impl Settings {
    pub fn operator_label(&self) -> &'static str {
        match self.operator {
            1 => "移动",
            2 => "联通",
            3 => "电信",
            _ => "校园网直连",
        }
    }
}

pub fn settings_dir() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."))
        .join("SNNUAutoLogin")
}

pub fn load_settings() -> Result<Settings, String> {
    let path = settings_dir().join("settings.json");
    let text = std::fs::read_to_string(&path)
        .map_err(|e| format!("读不到 {}：{e}", path.display()))?;
    let value: serde_json::Value =
        serde_json::from_str(&text).map_err(|e| format!("settings.json 解析失败：{e}"))?;

    let mut settings = Settings::default();
    if let Some(s) = value.get("Account").and_then(|v| v.as_str()) {
        settings.account = s.to_string();
    }
    if let Some(op) = value.get("Operator").and_then(|v| v.as_u64()) {
        settings.operator = op.min(3) as u8;
    }
    if let Some(v) = value.get("CheckIntervalSeconds").and_then(|v| v.as_u64()) {
        settings.check_interval_seconds = v.clamp(5, 3600);
    }
    if let Some(v) = value.get("DefaultPort").and_then(|v| v.as_u64()) {
        settings.default_port = v as u16;
    }
    if let Some(v) = value.get("AutoReconnect").and_then(|v| v.as_bool()) {
        settings.auto_reconnect = v;
    }
    Ok(settings)
}

/// 用 DPAPI 解出 secrets.json 里的全局密码。没有密码文件时返回空串。
pub fn load_password() -> Result<String, String> {
    let path = settings_dir().join("secrets.json");
    let text = match std::fs::read_to_string(&path) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(String::new()),
        Err(e) => return Err(format!("读不到 {}：{e}", path.display())),
    };
    let value: serde_json::Value =
        serde_json::from_str(&text).map_err(|e| format!("secrets.json 解析失败：{e}"))?;
    let Some(encoded) = value.get("Global").and_then(|v| v.as_str()) else {
        return Ok(String::new());
    };
    if encoded.is_empty() {
        return Ok(String::new());
    }
    let cipher = base64::engine::general_purpose::STANDARD
        .decode(encoded)
        .map_err(|e| format!("密码密文不是合法 base64：{e}"))?;
    dpapi_unprotect(&cipher, DPAPI_ENTROPY)
}

fn dpapi_unprotect(cipher: &[u8], entropy: &[u8]) -> Result<String, String> {
    unsafe {
        let data_in = CRYPT_INTEGER_BLOB {
            cbData: cipher.len() as u32,
            pbData: cipher.as_ptr() as *mut u8,
        };
        let entropy_blob = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_ptr() as *mut u8,
        };
        let mut data_out = CRYPT_INTEGER_BLOB::default();
        CryptUnprotectData(
            &data_in,
            None,
            Some(&entropy_blob),
            None,
            None,
            0,
            &mut data_out,
        )
        .map_err(|e| format!("DPAPI 解密失败：{e}"))?;

        let plain = std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize);
        let text = String::from_utf8_lossy(plain).into_owned();
        let _ = LocalFree(Some(windows::Win32::Foundation::HLOCAL(
            data_out.pbData as *mut core::ffi::c_void,
        )));
        Ok(text)
    }
}
