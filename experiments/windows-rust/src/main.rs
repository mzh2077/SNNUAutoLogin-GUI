mod config;
mod engine;
mod netprobe;
mod platform;
mod portal;
mod ui;
mod wifi;

use std::rc::Rc;

use gpui::prelude::*;
use gpui::{
    App, Application, Bounds, TitlebarOptions, WindowBackgroundAppearance, WindowBounds,
    WindowOptions, px, size,
};
use gpui_platform_windows::WindowsPlatform;

use crate::ui::AppView;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.iter().any(|a| a == "--selftest") {
        selftest();
        return;
    }
    let start_hidden = args.iter().any(|a| a == "--tray");

    // 单实例：已有实例在跑就广播唤醒消息并退出
    if !platform::acquire_single_instance() {
        platform::broadcast_wake();
        return;
    }

    platform::start_tray();
    platform::start_session_monitor();

    let platform = WindowsPlatform::new(false).expect("无法创建 GPUI Windows 平台");
    Application::with_platform(Rc::new(platform)).run(move |cx: &mut App| {
        cx.on_window_closed(|cx, _| {
            if cx.windows().is_empty() {
                cx.quit();
            }
        })
        .detach();

        // 原版 Windows 端初始 520×680，最小 420×560；标题栏自绘，内容从 32px 标题栏下方开始。
        let bounds = Bounds::centered(None, size(px(520.), px(680.)), cx);
        cx.open_window(
            WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(bounds)),
                window_min_size: Some(size(px(420.), px(560.))),
                titlebar: Some(TitlebarOptions {
                    title: Some("SNNU 校园网助手（Rust 实验版）".into()),
                    appears_transparent: true,
                    ..Default::default()
                }),
                // 让 GPUI 按透明清屏，窗口底交给系统 Mica（见 platform::enable_window_mica）
                window_background: WindowBackgroundAppearance::MicaBackdrop,
                ..Default::default()
            },
            move |window, cx| {
                // 记住主窗口句柄，供托盘「显示主窗口」/ 最小化到托盘时还原
                platform::remember_main_window();
                // 打开系统 Mica 背景（跟原版 WinUI 的 MicaBackdrop 一致），界面据此决定根背景
                platform::enable_window_mica();
                let view = cx.new(|cx| AppView::new(cx, start_hidden));
                let _ = window;
                view
            },
        )
        .detach_and_log_err(cx);
        cx.activate(true);
    });
}

fn selftest() {
    println!("SNNUAutoLogin Rust 实验版 v{}", env!("CARGO_PKG_VERSION"));
    println!("data dir: {}", config::data_dir().display());
    match config::load_settings() {
        Ok((s, imported)) => println!(
            "settings: {} account={} operator={}({}) interval={}s port={} auto_reconnect={} rules={} auto_start={} minimize_to_tray={} keep_alive_on_lock={} guard={} failover={}",
            if imported { "imported" } else { "own" },
            s.account,
            s.operator,
            s.operator_label(),
            s.check_interval_seconds,
            s.default_port,
            s.auto_reconnect,
            s.connection_rules.len(),
            s.auto_start,
            s.minimize_to_tray,
            s.keep_alive_on_lock,
            s.device_guard_enabled,
            s.wifi_failover_enabled
        ),
        Err(e) => println!("settings error: {e}"),
    }
    match config::load_password() {
        Ok(p) => println!("password: decrypted, {} chars", p.chars().count()),
        Err(e) => println!("password error: {e}"),
    }
    match wifi::current_ssid() {
        Ok(ssid) => println!("wifi ssid: {ssid}"),
        Err(e) => println!("wifi error: {e}"),
    }
    match wifi::available_ssids() {
        Ok(list) => println!(
            "wifi available: {}",
            list.iter().take(6).map(|(s, q)| format!("{s}({q})")).collect::<Vec<_>>().join(", ")
        ),
        Err(e) => println!("wifi list error: {e}"),
    }
    let mut portal = portal::PortalClient::new();
    let discovered = portal.discover_port();
    println!("discovered port: {discovered:?}");
    let settings = config::load_settings().map(|(s, _)| s).unwrap_or_default();
    let port = discovered.unwrap_or(settings.default_port);
    match portal.status(port) {
        portal::ProbeResult::Online(info) => println!("status on {port}: ONLINE {info:?}"),
        portal::ProbeResult::Offline => println!("status on {port}: OFFLINE"),
        portal::ProbeResult::Unreachable(e) => println!("status on {port}: UNREACHABLE {e}"),
    }
    match portal.online_devices(port, None) {
        Ok(res) => println!("devices on {}: {} online {}", res.port, res.devices.len(), res.devices.iter().map(|d| format!("{}({})", d.ip, if d.is_current { "本机" } else { "其他" })).collect::<Vec<_>>().join(", ")),
        Err(e) => println!("devices error: {e}"),
    }
    for t in [settings.device_guard_probe_target.as_str(), settings.device_guard_external_probe_target.as_str()] {
        println!("probe {t}: {}", netprobe::probe_target(t, 3, false));
    }
    println!("autostart enabled: {}", platform::auto_start_enabled());
    println!("ffi sanity: {}", platform::ffi_sanity());
}
