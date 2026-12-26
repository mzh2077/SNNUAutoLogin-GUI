"""主窗口。

界面按 GNOME HIG / libadwaita 组织：`Adw.ApplicationWindow` +
`Adw.ToolbarView` + `Adw.HeaderBar`，标题栏右侧是主菜单；内容收在
`Adw.Clamp` 的一列里：状态头 → 信息行 → 主操作 + 更多操作 → 验证码卡片
→ 快捷设置 → 在线设备（折叠）→ 最近事件（折叠）。

后端状态每 3 秒轮询一次，所有网络调用都在 Worker 的工作线程里跑；
`--demo` 模式用内置假后台（`demo.DemoAgent`），不建 socket、不读写磁盘。
"""

from __future__ import annotations

import base64
import copy
import subprocess
import time
from typing import Any, Callable

import gi

# 必须先声明版本：机器上同时装了 GTK3 和 GTK4 时，不声明会加载到旧的那个。
gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")

from gi.repository import Adw, Gdk, Gio, GLib, Gtk  # noqa: E402

from . import dialogs, icons, notify, prefs  # noqa: E402
from . import strings as S  # noqa: E402
from .about import present_about  # noqa: E402
from .demo import DemoAgent  # noqa: E402
from .presentation import (  # noqa: E402
    ACTION_CONNECT,
    ACTION_RECHECK,
    ACTION_RELOGIN,
    KIND_AUTHENTICATING,
    KIND_CHECKING,
    KIND_FAILED,
    KIND_IDLE,
    KIND_OFFLINE,
    KIND_ONLINE,
    KIND_PORTAL_DOWN,
    describe_status,
    effective_rule_label,
    is_rule_effective,
    network_summary,
    tone_class,
)
from .worker import Worker  # noqa: E402

POLL_SECONDS = 3
TONE_CLASSES = ("success", "accent", "warning", "error", "dim-label")
MAX_EVENTS = 50


