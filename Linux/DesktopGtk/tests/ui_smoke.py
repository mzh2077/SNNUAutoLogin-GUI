"""没有 GTK 的机器上也能跑的界面冒烟测试。

做法是把 gi.repository 换成一组只记录状态的替身对象（按钮、开关、下拉框
都会真的发信号），然后构造主窗口、设置窗口、规则编辑窗口和关于窗口，
灌入 `--demo` 假后台数据，检查状态映射、文案、可见性、保存请求与通知。

它能抓 Python 层面的错（名字拼错、字段名写错、状态映射错、可见性判断错、
保存参数不对），抓不到「长得丑不丑」。后者交给 CI 里的真 GTK 截图。

    python3 Linux/DesktopGtk/tests/ui_smoke.py
"""

from __future__ import annotations

import queue
import sys
import time
import types
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))


# ---------------------------------------------------------------- gi 替身

IDLE_QUEUE: "queue.Queue[tuple]" = queue.Queue()
DIALOGS: list = []


def pump_idle() -> int:
    """在测试主线程里把 GLib.idle_add 排队的回调跑掉。"""
    count = 0
    while True:
        try:
            fn, args = IDLE_QUEUE.get_nowait()
        except queue.Empty:
            return count
        fn(*args)
        count += 1


class Widget:
    def __init__(self, **props):
        self._props = dict(props)
        self.children: list = []
        self.css: set[str] = set()
        self._handlers: dict[str, list] = {}
        self._controllers: list = []
        self.visible = True
        self.sensitive = True
        self.title = None
        self.subtitle = None
        self.label = None
        self.icon_name = None
        self.text = ""
        self.tooltip = None
        self.width_chars = None
        self.max_length = None
        self.placeholder_text = None
        self.focused = False
        self.hexpand = False
        self.vexpand = False
        self.halign = None
        self.valign = None
        self.size_request = None
        self.application = None
        self.presented = False
        self.closed = False
        self.paintable = None
        self.active = False
        self.selected = 0
        self.value = 0.0
        self.expanded = False
        self.rows: list = []
        self.actions: list = []
        self.header_suffix = None
        self.content = None
        self.menu_model = None
        self.button_label = None
        self.revealed = False
        self.pixel_size = 0
        self.accessible: list = []
        self.default_widget = None
        self.title_widget = None
        self.playbook = None
        for key, value in props.items():
            setattr(self, key, value)

    # -- 信号
    def connect(self, signal, callback):
        self._handlers.setdefault(signal, []).append(callback)
        return len(self._handlers[signal])

    def emit(self, signal, *args):
        result = None
        for callback in list(self._handlers.get(signal, [])):
            result = callback(self, *args)
        return result

    # -- 树
    def append(self, child):
        self.children.append(child)

    add = append

    def remove(self, child):
        if child in self.children:
            self.children.remove(child)

    def add_prefix(self, child):
        self.children.append(child)

    def add_suffix(self, child):
        self.children.append(child)

    def set_child(self, child):
        self.children = [child]
        self.content = child

    def set_content(self, child):
        self.content = child
        self.children = [child]

    def get_first_child(self):
        return self.children[0] if self.children else None

    def get_next_sibling(self):
        return None

    # -- 属性
    def set_visible(self, value):
        self.visible = bool(value)

    def get_visible(self):
        return self.visible

    def set_sensitive(self, value):
        self.sensitive = bool(value)

    def get_sensitive(self):
        return self.sensitive

    def add_css_class(self, name):
        self.css.add(name)

    def remove_css_class(self, name):
        self.css.discard(name)

    def has_css_class(self, name):
        return name in self.css

    def set_title(self, value):
        self.title = value

    def get_title(self):
        return self.title

    def set_subtitle(self, value):
        self.subtitle = value

    def get_subtitle(self):
        return self.subtitle

    def set_label(self, value):
        self.label = value

    def get_label(self):
        return self.label

    def set_text(self, value):
        self.text = value or ""

    def get_text(self):
        return self.text

    def has_focus(self):
        return self.focused

    def add_controller(self, controller):
        self._controllers.append(controller)
        controller.widget = self

    def update_property(self, _names, values):
        self.accessible = list(values)

    def set_default_widget(self, widget):
        self.default_widget = widget

    def get_display(self):
        return DISPLAY

    def get_application(self):
        return self.application or APPLICATION

    # -- 窗口
    def present(self, *args):
        self.presented = True
        self.visible = True
        if args:
            self.parent_window = args[0]

    def hide(self):
        self.visible = False

    def close(self):
        if self.closed:
            return
        result = self.emit("close-request")
        if result is not True:
            self.closed = True
            self.visible = False

    def set_tooltip_text(self, text):
        self.tooltip = text

    def set_default_size(self, width, height):
        self.default_width = width
        self.default_height = height

    def __getattr__(self, name):
        if name.startswith("set_"):
            attr = name[4:]

            def setter(value=None, *args, **kwargs):
                setattr(self, attr, value)

            return setter
        if name.startswith("get_"):
            attr = name[4:]

            def getter(*args, **kwargs):
                return getattr(self, attr, None)

            return getter
        raise AttributeError(name)


class Window(Widget):
    default_icon_name = None

    @classmethod
    def set_default_icon_name(cls, name):
        Window.default_icon_name = name


class ApplicationWindow(Window):
    def __init__(self, **props):
        super().__init__(**props)
        self.actions: dict[str, Action] = {}

    def add_action(self, action):
        self.actions[action.name] = action


class Image(Widget):
    def __init__(self, icon_name=None, **props):
        super().__init__(icon_name=icon_name, **props)

    def set_from_icon_name(self, name):
        self.icon_name = name

    def get_icon_name(self):
        return self.icon_name


class Label(Widget):
    def __init__(self, label=None, **props):
        super().__init__(label=label, **props)


class Button(Widget):
    def __init__(self, label=None, icon_name=None, **props):
        super().__init__(label=label, icon_name=icon_name, **props)


class Entry(Widget):
    def __init__(self, **props):
        super().__init__(**props)


class Picture(Widget):
    def set_paintable(self, paintable):
        self.paintable = paintable

    def get_paintable(self):
        return self.paintable


