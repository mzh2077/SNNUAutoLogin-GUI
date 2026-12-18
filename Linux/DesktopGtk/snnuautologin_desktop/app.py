"""程序入口：Adw.Application + 一个主窗口。

支持：
- 正常模式：界面 + 后台（Unix 域套接字）。
- `--demo`：内置假后台（纯内存、不建 socket、不读写磁盘），用于预览和截图。
- `--page`：兼容旧的页面参数（connection / rules / devices / settings）。
- `--screenshot`：把目标窗口渲染成 PNG 后退出。
"""

from __future__ import annotations

import argparse
import sys
from typing import Any

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")

from gi.repository import Adw, Gio, GLib, Gtk  # noqa: E402

from . import __version__  # noqa: E402
from . import strings as S  # noqa: E402
from .demo import DEMO_STATES  # noqa: E402
from .snapshot import SnapshotError, render_window_png  # noqa: E402
from .window import MainWindow  # noqa: E402

APP_ID = S.APP_ID
PAGES = ("connection", "rules", "devices", "settings")
DEMO_TABS = ("account", "general", "advanced")
COLOR_SCHEMES = ("default", "light", "dark")

# 截图前等一会儿，让首轮状态查询回来，界面不是「准备就绪」那个样子。
SCREENSHOT_DELAY_MS = 2500


class Application(Adw.Application):
    def __init__(
        self,
        *,
        page: str = "connection",
        screenshot: str | None = None,
        width: int = 480,
        height: int = 640,
        dump_widgets: bool = False,
        demo: bool = False,
        demo_state: str = "connected",
        demo_tab: str | None = None,
        demo_about: bool = False,
        color_scheme: str | None = None,
    ) -> None:
        super().__init__(application_id=APP_ID, flags=Gio.ApplicationFlags.DEFAULT_FLAGS)
        self._page = page
        self._screenshot = screenshot
        self._width = width
        self._height = height
        self._dump_widgets = dump_widgets
        self._demo = demo
        self._demo_state = demo_state
        self._demo_tab = demo_tab
        self._demo_about = demo_about
        self._color_scheme = color_scheme
        self._window: MainWindow | None = None
        self._about_window: Any = None
        self._background_held = False
        self._screenshot_scheduled = False

    # ------------------------------------------------------------ 后台驻留

    def hold_in_background(self) -> None:
        self._background_held = True
        try:
            self.hold()
        except Exception:
            pass

    def release_background(self) -> None:
        if not self._background_held:
            return
        self._background_held = False
        try:
            self.release()
        except Exception:
            pass

    def quit_app(self) -> None:
        self.release_background()
        self.quit()

    # ------------------------------------------------------------ 启动

    def _apply_color_scheme(self) -> None:
        if not self._color_scheme:
            return
        try:
            manager = Adw.StyleManager.get_default()
            scheme = getattr(Adw, "ColorScheme", None)
            if scheme is None:
                return
            mapping = {
                "light": getattr(scheme, "FORCE_LIGHT", None),
                "dark": getattr(scheme, "FORCE_DARK", None),
                "default": getattr(scheme, "DEFAULT", None),
            }
            value = mapping.get(self._color_scheme)
            if value is not None:
                manager.set_color_scheme(value)
        except Exception:
            pass

    def do_activate(self) -> None:
        if self._window is None:
            Gtk.Window.set_default_icon_name(APP_ID)
            self._apply_color_scheme()
            self._window = MainWindow(
                application=self,
                demo=self._demo,
                demo_state=self._demo_state,
                width=self._width,
                height=self._height,
            )
            self._apply_startup_state(self._window)
        else:
            # 第二次启动：已有实例，激活并把后台运行中的主窗口拿回来。
            self._window.show_main()

        self._window.present()
        if self._screenshot and not self._screenshot_scheduled:
            self._screenshot_scheduled = True
            GLib.timeout_add(SCREENSHOT_DELAY_MS, self._save_screenshot)

    def _apply_startup_state(self, window: MainWindow) -> None:
        if self._page == "devices":
            try:
                window._devices_expander.set_expanded(True)
            except Exception:
                pass

        tab: str | None = None
        if self._demo_tab:
            tab = self._demo_tab
        elif self._page == "settings":
            tab = "account"
        elif self._page == "rules":
            tab = "advanced"
        if tab:
            window.open_settings(tab)
            settings_window = window._settings_window
            if settings_window is not None:
                try:
                    settings_window.set_default_size(self._width, self._height)
                except Exception:
                    pass

        if self._demo_about:
            try:
                self._about_window = window.show_about(force_window=True)
            except Exception:
                self._about_window = None

    # ------------------------------------------------------------ 截图

    def _save_screenshot(self) -> bool:
        window = self._window
        if window is None:
            print(S.Cli.screenshot_no_window, file=sys.stderr)
            self.quit_app()
            return False

        target: Any = window
        label = S.Cli.target_main
        if self._about_window is not None:
            target = self._about_window
            label = S.Cli.target_about
        else:
            settings_window = getattr(window, "_settings_window", None)
            if settings_window is not None:
                target = settings_window
                label = S.Cli.target_settings

        print(
            S.Cli.screenshot_target.format(
                path=self._screenshot, page=self._page, target=label
            ),
            file=sys.stderr,
        )
        if self._dump_widgets:
            print(S.Cli.dump_header, file=sys.stderr)
            for line in dump_tree(target):
                print(f"{S.Cli.widget_line_prefix}{line}", file=sys.stderr)

        try:
            width, height = render_window_png(target, self._screenshot)
        except SnapshotError as exc:
            print(S.Cli.screenshot_failed.format(error=exc), file=sys.stderr)
            self.quit_app()
            return False

        print(
            S.Cli.screenshot_done.format(
                path=self._screenshot, width=width, height=height
            ),
            file=sys.stderr,
        )
        self.quit_app()
        return False


