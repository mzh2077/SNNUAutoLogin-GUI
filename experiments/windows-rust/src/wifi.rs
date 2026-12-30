//! 无线网络（wlanapi，原生 Windows 接口）：读当前 SSID、列可用网络、按配置连接。

use std::ffi::c_void;
use std::ptr::null_mut;

use windows::Win32::Foundation::HANDLE;
use windows::Win32::NetworkManagement::WiFi::{
    DOT11_SSID, WLAN_AVAILABLE_NETWORK_LIST, WLAN_CONNECTION_ATTRIBUTES, WLAN_CONNECTION_PARAMETERS,
    WLAN_INTERFACE_INFO, WLAN_INTERFACE_INFO_LIST, WLAN_OPCODE_VALUE_TYPE, WlanCloseHandle,
    WlanConnect, WlanEnumInterfaces, WlanFreeMemory, WlanGetAvailableNetworkList, WlanOpenHandle,
    WlanQueryInterface, dot11_BSS_type_any, wlan_connection_mode_profile, wlan_intf_opcode_current_connection,
    wlan_interface_state_connected,
};
use windows::core::PCWSTR;

struct WlanHandle(HANDLE);

impl WlanHandle {
    fn open() -> Result<Self, String> {
        unsafe {
            let mut handle = HANDLE::default();
            let mut negotiated = 0u32;
            let code = WlanOpenHandle(2, None, &mut negotiated, &mut handle);
            if code != 0 {
                return Err(format!("WlanOpenHandle 失败：{code}"));
            }
            Ok(Self(handle))
        }
    }
}

impl Drop for WlanHandle {
    fn drop(&mut self) {
        unsafe {
            let _ = WlanCloseHandle(self.0, None);
        }
    }
}

fn interfaces(handle: HANDLE) -> Result<Vec<WLAN_INTERFACE_INFO>, String> {
    unsafe {
        let mut list: *mut WLAN_INTERFACE_INFO_LIST = null_mut();
        let code = WlanEnumInterfaces(handle, None, &mut list);
        if code != 0 || list.is_null() {
            return Err(format!("WlanEnumInterfaces 失败：{code}"));
        }
        let count = (*list).dwNumberOfItems as usize;
        let items = std::slice::from_raw_parts((*list).InterfaceInfo.as_ptr(), count).to_vec();
        WlanFreeMemory(list as *const c_void);
        Ok(items)
    }
}

/// 返回当前已连接无线网络的 SSID。没有无线网卡/未连接时返回 Err。
pub fn current_ssid() -> Result<String, String> {
    let wlan = WlanHandle::open()?;
    let items = interfaces(wlan.0)?;
    let mut result: Result<String, String> = Err("没有已连接的无线网络".to_string());
    unsafe {
        for info in &items {
            if info.isState != wlan_interface_state_connected {
                continue;
            }
            let mut size = 0u32;
            let mut data: *mut c_void = null_mut();
            let mut opcode_type = WLAN_OPCODE_VALUE_TYPE(0);
            let code = WlanQueryInterface(
                wlan.0,
                &info.InterfaceGuid,
                wlan_intf_opcode_current_connection,
                None,
                &mut size,
                &mut data,
                Some(&mut opcode_type),
            );
            if code != 0 || data.is_null() {
                continue;
            }
            let conn = &*(data as *const WLAN_CONNECTION_ATTRIBUTES);
            let ssid = &conn.wlanAssociationAttributes.dot11Ssid;
            let len = (ssid.uSSIDLength as usize).min(32);
            result = Ok(String::from_utf8_lossy(&ssid.ucSSID[..len]).into_owned());
            WlanFreeMemory(data);
            break;
        }
    }
    result
}

/// 列出当前可见的无线网络 SSID（去重、按信号强弱排序）。
pub fn available_ssids() -> Result<Vec<(String, u32)>, String> {
    let wlan = WlanHandle::open()?;
    let items = interfaces(wlan.0)?;
    let mut out: Vec<(String, u32)> = Vec::new();
    unsafe {
        for info in &items {
            let mut list: *mut WLAN_AVAILABLE_NETWORK_LIST = null_mut();
            let code = WlanGetAvailableNetworkList(wlan.0, &info.InterfaceGuid, 0, None, &mut list);
            if code != 0 || list.is_null() {
                continue;
            }
            let count = (*list).dwNumberOfItems as usize;
            let first = (*list).Network.as_ptr();
            for i in 0..count {
                let net = &*first.add(i);
                let len = (net.dot11Ssid.uSSIDLength as usize).min(32);
                if len == 0 {
                    continue;
                }
                let ssid = String::from_utf8_lossy(&net.dot11Ssid.ucSSID[..len]).into_owned();
                if ssid.is_empty() || out.iter().any(|(s, _)| s == &ssid) {
                    continue;
                }
                out.push((ssid, net.wlanSignalQuality));
            }
            WlanFreeMemory(list as *const c_void);
        }
    }
    out.sort_by(|a, b| b.1.cmp(&a.1));
    Ok(out)
}

/// 按已保存的配置（profile 名 = SSID）连接指定无线网络。
pub fn connect(ssid: &str) -> Result<(), String> {
    let bytes = ssid.as_bytes();
    if bytes.is_empty() || bytes.len() > 32 {
        return Err("SSID 长度不合法".into());
    }
    let wlan = WlanHandle::open()?;
    let items = interfaces(wlan.0)?;
    let Some(info) = items
        .iter()
        .find(|i| i.isState == wlan_interface_state_connected)
        .or_else(|| items.first())
    else {
        return Err("没有可用的无线网卡".into());
    };

    let mut dot11 = DOT11_SSID::default();
    dot11.uSSIDLength = bytes.len() as u32;
    dot11.ucSSID[..bytes.len()].copy_from_slice(bytes);
    let wide: Vec<u16> = ssid.encode_utf16().chain(std::iter::once(0)).collect();
    let params = WLAN_CONNECTION_PARAMETERS {
        wlanConnectionMode: wlan_connection_mode_profile,
        strProfile: PCWSTR(wide.as_ptr()),
        pDot11Ssid: &mut dot11,
        pDesiredBssidList: null_mut(),
        dot11BssType: dot11_BSS_type_any,
        dwFlags: 0,
    };
    unsafe {
        let code = WlanConnect(wlan.0, &info.InterfaceGuid, &params, None);
        if code != 0 {
            return Err(format!("WlanConnect 失败：{code}（可能系统里没有保存该 Wi-Fi 的配置）"));
        }
    }
    Ok(())
}