class Scroll(Widget):
    pass


class Box(Widget):
    pass


class MenuButton(Widget):
    pass


class StringList:
    def __init__(self, items):
        self.items = list(items)

    @classmethod
    def new(cls, items):
        return cls(items)


class EventControllerFocus(Widget):
    pass


class IconTheme:
    def __init__(self):
        self.available = set(DEFAULT_ICONS)

    def has_icon(self, name):
        return name in self.available

    @classmethod
    def get_for_display(cls, _display):
        return ICON_THEME


class Row(Widget):
    def __init__(self, title=None, subtitle=None, **props):
        super().__init__(title=title, subtitle=subtitle, **props)
        self.activatable = False

    def set_activatable(self, value):
        self.activatable = bool(value)


class EntryRow(Row):
    pass


class PasswordEntryRow(EntryRow):
    pass


class SwitchRow(Row):
    def __init__(self, title=None, subtitle=None, active=False, **props):
        super().__init__(title=title, subtitle=subtitle, **props)
        self.active = bool(active)

    def get_active(self):
        return self.active

    def set_active(self, value):
        value = bool(value)
        if value == self.active:
            return
        self.active = value
        self.emit("notify::active", None)


class ComboRow(Row):
    def __init__(self, title=None, subtitle=None, model=None, **props):
        super().__init__(title=title, subtitle=subtitle, **props)
        self.model = model
        self.selected = 0

    def get_selected(self):
        return self.selected

    def set_selected(self, index):
        index = int(index)
        if index == self.selected:
            return
        self.selected = index
        self.emit("notify::selected", None)


class Adjustment:
    def __init__(self, lower, upper, step):
        self.lower = lower
        self.upper = upper
        self.step = step

    def set_upper(self, upper):
        self.upper = upper

    def get_upper(self):
        return self.upper


class SpinRow(Row):
    def __init__(self, **props):
        super().__init__(**props)
        self.value = float(props.get("value", 0))
        self.adjustment = props.get("adjustment")

    @classmethod
    def new_with_range(cls, low, high, step):
        row = cls()
        row.adjustment = Adjustment(low, high, step)
        row.value = float(low)
        return row

    def get_value(self):
        return self.value

    def set_value(self, value):
        value = float(value)
        if self.adjustment is not None:
            value = max(float(self.adjustment.lower), min(float(self.adjustment.upper), value))
        if value == self.value:
            return
        self.value = value
        self.emit("notify::value", None)

    def get_adjustment(self):
        return self.adjustment

    def set_digits(self, _digits):
        pass


class ExpanderRow(Row):
    def add_row(self, row):
        self.rows.append(row)
        self.children.append(row)

    def remove(self, row):
        if row in self.rows:
            self.rows.remove(row)
        if row in self.children:
            self.children.remove(row)

    def add_action(self, widget):
        self.actions.append(widget)
        self.children.append(widget)

    def get_expanded(self):
        return self.expanded

    def set_expanded(self, value):
        value = bool(value)
        if value == self.expanded:
            return
        self.expanded = value
        self.emit("notify::expanded", None)


class PreferencesGroup(Widget):
    def __init__(self, title=None, **props):
        super().__init__(title=title, **props)

    def add(self, row):
        self.children.append(row)

    def remove(self, row):
        if row in self.children:
            self.children.remove(row)

    def set_header_suffix(self, widget):
        self.header_suffix = widget


class PreferencesPage(Widget):
    def __init__(self, title=None, icon_name=None, **props):
        super().__init__(title=title, icon_name=icon_name, **props)

    def add(self, group):
        self.children.append(group)


class PreferencesWindow(Window):
    def __init__(self, title=None, **props):
        super().__init__(title=title, **props)
        self.pages: list = []
        self.visible_page = None

    def add(self, page):
        self.pages.append(page)
        self.children.append(page)

    def set_visible_page(self, page):
        self.visible_page = page


class AdwWindow(Window):
    pass


class HeaderBar(Widget):
    def pack_start(self, widget):
        self.children.append(widget)

    def pack_end(self, widget):
        self.children.append(widget)


class WindowTitle(Widget):
    def __init__(self, title=None, **props):
        super().__init__(title=title, **props)


class ToolbarView(Widget):
    def add_top_bar(self, widget):
        self.children.append(widget)

    def set_content(self, widget):
        self.content = widget
        self.children.append(widget)


class Banner(Widget):
    def set_title(self, value):
        self.title = value

    def set_revealed(self, value):
        self.revealed = bool(value)

    def set_button_label(self, value):
        self.button_label = value


class Toast(Widget):
    def __init__(self, title=None, timeout=0, **props):
        super().__init__(title=title, **props)
        self.timeout = timeout


class ToastOverlay(Widget):
    def add_toast(self, toast):
        self.children.append(toast)


class Clamp(Widget):
    pass


class AlertDialog(Widget):
    def __init__(self, heading=None, body=None, **props):
        super().__init__(heading=heading, body=body, **props)
        self.heading = heading
        self.body = body
        self.responses: list[tuple[str, str]] = []
        self.appearances: dict[str, object] = {}
        self.default_response = None
        self.close_response = None

    def add_response(self, response_id, label):
        self.responses.append((response_id, label))

    def set_response_appearance(self, response_id, appearance):
        self.appearances[response_id] = appearance

    def set_default_response(self, response_id):
        self.default_response = response_id

    def set_close_response(self, response_id):
        self.close_response = response_id

    def present(self, parent=None):
        self.presented = True
        self.parent = parent
        DIALOGS.append(self)

    def respond(self, response_id):
        self.emit("response", response_id)


class MessageDialog(AlertDialog):
    def present(self, parent=None):
        self.presented = True
        self.parent = parent or getattr(self, "transient_for", None)
        DIALOGS.append(self)


class AboutWindow(Window):
    def __init__(self, **fields):
        super().__init__(**fields)
        self.fields = dict(fields)


class AboutDialog(Widget):
    def __init__(self, **fields):
        super().__init__(**fields)
        self.fields = dict(fields)


