//! 读取当前无线连接的 SSID（wlanapi，原生 Windows 接口）。

use std::ffi::c_void;
use std::ptr::null_mut;

use windows::Win32::Foundation::HANDLE;
use windows::Win32::NetworkManagement::WiFi::{
    WLAN_CONNECTION_ATTRIBUTES, WLAN_INTERFACE_INFO_LIST, WLAN_OPCODE_VALUE_TYPE, WlanCloseHandle,
    WlanEnumInterfaces, WlanFreeMemory, WlanOpenHandle, WlanQueryInterface,
    wlan_intf_opcode_current_connection, wlan_interface_state_connected,
};

/// 返回当前已连接无线网络的 SSID。没有无线网卡/未连接时返回 Err。
pub fn current_ssid() -> Result<String, String> {
    unsafe {
        let mut handle = HANDLE::default();
        let mut negotiated = 0u32;
        let code = WlanOpenHandle(2, None, &mut negotiated, &mut handle);
        if code != 0 {
            return Err(format!("WlanOpenHandle 失败：{code}"));
        }

        let mut list: *mut WLAN_INTERFACE_INFO_LIST = null_mut();
        let code = WlanEnumInterfaces(handle, None, &mut list);
        if code != 0 || list.is_null() {
            WlanCloseHandle(handle, None);
            return Err(format!("WlanEnumInterfaces 失败：{code}"));
        }

        let count = (*list).dwNumberOfItems as usize;
        let items = std::slice::from_raw_parts((*list).InterfaceInfo.as_ptr(), count);
        let mut result: Result<String, String> = Err("没有已连接的无线网络".to_string());

        for info in items {
            if info.isState != wlan_interface_state_connected {
                continue;
            }
            let mut size = 0u32;
            let mut data: *mut c_void = null_mut();
            let mut opcode_type = WLAN_OPCODE_VALUE_TYPE(0);
            let code = WlanQueryInterface(
                handle,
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
            let bytes = &ssid.ucSSID[..len];
            result = Ok(String::from_utf8_lossy(bytes).into_owned());
            WlanFreeMemory(data);
            break;
        }

        WlanFreeMemory(list as *const c_void);
        WlanCloseHandle(handle, None);
        result
    }
}
