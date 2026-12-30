//! 实验版自己的配置与凭据存储。
//!
//! 首次启动时从原版 `%LOCALAPPDATA%\SNNUAutoLogin` 导入 settings.json / secrets.json；
//! 之后的读写都在 `%LOCALAPPDATA%\SNNUAutoLogin\experiments\windows-rust\` 下进行，
//! 不改写原版文件。JSON 结构与原版保持兼容（PascalCase 字段、算子枚举为数字），
//! 密码用同一把 DPAPI 熵（SNNU.AutoLogin.v1）加密，可互解。

use std::io::Write as _;
use std::path::PathBuf;

use base64::Engine as _;
use serde::{Deserialize, Serialize};
use windows::Win32::Foundation::LocalFree;
use windows::Win32::Security::Cryptography::{CRYPT_INTEGER_BLOB, CryptProtectData, CryptUnprotectData};

const DPAPI_ENTROPY: &[u8] = b"SNNU.AutoLogin.v1";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct ConnectionRule {
    pub id: String,
    /// 0 有线 / 1 任意无线 / 2 指定 SSID
    pub match_type: u8,
    pub ssid: String,
    pub account: String,
    /// 0 校园网直连 / 1 移动 / 2 联通 / 3 电信
    pub operator: u8,
    pub enabled: bool,
    pub password_ref: String,
}

impl Default for ConnectionRule {
    fn default() -> Self {
        Self {
            id: String::new(),
            match_type: 0,
            ssid: String::new(),
            account: String::new(),
            operator: 1,
            enabled: true,
            password_ref: String::new(),
        }
    }
}

impl ConnectionRule {
    pub fn match_label(&self) -> String {
        match self.match_type {
            2 => format!("无线：{}", if self.ssid.is_empty() { "（未填 SSID）" } else { &self.ssid }),
            1 => "任意无线".to_string(),
            _ => "有线".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Settings {
    pub account: String,
    /// 0 校园网直连 / 1 移动 / 2 联通 / 3 电信
    pub operator: u8,
    pub auto_start: bool,
    pub auto_reconnect: bool,
    pub minimize_to_tray: bool,
    pub keep_alive_on_lock: bool,
    pub check_interval_seconds: u64,
    /// 定时重新认证间隔（小时），0 表示关闭
    pub reauthenticate_interval_hours: u64,
    pub device_guard_enabled: bool,
    pub device_guard_threshold: u64,
    pub device_guard_probe_target: String,
    pub device_guard_external_probe_target: String,
    pub device_guard_fallback_external_probe_targets: String,
    pub device_guard_probe_use_proxy_fallback: bool,
    pub device_guard_probe_timeout_seconds: u64,
    pub wifi_failover_enabled: bool,
    pub wifi_failover_rounds: u64,
    pub wifi_failover_cooldown_minutes: u64,
    pub wifi_failover_settle_timeout_seconds: u64,
    pub wifi_failover_keep_fallback: bool,
    pub default_port: u16,
    pub connection_rules: Vec<ConnectionRule>,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            account: String::new(),
            operator: 1,
            auto_start: true,
            auto_reconnect: true,
            minimize_to_tray: true,
            keep_alive_on_lock: true,
            check_interval_seconds: 8,
            reauthenticate_interval_hours: 0,
            device_guard_enabled: false,
            device_guard_threshold: 2,
            device_guard_probe_target: "www.snnu.edu.cn".into(),
            device_guard_external_probe_target: "www.baidu.com".into(),
            device_guard_fallback_external_probe_targets:
                "https://connect.rom.miui.com/generate_204, https://connectivitycheck.platform.hicloud.com/generate_204"
                    .into(),
            device_guard_probe_use_proxy_fallback: true,
            device_guard_probe_timeout_seconds: 3,
            wifi_failover_enabled: false,
            wifi_failover_rounds: 3,
            wifi_failover_cooldown_minutes: 10,
            wifi_failover_settle_timeout_seconds: 45,
            wifi_failover_keep_fallback: true,
            default_port: 8603,
            connection_rules: Vec::new(),
        }
    }
}

impl Settings {
    pub fn operator_label(&self) -> &'static str {
        operator_label(self.operator)
    }