class StyleManager:
    def __init__(self):
        self.scheme = None

    @classmethod
    def get_default(cls):
        return STYLE_MANAGER

    def set_color_scheme(self, scheme):
        self.scheme = scheme


class Action:
    def __init__(self, name, _param=None):
        self.name = name
        self._handlers: dict[str, list] = {}

    @classmethod
    def new(cls, name, param=None):
        return cls(name, param)

    def connect(self, signal, callback):
        self._handlers.setdefault(signal, []).append(callback)

    def activate(self, *args):
        for callback in self._handlers.get("activate", []):
            callback(self, None)


class AppBase(Widget):
    def __init__(self, application_id=None, flags=None, **props):
        super().__init__(**props)
        self.application_id = application_id
        self.flags = flags
        self.held = 0
        self.quit_called = False
        self.notifications: list[tuple[str, object]] = []
        self.accels: dict[str, list[str]] = {}

    def hold(self):
        self.held += 1

    def release(self):
        self.held = max(0, self.held - 1)

    def hold_in_background(self):
        self.hold()

    def release_background(self):
        self.release()

    def quit_app(self):
        self.quit_called = True

    def quit(self):
        self.quit_called = True

    def set_accels_for_action(self, action, accels):
        self.accels[action] = list(accels)

    def send_notification(self, notification_id, notification):
        self.notifications.append((notification_id, notification))


class Notification:
    def __init__(self, title):
        self.title = title
        self.body = None

    @classmethod
    def new(cls, title):
        return cls(title)

    def set_body(self, body):
        self.body = body


class Menu:
    def __init__(self, **props):
        super().__init__(**props)
        self.items: list[tuple[str, str]] = []

    def append(self, label, action=None):
        self.items.append((label, action or ""))


class Texture:
    def __init__(self, data):
        self.data = data

    @classmethod
    def new_from_bytes(cls, data):
        return cls(data)


class Clipboard:
    def __init__(self):
        self.text = ""

    def set(self, text):
        self.text = text


class Display:
    def __init__(self):
        self.clipboard = Clipboard()

    def get_clipboard(self):
        return self.clipboard


DISPLAY = Display()
STYLE_MANAGER = StyleManager()
APPLICATION = AppBase()

DEFAULT_ICONS = {
    "object-select-symbolic",
    "emblem-synchronizing-symbolic",
    "view-refresh-symbolic",
    "network-offline-symbolic",
    "network-error-symbolic",
    "dialog-error-symbolic",
    "dialog-information-symbolic",
    "avatar-default-symbolic",
    "preferences-system-symbolic",
    "emblem-system-symbolic",
    "go-up-symbolic",
    "go-down-symbolic",
    "document-edit-symbolic",
    "user-trash-symbolic",
    "open-menu-symbolic",
}
ICON_THEME = IconTheme()


def _build_gi() -> None:
    adw = types.ModuleType("gi.repository.Adw")
    gtk = types.ModuleType("gi.repository.Gtk")
    gdk = types.ModuleType("gi.repository.Gdk")
    gio = types.ModuleType("gi.repository.Gio")
    glib = types.ModuleType("gi.repository.GLib")

    adw.ApplicationWindow = ApplicationWindow
    adw.Application = AppBase
    adw.ActionRow = Row
    adw.EntryRow = EntryRow
    adw.PasswordEntryRow = PasswordEntryRow
    adw.SwitchRow = SwitchRow
    adw.ComboRow = ComboRow
    adw.SpinRow = SpinRow
    adw.ExpanderRow = ExpanderRow
    adw.PreferencesGroup = PreferencesGroup
    adw.PreferencesPage = PreferencesPage
    adw.PreferencesWindow = PreferencesWindow
    adw.Window = AdwWindow
    adw.HeaderBar = HeaderBar
    adw.WindowTitle = WindowTitle
    adw.ToolbarView = ToolbarView
    adw.Banner = Banner
    adw.ToastOverlay = ToastOverlay
    adw.Toast = Toast
    adw.Clamp = Clamp
    adw.AlertDialog = AlertDialog
    adw.MessageDialog = MessageDialog
    adw.AboutWindow = AboutWindow
    adw.AboutDialog = AboutDialog
    adw.StyleManager = StyleManager
    adw.ColorScheme = types.SimpleNamespace(DEFAULT=0, FORCE_LIGHT=1, FORCE_DARK=2)
    adw.ResponseAppearance = types.SimpleNamespace(SUGGESTED=1, DESTRUCTIVE=2)

    gtk.Window = Window
    gtk.Box = Box
    gtk.Label = Label
    gtk.Image = Image
    gtk.Button = Button
    gtk.Entry = Entry
    gtk.Picture = Picture
    gtk.ScrolledWindow = Scroll
    gtk.MenuButton = MenuButton
    gtk.StringList = StringList
    gtk.IconTheme = IconTheme
    gtk.EventControllerFocus = EventControllerFocus
    gtk.Orientation = types.SimpleNamespace(VERTICAL=0, HORIZONTAL=1)
    gtk.Align = types.SimpleNamespace(START=0, CENTER=1, FILL=2)
    gtk.PolicyType = types.SimpleNamespace(NEVER=0, AUTOMATIC=1)
    gtk.ContentFit = types.SimpleNamespace(CONTAIN=0, SCALE_DOWN=1)
    gtk.License = types.SimpleNamespace(CUSTOM=2, MIT_X11=0)
    gtk.AccessibleProperty = types.SimpleNamespace(LABEL=0)

    gdk.Texture = Texture
    gdk.Display = types.SimpleNamespace(get_default=lambda: DISPLAY)

    gio.SimpleAction = Action
    gio.Menu = Menu
    gio.Notification = Notification
    gio.ApplicationFlags = types.SimpleNamespace(DEFAULT_FLAGS=0)

    def idle_add(fn, *args):
        IDLE_QUEUE.put((fn, args))
        return IDLE_QUEUE.qsize()

    glib.idle_add = idle_add
    glib.timeout_add_seconds = lambda *_a, **_k: 1
    glib.timeout_add = lambda *_a, **_k: 1
    glib.source_remove = lambda _ident: True
    glib.Bytes = types.SimpleNamespace(new=lambda data: data)

    repository = types.ModuleType("gi.repository")
    for module in (adw, gtk, gdk, gio, glib):
        setattr(repository, module.__name__.split(".")[-1], module)

    gi = types.ModuleType("gi")
    gi.repository = repository
    gi.require_version = lambda *_a, **_k: None
    sys.modules["gi"] = gi
    sys.modules["gi.repository"] = repository


