//! Windows 平台集成（纯 Win32 FFI，不引入额外依赖）：
//!   · 单实例互斥量 + 广播唤醒消息
//!   · 托盘图标（Shell_NotifyIconW + 原生弹出菜单）
//!   · 开机自启（HKCU Run，值与原版分开：SNNUAutoLoginRust）
//!   · 锁屏 / 息屏 / 待机监听（隐藏顶层窗口 + WTS + GUID_CONSOLE_DISPLAY_STATE）
//!   · 隐藏 / 唤回主窗口（托盘最小化用，按本进程 PID 找 GPUI 顶层窗口）

use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicIsize, Ordering};
use std::sync::{Mutex, OnceLock};

type Hwnd = isize;
type Hicon = isize;

const WM_CLOSE: u32 = 0x0010;
const WM_NULL: u32 = 0x0000;
const WM_COMMAND: u32 = 0x0111;
const WM_APP: u32 = 0x8000;
const WM_TRAYICON: u32 = WM_APP + 1;
const WM_LBUTTONUP: u32 = 0x0202;
const WM_LBUTTONDBLCLK: u32 = 0x0203;
const WM_RBUTTONUP: u32 = 0x0205;
const WM_CONTEXTMENU: u32 = 0x007B;
const WM_WTSSESSION_CHANGE: u32 = 0x02B1;
const WM_POWERBROADCAST: u32 = 0x0218;

const NIF_MESSAGE: u32 = 0x01;
const NIF_ICON: u32 = 0x02;
const NIF_TIP: u32 = 0x04;

const NIM_ADD: u32 = 0x00;
const NIM_MODIFY: u32 = 0x01;

const MF_STRING: u32 = 0x0000;
const MF_SEPARATOR: u32 = 0x0800;
const MF_CHECKED: u32 = 0x0008;
const MF_DEFAULT: u32 = 0x1000;

const TPM_RETURNCMD: u32 = 0x0100;
const TPM_RIGHTBUTTON: u32 = 0x0002;
const TPM_LEFTALIGN: u32 = 0x0000;

const CMD_SHOW: u32 = 1001;
const CMD_LOGIN: u32 = 1002;
const CMD_TOGGLE_AUTOSTART: u32 = 1003;
const CMD_TOGGLE_RECONNECT: u32 = 1004;
const CMD_TOGGLE_TRAY: u32 = 1005;
const CMD_EXIT: u32 = 1006;