    pub fn fallback_external_targets(&self) -> Vec<String> {
        self.device_guard_fallback_external_probe_targets
            .split([',', ';', '\r', '\n'])
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .take(5)
            .map(str::to_string)
            .collect()
    }
}

pub fn operator_label(op: u8) -> &'static str {
    match op {
        1 => "中国移动",
        2 => "中国联通",
        3 => "中国电信",
        _ => "校园网直连",
    }
}

pub fn original_dir() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."))
        .join("SNNUAutoLogin")
}

/// 实验版自己的数据目录；可用 SNNUAUTOLOGIN_RUST_HOME 覆盖（测试用）。
pub fn data_dir() -> PathBuf {
    if let Some(dir) = std::env::var_os("SNNUAUTOLOGIN_RUST_HOME") {
        return PathBuf::from(dir);
    }
    original_dir().join("experiments").join("windows-rust")
}

/// 读取实验版设置；自己的文件不存在时从原版导入（只读，不回写）。
pub fn load_settings() -> Result<(Settings, bool), String> {
    let own = data_dir().join("settings.json");
    if own.exists() {
        let text = std::fs::read_to_string(&own)
            .map_err(|e| format!("读不到 {}：{e}", own.display()))?;
        let mut s: Settings =
            serde_json::from_str(&text).map_err(|e| format!("settings.json 解析失败：{e}"))?;
        s.normalize();
        return Ok((s, false));
    }
    let legacy = original_dir().join("settings.json");
    if legacy.exists() {
        let text = std::fs::read_to_string(&legacy)
            .map_err(|e| format!("读不到 {}：{e}", legacy.display()))?;
        let mut s: Settings = serde_json::from_str(&text)
            .map_err(|e| format!("原版 settings.json 解析失败：{e}"))?;
        s.normalize();
        return Ok((s, true));
    }
    Ok((Settings::default(), true))
}

impl Settings {
    pub fn normalize(&mut self) {
        self.operator = self.operator.min(3);
        self.check_interval_seconds = self.check_interval_seconds.clamp(4, 120);
        self.reauthenticate_interval_hours = self.reauthenticate_interval_hours.min(8760);
        self.device_guard_threshold = self.device_guard_threshold.clamp(1, 20);
        self.device_guard_probe_timeout_seconds =
            self.device_guard_probe_timeout_seconds.clamp(1, 30);
        self.wifi_failover_rounds = self.wifi_failover_rounds.clamp(2, 10);
        self.wifi_failover_cooldown_minutes = self.wifi_failover_cooldown_minutes.clamp(1, 60);
        self.wifi_failover_settle_timeout_seconds =
            self.wifi_failover_settle_timeout_seconds.clamp(15, 120);
        if self.default_port < 1 {
            self.default_port = 8603;
        }
        if self.connection_rules.len() > 20 {
            self.connection_rules.truncate(20);
        }
        for r in &mut self.connection_rules {
            r.operator = r.operator.min(3);
            if r.match_type > 2 {
                r.match_type = 0;
            }
        }
    }
}

pub fn save_settings(s: &Settings) -> Result<(), String> {
    let dir = data_dir();
    std::fs::create_dir_all(&dir).map_err(|e| format!("无法创建配置目录 {}：{e}", dir.display()))?;
    let json = serde_json::to_string_pretty(s).map_err(|e| format!("设置序列化失败：{e}"))?;
    write_atomic(&dir.join("settings.json"), json.as_bytes())
}

fn write_atomic(path: &PathBuf, bytes: &[u8]) -> Result<(), String> {
    let tmp = path.with_extension("tmp");
    let mut f = std::fs::File::create(&tmp).map_err(|e| format!("写入 {} 失败：{e}", tmp.display()))?;
    f.write_all(bytes)
        .and_then(|_| f.sync_all())
        .map_err(|e| format!("写入 {} 失败：{e}", tmp.display()))?;
    drop(f);
    std::fs::rename(&tmp, path).map_err(|e| format!("替换 {} 失败：{e}", path.display()))
}