_build_gi()

from snnuautologin_desktop import app as app_module  # noqa: E402
from snnuautologin_desktop import (  # noqa: E402
    client,
    dialogs,
    presentation,
    strings as S,
    window,
)
from snnuautologin_desktop.demo import DEMO_STATES, DemoAgent  # noqa: E402


# ---------------------------------------------------------------- 辅助


def _reset() -> None:
    DIALOGS.clear()
    DISPLAY.clipboard.text = ""
    APPLICATION.notifications.clear()
    APPLICATION.held = 0
    APPLICATION.quit_called = False
    APPLICATION.accels.clear()


def _wait(win, seconds: float = 5.0) -> None:
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        pump_idle()
        worker = getattr(win, "_worker", None)
        if worker is None or worker.active == 0:
            pump_idle()
            worker = getattr(win, "_worker", None)
            if worker is None or worker.active == 0:
                return
        time.sleep(0.002)
    raise AssertionError("后台任务没有结束")


def _make_window(state: str = "connected", ui_prefs: dict | None = None):
    _reset()
    win = window.MainWindow(
        application=APPLICATION,
        demo=True,
        demo_state=state,
        ui_prefs=ui_prefs,
    )
    _wait(win)
    return win


def _record_commands(win) -> list[str]:
    commands: list[str] = []
    original = win._transport

    def wrapped(request: dict) -> dict:
        commands.append(str(request.get("command") or ""))
        return original(request)

    win._transport = wrapped
    return commands


def _find_child(widget, predicate):
    for child in getattr(widget, "children", []):
        if predicate(child):
            return child
    return None


def _button_by_label(widget, label: str):
    return _find_child(widget, lambda c: getattr(c, "label", None) == label)


def _toast_titles(win) -> list[str]:
    return [
        str(getattr(child, "title", ""))
        for child in win._toast_overlay.children
        if isinstance(child, Toast)
    ]


# ---------------------------------------------------------------- 纯逻辑测试


def test_status_mapping_matches_windows_copy() -> None:
    settings = {"autoReconnect": True}
    online = presentation.describe_status(
        {"state": "Online", "detail": "认证成功", "canAuthenticate": True}, settings
    )
    assert online.title == S.Status.connected
    assert online.detail == S.Status.connected_auto
    assert online.action_label == S.Status.action_relogin
    assert online.icon and all(name.endswith("-symbolic") for name in online.icon)

    manual = presentation.describe_status({"state": "Online"}, {"autoReconnect": False})
    assert manual.detail == S.Status.connected_manual

    connecting = presentation.describe_status({"state": "Connecting"}, settings)
    assert connecting.title == S.Status.authenticating
    assert connecting.detail == S.Status.submitting
    assert connecting.action_label == S.Status.action_authenticating
    assert connecting.busy and not connecting.enabled

    captcha = presentation.describe_status({"state": "CaptchaRequired"}, settings)
    assert captcha.title == S.Status.authenticating
    assert captcha.detail == S.Status.captcha_required

    offline = presentation.describe_status({"state": "Offline", "detail": "未认证"}, settings)
    assert offline.title == S.Status.offline
    assert offline.detail == S.Status.offline_hint
    assert offline.action_label == S.Status.action_connect

    portal = presentation.describe_status(
        {"state": "Offline", "detail": "连接认证门户 Portal 超时"}, settings
    )
    assert portal.title == S.Status.portal_down
    assert portal.detail == S.Status.portal_down_hint
    assert portal.action_label == S.Status.action_recheck
    assert portal.enabled

    failed_portal = presentation.describe_status(
        {"state": "Failed", "detail": "Portal 超时"}, settings
    )
    assert failed_portal.kind == presentation.KIND_PORTAL_DOWN

    failed = presentation.describe_status({"state": "Failed", "detail": ""}, settings)
    assert failed.title == S.Status.failed
    assert failed.detail == S.Status.failed_fallback

    failed_detail = presentation.describe_status(
        {"state": "Failed", "detail": "账号或密码不正确"}, settings
    )
    assert failed_detail.detail == "账号或密码不正确"

    idle = presentation.describe_status(None, settings)
    assert idle.title == S.Status.idle and idle.detail == S.Status.idle_hint

    checking = presentation.describe_status({"state": "Checking"}, settings)
    assert checking.title == S.Status.checking
    assert checking.detail == S.Status.checking_hint


def test_demo_agent_covers_all_states_and_commands() -> None:
    expected_states = {
        "connected": "Online",
        "connecting": "Connecting",
        "offline": "Offline",
        "portal-down": "Offline",
        "failed": "Failed",
        "captcha": "CaptchaRequired",
    }
    assert set(DEMO_STATES) == set(expected_states)
    for name, conn_state in expected_states.items():
        agent = DemoAgent(name)
        status = agent.status()
        assert status["state"] == conn_state, (name, status["state"])
        assert status["awaitingCaptcha"] is (name == "captcha")
        reply = agent.dispatch({"command": "settings"})
        assert reply["success"] and isinstance(reply["settings"], dict)

    agent = DemoAgent("connected")
    old_version = str(agent.version)
    response = agent.dispatch(
        {"command": "save-settings", "settings": agent.settings, "settingsVersion": "stale"}
    )
    assert response["success"] is False
    assert "重新加载" in response["message"]
    ok = agent.dispatch(
        {
            "command": "save-settings",
            "settings": agent.settings,
            "settingsVersion": old_version,
        }
    )
    assert ok["success"] and agent.version != old_version

    agent = DemoAgent("offline")
    login = agent.dispatch({"command": "login"})
    assert login["success"] and login["status"]["state"] == "Online"

    agent = DemoAgent("captcha")
    captcha = agent.dispatch({"command": "captcha"})
    assert captcha["captcha"]
    submitted = agent.dispatch({"command": "captcha-submit", "code": "abcd"})
    assert submitted["success"] and submitted["status"]["state"] == "Online"

    agent = DemoAgent("connected")
    offline = agent.dispatch({"command": "device-offline", "device": "missing"})
    assert offline["success"] is False
    removed = agent.dispatch({"command": "device-offline", "device": "tok-1"})
    assert removed["success"] and len(removed["devices"]) == 2
    assert agent.dispatch({"command": "nope"})["success"] is False
    assert agent.dispatch({"command": "disconnect"})["status"]["state"] == "Offline"