class MainWindow(Adw.ApplicationWindow):
    def __init__(
        self,
        *,
        application: Any = None,
        transport: Callable[[dict], dict] | None = None,
        demo: bool = False,
        demo_state: str = "connected",
        width: int = 480,
        height: int = 640,
        ui_prefs: dict | None = None,
        poll: bool | None = None,
        **kwargs: Any,
    ) -> None:
        super().__init__(
            application=application,
            title=S.App.name,
            default_width=width,
            default_height=height,
            **kwargs,
        )
        self.set_size_request(360, 480)

        self._worker = Worker()
        self._demo = bool(demo)
        self._demo_state = demo_state
        if demo:
            self._demo_agent: DemoAgent | None = DemoAgent(demo_state)
            self._transport: Callable[[dict], dict] | None = self._demo_agent.dispatch
        else:
            self._demo_agent = None
            self._transport = transport

        self._settings: dict | None = None
        self._settings_version = ""
        self._status: dict | None = None
        self._had_first_status = False
        self._presentation = describe_status(None, None)
        self._network_version: int | None = None
        self._syncing = False
        self._timer = 0
        self._banner_is_transport = False
        self._allow_close = False
        self._held = False
        self._settings_window: Any = None
        self._settings_listeners: list[Callable[[], None]] = []

        self._devices: list = []
        self._devices_loaded = False
        self._devices_loading = False
        self._devices_error: str | None = None
        self._devices_dirty = True
        self._device_rows: list[Gtk.Widget] = []

        self._events: list[dict] = []
        self._event_rows: list[Gtk.Widget] = []
        self._last_event_kind: str | None = None
        self._last_event_detail = ""

        self._captcha_texture: Any = None
        self._captcha_asked = False
        self._captcha_loading = False

        if ui_prefs is not None:
            self._ui_prefs = dict(ui_prefs)
        elif self._demo:
            self._ui_prefs = dict(prefs.DEFAULT_PREFS)
        else:
            self._ui_prefs = prefs.load_prefs()
        self._ui_prefs.setdefault("notifications", False)

        self._build_actions()
        self._build_ui()
        self._render_status(self._presentation)
        self._render_devices()
        self._render_events()

        self.connect("close-request", self._on_close_request)
        if poll is None:
            poll = not self._demo
        if poll:
            self._timer = GLib.timeout_add_seconds(POLL_SECONDS, self._poll)
        GLib.idle_add(self._bootstrap)

    # ---------------------------------------------------------------- 骨架

    def _build_actions(self) -> None:
        handlers = (
            ("settings", lambda *_: self.open_settings("account")),
            ("about", lambda *_: self.show_about()),
            ("quit", lambda *_: self.quit_app()),
            ("refresh", lambda *_: self.refresh_status(announce=True)),
            ("primary", lambda *_: self.activate_primary()),
            ("disconnect", lambda *_: self.request_disconnect()),
            ("switch-outlet", lambda *_: self.open_settings("account")),
        )
        for name, callback in handlers:
            action = Gio.SimpleAction.new(name, None)
            action.connect("activate", callback)
            self.add_action(action)

        app = self.get_application()
        if app is not None and hasattr(app, "set_accels_for_action"):
            app.set_accels_for_action("win.settings", ["<Control>comma"])
            app.set_accels_for_action("win.quit", ["<Control>q"])
            app.set_accels_for_action("win.primary", ["<Control>r"])

    def _build_ui(self) -> None:
        self._banner = Adw.Banner()
        self._banner.set_button_label(S.Common.close)
        self._banner.connect("button-clicked", lambda *_: self._dismiss_banner())

        self._toast_overlay = Adw.ToastOverlay()
        self._toasts = self._toast_overlay

        column = Gtk.Box(
            orientation=Gtk.Orientation.VERTICAL,
            spacing=18,
            margin_top=18,
            margin_bottom=24,
            margin_start=18,
            margin_end=18,
        )
        column.append(self._build_status_header())
        column.append(self._build_info_group())
        column.append(self._build_primary_row())
        column.append(self._build_captcha_box())
        column.append(self._build_quick_group())
        column.append(self._build_devices_expander())
        column.append(self._build_events_expander())

        clamp = Adw.Clamp(maximum_size=600, tightening_threshold=400)
        clamp.set_child(column)

        scrolled = Gtk.ScrolledWindow()
        scrolled.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        scrolled.set_vexpand(True)
        scrolled.set_child(clamp)
        self._toast_overlay.set_child(scrolled)
        self._toast_overlay.set_vexpand(True)

        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        body.append(self._banner)
        body.append(self._toast_overlay)

        self._header = Adw.HeaderBar()
        self._header.set_title_widget(Adw.WindowTitle(title=S.App.name))
        menu = Gio.Menu()
        menu.append(S.Main.menu_settings, "win.settings")
        menu.append(S.Main.menu_about, "win.about")
        menu.append(S.Main.menu_quit, "win.quit")
        self._menu_button = Gtk.MenuButton(
            icon_name="open-menu-symbolic",
            menu_model=menu,
            tooltip_text=S.Main.menu_title,
        )
        icons.set_accessible_label(self._menu_button, S.Main.menu_title)
        self._header.pack_end(self._menu_button)

        view = Adw.ToolbarView()
        view.add_top_bar(self._header)
        view.set_content(body)
        self.set_content(view)
        if hasattr(self, "set_default_widget"):
            self.set_default_widget(self._primary_button)

    def _build_status_header(self) -> Gtk.Widget:
        box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=16)
        self._status_icon = Gtk.Image()
        self._status_icon.set_pixel_size(44)
        self._status_icon.set_valign(Gtk.Align.CENTER)
        box.append(self._status_icon)

        texts = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=2)
        texts.set_hexpand(True)
        self._title_label = Gtk.Label()
        self._title_label.set_xalign(0.0)
        self._title_label.set_halign(Gtk.Align.START)
        self._title_label.set_wrap(True)
        self._title_label.add_css_class("title-1")
        self._detail_label = Gtk.Label()
        self._detail_label.set_xalign(0.0)
        self._detail_label.set_halign(Gtk.Align.START)
        self._detail_label.set_wrap(True)
        self._detail_label.add_css_class("dim-label")
        texts.append(self._title_label)
        texts.append(self._detail_label)
        box.append(texts)
        self._status_header = box
        return box

    def _build_info_group(self) -> Gtk.Widget:
        self._info_group = Adw.PreferencesGroup()
        self._row_account = Adw.ActionRow(title=S.Main.current_account)
        self._row_outlet = Adw.ActionRow(title=S.Main.current_outlet)
        self._row_ip = Adw.ActionRow(title=S.Main.ip_address)
        self._row_duration = Adw.ActionRow(title=S.Main.connected_duration)
        self._info_rows = [
            self._row_account,
            self._row_outlet,
            self._row_ip,
            self._row_duration,
        ]
        for row in self._info_rows:
            row.set_visible(False)
            self._info_group.add(row)
        self._info_group.set_visible(False)
        return self._info_group

    def _build_primary_row(self) -> Gtk.Widget:
        box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
        self._primary_button = Gtk.Button(label=S.Status.action_connect)
        self._primary_button.add_css_class("suggested-action")
        self._primary_button.set_hexpand(True)
        self._primary_button.set_size_request(-1, 44)
        self._primary_button.connect("clicked", lambda *_: self.activate_primary())
        box.append(self._primary_button)

        more = Gio.Menu()
        more.append(S.Main.refresh_status, "win.refresh")
        more.append(S.Main.switch_outlet, "win.switch-outlet")
        more.append(S.Main.disconnect, "win.disconnect")
        self._more_button = Gtk.MenuButton(
            icon_name="open-menu-symbolic",
            menu_model=more,
            tooltip_text=S.Main.more_actions,
        )
        self._more_button.add_css_class("flat")
        self._more_button.set_valign(Gtk.Align.CENTER)
        icons.set_accessible_label(self._more_button, S.Main.more_actions)
        box.append(self._more_button)
        return box

    def _build_captcha_box(self) -> Gtk.Widget:
        box = Gtk.Box(
            orientation=Gtk.Orientation.VERTICAL,
            spacing=8,
            margin_top=12,
            margin_bottom=12,
            margin_start=12,
            margin_end=12,
        )
        box.add_css_class("card")

        title = Gtk.Label()
        title.set_label(S.Captcha.title)
        title.set_xalign(0.0)
        title.set_halign(Gtk.Align.START)
        title.add_css_class("heading")
        box.append(title)

        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        self._captcha_picture = Gtk.Picture()
        self._captcha_picture.set_size_request(120, 40)
        self._captcha_picture.set_content_fit(Gtk.ContentFit.CONTAIN)
        row.append(self._captcha_picture)

        self._captcha_entry = Gtk.Entry(
            placeholder_text=S.Captcha.placeholder,
            max_length=8,
            width_chars=10,
        )
        self._captcha_entry.set_hexpand(True)
        self._captcha_entry.connect("activate", lambda *_: self.submit_captcha())
        row.append(self._captcha_entry)

        submit = Gtk.Button(label=S.Captcha.submit)
        submit.add_css_class("suggested-action")
        submit.set_valign(Gtk.Align.CENTER)
        submit.connect("clicked", lambda *_: self.submit_captcha())
        row.append(submit)
        box.append(row)

        hint_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        hint = Gtk.Label()
        hint.set_label(S.Captcha.hint)
        hint.set_xalign(0.0)
        hint.set_halign(Gtk.Align.START)
        hint.set_hexpand(True)
        hint.add_css_class("dim-label")
        hint_row.append(hint)
        refresh = Gtk.Button(label=S.Captcha.refresh)
        refresh.add_css_class("flat")
        refresh.set_valign(Gtk.Align.CENTER)
        refresh.connect("clicked", lambda *_: self._load_captcha(refresh=True))
        hint_row.append(refresh)
        box.append(hint_row)

        box.set_visible(False)
        self._captcha_group = box
        return box

    def _build_quick_group(self) -> Gtk.Widget:
        group = Adw.PreferencesGroup(title=S.Main.quick_settings)

        self._row_q_account = Adw.ActionRow(
            title=S.Main.account, subtitle=S.Main.no_account
        )
        edit = Gtk.Button(label=S.Main.edit)
        edit.add_css_class("flat")
        edit.set_valign(Gtk.Align.CENTER)
        edit.connect("clicked", lambda *_: self.open_settings("account"))
        self._row_q_account.add_suffix(edit)
        self._row_q_account.set_activatable(True)
        self._row_q_account.connect("activated", lambda *_: self.open_settings("account"))
        group.add(self._row_q_account)

        self._combo_operator = Adw.ComboRow(
            title=S.Main.operator_label,
            model=Gtk.StringList.new(
                [S.Options.operator_name(name) for name in S.Options.operators]
            ),
        )
        self._combo_operator.connect("notify::selected", self._on_operator_changed)
        group.add(self._combo_operator)

        self._switch_autostart = Adw.SwitchRow(title=S.Main.auto_start)
        self._switch_autostart.connect("notify::active", self._on_autostart_changed)
        group.add(self._switch_autostart)

        self._switch_reconnect = Adw.SwitchRow(title=S.Main.auto_reconnect)
        self._switch_reconnect.connect("notify::active", self._on_reconnect_changed)
        group.add(self._switch_reconnect)
        return group

    def _build_devices_expander(self) -> Gtk.Widget:
        self._devices_expander = Adw.ExpanderRow(
            title=S.Devices.title, subtitle=S.Devices.summary_idle
        )
        refresh = Gtk.Button(icon_name="view-refresh-symbolic", tooltip_text=S.Devices.refresh)
        refresh.add_css_class("flat")
        refresh.set_valign(Gtk.Align.CENTER)
        icons.set_accessible_label(refresh, S.Devices.refresh)
        refresh.connect("clicked", lambda *_: self._on_refresh_devices())
        self._add_expander_action(self._devices_expander, refresh)
        self._devices_expander.connect("notify::expanded", self._on_devices_expanded)
        self._devices_expander.set_expanded(False)
        return self._devices_expander

    def _build_events_expander(self) -> Gtk.Widget:
        self._events_expander = Adw.ExpanderRow(
            title=S.Events.title, subtitle=S.Events.count(0)
        )
        copy = Gtk.Button(label=S.Events.copy)
        copy.add_css_class("flat")
        copy.set_valign(Gtk.Align.CENTER)
        copy.connect("clicked", lambda *_: self._copy_events())
        clear = Gtk.Button(label=S.Events.clear)
        clear.add_css_class("flat")
        clear.set_valign(Gtk.Align.CENTER)
        clear.connect("clicked", lambda *_: self._clear_events())
        self._add_expander_action(self._events_expander, copy)
        self._add_expander_action(self._events_expander, clear)
        self._events_expander.set_expanded(False)
        return self._events_expander

    @staticmethod
    def _add_expander_action(expander: Any, widget: Gtk.Widget) -> None:
        try:
            expander.add_action(widget)
            return
        except (AttributeError, TypeError):
            pass
        try:
            expander.add_suffix(widget)
        except (AttributeError, TypeError):
            pass

    # ------------------------------------------------------------ 关闭/后台

    def _on_close_request(self, *_args: Any) -> bool:
        if self._allow_close:
            self._cleanup()
            return False
        minimize = bool((self._settings or {}).get("minimizeToTray", True))
        if not minimize:
            self._allow_close = True
            self._cleanup()
            return False
        self.enter_background()
        return True

    def enter_background(self) -> None:
        try:
            self.set_visible(False)
        except Exception:
            pass
        try:
            self.hide()
        except Exception:
            pass
        app = self.get_application()
        if app is not None:
            hold = getattr(app, "hold_in_background", None)
            if hold is not None:
                hold()
            elif hasattr(app, "hold"):
                app.hold()
        self._held = True
        notify.send_notification(
            app, S.Notifications.background_title, S.Notifications.background_body
        )

    def show_main(self) -> None:
        if self._held:
            app = self.get_application()
            release = getattr(app, "release_background", None)
            if release is not None:
                release()
            self._held = False
        self.present()

    def quit_app(self) -> None:
        self._allow_close = True
        if self._settings_window is not None:
            try:
                self._settings_window.close()
            except Exception:
                pass
            self._settings_window = None
        self._cleanup()
        app = self.get_application()
        if app is not None:
            quit_app = getattr(app, "quit_app", None)
            if quit_app is not None:
                quit_app()
            else:
                app.quit()
        else:
            try:
                self.close()
            except Exception:
                pass

    def _cleanup(self) -> None:
        if self._timer:
            try:
                GLib.source_remove(self._timer)
            except Exception:
                pass
            self._timer = 0

    # ------------------------------------------------------------ 通信

    def _send_sync(self, request: dict) -> dict:
        if self._transport is not None:
            return self._transport(request)
        from . import client

        return client.send(request)

    def _task_settings(self) -> dict:
        try:
            return self._send_sync({"command": "settings"})
        except Exception as exc:
            from . import client

            if isinstance(exc, client.AgentUnavailable) and not self._demo:
                _start_service()
                return self._send_sync({"command": "settings"})
            raise

    def _bootstrap(self) -> bool:
        if self._settings is None:
            self._reload_settings(announce=False)
        return False

    def reload_settings(self, *, announce: bool = False) -> None:
        self._reload_settings(announce=announce)

    def _reload_settings(self, *, announce: bool = False) -> None:
        self._worker.submit(
            self._task_settings,
            lambda reply: self._on_settings(reply, announce),
            self._on_error,
        )

    def _on_settings(self, reply: dict, announce: bool = False) -> None:
        settings = reply.get("settings")
        if not isinstance(settings, dict):
            from . import client

            self._on_error(client.AgentError(reply.get("message") or S.Errors.no_settings))
            return
        self._settings = settings
        self._settings_version = reply.get("settingsVersion") or ""
        self._adopt_settings(settings, notify=True)
        if isinstance(reply.get("status"), dict):
            self._apply_status(reply.get("status"))
        elif not self._had_first_status:
            self.refresh_status(announce=False)
        if self._banner_is_transport:
            self._dismiss_banner()
        if announce:
            self._toast(S.Settings.settings_reloaded)

    def _adopt_settings(self, settings: dict, *, notify: bool = True) -> None:
        if not isinstance(settings, dict):
            return
        self._syncing = True
        try:
            account = str(settings.get("account") or "").strip()
            self._row_q_account.set_subtitle(account or S.Main.no_account)
            operator = settings.get("operator") or "Campus"
            index = (
                S.Options.operators.index(operator)
                if operator in S.Options.operators
                else 0
            )
            self._combo_operator.set_selected(index)
            self._switch_autostart.set_active(bool(settings.get("autoStart")))
            self._switch_reconnect.set_active(bool(settings.get("autoReconnect")))
        finally:
            self._syncing = False
        if isinstance(self._status, dict):
            self._presentation = describe_status(self._status, settings)
            self._render_status(self._presentation)
        self._update_info_rows(self._status)
        if notify:
            self._notify_settings_listeners()

    def _notify_settings_listeners(self) -> None:
        for listener in list(self._settings_listeners):
            try:
                listener()
            except Exception:
                pass

    def _poll(self) -> bool:
        if self._worker.active == 0:
            self.refresh_status(announce=False)
        return True

    def refresh_status(self, *, announce: bool = False) -> None:
        self._worker.submit(
            lambda: self._send_sync({"command": "status"}),
            lambda reply: self._on_status_reply(reply, announce),
            self._on_error,
        )

    def _on_status_reply(self, reply: dict, announce: bool = False) -> None:
        if self._banner_is_transport:
            self._dismiss_banner()
        self._apply_status(reply.get("status"))
        if self._settings is None:
            self._reload_settings()
        if announce:
            self._toast(S.Status.rechecked)

    def _on_error(self, exc: BaseException) -> None:
        message = str(exc) or type(exc).__name__
        self._show_banner(message, transport=True)

    def _show_banner(self, message: str, *, transport: bool = False) -> None:
        self._banner_is_transport = transport
        self._banner.set_title(message)
        self._banner.set_revealed(True)

    def _dismiss_banner(self) -> None:
        self._banner_is_transport = False
        self._banner.set_revealed(False)

    def _toast(self, message: str) -> None:
        if message:
            self._toast_overlay.add_toast(Adw.Toast(title=message, timeout=4))

    # ------------------------------------------------------------ 状态渲染

    def _apply_status(self, status: dict | None) -> None:
        if not isinstance(status, dict):
            return
        first = not self._had_first_status
        self._had_first_status = True
        self._status = status
        self._presentation = describe_status(status, self._settings)
        self._render_status(self._presentation)
        self._update_info_rows(status)

        version = status.get("networkVersion")
        if version is not None:
            if self._network_version is None:
                self._network_version = version
            elif version != self._network_version:
                self._network_version = version
                self._devices_dirty = True
                self._devices = []
                self._devices_loaded = False
                if self._devices_expander.get_expanded():
                    self._refresh_devices()
                else:
                    self._render_devices()
                self._captcha_asked = False
                self._set_captcha(None)

        awaiting = bool(status.get("awaitingCaptcha"))
        self._captcha_group.set_visible(awaiting)
        if awaiting:
            if (
                self._captcha_texture is None
                and not self._captcha_asked
                and not self._captcha_loading
            ):
                self._captcha_asked = True
                self._load_captcha(refresh=False)
        else:
            self._captcha_asked = False
            if self._captcha_texture is not None:
                self._set_captcha(None)
            self._captcha_entry.set_text("")

        kind = self._presentation.kind
        detail = self._presentation.detail
        if not first:
            changed = kind != self._last_event_kind or (
                kind == KIND_FAILED and detail != self._last_event_detail
            )
            if changed:
                self._record_event(self._event_text(self._last_event_kind, kind, detail))
                self._maybe_notify(self._last_event_kind, kind)
        self._last_event_kind = kind
        self._last_event_detail = detail
        self._notify_settings_listeners()

    def _render_status(self, presentation: Any) -> None:
        self._title_label.set_label(presentation.title)
        self._detail_label.set_label(presentation.detail)
        for name in TONE_CLASSES:
            self._status_icon.remove_css_class(name)
        self._status_icon.add_css_class(tone_class(presentation.tone))
        icons.apply_icon(self, self._status_icon, presentation.icon)
        icons.set_accessible_label(self._status_icon, presentation.title)
        self._primary_button.set_label(presentation.action_label)
        self._primary_button.set_sensitive(bool(presentation.enabled))
        icons.set_accessible_label(
            self._primary_button,
            S.Main.primary_button_accessible(presentation.action_label),
        )

    def _update_info_rows(self, status: dict | None) -> None:
        current = status if isinstance(status, dict) else {}
        settings = self._settings or {}

        account = str(settings.get("account") or "").strip() or str(
            current.get("account") or ""
        ).strip()
        outlet = ""
        if settings.get("operator"):
            outlet = S.Options.operator_name(settings.get("operator"))
        elif effective_rule_label(current):
            outlet = effective_rule_label(current)

        ip = str(current.get("ip") or "").strip()
        duration = str(
            current.get("connectedDuration") or current.get("duration") or ""
        ).strip()

        for row, value in (
            (self._row_account, account),
            (self._row_outlet, outlet),
            (self._row_ip, ip),
            (self._row_duration, duration),
        ):
            if value:
                row.set_subtitle(value)
                row.set_visible(True)
            else:
                row.set_subtitle("")
                row.set_visible(False)
        self._info_group.set_visible(any(row.get_visible() for row in self._info_rows))

    def activate_primary(self) -> None:
        action = self._presentation.action
        if action == ACTION_RECHECK:
            self.refresh_status(announce=True)
        elif action in (ACTION_CONNECT, ACTION_RELOGIN):
            self.login()

    def login(self) -> None:
        if self._settings is None:
            self._toast(S.Errors.backend_not_ready)
            return
        if not str(self._settings.get("account") or "").strip():
            self._toast(S.Main.invalid_account)
            return
        self.run_command({"command": "login"}, self._on_login_done)

    def _on_login_done(self, reply: dict) -> None:
        status = reply.get("status")
        self._apply_status(status)
        if reply.get("success"):
            self._dismiss_banner()
            self._toast(reply.get("message") or S.Main.logged_in)
        elif isinstance(status, dict) and status.get("awaitingCaptcha"):
            self._dismiss_banner()
        else:
            self._show_banner(reply.get("message") or S.Errors.login_failed)

    # ------------------------------------------------------------ 设置保存

    def submit_settings(
        self,
        mutate: Callable[[dict], None],
        done: str,
        extra: Callable[[dict], Any] | None = None,
        after: Callable[[], None] | None = None,
    ) -> bool:
        if self._settings is None:
            self._toast(S.Errors.backend_not_ready)
            return False
        settings = copy.deepcopy(self._settings)
        mutate(settings)
        version = self._settings_version

        def task() -> tuple[bool, dict]:
            reply = self._send_sync(
                {"command": "save-settings", "settings": settings, "settingsVersion": version}
            )
            saved = bool(reply.get("success"))
            if saved and extra is not None:
                follow = extra(settings)
                if isinstance(follow, list):
                    for request in follow:
                        reply = self._send_sync(request)
                elif follow:
                    reply = self._send_sync(follow)
            return saved, reply

        def finished(outcome: tuple[bool, dict]) -> None:
            saved, reply = outcome
            if not reply.get("success"):
                message = reply.get("message") or S.Errors.save_failed
                self._show_banner(message)
                if saved or S.Protocol.settings_conflict_marker in message:
                    self._reload_settings()
                else:
                    self._adopt_settings(self._settings or {}, notify=False)
                return
            self._dismiss_banner()
            if isinstance(reply.get("status"), dict):
                self._apply_status(reply.get("status"))
            if after is not None:
                after()
            self._toast(reply.get("message") or done)
            self._reload_settings()

        self._worker.submit(task, finished, self._on_error)
        return True

    def _on_operator_changed(self, *_args: Any) -> None:
        if self._syncing or self._settings is None:
            return
        index = self._combo_operator.get_selected()
        if index < 0 or index >= len(S.Options.operators):
            return
        self.change_operator(S.Options.operators[index])

    def change_operator(self, operator: str) -> None:
        if self._settings is None:
            return
        current = self._settings.get("operator") or "Campus"
        if operator == current:
            return
        name = S.Options.operator_name(operator)
        online = bool(
            isinstance(self._status, dict) and self._status.get("state") == "Online"
        )
        if online:
            dialogs.confirm(
                self,
                S.Main.switch_operator_title.format(name=name),
                S.Main.switch_operator_message,
                S.Main.reconnect_now,
                S.Main.later,
                lambda: self._save_operator(operator, reconnect=True),
                on_cancel=lambda: self._save_operator(operator, reconnect=False),
            )
        else:
            self._save_operator(operator, reconnect=False)

    def _save_operator(self, operator: str, *, reconnect: bool = False) -> None:
        def mutate(settings: dict) -> None:
            settings["operator"] = operator

        def extra(_settings: dict) -> Any:
            if reconnect:
                return [{"command": "disconnect"}, {"command": "login"}]
            return None

        self.submit_settings(mutate, S.Main.operator_saved, extra)

    def _on_autostart_changed(self, *_args: Any) -> None:
        if self._syncing or self._settings is None:
            return
        active = bool(self._switch_autostart.get_active())
        if active == bool(self._settings.get("autoStart")):
            return

        def mutate(settings: dict) -> None:
            settings["autoStart"] = active

        self.submit_settings(mutate, S.Main.settings_saved)

    def _on_reconnect_changed(self, *_args: Any) -> None:
        if self._syncing or self._settings is None:
            return
        active = bool(self._switch_reconnect.get_active())
        if active == bool(self._settings.get("autoReconnect")):
            return

        def mutate(settings: dict) -> None:
            settings["autoReconnect"] = active

        self.submit_settings(mutate, S.Main.settings_saved)

    # ------------------------------------------------------------ 验证码

    def _load_captcha(self, *, refresh: bool = False) -> None:
        if self._captcha_loading:
            return
        self._captcha_loading = True
        command = "captcha-refresh" if refresh else "captcha"

        def task() -> dict:
            return self._send_sync({"command": command})

        def finished(reply: dict) -> None:
            self._captcha_loading = False
            if isinstance(reply.get("status"), dict):
                self._apply_status(reply.get("status"))
            data = reply.get("captcha")
            if isinstance(data, str) and data:
                try:
                    self._set_captcha(base64.b64decode(data))
                except (ValueError, TypeError):
                    self._set_captcha(None)
            elif not reply.get("success"):
                self._toast(reply.get("message") or S.Errors.captcha_load_failed)
            if refresh:
                self._captcha_entry.set_text("")

        def failed(exc: BaseException) -> None:
            self._captcha_loading = False
            self._on_error(exc)

        self._worker.submit(task, finished, failed)

    def _set_captcha(self, data: bytes | None) -> None:
        if not data:
            self._captcha_texture = None
            try:
                self._captcha_picture.set_paintable(None)
            except Exception:
                pass
            return
        try:
            texture = Gdk.Texture.new_from_bytes(GLib.Bytes.new(data))
        except Exception:
            self._set_captcha(None)
            return
        self._captcha_texture = texture
        try:
            self._captcha_picture.set_paintable(texture)
        except Exception:
            pass

    def submit_captcha(self) -> None:
        code = self._captcha_entry.get_text().strip()
        if not code:
            self._toast(S.Captcha.empty_code)
            return

        def finished(reply: dict) -> None:
            self._apply_status(reply.get("status"))
            if reply.get("success"):
                self._toast(reply.get("message") or S.Captcha.submitted)
            else:
                self._toast(reply.get("message") or S.Captcha.incorrect)
            self._captcha_entry.set_text("")
            status = reply.get("status")
            if isinstance(status, dict) and status.get("awaitingCaptcha"):
                self._load_captcha(refresh=False)

        self.run_command({"command": "captcha-submit", "code": code}, finished)

    # ------------------------------------------------------------ 设备

    def _on_devices_expanded(self, expander: Any, *_args: Any) -> None:
        if (
            expander.get_expanded()
            and self._devices_dirty
            and not self._devices_loading
        ):
            self._refresh_devices()

    def _on_refresh_devices(self) -> None:
        self._devices_expander.set_expanded(True)
        self._refresh_devices()

    def _refresh_devices(self) -> None:
        if self._devices_loading:
            return
        self._devices_loading = True
        self._devices_error = None
        self._render_devices()

        def task() -> dict:
            return self._send_sync({"command": "devices"})

        def finished(reply: dict) -> None:
            self._devices_loading = False
            if isinstance(reply.get("status"), dict):
                self._apply_status(reply.get("status"))
            devices = reply.get("devices")
            if reply.get("success") and isinstance(devices, list):
                self._devices = devices
                self._devices_loaded = True
                self._devices_dirty = False
                self._devices_error = None
            else:
                self._devices_loaded = True
                self._devices_error = reply.get("message") or S.Devices.failed
            self._render_devices()
            if not reply.get("success"):
                self._show_banner(reply.get("message") or S.Devices.failed)

        def failed(exc: BaseException) -> None:
            self._devices_loading = False
            self._devices_loaded = True
            self._devices_error = str(exc) or S.Devices.failed
            self._render_devices()
            self._on_error(exc)

        self._worker.submit(task, finished, failed)

    def _remove_devices_rows(self) -> None:
        for row in self._device_rows:
            try:
                self._devices_expander.remove(row)
            except Exception:
                pass
        self._device_rows.clear()

    def _render_devices(self) -> None:
        self._remove_devices_rows()
        if self._devices_loading:
            self._set_devices_summary(S.Devices.summary_loading)
            self._append_device_row(Adw.ActionRow(title=S.Devices.loading_placeholder))
            return
        if self._devices_error:
            self._set_devices_summary(S.Devices.summary_failed)
            row = Adw.ActionRow(title=S.Devices.failed, subtitle=self._devices_error)
            retry = Gtk.Button(label=S.Devices.retry)
            retry.set_valign(Gtk.Align.CENTER)
            retry.connect("clicked", lambda *_: self._on_refresh_devices())
            row.add_suffix(retry)
            self._append_device_row(row)
            return
        if not self._devices_loaded:
            self._set_devices_summary(S.Devices.summary_idle)
            self._append_device_row(Adw.ActionRow(title=S.Devices.empty))
            return
        self._set_devices_summary(S.Devices.summary_count(len(self._devices)))
        if not self._devices:
            self._append_device_row(Adw.ActionRow(title=S.Devices.empty))
            return
        for device in self._devices:
            self._append_device_row(self._make_device_row(device))

    def _append_device_row(self, row: Any) -> None:
        try:
            self._devices_expander.add_row(row)
        except (AttributeError, TypeError):
            pass
        self._device_rows.append(row)

    def _set_devices_summary(self, text: str) -> None:
        try:
            self._devices_expander.set_subtitle(text)
        except Exception:
            pass

    def _make_device_row(self, device: dict) -> Any:
        name = str(device.get("name") or S.Devices.unknown_device)
        parts = [str(device.get("ip") or "—"), str(device.get("mac") or "—")]
        if device.get("loginTime"):
            parts.append(str(device["loginTime"]))
        if device.get("status"):
            parts.append(str(device["status"]))
        row = Adw.ActionRow(title=name, subtitle=" · ".join(parts))
        if device.get("isCurrent"):
            tag = Gtk.Label(label=S.Devices.this_device)
            tag.add_css_class("dim-label")
            tag.set_valign(Gtk.Align.CENTER)
            row.add_suffix(tag)
        elif device.get("canForceOffline"):
            token = str(device.get("id") or "")
            button = Gtk.Button(label=S.Devices.offline)
            button.add_css_class("destructive-action")
            button.set_valign(Gtk.Align.CENTER)
            button.connect(
                "clicked",
                lambda *_, t=token, n=name: self._confirm_offline_device(t, n),
            )
            row.add_suffix(button)
        return row

    def _confirm_offline_device(self, token: str, name: str) -> None:
        dialogs.confirm(
            self,
            S.Devices.offline_confirm_title,
            S.Devices.offline_confirm_message.format(name=name),
            S.Devices.offline,
            S.Common.cancel,
            lambda: self._offline_device(token),
            destructive=True,
        )

    def _offline_device(self, token: str) -> None:
        def finished(reply: dict) -> None:
            self._apply_status(reply.get("status"))
            if reply.get("success"):
                self._dismiss_banner()
                self._toast(reply.get("message") or S.Devices.offline_done)
                devices = reply.get("devices")
                if isinstance(devices, list):
                    self._devices = devices
                    self._devices_loaded = True
                    self._devices_dirty = False
                    self._render_devices()
                else:
                    self._refresh_devices()
            else:
                self._show_banner(reply.get("message") or S.Devices.offline_failed)
                self._refresh_devices()

        self.run_command({"command": "device-offline", "device": token}, finished)

    # ------------------------------------------------------------ 事件

    def _event_text(self, previous_kind: str | None, kind: str, detail: str) -> str:
        if kind == KIND_ONLINE:
            return S.Events.connected
        if kind == KIND_OFFLINE:
            return S.Events.offline if previous_kind == KIND_ONLINE else S.Events.disconnected
        if kind == KIND_PORTAL_DOWN:
            return S.Events.portal_down
        if kind == KIND_FAILED:
            return detail or S.Events.failed
        if kind == KIND_CHECKING:
            return S.Events.checking
        if kind == KIND_AUTHENTICATING:
            return S.Events.authenticating
        if kind == KIND_IDLE:
            return S.Events.idle
        return S.Events.idle

    def _record_event(self, text: str) -> None:
        stamp = time.strftime("%H:%M")
        if self._events and self._events[0].get("text") == text:
            self._events[0]["count"] = int(self._events[0].get("count", 1)) + 1
            self._events[0]["time"] = stamp
        else:
            self._events.insert(0, {"text": text, "time": stamp, "count": 1})
            del self._events[MAX_EVENTS:]
        self._render_events()

    def _render_events(self) -> None:
        for row in self._event_rows:
            try:
                self._events_expander.remove(row)
            except Exception:
                pass
        self._event_rows.clear()
        try:
            self._events_expander.set_subtitle(S.Events.count(len(self._events)))
        except Exception:
            pass
        if not self._events:
            row = Adw.ActionRow(title=S.Events.empty)
            self._append_event_row(row)
            return
        for entry in self._events:
            subtitle = S.Events.occurrence(
                str(entry.get("time") or ""), int(entry.get("count", 1))
            )
            row = Adw.ActionRow(title=str(entry.get("text") or ""), subtitle=subtitle)
            self._append_event_row(row)

    def _append_event_row(self, row: Any) -> None:
        try:
            self._events_expander.add_row(row)
        except (AttributeError, TypeError):
            pass
        self._event_rows.append(row)

    def _copy_events(self) -> None:
        if not self._events:
            return
        text = "\n".join(
            f"{entry.get('time', '')} {entry.get('text', '')}".strip()
            for entry in self._events
        )
        try:
            display = Gdk.Display.get_default()
            display.get_clipboard().set(text)
        except Exception:
            pass
        self._toast(S.Events.copied)

    def _clear_events(self) -> None:
        self._events.clear()
        self._render_events()
        self._toast(S.Events.cleared)

    def _maybe_notify(self, previous_kind: str | None, kind: str) -> None:
        if not self.notifications_enabled():
            return
        app = self.get_application()
        if kind == KIND_ONLINE and previous_kind != KIND_ONLINE:
            notify.send_notification(
                app, S.Notifications.reconnected_title, S.Notifications.reconnected_body
            )
        elif kind in (KIND_OFFLINE, KIND_PORTAL_DOWN) and previous_kind not in (
            KIND_OFFLINE,
            KIND_PORTAL_DOWN,
        ):
            notify.send_notification(
                app, S.Notifications.offline_title, S.Notifications.offline_body
            )
        elif kind == KIND_FAILED and previous_kind != KIND_FAILED:
            notify.send_notification(
                app, S.Notifications.failed_title, S.Notifications.failed_body
            )

    # ------------------------------------------------------------ 断开

    def request_disconnect(self) -> None:
        dialogs.confirm(
            self,
            S.Main.disconnect_confirm_title,
            S.Main.disconnect_confirm_message,
            S.Main.disconnect_confirm,
            S.Common.cancel,
            self._disconnect,
            destructive=True,
        )

    def _disconnect(self) -> None:
        def finished(reply: dict) -> None:
            self._apply_status(reply.get("status"))
            if reply.get("success"):
                self._dismiss_banner()
                self._toast(reply.get("message") or S.Main.disconnected)
            else:
                self._show_banner(reply.get("message") or S.Errors.operation_failed)

        self.run_command({"command": "disconnect"}, finished)

    # ------------------------------------------------------------ 设置窗口接口

    def add_settings_listener(self, callback: Callable[[], None]) -> None:
        if callback not in self._settings_listeners:
            self._settings_listeners.append(callback)

    def remove_settings_listener(self, callback: Callable[[], None]) -> None:
        if callback in self._settings_listeners:
            self._settings_listeners.remove(callback)

    def current_settings(self) -> dict | None:
        return self._settings

    def current_status(self) -> dict | None:
        return self._status

    def notifications_enabled(self) -> bool:
        return bool(self._ui_prefs.get("notifications", False))

    def set_notifications(self, enabled: bool) -> None:
        self._ui_prefs["notifications"] = bool(enabled)
        if not self._demo:
            prefs.save_prefs(self._ui_prefs)

    def run_command(
        self,
        request: dict,
        on_done: Callable[[dict], None],
        on_error: Callable[[BaseException], None] | None = None,
    ) -> None:
        self._worker.submit(
            lambda: self._send_sync(request),
            on_done,
            on_error if on_error is not None else self._on_error,
        )

    def probe(self, callback: Callable[[dict], None] | None = None) -> None:
        def finished(reply: dict) -> None:
            if isinstance(reply.get("status"), dict):
                self._apply_status(reply.get("status"))
            if reply.get("success"):
                self._dismiss_banner()
                self._toast(reply.get("message") or S.Settings.probe_done)
            else:
                self._show_banner(reply.get("message") or S.Errors.probe_failed)
            if callback is not None:
                callback(reply)

        self.run_command({"command": "probe"}, finished)

    def probe_target_context(self) -> dict:
        status = self._status if isinstance(self._status, dict) else {}
        settings = self._settings or {}
        network = status.get("network") if isinstance(status.get("network"), dict) else {}
        port = status.get("port") or settings.get("defaultPort")
        return {
            "network": network,
            "network_summary": network_summary(status),
            "rule": status.get("effectiveRule") or "",
            "port": port,
            "effective_rule": effective_rule_label(status),
            "status": status,
        }

    def is_rule_effective(self, rule: dict) -> bool:
        return is_rule_effective(rule, self._status)

    def open_settings(self, tab: str = "account") -> None:
        from .settings_window import SettingsWindow

        if self._settings_window is not None:
            try:
                self._settings_window.present()
                if hasattr(self._settings_window, "show_tab"):
                    self._settings_window.show_tab(tab)
                return
            except Exception:
                self._settings_window = None
        window = SettingsWindow(self, tab=tab)
        self._settings_window = window
        window.connect("close-request", self._on_settings_window_closed)
        window.present()

    def _on_settings_window_closed(self, *_args: Any) -> bool:
        self._settings_window = None
        return False

    def show_about(self, *, force_window: bool = False) -> Any:
        return present_about(self, force_window=force_window)


def _int(value: Any, fallback: int) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return fallback


def _start_service() -> None:
    """后台没起来时尝试拉起用户服务，和 Windows 版打开窗口时的行为一致。"""
    try:
        subprocess.run(
            ["systemctl", "--user", "start", "snnuautologin.service"],
            timeout=10,
            capture_output=True,
            check=False,
        )
    except (OSError, subprocess.SubprocessError):
        pass