fn secrets_path() -> PathBuf {
    let own = data_dir().join("secrets.json");
    if own.exists() {
        return own;
    }
    let legacy = original_dir().join("secrets.json");
    if legacy.exists() {
        return legacy;
    }
    own
}

fn read_global_cipher() -> Result<Option<String>, String> {
    let path = secrets_path();
    let text = match std::fs::read_to_string(&path) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(format!("读不到 {}：{e}", path.display())),
    };
    let value: serde_json::Value =
        serde_json::from_str(&text).map_err(|e| format!("secrets.json 解析失败：{e}"))?;
    let Some(encoded) = value.get("Global").and_then(|v| v.as_str()) else {
        return Ok(None);
    };
    if encoded.is_empty() {
        return Ok(None);
    }
    Ok(Some(encoded.to_string()))
}

fn read_rule_ciphers() -> serde_json::Map<String, serde_json::Value> {
    let path = secrets_path();
    let Ok(text) = std::fs::read_to_string(&path) else {
        return serde_json::Map::new();
    };
    let Ok(value) = serde_json::from_str::<serde_json::Value>(&text) else {
        return serde_json::Map::new();
    };
    value
        .get("Rules")
        .and_then(|v| v.as_object())
        .cloned()
        .unwrap_or_default()
}

/// 用 DPAPI 解出全局密码；没有密码文件时返回空串。
pub fn load_password() -> Result<String, String> {
    let Some(encoded) = read_global_cipher()? else {
        return Ok(String::new());
    };
    let cipher = base64::engine::general_purpose::STANDARD
        .decode(encoded.as_bytes())
        .map_err(|e| format!("密码密文不是合法 base64：{e}"))?;
    dpapi_unprotect(&cipher, DPAPI_ENTROPY)
}

/// 解出某条规则自己的密码；没有时返回 None（调用方回退到全局密码）。
pub fn load_rule_password(rule: &ConnectionRule) -> Option<String> {
    let rules = read_rule_ciphers();
    let key = if rule.password_ref.trim().is_empty() { &rule.id } else { &rule.password_ref };
    let encoded = rules.get(key)?.as_str()?;
    if encoded.is_empty() {
        return None;
    }
    let cipher = base64::engine::general_purpose::STANDARD.decode(encoded.as_bytes()).ok()?;
    dpapi_unprotect(&cipher, DPAPI_ENTROPY).ok().filter(|s| !s.is_empty())
}

/// 这条规则是否单独存了密码（只检查密文是否存在，不解密）。
pub fn rule_has_password(rule: &ConnectionRule) -> bool {
    let rules = read_rule_ciphers();
    let key = if rule.password_ref.trim().is_empty() { &rule.id } else { &rule.password_ref };
    rules.get(key).and_then(|v| v.as_str()).is_some_and(|s| !s.is_empty())
}

fn rule_secret_key(rule: &ConnectionRule) -> &str {
    if rule.password_ref.trim().is_empty() {
        &rule.id
    } else {
        &rule.password_ref
    }
}

fn write_secrets(global: &str, rules: serde_json::Map<String, serde_json::Value>) -> Result<(), String> {
    let dir = data_dir();
    std::fs::create_dir_all(&dir).map_err(|e| format!("无法创建配置目录 {}：{e}", dir.display()))?;
    let doc = serde_json::json!({
        "SchemaVersion": 1,
        "Global": global,
        "Rules": serde_json::Value::Object(rules),
    });
    let json = serde_json::to_string_pretty(&doc).map_err(|e| format!("凭据序列化失败：{e}"))?;
    write_atomic(&dir.join("secrets.json"), json.as_bytes())
}

fn encrypt_secret(plain: &str) -> Result<String, String> {
    let cipher = dpapi_protect(plain.as_bytes(), DPAPI_ENTROPY)?;
    Ok(base64::engine::general_purpose::STANDARD.encode(cipher))
}

/// 把全局密码加密写进实验版自己的 secrets.json（保留规则密码条目）。
pub fn save_password(password: &str) -> Result<(), String> {
    let global = if password.is_empty() {
        String::new()
    } else {
        encrypt_secret(password)?
    };
    let rules = read_rule_ciphers();
    write_secrets(&global, rules)
}