# ---------------------------------------------------------------- 主窗口测试


def test_main_window_renders_online_state() -> None:
    win = _make_window("connected")
    assert win._title_label.get_label() == S.Status.connected
    assert win._detail_label.get_label() == S.Status.connected_auto
    assert win._primary_button.get_label() == S.Status.action_relogin
    assert win._primary_button.get_sensitive() is True
    assert win._status_icon.has_css_class("success")
    assert win._status_icon.icon_name == "object-select-symbolic"
    assert win._status_icon.accessible
    assert win._primary_button.accessible == [
        S.Main.primary_button_accessible(S.Status.action_relogin)
    ]

    assert win._row_account.visible and win._row_account.subtitle == "demo-user"
    assert win._row_outlet.visible and win._row_outlet.subtitle == "中国移动"
    # 后端没有 IP / 时长字段，有值才显示
    assert win._row_ip.visible is False and win._row_duration.visible is False
    assert win._info_group.visible is True

    assert win._row_q_account.subtitle == "demo-user"
    assert win._combo_operator.get_selected() == 1
    assert win._switch_autostart.get_active() is True
    assert win._switch_reconnect.get_active() is True
    assert win._captcha_group.get_visible() is False
    assert win._devices_expander.get_expanded() is False
    assert win._events_expander.get_expanded() is False
    assert win._events_expander.subtitle == S.Events.count(0)
    assert win._menu_button.menu_model.items == [
        (S.Main.menu_settings, "win.settings"),
        (S.Main.menu_about, "win.about"),
        (S.Main.menu_quit, "win.quit"),
    ]
    assert APPLICATION.accels["win.settings"] == ["<Control>comma"]
    assert APPLICATION.accels["win.quit"] == ["<Control>q"]
    assert APPLICATION.accels["win.primary"] == ["<Control>r"]


def test_status_transitions_record_events_and_notify() -> None:
    win = _make_window("connected", ui_prefs={"notifications": True})
    assert win._events == []
    assert APPLICATION.notifications == []

    win._demo_agent.state_name = "offline"
    win.refresh_status()
    _wait(win)
    assert win._title_label.get_label() == S.Status.offline
    assert win._events[0]["text"] == S.Events.offline
    assert win._events_expander.subtitle == S.Events.count(1)
    assert APPLICATION.notifications[-1][1].title == S.Notifications.offline_title

    win._demo_agent.state_name = "connected"
    win.refresh_status()
    _wait(win)
    assert win._events[0]["text"] == S.Events.connected
    assert APPLICATION.notifications[-1][1].title == S.Notifications.reconnected_title

    win._demo_agent.state_name = "failed"
    win.refresh_status()
    _wait(win)
    assert win._title_label.get_label() == S.Status.failed
    assert win._events[0]["text"] == "账号或密码不正确"
    assert APPLICATION.notifications[-1][1].title == S.Notifications.failed_title
    event_count = len(win._events)

    # 同一状态重复轮询不重复记事件
    win.refresh_status()
    _wait(win)
    assert len(win._events) == event_count

    # 连接中（认证中）是过渡态，不记成失败/成功
    win._demo_agent.state_name = "captcha"
    win.refresh_status()
    _wait(win)
    assert win._title_label.get_label() == S.Status.authenticating
    assert win._events[0]["text"] == S.Events.authenticating

    # 关闭通知偏好后不再发系统通知
    _reset()
    silent = _make_window("connected", ui_prefs={"notifications": False})
    silent._demo_agent.state_name = "offline"
    silent.refresh_status()
    _wait(silent)
    assert silent._events, "本地事件仍要记录"
    assert APPLICATION.notifications == []


def test_events_copy_and_clear() -> None:
    win = _make_window("connected", ui_prefs={"notifications": False})
    win._demo_agent.state_name = "offline"
    win.refresh_status()
    _wait(win)
    win._copy_events()
    assert S.Events.offline in DISPLAY.clipboard.text
    assert S.Events.copied in _toast_titles(win)

    win._clear_events()
    assert win._events == []
    assert win._events_expander.subtitle == S.Events.count(0)
    assert win._event_rows and win._event_rows[0].title == S.Events.empty
    assert S.Events.cleared in _toast_titles(win)


def test_captcha_card_loads_and_submits() -> None:
    win = _make_window("captcha")
    assert win._title_label.get_label() == S.Status.authenticating
    assert win._detail_label.get_label() == S.Status.captcha_required
    assert win._primary_button.get_label() == S.Status.action_connect
    assert win._primary_button.get_sensitive() is False
    assert win._captcha_group.get_visible() is True
    assert win._captcha_texture is not None
    assert win._captcha_picture.get_paintable() is not None

    win._captcha_entry.set_text("")
    win.submit_captcha()
    assert S.Captcha.empty_code in _toast_titles(win)

    win._captcha_entry.set_text("abcd")
    win.submit_captcha()
    _wait(win)
    assert win._demo_agent.state_name == "connected"
    assert win._title_label.get_label() == S.Status.connected
    assert win._captcha_group.get_visible() is False
    assert win._captcha_texture is None


def test_primary_button_connects_and_validates_account() -> None:
    win = _make_window("offline")
    assert win._title_label.get_label() == S.Status.offline
    assert win._primary_button.get_label() == S.Status.action_connect
    win._primary_button.emit("clicked")
    _wait(win)
    assert win._demo_agent.state_name == "connected"
    assert win._title_label.get_label() == S.Status.connected

    win = _make_window("offline")
    win._demo_agent.state_name = "offline"
    win._demo_agent.settings["account"] = ""
    win._settings["account"] = ""
    win.refresh_status()
    _wait(win)
    win._primary_button.emit("clicked")
    _wait(win)
    assert win._demo_agent.state_name == "offline"
    assert S.Main.invalid_account in _toast_titles(win)