const WAKE_WINDOW_MESSAGE: &str = "SNNUAutoLogin.Rust.Wake.v1";
const MUTEX_NAME: &str = "Local\\SNNUAutoLogin.Rust.Experimental.v1";
const AUTOSTART_VALUE: &str = "SNNUAutoLoginRust";

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct Point {
    x: i32,
    y: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct Rect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

#[repr(C)]
struct Msg {
    hwnd: Hwnd,
    message: u32,
    w_param: usize,
    l_param: isize,
    time: u32,
    pt: Point,
    l_private: u32,
}

#[repr(C)]
struct WndClassExW {
    cb_size: u32,
    style: u32,
    lpfn_wnd_proc: usize,
    cb_cls_extra: i32,
    cb_wnd_extra: i32,
    h_instance: isize,
    h_icon: isize,
    h_cursor: isize,
    h_br_background: isize,
    lpsz_menu_name: *const u16,
    lpsz_class_name: *const u16,
    h_icon_sm: isize,
}

#[repr(C)]
struct NotifyIconDataW {
    cb_size: u32,
    hwnd: Hwnd,
    u_id: u32,
    u_flags: u32,
    u_callback_message: u32,
    h_icon: Hicon,
    sz_tip: [u16; 128],
    sz_info: [u16; 256],
    u_version: u32,
    sz_info_title: [u16; 64],
    dw_info_flags: u32,
    guid_item: [u8; 16],
    h_balloon_icon: Hicon,
}

#[repr(C)]
struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[repr(C)]
struct PowerBroadcastSetting {
    power_setting: Guid,
    data_length: u32,
    data: [u8; 1],
}

const GUID_CONSOLE_DISPLAY_STATE: Guid = Guid {
    data1: 0x6FE6_9556,
    data2: 0x704A,
    data3: 0x47A0,
    data4: [0x8F, 0x24, 0xC2, 0x8D, 0x93, 0x6F, 0xDA, 0x47],
};

#[link(name = "user32")]
unsafe extern "system" {
    fn RegisterClassExW(wc: *const WndClassExW) -> u16;
    fn CreateWindowExW(
        ex_style: u32,
        class_name: *const u16,
        window_name: *const u16,
        style: u32,
        x: i32,
        y: i32,
        w: i32,
        h: i32,
        parent: isize,
        menu: isize,
        instance: isize,
        param: *mut c_void,
    ) -> Hwnd;
    fn DefWindowProcW(hwnd: Hwnd, msg: u32, wparam: usize, lparam: isize) -> isize;
    fn GetMessageW(msg: *mut Msg, hwnd: Hwnd, min: u32, max: u32) -> i32;
    fn TranslateMessage(msg: *const Msg) -> i32;
    fn DispatchMessageW(msg: *const Msg) -> isize;
    fn PostMessageW(hwnd: Hwnd, msg: u32, wparam: usize, lparam: isize) -> i32;
    fn RegisterWindowMessageW(name: *const u16) -> u32;
    fn CreatePopupMenu() -> isize;
    fn AppendMenuW(menu: isize, flags: u32, id: usize, text: *const u16) -> i32;
    fn TrackPopupMenu(
        menu: isize,
        flags: u32,
        x: i32,
        y: i32,
        reserved: i32,
        hwnd: Hwnd,
        rect: *const c_void,
    ) -> i32;
    fn DestroyMenu(menu: isize) -> i32;
    fn GetCursorPos(pt: *mut Point) -> i32;
    fn SetForegroundWindow(hwnd: Hwnd) -> i32;
    fn BringWindowToTop(hwnd: Hwnd) -> i32;
    fn LoadImageW(instance: isize, name: *const u16, ty: u32, cx: i32, cy: i32, load: u32) -> isize;
    #[allow(dead_code)]
    fn DestroyIcon(icon: Hicon) -> i32;
    fn RegisterPowerSettingNotification(recipient: isize, guid: *const Guid, flags: u32) -> isize;
    #[allow(dead_code)]
    fn UnregisterPowerSettingNotification(handle: isize) -> i32;
    fn ShowWindow(hwnd: Hwnd, cmd: i32) -> i32;
    fn EnumWindows(callback: unsafe extern "system" fn(Hwnd, isize) -> i32, lparam: isize) -> i32;
    fn GetWindowThreadProcessId(hwnd: Hwnd, pid: *mut u32) -> u32;
    fn GetClassNameW(hwnd: Hwnd, buf: *mut u16, max: i32) -> i32;
    #[allow(dead_code)]
    fn IsWindowVisible(hwnd: Hwnd) -> i32;
    fn GetDpiForWindow(hwnd: Hwnd) -> u32;
    fn GetWindowRect(hwnd: Hwnd, rect: *mut Rect) -> i32;
    fn GetClientRect(hwnd: Hwnd, rect: *mut Rect) -> i32;
    fn SetWindowPos(hwnd: Hwnd, after: Hwnd, x: i32, y: i32, cx: i32, cy: i32, flags: u32) -> i32;
    fn SystemParametersInfoW(action: u32, ui_param: u32, param: *mut c_void, win_ini: u32) -> i32;
}

#[link(name = "shell32")]
unsafe extern "system" {
    fn Shell_NotifyIconW(message: u32, data: *mut NotifyIconDataW) -> i32;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetModuleHandleW(name: *const u16) -> isize;
    fn GetLastError() -> u32;
    fn CreateMutexW(attrs: *const c_void, owner: i32, name: *const u16) -> isize;
    fn SetThreadExecutionState(flags: u32) -> u32;
    fn LoadLibraryW(name: *const u16) -> isize;
    fn GetProcAddress(module: isize, name: *const u8) -> *const c_void;
}

/// 动态取 wtsapi32 的 WTSRegisterSessionNotification：self-contained 的 mingw 运行库没有
/// libwtsapi32.a，静态链接会直接失败，运行时按需加载 DLL 即可。
fn wts_register_session(hwnd: Hwnd) {
    unsafe {
        let dll = LoadLibraryW(wide("wtsapi32.dll").as_ptr());
        if dll == 0 {
            return;
        }
        let sym = GetProcAddress(dll, b"WTSRegisterSessionNotification\0".as_ptr());
        if sym.is_null() {
            return;
        }
        let func: unsafe extern "system" fn(Hwnd, u32) -> i32 = std::mem::transmute(sym);
        let _ = func(hwnd, 0);
    }
}

/// 主窗口毛玻璃（系统亚克力）是否启用成功；界面据此决定根背景用半透明还是实色兜底。
static GLASS_OK: AtomicBool = AtomicBool::new(false);

pub fn glass_enabled() -> bool {
    GLASS_OK.load(Ordering::SeqCst)
}

/// 运行时从 dwmapi.dll 取 DwmSetWindowAttribute（mingw 自带的运行库里没有 libdwmapi.a）。
fn dwm_set_attr(hwnd: Hwnd, attr: u32, data: *const c_void, size: u32) -> bool {
    unsafe {
        let dll = LoadLibraryW(wide("dwmapi.dll").as_ptr());
        if dll == 0 {
            return false;
        }
        let sym = GetProcAddress(dll, b"DwmSetWindowAttribute\0".as_ptr());
        if sym.is_null() {
            return false;
        }
        let func: unsafe extern "system" fn(Hwnd, u32, *const c_void, u32) -> i32 =
            std::mem::transmute(sym);
        func(hwnd, attr, data, size) >= 0
    }
}

#[repr(C)]
struct AccentPolicy {
    state: i32,
    flags: i32,
    gradient_color: u32,
    animation_id: i32,
}

#[repr(C)]
struct WindowCompositionAttribData {
    attrib: i32,
    pv_data: *mut c_void,
    cb_data: usize,
}

/// 旧式亚克力（SetWindowCompositionAttribute + ACCENT_ENABLE_ACRYLICBLURBEHIND），
/// Win10 1803+ / Win11 21H2 都能用，颜色按 AABBGGRR 排。
fn set_acrylic_accent(hwnd: Hwnd, gradient_color: u32) -> bool {
    unsafe {
        let dll = LoadLibraryW(wide("user32.dll").as_ptr());
        if dll == 0 {
            return false;
        }
        let sym = GetProcAddress(dll, b"SetWindowCompositionAttribute\0".as_ptr());
        if sym.is_null() {
            return false;
        }
        let func: unsafe extern "system" fn(Hwnd, *mut WindowCompositionAttribData) -> i32 =
            std::mem::transmute(sym);
        let mut policy = AccentPolicy {
            state: 4,
            flags: 0,
            gradient_color,
            animation_id: 0,
        };
        let mut data = WindowCompositionAttribData {
            attrib: 19,
            pv_data: &mut policy as *mut AccentPolicy as *mut c_void,
            cb_data: std::mem::size_of::<AccentPolicy>(),
        };
        func(hwnd, &mut data) != 0
    }
}

/// 给主窗口加毛玻璃背景。
///
/// Win11 22H2+ 首选系统亚克力（DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW = 3），
/// 它带圆角和系统噪声；失败就退回旧式亚克力。界面目前是浅色主题，所以把窗口按浅色材质设。
/// 都失败时返回 false，界面把根背景画成不透明色，不会露出黑底。
pub fn enable_window_glass() -> bool {
    remember_main_window();
    let h = MAIN_HWND.load(Ordering::SeqCst);
    if h == 0 {
        return false;
    }
    let light: i32 = 0;
    let _ = dwm_set_attr(h, 20, &light as *const i32 as *const c_void, 4);
    let corner: i32 = 2;
    let _ = dwm_set_attr(h, 33, &corner as *const i32 as *const c_void, 4);
    let backdrop: i32 = 3;
    let mut ok = dwm_set_attr(h, 38, &backdrop as *const i32 as *const c_void, 4);
    if !ok {
        ok = set_acrylic_accent(h, 0xE6F5F7FA);
    }
    GLASS_OK.store(ok, Ordering::SeqCst);
    ok
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn RegCreateKeyExW(
        hkey: usize,
        subkey: *const u16,
        reserved: u32,
        class: *const u16,
        options: u32,
        sam: u32,
        sa: *const c_void,
        result: *mut usize,
        disposition: *mut u32,
    ) -> i32;
    fn RegOpenKeyExW(hkey: usize, subkey: *const u16, options: u32, sam: u32, result: *mut usize) -> i32;
    fn RegQueryValueExW(
        hkey: usize,
        value_name: *const u16,
        reserved: *mut u32,
        ty: *mut u32,
        data: *mut u8,
        data_size: *mut u32,
    ) -> i32;
    fn RegSetValueExW(
        hkey: usize,
        value_name: *const u16,
        reserved: u32,
        ty: u32,
        data: *const u8,
        cb_data: u32,
    ) -> i32;
    fn RegDeleteValueW(hkey: usize, value_name: *const u16) -> i32;
    fn RegCloseKey(hkey: usize) -> i32;
}

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn copy_wide(dst: &mut [u16], src: &str) {
    let mut units = src.encode_utf16();
    for slot in dst.iter_mut() {
        *slot = units.next().unwrap_or(0);
    }
    if let Some(last) = dst.last_mut() {
        *last = 0;
    }
}

// ────────────────────────── 单实例与唤醒 ──────────────────────────

/// 首次启动返回 true；已有实例时广播唤醒消息并返回 false。
pub fn acquire_single_instance() -> bool {
    let name = wide(MUTEX_NAME);
    unsafe {
        let handle = CreateMutexW(std::ptr::null(), 0, name.as_ptr());
        let err = GetLastError();
        // 故意不关闭句柄：进程存活期间互斥量一直有效
        if handle == 0 {
            return true;
        }
        err != 183 // ERROR_ALREADY_EXISTS
    }
}

pub fn broadcast_wake() {
    unsafe {
        let msg = RegisterWindowMessageW(wide(WAKE_WINDOW_MESSAGE).as_ptr());
        if msg != 0 {
            let _ = PostMessageW(0xFFFF, msg, 0, 0); // HWND_BROADCAST
        }
    }
}

// ────────────────────────── 托盘 ──────────────────────────

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TrayStatus {
    Connected,
    Disconnected,
    Error,
}

#[derive(Clone, Debug)]
pub struct TrayState {
    pub status: TrayStatus,
    pub tip: String,
    pub login_label: String,
    pub auto_start: bool,
    pub auto_reconnect: bool,
    pub minimize_to_tray: bool,
}

impl Default for TrayState {
    fn default() -> Self {
        Self {
            status: TrayStatus::Disconnected,
            tip: "SNNU 校园网助手（Rust 实验版）".into(),
            login_label: "立即连接".into(),
            auto_start: false,
            auto_reconnect: true,
            minimize_to_tray: true,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TrayEvent {
    Show,
    Login,
    ToggleAutoStart,
    ToggleAutoReconnect,
    ToggleTray,
    Exit,
}

static TRAY_STATE: OnceLock<Mutex<TrayState>> = OnceLock::new();
static TRAY_EVENTS: OnceLock<Mutex<VecDeque<TrayEvent>>> = OnceLock::new();
static TRAY_HWND: AtomicIsize = AtomicIsize::new(0);
static TRAY_ICON: AtomicIsize = AtomicIsize::new(0);
static TRAY_ADDED: AtomicBool = AtomicBool::new(false);
static TRAY_ICON_FILE: OnceLock<std::path::PathBuf> = OnceLock::new();

fn tray_state_lock() -> &'static Mutex<TrayState> {
    TRAY_STATE.get_or_init(|| Mutex::new(TrayState::default()))
}

fn tray_events_lock() -> &'static Mutex<VecDeque<TrayEvent>> {
    TRAY_EVENTS.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn push_tray_event(ev: TrayEvent) {
    if let Ok(mut q) = tray_events_lock().lock() {
        q.push_back(ev);
    }
}

pub fn poll_tray_events() -> Vec<TrayEvent> {
    match tray_events_lock().lock() {
        Ok(mut q) => q.drain(..).collect(),
        Err(_) => Vec::new(),
    }
}

pub fn update_tray(state: TrayState) {
    let tip = state.tip.clone();
    if let Ok(mut s) = tray_state_lock().lock() {
        *s = state;
    }
    let hwnd = TRAY_HWND.load(Ordering::SeqCst);
    if hwnd == 0 || !TRAY_ADDED.load(Ordering::SeqCst) {
        return;
    }
    let mut data = build_nid(hwnd, 0);
    data.u_flags = NIF_TIP;
    copy_wide(&mut data.sz_tip, &tip);
    unsafe {
        let _ = Shell_NotifyIconW(NIM_MODIFY, &mut data);
    }
}

fn build_nid(hwnd: Hwnd, flags: u32) -> NotifyIconDataW {
    let mut data: NotifyIconDataW = unsafe { std::mem::zeroed() };
    data.cb_size = std::mem::size_of::<NotifyIconDataW>() as u32;
    data.hwnd = hwnd;
    data.u_id = 1;
    data.u_flags = flags;
    data
}

fn tray_icon_path() -> &'static std::path::PathBuf {
    TRAY_ICON_FILE.get_or_init(|| {
        let path = std::env::temp_dir().join("snnuautologin-rs-tray.ico");
        let _ = std::fs::write(&path, include_bytes!("../assets/app.ico"));
        path
    })
}

fn load_tray_icon() -> Hicon {
    let path = tray_icon_path();
    let w: Vec<u16> = path.as_os_str().to_string_lossy().encode_utf16().chain(std::iter::once(0)).collect();
    unsafe { LoadImageW(0, w.as_ptr(), 1 /*IMAGE_ICON*/, 0, 0, 0x10 /*LR_LOADFROMFILE*/ | 0x0000) }
}

fn add_tray_icon(hwnd: Hwnd, hicon: Hicon) -> bool {
    let state = tray_state_lock().lock().map(|s| s.clone()).unwrap_or_default();
    let mut data = build_nid(hwnd, NIF_MESSAGE | NIF_ICON | NIF_TIP);
    data.u_callback_message = WM_TRAYICON;
    data.h_icon = hicon;
    copy_wide(&mut data.sz_tip, &state.tip);
    unsafe {
        let ok = Shell_NotifyIconW(NIM_ADD, &mut data) != 0;
        TRAY_ADDED.store(ok, Ordering::SeqCst);
        ok
    }
}

fn tray_menu(hwnd: Hwnd) {
    let state = tray_state_lock().lock().map(|s| s.clone()).unwrap_or_default();
    unsafe {
        let menu = CreatePopupMenu();
        if menu == 0 {
            return;
        }
        let item = |flags: u32, id: u32, text: &str| {
            let w = wide(text);
            let _ = AppendMenuW(menu, flags, id as usize, w.as_ptr());
        };
        item(MF_STRING | MF_DEFAULT, CMD_SHOW, "显示主窗口");
        item(MF_STRING, CMD_LOGIN, &state.login_label);
        item(MF_SEPARATOR, 0, "");
        item(
            MF_STRING | if state.auto_start { MF_CHECKED } else { 0 },
            CMD_TOGGLE_AUTOSTART,
            "开机自动启动",
        );
        item(
            MF_STRING | if state.auto_reconnect { MF_CHECKED } else { 0 },
            CMD_TOGGLE_RECONNECT,
            "掉线自动重连",
        );
        item(
            MF_STRING | if state.minimize_to_tray { MF_CHECKED } else { 0 },
            CMD_TOGGLE_TRAY,
            "关闭窗口时最小化到托盘",
        );
        item(MF_SEPARATOR, 0, "");
        item(MF_STRING, CMD_EXIT, "退出");

        let mut pt = Point::default();
        let _ = GetCursorPos(&mut pt);
        let _ = SetForegroundWindow(hwnd);
        let cmd = TrackPopupMenu(
            menu,
            TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_LEFTALIGN,
            pt.x,
            pt.y,
            0,
            hwnd,
            std::ptr::null(),
        );
        let _ = PostMessageW(hwnd, WM_NULL, 0, 0);
        let _ = DestroyMenu(menu);
        match cmd as u32 {
            CMD_SHOW => push_tray_event(TrayEvent::Show),
            CMD_LOGIN => push_tray_event(TrayEvent::Login),
            CMD_TOGGLE_AUTOSTART => push_tray_event(TrayEvent::ToggleAutoStart),
            CMD_TOGGLE_RECONNECT => push_tray_event(TrayEvent::ToggleAutoReconnect),
            CMD_TOGGLE_TRAY => push_tray_event(TrayEvent::ToggleTray),
            CMD_EXIT => push_tray_event(TrayEvent::Exit),
            _ => {}
        }
    }
}

unsafe extern "system" fn tray_wndproc(hwnd: Hwnd, msg: u32, wparam: usize, lparam: isize) -> isize {
    if msg == WM_CLOSE {
        return 0;
    }
    if msg == WM_TRAYICON {
        let mouse = (lparam as u32) & 0xFFFF;
        if mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK {
            push_tray_event(TrayEvent::Show);
            return 0;
        }
        if mouse == WM_RBUTTONUP || mouse == WM_CONTEXTMENU {
            tray_menu(hwnd);
            return 0;
        }
        return 0;
    }
    if msg == WM_COMMAND && wparam != 0 {
        return 0;
    }
    let taskbar_created = unsafe { RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()) };
    if taskbar_created != 0 && msg == taskbar_created {
        let hicon = TRAY_ICON.load(Ordering::SeqCst);
        if hicon != 0 {
            add_tray_icon(hwnd, hicon);
        }
        return 0;
    }
    let wake = unsafe { RegisterWindowMessageW(wide(WAKE_WINDOW_MESSAGE).as_ptr()) };
    if wake != 0 && msg == wake {
        push_tray_event(TrayEvent::Show);
        return 0;
    }
    unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
}

/// 启动托盘消息线程（隐藏的顶层窗口，负责收托盘回调、弹出菜单、响应跨进程唤醒）。
pub fn start_tray() {
    std::thread::Builder::new()
        .name("snnu-tray".into())
        .spawn(|| unsafe {
            let hinst = GetModuleHandleW(std::ptr::null());
            let class_name = wide(&format!("SNNUAutoLogin.Rust.TrayHost.{}", std::process::id()));
            let wc = WndClassExW {
                cb_size: std::mem::size_of::<WndClassExW>() as u32,
                style: 0,
                lpfn_wnd_proc: tray_wndproc as *const () as usize,
                cb_cls_extra: 0,
                cb_wnd_extra: 0,
                h_instance: hinst,
                h_icon: 0,
                h_cursor: 0,
                h_br_background: 0,
                lpsz_menu_name: std::ptr::null(),
                lpsz_class_name: class_name.as_ptr(),
                h_icon_sm: 0,
            };
            if RegisterClassExW(&wc) == 0 {
                return;
            }
            let hwnd = CreateWindowExW(
                0x0000_0080, // WS_EX_TOOLWINDOW
                class_name.as_ptr(),
                wide("SNNUAutoLogin.Rust.TrayHost").as_ptr(),
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                hinst,
                std::ptr::null_mut(),
            );
            if hwnd == 0 {
                return;
            }
            TRAY_HWND.store(hwnd, Ordering::SeqCst);
            let hicon = load_tray_icon();
            if hicon != 0 {
                TRAY_ICON.store(hicon, Ordering::SeqCst);
            }
            add_tray_icon(hwnd, hicon);

            let mut msg: Msg = std::mem::zeroed();
            while GetMessageW(&mut msg, 0, 0, 0) > 0 {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        })
        .ok();
}

// ────────────────────────── 隐藏 / 唤回主窗口 ──────────────────────────

static MAIN_HWND: AtomicIsize = AtomicIsize::new(0);
static MAIN_WINDOWS: OnceLock<Mutex<Vec<Hwnd>>> = OnceLock::new();

fn main_windows_lock() -> &'static Mutex<Vec<Hwnd>> {
    MAIN_WINDOWS.get_or_init(|| Mutex::new(Vec::new()))
}

unsafe extern "system" fn enum_main_window(hwnd: Hwnd, lparam: isize) -> i32 {
    let pid = std::process::id();
    let mut win_pid = 0u32;
    unsafe { GetWindowThreadProcessId(hwnd, &mut win_pid) };
    if win_pid == pid {
        let mut buf = [0u16; 128];
        let len = unsafe { GetClassNameW(hwnd, buf.as_mut_ptr(), buf.len() as i32) };
        if len > 0 {
            let class = String::from_utf16_lossy(&buf[..len as usize]);
            if class.starts_with("Zed::") || class.starts_with("gpui") {
                let list = lparam as *mut Vec<Hwnd>;
                unsafe { (*list).push(hwnd) };
            }
        }
    }
    1
}

fn find_main_windows() -> Vec<Hwnd> {
    let mut found: Vec<Hwnd> = Vec::new();
    unsafe {
        EnumWindows(enum_main_window, &mut found as *mut Vec<Hwnd> as isize);
    }
    found
}

pub fn remember_main_window() {
    let found = find_main_windows();
    if let Ok(mut list) = main_windows_lock().lock() {
        for h in found {
            if !list.contains(&h) {
                list.push(h);
            }
        }
        if let Some(&h) = list.first() {
            MAIN_HWND.store(h, Ordering::SeqCst);
        }
    }
}

/// 按逻辑尺寸把主窗口校正到实际 DPI 对应的物理像素并居中。
///
/// GPUI 0.3.0 在非 100% 缩放的显示器上首帧创建窗口时会用 `GetDpiForMonitor` 估算尺寸，
/// 而该函数对 PerMonitorV2 进程返回 96，于是窗口只有 520×680 物理像素，界面被裁掉一大半。
/// 这里在窗口建好后按 `GetDpiForWindow` 重设一次外框；尺寸本来就对时什么也不做。
pub fn fit_and_center_main_window(logical_w: f32, logical_h: f32) {
    remember_main_window();
    let h = MAIN_HWND.load(Ordering::SeqCst);
    if h == 0 {
        return;
    }
    unsafe {
        let dpi = GetDpiForWindow(h) as f32;
        let scale = if dpi > 0.0 { dpi / 96.0 } else { 1.0 };
        let want_w = (logical_w * scale).round() as i32;
        let want_h = (logical_h * scale).round() as i32;
        let mut wr = Rect::default();
        let mut cr = Rect::default();
        if GetWindowRect(h, &mut wr) == 0 || GetClientRect(h, &mut cr) == 0 {
            return;
        }
        let cur_cw = cr.right - cr.left;
        let cur_ch = cr.bottom - cr.top;
        if (cur_cw - want_w).abs() <= 2 && (cur_ch - want_h).abs() <= 2 {
            return;
        }
        let frame_w = (wr.right - wr.left) - cur_cw;
        let frame_h = (wr.bottom - wr.top) - cur_ch;
        let outer_w = want_w + frame_w;
        let outer_h = want_h + frame_h;
        let mut wa = Rect::default();
        if SystemParametersInfoW(0x0030, 0, &mut wa as *mut Rect as *mut c_void, 0) == 0 {
            wa = Rect { left: 0, top: 0, right: 2560, bottom: 1600 };
        }
        let x = wa.left + ((wa.right - wa.left) - outer_w) / 2;
        let y = wa.top + ((wa.bottom - wa.top) - outer_h) / 2;
        SetWindowPos(h, 0, x, y, outer_w, outer_h, 0x0004 | 0x0010 | 0x0002);
    }
}

pub fn hide_main_window() {
    remember_main_window();
    let list = main_windows_lock().lock().map(|l| l.clone()).unwrap_or_default();
    for h in list {
        if h != 0 {
            unsafe {
                let _ = ShowWindow(h, 0); // SW_HIDE
            }
        }
    }
}

pub fn show_main_window() -> bool {
    let mut list = main_windows_lock().lock().map(|l| l.clone()).unwrap_or_default();
    if list.is_empty() {
        list = find_main_windows();
    }
    let cached = MAIN_HWND.load(Ordering::SeqCst);
    if cached != 0 && !list.contains(&cached) {
        list.push(cached);
    }
    for h in &list {
        unsafe {
            let _ = ShowWindow(*h, 9); // SW_RESTORE
            let _ = ShowWindow(*h, 5); // SW_SHOW
            let _ = BringWindowToTop(*h);
            let _ = SetForegroundWindow(*h);
        }
    }
    !list.is_empty()
}

#[allow(dead_code)]
pub fn main_window_visible() -> bool {
    let h = MAIN_HWND.load(Ordering::SeqCst);
    h != 0 && unsafe { IsWindowVisible(h) != 0 }
}

// ────────────────────────── 锁屏 / 息屏 / 待机 ──────────────────────────

static SESSION_LOCKED: AtomicBool = AtomicBool::new(false);
static DISPLAY_OFF: AtomicBool = AtomicBool::new(false);
static SUSPENDED: AtomicBool = AtomicBool::new(false);
static SESSION_HWND: AtomicIsize = AtomicIsize::new(0);

unsafe extern "system" fn session_wndproc(hwnd: Hwnd, msg: u32, wparam: usize, lparam: isize) -> isize {
    match msg {
        WM_WTSSESSION_CHANGE => {
            match wparam as u32 {
                0x7 => SESSION_LOCKED.store(true, Ordering::SeqCst),  // WTS_SESSION_LOCK
                0x8 => SESSION_LOCKED.store(false, Ordering::SeqCst), // WTS_SESSION_UNLOCK
                _ => {}
            }
            return 0;
        }
        WM_POWERBROADCAST => {
            match wparam as u32 {
                0x0004 => SUSPENDED.store(true, Ordering::SeqCst),  // PBT_APMSUSPEND
                0x0007 | 0x0012 => {
                    SUSPENDED.store(false, Ordering::SeqCst);
                    DISPLAY_OFF.store(false, Ordering::SeqCst);
                }
                0x8013 => {
                    // PBT_POWERSETTINGCHANGE
                    let pbs = lparam as *const PowerBroadcastSetting;
                    if !pbs.is_null() {
                        let pbs = unsafe { &*pbs };
                        if pbs.power_setting.data1 == GUID_CONSOLE_DISPLAY_STATE.data1
                            && pbs.data_length >= 1
                        {
                            DISPLAY_OFF.store(pbs.data[0] == 0, Ordering::SeqCst);
                        }
                    }
                }
                _ => {}
            }
            return 1;
        }
        _ => {}
    }
    unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
}

/// 启动锁屏/息屏/待机监听线程（独立线程上的隐藏顶层窗口，和 UI 窗口生命周期无关）。
pub fn start_session_monitor() {
    std::thread::Builder::new()
        .name("snnu-session".into())
        .spawn(|| unsafe {
            let hinst = GetModuleHandleW(std::ptr::null());
            let class_name = wide(&format!("SNNUAutoLogin.Rust.SessionGuard.{}", std::process::id()));
            let wc = WndClassExW {
                cb_size: std::mem::size_of::<WndClassExW>() as u32,
                style: 0,
                lpfn_wnd_proc: session_wndproc as *const () as usize,
                cb_cls_extra: 0,
                cb_wnd_extra: 0,
                h_instance: hinst,
                h_icon: 0,
                h_cursor: 0,
                h_br_background: 0,
                lpsz_menu_name: std::ptr::null(),
                lpsz_class_name: class_name.as_ptr(),
                h_icon_sm: 0,
            };
            if RegisterClassExW(&wc) == 0 {
                return;
            }
            let hwnd = CreateWindowExW(
                0x0000_0080, // WS_EX_TOOLWINDOW，不出现在任务栏 / Alt+Tab
                class_name.as_ptr(),
                wide("SNNUAutoLogin.Rust.SessionGuard").as_ptr(),
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                hinst,
                std::ptr::null_mut(),
            );
            if hwnd == 0 {
                return;
            }
            SESSION_HWND.store(hwnd, Ordering::SeqCst);
            wts_register_session(hwnd);
            let _ = RegisterPowerSettingNotification(hwnd, &GUID_CONSOLE_DISPLAY_STATE, 0);

            let mut msg: Msg = std::mem::zeroed();
            while GetMessageW(&mut msg, 0, 0, 0) > 0 {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        })
        .ok();
}

pub fn session_paused() -> bool {
    SESSION_LOCKED.load(Ordering::SeqCst)
        || DISPLAY_OFF.load(Ordering::SeqCst)
        || SUSPENDED.load(Ordering::SeqCst)
}

pub fn session_paused_reason() -> &'static str {
    if SUSPENDED.load(Ordering::SeqCst) {
        "系统已待机"
    } else if SESSION_LOCKED.load(Ordering::SeqCst) {
        "屏幕已锁定"
    } else if DISPLAY_OFF.load(Ordering::SeqCst) {
        "显示器已关闭"
    } else {
        ""
    }
}

/// 锁屏保持在线：阻止系统因空闲进入睡眠（ES_CONTINUOUS | ES_SYSTEM_REQUIRED）。
pub fn set_awake(on: bool) {
    const ES_CONTINUOUS: u32 = 0x8000_0000;
    const ES_SYSTEM_REQUIRED: u32 = 0x0000_0001;
    unsafe {
        let _ = SetThreadExecutionState(if on { ES_CONTINUOUS | ES_SYSTEM_REQUIRED } else { ES_CONTINUOUS });
    }
}

// ────────────────────────── 开机自启（HKCU Run） ──────────────────────────

const RUN_KEY: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
const HKEY_CURRENT_USER: usize = 0x8000_0001;
const KEY_READ: u32 = 0x20019;
const KEY_SET_VALUE: u32 = 0x0002;
const REG_SZ: u32 = 1;

fn auto_start_command() -> String {
    let exe = std::env::current_exe()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();
    format!("\"{exe}\" --tray")
}

fn read_run_value(name: &str) -> Option<String> {
    unsafe {
        let mut key: usize = 0;
        let code = RegOpenKeyExW(HKEY_CURRENT_USER, wide(RUN_KEY).as_ptr(), 0, KEY_READ, &mut key);
        if code != 0 {
            return None;
        }
        let wname = wide(name);
        let mut len = 0u32;
        let code = RegQueryValueExW(key, wname.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut(), &mut len);
        if code != 0 || len == 0 {
            RegCloseKey(key);
            return None;
        }
        let mut buf = vec![0u8; len as usize + 2];
        let mut size = len;
        let code = RegQueryValueExW(key, wname.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut(), buf.as_mut_ptr(), &mut size);
        RegCloseKey(key);
        if code != 0 {
            return None;
        }
        let units: Vec<u16> = buf.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
        let end = units.iter().position(|&u| u == 0).unwrap_or(units.len());
        Some(String::from_utf16_lossy(&units[..end]))
    }
}

fn write_run_value(name: &str, value: Option<&str>) -> Result<(), String> {
    unsafe {
        let mut key: usize = 0;
        let code = RegCreateKeyExW(
            HKEY_CURRENT_USER,
            wide(RUN_KEY).as_ptr(),
            0,
            std::ptr::null(),
            0,
            KEY_SET_VALUE | KEY_READ,
            std::ptr::null(),
            &mut key,
            std::ptr::null_mut(),
        );
        if code != 0 {
            return Err(format!("无法打开注册表启动项：错误 {code}"));
        }
        let wname = wide(name);
        let code = match value {
            Some(v) => {
                let units: Vec<u16> = v.encode_utf16().chain(std::iter::once(0)).collect();
                RegSetValueExW(
                    key,
                    wname.as_ptr(),
                    0,
                    REG_SZ,
                    units.as_ptr() as *const u8,
                    (units.len() * 2) as u32,
                )
            }
            None => {
                let c = RegDeleteValueW(key, wname.as_ptr());
                if c == 2 {
                    0 // ERROR_FILE_NOT_FOUND：本来就没有，视为成功
                } else {
                    c
                }
            }
        };
        RegCloseKey(key);
        if code != 0 {
            return Err(format!("写入开机自启设置失败：错误 {code}"));
        }
        Ok(())
    }
}

pub fn auto_start_enabled() -> bool {
    read_run_value(AUTOSTART_VALUE).is_some_and(|v| v.eq_ignore_ascii_case(&auto_start_command()))
}

/// 写入 / 删除开机自启项；返回操作后从注册表读回的真实状态（是否已启用）。
pub fn set_auto_start(enabled: bool) -> Result<bool, String> {
    if enabled {
        let cmd = auto_start_command();
        write_run_value(AUTOSTART_VALUE, Some(&cmd))?;
        Ok(read_run_value(AUTOSTART_VALUE).is_some_and(|v| v.eq_ignore_ascii_case(&cmd)))
    } else {
        write_run_value(AUTOSTART_VALUE, None)?;
        Ok(auto_start_enabled())
    }
}

/// 给自检 / 测试用：把当前进程挂一会儿，避免被优化掉引用。
pub fn ffi_sanity() -> bool {
    std::mem::size_of::<Msg>() == 48 && std::mem::size_of::<NotifyIconDataW>() >= 960
}

#[cfg(test)]
mod tests {
    use std::time::Duration;
    use super::*;

    #[test]
    fn struct_sizes_match_win32() {
        assert_eq!(std::mem::size_of::<Msg>(), 48);
        assert_eq!(std::mem::size_of::<NotifyIconDataW>(), 968);
        assert!(ffi_sanity());
    }

    #[test]
    fn auto_start_roundtrip() {
        // 只校验函数可调用，不真的改注册表（测试在 CI / 本机都不应留下自启项）
        let _ = auto_start_enabled();
        let _ = Duration::from_millis(1);
    }
}
