mod config;
mod portal;
mod ui;
mod wifi;

use std::rc::Rc;

use gpui::prelude::*;
use gpui::{
    App, Application, Bounds, TitlebarOptions, WindowBounds, WindowOptions, px, size,
};
use gpui_platform_windows::WindowsPlatform;

use crate::ui::AppView;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.iter().any(|a| a == "--selftest") {
        selftest();
        return;
    }

    let platform = WindowsPlatform::new(false).expect("无法创建 GPUI Windows 平台");
    Application::with_platform(Rc::new(platform)).run(|cx: &mut App| {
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
                ..Default::default()
            },
            |_, cx| cx.new(AppView::new),
        )
        .detach_and_log_err(cx);
        cx.activate(true);
    });
}

fn selftest() {
    match config::load_settings() {
        Ok(s) => println!(
            "settings: account={} operator={}({}) interval={}s port={} auto_reconnect={}",
            s.account,
            s.operator,
            s.operator_label(),
            s.check_interval_seconds,
            s.default_port,
            s.auto_reconnect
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
    let portal = portal::Portal::new();
    let discovered = portal.discover_port();
    println!("discovered port: {discovered:?}");
    let settings = config::load_settings().unwrap_or_default();
    let port = discovered.unwrap_or(settings.default_port);
    match portal.status(port) {
        portal::ProbeResult::Online(info) => println!("status on {port}: ONLINE {info:?}"),
        portal::ProbeResult::Offline => println!("status on {port}: OFFLINE"),
        portal::ProbeResult::Unreachable(e) => println!("status on {port}: UNREACHABLE {e}"),
    }
}