def test_operator_switch_confirmation_paths() -> None:
    win = _make_window("connected")
    commands = _record_commands(win)
    win._combo_operator.set_selected(0)  # 中国移动 -> 校园网直连
    assert len(DIALOGS) == 1
    dialog = DIALOGS[-1]
    assert dialog.heading == S.Main.switch_operator_title.format(name="校园网直连")
    assert dialog.appearances.get("confirm") == 1  # ResponseAppearance.SUGGESTED
    assert win._demo_agent.settings["operator"] == "Mobile", "点确认前不能保存"
    dialog.respond("confirm")
    _wait(win)
    assert win._demo_agent.settings["operator"] == "Campus"
    assert win._settings["operator"] == "Campus"
    assert win._combo_operator.get_selected() == 0
    assert "save-settings" in commands
    assert "disconnect" in commands and "login" in commands
    assert win._demo_agent.state_name == "connected"

    win = _make_window("connected")
    commands = _record_commands(win)
    win._combo_operator.set_selected(0)
    DIALOGS[-1].respond("cancel")  # 以后再说：只保存出口，不立刻重连
    _wait(win)
    assert win._demo_agent.settings["operator"] == "Campus"
    assert "save-settings" in commands
    assert "disconnect" not in commands and "login" not in commands
    assert win._demo_agent.state_name == "connected"

    win = _make_window("offline")
    win._combo_operator.set_selected(0)
    assert DIALOGS == [], "离线时切换出口不需要确认"
    _wait(win)
    assert win._demo_agent.settings["operator"] == "Campus"
    assert win._demo_agent.state_name == "offline"


def test_quick_switches_save_settings() -> None:
    win = _make_window("connected")
    commands = _record_commands(win)

    win._switch_autostart.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["autoStart"] is False
    assert S.Main.settings_saved in _toast_titles(win)

    win._switch_reconnect.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["autoReconnect"] is False
    # Online 状态的说明随 autoReconnect 变化
    assert win._detail_label.get_label() == S.Status.connected_manual
    assert commands.count("save-settings") == 2


def test_disconnect_requires_confirmation() -> None:
    win = _make_window("connected")
    win.request_disconnect()
    assert win._demo_agent.state_name == "connected"
    dialog = DIALOGS[-1]
    assert dialog.heading == S.Main.disconnect_confirm_title
    assert dialog.appearances.get("confirm") == 2  # DESTRUCTIVE
    dialog.respond("confirm")
    _wait(win)
    assert win._demo_agent.state_name == "offline"
    assert win._title_label.get_label() == S.Status.offline
    assert S.Demo.disconnected in _toast_titles(win)


def test_devices_expander_loads_on_demand_and_offlines_device() -> None:
    win = _make_window("connected")
    assert [row.title for row in win._device_rows] == [S.Devices.empty]
    assert win._devices_expander.subtitle == S.Devices.summary_idle

    win._devices_expander.set_expanded(True)
    _wait(win)
    titles = [row.title for row in win._device_rows]
    assert titles == list(S.Demo.device_names), titles
    assert win._devices_expander.subtitle == S.Devices.summary_count(3)
    assert win._devices_expander.get_expanded() is True

    current_row = win._device_rows[1]
    assert _button_by_label(current_row, S.Devices.offline) is None
    assert _find_child(current_row, lambda c: getattr(c, "label", None) == S.Devices.this_device)
    first_row = win._device_rows[0]
    offline_button = _button_by_label(first_row, S.Devices.offline)
    assert offline_button is not None
    assert offline_button.has_css_class("destructive-action")

    offline_button.emit("clicked")
    dialog = DIALOGS[-1]
    assert dialog.heading == S.Devices.offline_confirm_title
    assert S.Demo.device_names[0] in dialog.body
    dialog.respond("confirm")
    _wait(win)
    assert len(win._demo_agent.devices) == 2
    assert [row.title for row in win._device_rows] == [
        S.Demo.device_names[1],
        S.Demo.device_names[2],
    ]
    assert win._devices_expander.subtitle == S.Devices.summary_count(2)
    assert S.Demo.device_offline in _toast_titles(win)

    # 刷新失败时保留列表并显示可重试的提示
    original = win._transport

    def failing(request: dict) -> dict:
        if request.get("command") == "devices":
            return {"success": False, "message": S.Demo.device_offline_failed}
        return original(request)

    win._transport = failing
    win._on_refresh_devices()
    _wait(win)
    assert win._devices_expander.subtitle == S.Devices.summary_failed
    assert _button_by_label(win._device_rows[0], S.Devices.retry) is not None
    assert len(win._devices) == 2


def test_close_request_background_and_quit() -> None:
    win = _make_window("connected")
    win._settings["minimizeToTray"] = True
    prevented = win.emit("close-request")
    assert prevented is True
    assert win.visible is False
    assert APPLICATION.held >= 1
    assert APPLICATION.notifications[-1][1].title == S.Notifications.background_title

    win.show_main()
    assert win.visible is True
    assert APPLICATION.held == 0

    win._settings["minimizeToTray"] = False
    prevented = win.emit("close-request")
    assert prevented is False
    assert win._allow_close is True

    win2 = _make_window("connected")
    win2.quit_app()
    assert APPLICATION.quit_called is True
    assert win2._allow_close is True


def test_about_uses_polyform_and_credits_fluent_icons() -> None:
    win = _make_window("connected")
    about_window = win.show_about(force_window=True)
    assert isinstance(about_window, AboutWindow)
    fields = about_window.fields
    assert fields["application_name"] == S.App.name
    assert fields["application_icon"] == S.APP_ID
    assert fields["license"] == S.About.license_name
    assert fields["license_type"] == 2  # Gtk.License.CUSTOM
    assert "PolyForm Noncommercial 1.0 + NO CLAUDE" in fields["comments"]
    assert "Fluent" in fields["comments"]

    about_dialog = win.show_about()
    assert isinstance(about_dialog, AboutDialog)
    assert about_dialog.fields["license"] == S.About.license_name
    assert about_dialog.fields["application_icon"] == S.APP_ID