def dump_tree(root: Any, max_depth: int = 20, max_lines: int = 2000) -> list[str]:
    lines: list[str] = []

    def walk(widget: Any, depth: int) -> None:
        if depth > max_depth or len(lines) >= max_lines:
            return
        info = type(widget).__name__
        title = widget.get_title() if hasattr(widget, "get_title") else None
        if isinstance(title, str) and title:
            info += f"[{title}]"
        if hasattr(widget, "get_label"):
            try:
                text = widget.get_label()
            except Exception:
                text = None
            if isinstance(text, str) and text:
                info += f"[{text}]"
        if hasattr(widget, "get_icon_name"):
            try:
                icon = widget.get_icon_name()
            except Exception:
                icon = None
            if isinstance(icon, str) and icon:
                info += f"[icon={icon}]"
        if hasattr(widget, "get_visible") and not widget.get_visible():
            info += S.Cli.dump_hidden
        lines.append("  " * depth + info)
        child = widget.get_first_child() if hasattr(widget, "get_first_child") else None
        while child is not None:
            walk(child, depth + 1)
            child = child.get_next_sibling() if hasattr(child, "get_next_sibling") else None

    walk(root, 0)
    return lines


def main(argv: list[str] | None = None) -> int:
    argv = list(sys.argv if argv is None else argv)
    parser = argparse.ArgumentParser(
        prog="snnuautologin-desktop", description=S.Cli.description
    )
    parser.add_argument(
        "--page",
        choices=PAGES,
        default="connection",
        help=S.Cli.page_help,
    )
    parser.add_argument("--screenshot", metavar="PATH", help=S.Cli.screenshot_help)
    parser.add_argument("--width", type=int, default=480, help=S.Cli.width_help)
    parser.add_argument("--height", type=int, default=640, help=S.Cli.height_help)
    parser.add_argument("--dump-widgets", action="store_true", help=S.Cli.dump_widgets_help)
    parser.add_argument("--demo", action="store_true", help=S.Cli.demo_help)
    parser.add_argument(
        "--demo-state",
        choices=DEMO_STATES,
        default="connected",
        help=S.Cli.demo_state_help,
    )
    parser.add_argument(
        "--demo-tab",
        choices=DEMO_TABS,
        default=None,
        help=S.Cli.demo_tab_help,
    )
    parser.add_argument("--demo-about", action="store_true", help=S.Cli.demo_about_help)
    parser.add_argument(
        "--demo-color-scheme",
        choices=COLOR_SCHEMES,
        default=None,
        help=S.Cli.demo_color_scheme_help,
    )
    parser.add_argument("--version", action="version", version=f"%(prog)s {__version__}")

    # GTK / Adw 自己也有命令行参数，这里只挑自己要的，其余原样交给它们去忽略。
    args, _rest = parser.parse_known_args(argv[1:])
    app = Application(
        page=args.page,
        screenshot=args.screenshot,
        width=args.width,
        height=args.height,
        dump_widgets=args.dump_widgets,
        demo=args.demo,
        demo_state=args.demo_state,
        demo_tab=args.demo_tab,
        demo_about=args.demo_about,
        color_scheme=args.demo_color_scheme,
    )
    return app.run([argv[0] if argv else "snnuautologin-desktop"])