/// 保存某条连接规则自己的密码（空串表示删除该条目的独立密码）。
pub fn save_rule_password(rule: &ConnectionRule, password: &str) -> Result<(), String> {
    let mut rules = read_rule_ciphers();
    let key = rule_secret_key(rule).to_string();
    if password.is_empty() {
        rules.remove(&key);
    } else {
        rules.insert(key, serde_json::Value::String(encrypt_secret(password)?));
    }
    let global = read_global_cipher().ok().flatten().unwrap_or_default();
    write_secrets(&global, rules)
}

/// 删除某条连接规则自己的密码条目。
pub fn delete_rule_password(rule: &ConnectionRule) -> Result<(), String> {
    let mut rules = read_rule_ciphers();
    let key = rule_secret_key(rule).to_string();
    if rules.remove(&key).is_none() {
        return Ok(());
    }
    let global = read_global_cipher().ok().flatten().unwrap_or_default();
    write_secrets(&global, rules)
}

fn dpapi_protect(plain: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
    unsafe {
        let data_in = CRYPT_INTEGER_BLOB {
            cbData: plain.len() as u32,
            pbData: plain.as_ptr() as *mut u8,
        };
        let entropy_blob = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_ptr() as *mut u8,
        };
        let mut data_out = CRYPT_INTEGER_BLOB::default();
        CryptProtectData(
            &data_in,
            None,
            Some(&entropy_blob),
            None,
            None,
            0,
            &mut data_out,
        )
        .map_err(|e| format!("DPAPI 加密失败：{e}"))?;
        let cipher = std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize).to_vec();
        let _ = LocalFree(Some(windows::Win32::Foundation::HLOCAL(
            data_out.pbData as *mut core::ffi::c_void,
        )));
        Ok(cipher)
    }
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

/// 追加一行日志到数据目录下的 logs/app.log（超过 1 MB 自动截断）。
pub fn append_log(line: &str) {
    let dir = data_dir().join("logs");
    if std::fs::create_dir_all(&dir).is_err() {
        return;
    }
    let path = dir.join("app.log");
    if let Ok(meta) = std::fs::metadata(&path)
        && meta.len() > 1024 * 1024
    {
        let _ = std::fs::remove_file(&path);
    }
    if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(&path) {
        let _ = writeln!(f, "{line}");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_roundtrip_keeps_field_names() {
        let mut s = Settings::default();
        s.account = "42662134".into();
        s.operator = 1;
        s.auto_start = true;
        s.check_interval_seconds = 8;
        s.connection_rules.push(ConnectionRule {
            id: "r1".into(),
            match_type: 2,
            ssid: "SNNU".into(),
            account: "42662134".into(),
            operator: 2,
            enabled: true,
            password_ref: String::new(),
        });
        let json = serde_json::to_string(&s).unwrap();
        assert!(json.contains("\"Account\":\"42662134\""));
        assert!(json.contains("\"Operator\":1"));
        assert!(json.contains("\"CheckIntervalSeconds\":8"));
        assert!(json.contains("\"ConnectionRules\""));
        assert!(json.contains("\"MatchType\":2"));
        let back: Settings = serde_json::from_str(&json).unwrap();
        assert_eq!(back.account, "42662134");
        assert_eq!(back.connection_rules.len(), 1);
        assert_eq!(back.connection_rules[0].ssid, "SNNU");
    }

    #[test]
    fn partial_json_uses_defaults() {
        let s: Settings = serde_json::from_str(r#"{"Account":"x","AutoReconnect":false}"#).unwrap();
        assert_eq!(s.account, "x");
        assert!(!s.auto_reconnect);
        assert!(s.minimize_to_tray);
        assert_eq!(s.check_interval_seconds, 8);
        assert_eq!(s.default_port, 8603);
    }

    #[test]
    fn fallback_targets_are_split() {
        let s = Settings::default();
        let list = s.fallback_external_targets();
        assert_eq!(list.len(), 2);
        assert!(list[0].starts_with("https://"));
    }
}