# ---------------------------------------------------------------- 设置窗口测试


def _open_settings(win, tab: str = "account"):
    win.open_settings(tab)
    pump_idle()
    return win._settings_window


def test_settings_window_pages_and_initial_sync() -> None:
    win = _make_window("connected")
    sw = _open_settings(win, "account")
    assert sw.pages and [page.title for page in sw.pages] == [
        S.Settings.tab_account,
        S.Settings.tab_general,
        S.Settings.tab_advanced,
    ]
    assert sw.visible_page is sw._page_account
    assert win._settings_window is sw

    assert sw._entry_account.get_text() == "demo-user"
    assert sw._combo_operator.get_selected() == 1
    assert sw._row_credential.subtitle == S.Protocol.credential_available
    assert sw._row_keyring.visible is False

    assert sw._switch_reconnect.get_active() is True
    assert sw._switch_autostart.get_active() is True
    assert sw._switch_close.get_active() is True
    assert sw._switch_notify.get_active() is False

    assert int(sw._spin_interval.get_value()) == 8
    assert sw._switch_reauth.get_active() is False
    assert sw._spin_reauth.visible is False
    assert sw._combo_reauth_unit.visible is False
    assert int(sw._spin_reauth.get_value()) == 24

    assert sw._switch_guard.get_active() is True
    assert int(sw._spin_threshold.get_value()) == 2
    assert sw._spin_threshold.visible is True
    assert sw._row_last_check.visible is True
    assert S.Demo.last_probe_at in sw._row_last_check.subtitle

    assert sw._entry_probe_campus.get_text() == "202.117.144.205"
    assert sw._entry_probe_external.get_text() == "www.baidu.com"
    assert int(sw._spin_probe_timeout.get_value()) == 3
    assert sw._row_probe_entry.title == S.Settings.current_entry(8603)
    assert "SNNU" in sw._row_probe_entry.subtitle

    assert sw._row_rules_current.subtitle == "无线 · SNNU"
    titles = [row.title for row in sw._rule_rows]
    assert titles == ["有线", "无线（指定 SSID）", "无线（任意 SSID）"], titles
    assert "SNNU" in sw._rule_rows[1].subtitle
    assert "中国移动" in sw._rule_rows[1].subtitle
    assert _find_child(sw._rule_rows[1], lambda c: getattr(c, "label", None) == S.Rules.in_use)
    assert S.Rules.disabled in sw._rule_rows[2].subtitle
    assert sw._rules_add_button.get_sensitive() is True

    sw.show_tab("general")
    assert sw.visible_page is sw._page_general
    sw.show_tab("rules")
    assert sw.visible_page is sw._page_advanced


def test_settings_window_syncs_keyring_hint_and_status() -> None:
    win = _make_window("connected")
    sw = _open_settings(win)
    win._status["credentialStatus"] = "未配置密码或密钥环不可用／尚未解锁"
    sw._sync_from_parent()
    assert sw._row_keyring.visible is True
    assert sw._row_credential.subtitle == "未配置密码或密钥环不可用／尚未解锁"
    win._status["credentialStatus"] = S.Protocol.credential_available
    sw._sync_from_parent()
    assert sw._row_keyring.visible is False


def test_settings_window_switches_save_immediately() -> None:
    win = _make_window("connected")
    sw = _open_settings(win)

    sw._switch_reconnect.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["autoReconnect"] is False
    # 主窗口快捷设置同步
    assert win._switch_reconnect.get_active() is False

    sw._switch_autostart.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["autoStart"] is False
    assert win._switch_autostart.get_active() is False

    sw._switch_close.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["minimizeToTray"] is False

    sw._switch_notify.set_active(True)
    _wait(win)
    assert win.notifications_enabled() is True
    assert S.Main.settings_saved in _toast_titles(win)
    sw._switch_notify.set_active(False)
    assert win.notifications_enabled() is False

    sw._switch_guard.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardEnabled"] is False
    assert sw._spin_threshold.visible is False
    assert sw._row_last_check.visible is False

    sw._switch_guard.set_active(True)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardEnabled"] is True
    assert sw._spin_threshold.visible is True


def test_settings_window_advanced_values_save() -> None:
    win = _make_window("connected")
    sw = _open_settings(win, "advanced")

    sw._spin_interval.set_value(15)
    _wait(win)
    assert win._demo_agent.settings["checkIntervalSeconds"] == 15
    assert "15" in sw._spin_interval.subtitle

    sw._switch_reauth.set_active(True)
    _wait(win)
    assert win._demo_agent.settings["reauthenticateIntervalHours"] == 24
    assert sw._spin_reauth.visible is True
    assert sw._combo_reauth_unit.visible is True
    assert sw._combo_reauth_unit.get_selected() == 1  # 24 小时显示为 1 天
    assert int(sw._spin_reauth.get_value()) == 1

    sw._combo_reauth_unit.set_selected(0)  # 切回小时：1 天 -> 24 小时
    _wait(win)
    assert sw._last_unit_index == 0
    assert int(sw._spin_reauth.get_value()) == 24
    assert win._demo_agent.settings["reauthenticateIntervalHours"] == 24

    sw._spin_reauth.set_value(12)
    _wait(win)
    assert win._demo_agent.settings["reauthenticateIntervalHours"] == 12

    sw._switch_reauth.set_active(False)
    _wait(win)
    assert win._demo_agent.settings["reauthenticateIntervalHours"] == 0
    assert sw._spin_reauth.visible is False

    sw._spin_threshold.set_value(4)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardThreshold"] == 4

    sw._spin_probe_timeout.set_value(5)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardProbeTimeoutSeconds"] == 5

    sw._entry_probe_campus.set_text("10.0.0.1")
    sw._commit_probe_entry("deviceGuardProbeTarget", sw._entry_probe_campus)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardProbeTarget"] == "10.0.0.1"

    sw._entry_probe_external.set_text("example.com")
    sw._commit_probe_entry("deviceGuardExternalProbeTarget", sw._entry_probe_external)
    _wait(win)
    assert win._demo_agent.settings["deviceGuardExternalProbeTarget"] == "example.com"


def test_settings_window_check_now_and_password() -> None:
    win = _make_window("connected")
    sw = _open_settings(win)
    check_button = _button_by_label(sw._row_last_check, S.Settings.check_now)
    assert check_button is not None
    check_button.emit("clicked")
    _wait(win)
    assert sw._row_last_check.subtitle == S.Demo.probe_detail
    assert S.Demo.probe_detail in _toast_titles(win)

    sw._entry_password.set_text("secret-value")
    sw._commit_password()
    _wait(win)
    assert sw._entry_password.get_text() == ""
    assert S.Demo.password_saved in _toast_titles(win)

    # 账号输入在回车/失焦时提交
    sw._entry_account.set_text("demo-updated")
    sw._commit_account()
    _wait(win)
    assert win._demo_agent.settings["account"] == "demo-updated"
    assert win._row_q_account.subtitle == "demo-updated"
    assert sw._entry_account.get_text() == "demo-updated"


def test_settings_window_rules_edit_add_delete_move() -> None:
    win = _make_window("connected")
    sw = _open_settings(win, "advanced")
    commands = _record_commands(win)

    sw._move_rule(0, 1)
    _wait(win)
    order = [rule["matchType"] for rule in win._demo_agent.settings["connectionRules"]]
    assert order == ["WirelessSsid", "Wired", "WirelessAny"], order
    assert [row.title for row in sw._rule_rows] == [
        "无线（指定 SSID）",
        "有线",
        "无线（任意 SSID）",
    ]

    sw._move_rule(0, -1)  # 已经在最上面，忽略
    _wait(win)
    assert [rule["matchType"] for rule in win._demo_agent.settings["connectionRules"]] == order

    sw._confirm_delete_rule(2)
    assert win._demo_agent.settings["connectionRules"][2]["matchType"] == "WirelessAny"
    DIALOGS[-1].respond("confirm")
    _wait(win)
    assert len(win._demo_agent.settings["connectionRules"]) == 2
    assert len(sw._rule_rows) == 2
    assert S.Rules.deleted in _toast_titles(win)

    sw._add_rule()
    editor = sw._rule_editor
    assert editor is not None
    # 指定 SSID 但名称为空：编辑器内提示，不提交
    editor._combo_type.set_selected(2)
    assert editor._entry_ssid.visible is True
    editor._entry_ssid.set_text("")
    editor._entry_account.set_text("new-user")
    editor._submit()
    assert editor.closed is False
    assert editor._error_label.visible is True
    assert editor._error_label.label == S.Rules.ssid_required
    assert len(win._demo_agent.settings["connectionRules"]) == 2

    editor._entry_ssid.set_text("NEW-WIFI")
    editor._entry_account.set_text("")
    editor._submit()
    assert editor._error_label.label == S.Rules.account_required

    editor._entry_account.set_text("new-user")
    editor._entry_password.set_text("new-pass")
    editor._combo_operator.set_selected(1)
    editor._switch_enabled.set_active(True)
    editor._submit()
    assert editor.closed is True
    assert sw._rule_editor is None
    _wait(win)
    rules = win._demo_agent.settings["connectionRules"]
    assert len(rules) == 3
    added = rules[-1]
    assert added["matchType"] == "WirelessSsid"
    assert added["ssid"] == "NEW-WIFI"
    assert added["account"] == "new-user"
    assert added["operator"] == "Mobile"
    assert added["enabled"] is True
    assert added["id"]
    assert "password" in commands
    assert S.Demo.password_saved in _toast_titles(win)
    assert sw._rule_rows[-1].title == "无线（指定 SSID）"


def test_settings_window_closes_and_unregisters_listener() -> None:
    win = _make_window("connected")
    sw = _open_settings(win)
    assert sw._listener in win._settings_listeners
    sw.close()
    assert sw.closed is True
    assert sw._listener not in win._settings_listeners
    assert win._settings_window is None


# ---------------------------------------------------------------- 应用入口测试


def test_application_page_mapping_and_single_instance() -> None:
    _reset()
    app = app_module.Application(demo=True, page="rules", demo_state="connected")
    app.do_activate()
    _wait(app._window)
    assert app._window is not None
    settings_window = app._window._settings_window
    assert settings_window is not None
    assert settings_window.visible_page is settings_window._page_advanced

    first = app._window
    first.enter_background()
    assert first.visible is False
    app.do_activate()
    assert app._window is first
    assert first.visible is True
    assert app._background_held is False

    _reset()
    app2 = app_module.Application(demo=True, page="devices")
    app2.do_activate()
    _wait(app2._window)
    assert app2._window._devices_expander.get_expanded() is True
    assert [row.title for row in app2._window._device_rows] == list(S.Demo.device_names)

    _reset()
    app3 = app_module.Application(demo=True, demo_tab="general")
    app3.do_activate()
    _wait(app3._window)
    assert app3._window._settings_window.visible_page is app3._window._settings_window._page_general

    _reset()
    app4 = app_module.Application(demo=True, demo_about=True)
    app4.do_activate()
    _wait(app4._window)
    assert isinstance(app4._about_window, AboutWindow)
    assert app4._about_window.presented is True

    _reset()
    app5 = app_module.Application(demo=True, color_scheme="dark")
    app5.do_activate()
    _wait(app5._window)
    assert STYLE_MANAGER.scheme == 2  # FORCE_DARK
    assert Window.default_icon_name == S.APP_ID


def main() -> int:
    tests = [(name, value) for name, value in sorted(globals().items()) if name.startswith("test_")]
    failures = 0
    for name, test in tests:
        try:
            test()
        except AssertionError as exc:
            failures += 1
            print(f"FAIL {name}: {exc}")
        except Exception as exc:  # noqa: BLE001
            import traceback

            failures += 1
            print(f"ERROR {name}: {type(exc).__name__}: {exc}")
            traceback.print_exc()
        else:
            print(f"ok   {name}")
    print(f"\n{len(tests) - failures}/{len(tests)} 通过")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
