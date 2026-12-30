"""设置窗口：账号 / 通用 / 高级三页，以及连接规则编辑窗口。

窗口本身用 `Adw.PreferencesWindow`（libadwaita 1.0 起就有；不用 1.5 才有的
`Adw.PreferencesDialog`）。改动即时保存：开关和下拉框变更就提交，文本项在
回车（apply）或失焦时提交。与主窗口的同步靠主窗口的 settings listener。
"""

from __future__ import annotations

import copy
import time
import uuid
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")

from gi.repository import Adw, Gtk  # noqa: E402

from . import dialogs, icons  # noqa: E402
from . import strings as S  # noqa: E402
from .presentation import network_summary  # noqa: E402

MAX_RULES = 20
REAUTH_DEFAULT_HOURS = 24


def _int(value: Any, fallback: int) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return fallback


def _safe_connect(widget: Any, signal: str, callback: Callable[..., None]) -> None:
    try:
        widget.connect(signal, callback)
    except (TypeError, AttributeError):
        pass


def _connect_focus_commit(widget: Any, callback: Callable[[], None]) -> None:
    try:
        controller = Gtk.EventControllerFocus()
        controller.connect("leave", lambda *_: callback())
        widget.add_controller(controller)
    except Exception:
        pass


def _has_focus(widget: Any) -> bool:
    try:
        flags = widget.get_state_flags()
        if hasattr(Gtk, "StateFlags") and hasattr(Gtk.StateFlags, "FOCUS_WITHIN"):
            if bool(flags & Gtk.StateFlags.FOCUS_WITHIN):
                return True
        return bool(widget.has_focus())
    except Exception:
        return False


class SettingsWindow(Adw.PreferencesWindow):
    def __init__(self, parent: Any, tab: str = "account") -> None:
        super().__init__(
            title=S.Settings.title,
            transient_for=parent,
            modal=False,
            default_width=560,
            default_height=680,
        )
        self._parent = parent
        self._syncing = False
        self._closed = False
        self._rules_snapshot: Any = None
        self._rule_rows: list[Any] = []
        self._rule_editor: Any = None
        self._last_unit_index = 0

        self._listener = self._on_parent_changed
        if hasattr(parent, "add_settings_listener"):
            parent.add_settings_listener(self._listener)

        self._page_account = self._build_account_page()
        self._page_general = self._build_general_page()
        self._page_advanced = self._build_advanced_page()
        for page in (self._page_account, self._page_general, self._page_advanced):
            self.add(page)
        self.connect("close-request", self._on_close)
        self._sync_from_parent()
        self.show_tab(tab)

    # ---------------------------------------------------------------- 通用

    def show_tab(self, tab: str) -> None:
        mapping = {
            "account": self._page_account,
            "settings": self._page_account,
            "general": self._page_general,
            "advanced": self._page_advanced,
            "rules": self._page_advanced,
        }
        page = mapping.get(tab or "account", self._page_account)
        setter = getattr(self, "set_visible_page", None)
        if setter is not None:
            try:
                setter(page)
            except Exception:
                pass

    def _toast(self, message: str) -> None:
        if message and hasattr(self._parent, "_toast"):
            self._parent._toast(message)

    def _banner(self, message: str) -> None:
        if message and hasattr(self._parent, "_show_banner"):
            self._parent._show_banner(message)

    def _reload(self) -> None:
        reload = getattr(self._parent, "reload_settings", None)
        if reload is not None:
            reload(announce=True)
        elif hasattr(self._parent, "_reload_settings"):
            self._parent._reload_settings(announce=True)

    def _on_close(self, *_args: Any) -> bool:
        self._closed = True
        if hasattr(self._parent, "remove_settings_listener"):
            self._parent.remove_settings_listener(self._listener)
        return False

    def _on_parent_changed(self) -> None:
        if self._closed:
            return
        self._sync_from_parent()

    # ---------------------------------------------------------------- 账号页

    def _build_account_page(self) -> Any:
        page = Adw.PreferencesPage(
            title=S.Settings.tab_account,
            icon_name=icons.pick_icon(
                self, ("avatar-default-symbolic", "system-users-symbolic", "user-info-symbolic")
            ),
        )
        group = Adw.PreferencesGroup(title=S.Settings.section_account)
        reload_button = Gtk.Button(label=S.Settings.reload)
        reload_button.set_valign(Gtk.Align.CENTER)
        reload_button.connect("clicked", lambda *_: self._reload())
        try:
            group.set_header_suffix(reload_button)
        except Exception:
            pass

        self._entry_account = Adw.EntryRow(title=S.Settings.student_id)
        _safe_connect(self._entry_account, "apply", lambda *_: self._commit_account())
        _safe_connect(self._entry_account, "entry-activated", lambda *_: self._commit_account())
        _connect_focus_commit(self._entry_account, self._commit_account)
        group.add(self._entry_account)

        self._entry_password = Adw.PasswordEntryRow(title=S.Settings.password)
        _safe_connect(self._entry_password, "apply", lambda *_: self._commit_password())
        _safe_connect(self._entry_password, "entry-activated", lambda *_: self._commit_password())
        _connect_focus_commit(self._entry_password, self._commit_password)
        group.add(self._entry_password)

        self._row_password_hint = Adw.ActionRow(
            title=S.Settings.password_hint, subtitle=S.Settings.password_local_only
        )
        group.add(self._row_password_hint)

        self._combo_operator = Adw.ComboRow(
            title=S.Settings.operator_label,
            model=Gtk.StringList.new(
                [S.Options.operator_name(name) for name in S.Options.operators]
            ),
        )
        self._combo_operator.connect("notify::selected", self._on_operator_changed)
        group.add(self._combo_operator)

        self._row_credential = Adw.ActionRow(
            title=S.Settings.credential_status, subtitle="—"
        )
        group.add(self._row_credential)

        self._row_keyring = Adw.ActionRow(title=S.Settings.keyring_unavailable)
        self._row_keyring.set_visible(False)
        group.add(self._row_keyring)

        page.add(group)
        return page

    def _commit_account(self) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        account = self._entry_account.get_text().strip()
        if account == str(settings.get("account") or "").strip():
            return

        def mutate(current: dict) -> None:
            current["account"] = account

        self._parent.submit_settings(mutate, S.Main.account_saved)

    def _commit_password(self) -> None:
        if self._syncing:
            return
        secret = self._entry_password.get_text()
        if not secret:
            return

        def finished(reply: dict) -> None:
            if self._closed:
                return
            if reply.get("success"):
                self._entry_password.set_text("")
                self._toast(reply.get("message") or S.Main.password_saved)
                refresh = getattr(self._parent, "refresh_status", None)
                if refresh is not None:
                    refresh(announce=False)
            else:
                self._banner(reply.get("message") or S.Errors.save_failed)

        self._parent.run_command(
            {"command": "password", "password": secret, "save": True}, finished
        )

    def _on_operator_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        index = self._combo_operator.get_selected()
        if 0 <= index < len(S.Options.operators):
            change = getattr(self._parent, "change_operator", None)
            if change is not None:
                change(S.Options.operators[index])

    # ---------------------------------------------------------------- 通用页

    def _build_general_page(self) -> Any:
        page = Adw.PreferencesPage(
            title=S.Settings.tab_general,
            icon_name=icons.pick_icon(
                self, ("preferences-system-symbolic", "emblem-system-symbolic")
            ),
        )
        group = Adw.PreferencesGroup(title=S.Settings.section_general)

        self._switch_reconnect = Adw.SwitchRow(title=S.Settings.auto_reconnect)
        self._switch_reconnect.connect("notify::active", self._on_reconnect_toggled)
        group.add(self._switch_reconnect)

        self._switch_unattended = Adw.SwitchRow(
            title="无人值守外网恢复", subtitle="确认外网持续不可达时受控恢复认证"
        )
        self._switch_unattended.connect("notify::active", self._on_unattended_toggled)
        group.add(self._switch_unattended)

        self._switch_maintenance = Adw.SwitchRow(title="暂停自动恢复（1小时）", subtitle="保留健康检测，到期自动恢复")
        self._switch_maintenance.connect("notify::active", self._on_maintenance_toggled)
        group.add(self._switch_maintenance)

        self._switch_autostart = Adw.SwitchRow(
            title=S.Settings.auto_start, subtitle=S.Settings.auto_start_description
        )
        self._switch_autostart.connect("notify::active", self._on_autostart_toggled)
        group.add(self._switch_autostart)

        self._switch_close = Adw.SwitchRow(
            title=S.Settings.close_background,
            subtitle=S.Settings.close_background_description,
        )
        self._switch_close.connect("notify::active", self._on_close_toggled)
        group.add(self._switch_close)

        self._switch_notify = Adw.SwitchRow(
            title=S.Settings.notifications,
            subtitle=S.Settings.notifications_description,
        )
        self._switch_notify.connect("notify::active", self._on_notify_toggled)
        group.add(self._switch_notify)

        page.add(group)
        return page

    def _save_switch(self, key: str, active: bool, done: str) -> None:
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        if bool(settings.get(key)) == bool(active):
            return

        def mutate(current: dict) -> None:
            current[key] = bool(active)

        self._parent.submit_settings(mutate, done)

    def _on_reconnect_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "autoReconnect", bool(self._switch_reconnect.get_active()), S.Main.settings_saved
        )

    def _on_unattended_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "unattendedRecoveryEnabled", bool(self._switch_unattended.get_active()), S.Main.settings_saved
        )

    def _on_maintenance_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        active = bool(self._switch_maintenance.get_active())
        until = int(time.time()) + 3600 if active else 0
        self._parent.submit_settings(lambda current: current.__setitem__("recoveryPauseUntilUnixSeconds", until), S.Main.settings_saved)

    def _on_autostart_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "autoStart", bool(self._switch_autostart.get_active()), S.Main.settings_saved
        )

    def _on_close_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "minimizeToTray", bool(self._switch_close.get_active()), S.Main.settings_saved
        )

    def _on_notify_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        active = bool(self._switch_notify.get_active())
        if hasattr(self._parent, "notifications_enabled") and (
            active == bool(self._parent.notifications_enabled())
        ):
            return
        if hasattr(self._parent, "set_notifications"):
            self._parent.set_notifications(active)
            self._toast(S.Main.settings_saved)

    # ---------------------------------------------------------------- 高级页

    def _build_advanced_page(self) -> Any:
        page = Adw.PreferencesPage(
            title=S.Settings.tab_advanced,
            icon_name=icons.pick_icon(
                self, ("emblem-system-symbolic", "applications-engineering-symbolic")
            ),
        )
        page.add(self._build_connection_group())
        page.add(self._build_guard_group())
        page.add(self._build_probe_group())
        page.add(self._build_rules_group())
        return page

    def _build_connection_group(self) -> Any:
        group = Adw.PreferencesGroup(title=S.Settings.section_connection)

        self._spin_interval = Adw.SpinRow.new_with_range(4, 120, 1)
        self._spin_interval.set_title(S.Settings.check_interval)
        self._set_digits(self._spin_interval)
        _safe_connect(self._spin_interval, "notify::value", self._on_interval_changed)
        group.add(self._spin_interval)

        self._switch_reauth = Adw.SwitchRow(
            title=S.Settings.reauth_toggle, subtitle=S.Settings.reauth_description
        )
        self._switch_reauth.connect("notify::active", self._on_reauth_toggled)
        group.add(self._switch_reauth)

        self._spin_reauth = Adw.SpinRow.new_with_range(1, 720, 1)
        self._spin_reauth.set_title(S.Settings.reauth_interval)
        self._set_digits(self._spin_reauth)
        _safe_connect(self._spin_reauth, "notify::value", self._on_reauth_value_changed)
        self._spin_reauth.set_visible(False)
        group.add(self._spin_reauth)

        self._combo_reauth_unit = Adw.ComboRow(
            title=S.Settings.reauth_interval,
            model=Gtk.StringList.new([S.Settings.unit_hour, S.Settings.unit_day]),
        )
        self._combo_reauth_unit.connect("notify::selected", self._on_reauth_unit_changed)
        self._combo_reauth_unit.set_visible(False)
        group.add(self._combo_reauth_unit)
        return group

    def _build_guard_group(self) -> Any:
        group = Adw.PreferencesGroup(title=S.Settings.section_guard)

        self._switch_guard = Adw.SwitchRow(
            title=S.Settings.guard_toggle, subtitle=S.Settings.guard_description
        )
        self._switch_guard.connect("notify::active", self._on_guard_toggled)
        group.add(self._switch_guard)

        self._spin_threshold = Adw.SpinRow.new_with_range(1, 50, 1)
        self._spin_threshold.set_title(S.Settings.guard_threshold)
        self._set_subtitle(self._spin_threshold, S.Settings.guard_threshold_description)
        self._set_digits(self._spin_threshold)
        _safe_connect(self._spin_threshold, "notify::value", self._on_threshold_changed)
        group.add(self._spin_threshold)

        self._row_last_check = Adw.ActionRow(
            title=S.Settings.last_check, subtitle=S.Settings.never_checked
        )
        check_button = Gtk.Button(label=S.Settings.check_now)
        check_button.set_valign(Gtk.Align.CENTER)
        check_button.connect("clicked", lambda *_: self._on_check_now())
        self._row_last_check.add_suffix(check_button)
        group.add(self._row_last_check)

        self._switch_failover = Adw.SwitchRow(
            title=S.Settings.wifi_failover_toggle,
            subtitle=S.Settings.wifi_failover_description,
        )
        self._switch_failover.connect("notify::active", self._on_failover_toggled)
        group.add(self._switch_failover)

        self._spin_failover_rounds = Adw.SpinRow.new_with_range(2, 10, 1)
        self._spin_failover_rounds.set_title(S.Settings.wifi_failover_rounds)
        self._set_subtitle(self._spin_failover_rounds, S.Settings.wifi_failover_rounds_description)
        self._set_digits(self._spin_failover_rounds)
        _safe_connect(
            self._spin_failover_rounds, "notify::value", self._on_failover_rounds_changed
        )
        group.add(self._spin_failover_rounds)

        self._spin_failover_cooldown = Adw.SpinRow.new_with_range(1, 60, 1)
        self._spin_failover_cooldown.set_title(S.Settings.wifi_failover_cooldown)
        self._set_subtitle(
            self._spin_failover_cooldown, S.Settings.wifi_failover_cooldown_description
        )
        self._set_digits(self._spin_failover_cooldown)
        _safe_connect(
            self._spin_failover_cooldown, "notify::value", self._on_failover_cooldown_changed
        )
        group.add(self._spin_failover_cooldown)

        self._spin_failover_settle = Adw.SpinRow.new_with_range(15, 120, 1)
        self._spin_failover_settle.set_title(S.Settings.wifi_failover_settle_timeout)
        self._set_subtitle(
            self._spin_failover_settle, S.Settings.wifi_failover_settle_timeout_description
        )
        self._set_digits(self._spin_failover_settle)
        _safe_connect(
            self._spin_failover_settle, "notify::value", self._on_failover_settle_changed
        )
        group.add(self._spin_failover_settle)

        self._switch_failover_keep = Adw.SwitchRow(
            title=S.Settings.wifi_failover_keep_fallback,
            subtitle=S.Settings.wifi_failover_keep_fallback_description,
        )
        self._switch_failover_keep.connect("notify::active", self._on_failover_keep_toggled)
        group.add(self._switch_failover_keep)
        return group

    def _build_probe_group(self) -> Any:
        group = Adw.PreferencesGroup(title=S.Settings.section_probe)

        self._row_probe_campus, self._entry_probe_campus = self._entry_with_subtitle(
            S.Settings.probe_campus,
            S.Settings.probe_campus_description,
            S.Settings.probe_campus_placeholder,
        )
        _safe_connect(
            self._entry_probe_campus,
            "activate",
            lambda *_: self._commit_probe_entry("deviceGuardProbeTarget", self._entry_probe_campus),
        )
        _connect_focus_commit(
            self._entry_probe_campus,
            lambda: self._commit_probe_entry(
                "deviceGuardProbeTarget", self._entry_probe_campus
            ),
        )
        group.add(self._row_probe_campus)

        self._row_probe_external, self._entry_probe_external = self._entry_with_subtitle(
            S.Settings.probe_external,
            S.Settings.probe_external_description,
            S.Settings.probe_external_placeholder,
        )
        _safe_connect(
            self._entry_probe_external,
            "activate",
            lambda *_: self._commit_probe_entry(
                "deviceGuardExternalProbeTarget", self._entry_probe_external
            ),
        )
        _connect_focus_commit(
            self._entry_probe_external,
            lambda: self._commit_probe_entry(
                "deviceGuardExternalProbeTarget", self._entry_probe_external
            ),
        )
        group.add(self._row_probe_external)

        self._row_probe_fallback, self._entry_probe_fallback = self._entry_with_subtitle(
            S.Settings.probe_fallback,
            S.Settings.probe_fallback_description,
            S.Settings.probe_fallback_placeholder,
        )
        _safe_connect(
            self._entry_probe_fallback,
            "activate",
            lambda *_: self._commit_probe_entry(
                "deviceGuardFallbackExternalProbeTargets", self._entry_probe_fallback
            ),
        )
        _connect_focus_commit(
            self._entry_probe_fallback,
            lambda: self._commit_probe_entry(
                "deviceGuardFallbackExternalProbeTargets", self._entry_probe_fallback
            ),
        )
        group.add(self._row_probe_fallback)

        self._switch_probe_proxy = Adw.SwitchRow(
            title=S.Settings.probe_proxy_fallback,
            subtitle=S.Settings.probe_proxy_fallback_description,
        )
        self._switch_probe_proxy.connect("notify::active", self._on_probe_proxy_toggled)
        group.add(self._switch_probe_proxy)

        self._spin_probe_timeout = Adw.SpinRow.new_with_range(1, 30, 1)
        self._spin_probe_timeout.set_title(S.Settings.probe_timeout_label())
        self._set_subtitle(self._spin_probe_timeout, S.Settings.probe_timeout_description)
        self._set_digits(self._spin_probe_timeout)
        _safe_connect(self._spin_probe_timeout, "notify::value", self._on_timeout_changed)
        group.add(self._spin_probe_timeout)

        self._row_probe_entry = Adw.ActionRow(
            title=S.Settings.current_entry(None), subtitle=S.Rules.reading
        )
        group.add(self._row_probe_entry)
        return group

    def _build_rules_group(self) -> Any:
        self._rules_group = Adw.PreferencesGroup(title=S.Rules.section)
        self._rules_add_button = Gtk.Button(label=S.Rules.add)
        self._rules_add_button.set_valign(Gtk.Align.CENTER)
        self._rules_add_button.connect("clicked", lambda *_: self._add_rule())
        try:
            self._rules_group.set_header_suffix(self._rules_add_button)
        except Exception:
            pass

        self._row_rules_current = Adw.ActionRow(
            title=S.Rules.current_network, subtitle=S.Rules.reading
        )
        self._rules_group.add(self._row_rules_current)
        self._rules_footer_row = Adw.ActionRow(title=S.Rules.footer)
        self._rules_group.add(self._rules_footer_row)
        return self._rules_group

    @staticmethod
    def _set_digits(spin: Any) -> None:
        try:
            spin.set_digits(0)
        except Exception:
            pass

    @staticmethod
    def _set_subtitle(row: Any, text: str) -> None:
        try:
            row.set_subtitle(text)
        except Exception:
            pass

    def _entry_with_subtitle(self, title: str, subtitle: str, placeholder: str):
        row = Adw.ActionRow(title=title, subtitle=subtitle)
        entry = Gtk.Entry(placeholder_text=placeholder)
        entry.set_valign(Gtk.Align.CENTER)
        entry.set_hexpand(True)
        try:
            entry.set_width_chars(18)
        except Exception:
            pass
        row.add_suffix(entry)
        try:
            row.set_activatable(False)
        except Exception:
            pass
        return row, entry

    # ---------------------------------------------------------------- 高级页动作

    def _on_interval_changed(self, *_args: Any) -> None:
        value = _int(self._spin_interval.get_value(), 8)
        self._set_subtitle(self._spin_interval, S.Settings.seconds(value))
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        if _int(settings.get("checkIntervalSeconds"), 8) == value:
            return

        def mutate(current: dict) -> None:
            current["checkIntervalSeconds"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _reauth_hours(self) -> int:
        unit = 1 if self._combo_reauth_unit.get_selected() == 1 else 0
        value = max(1, _int(self._spin_reauth.get_value(), 1))
        return value * 24 if unit == 1 else value

    def _set_reauth_range(self, unit_index: int) -> None:
        try:
            adjustment = self._spin_reauth.get_adjustment()
            adjustment.set_upper(365 if unit_index == 1 else 720)
        except Exception:
            pass

    def _on_reauth_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        enabled = bool(self._switch_reauth.get_active())
        self._spin_reauth.set_visible(enabled)
        self._combo_reauth_unit.set_visible(enabled)
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        current = _int(settings.get("reauthenticateIntervalHours"), 0)
        target = self._reauth_hours() if enabled else 0
        if current == target:
            return

        def mutate(current_settings: dict) -> None:
            current_settings["reauthenticateIntervalHours"] = target

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_reauth_value_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        if not bool(self._switch_reauth.get_active()):
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        target = self._reauth_hours()
        if _int(settings.get("reauthenticateIntervalHours"), 0) == target:
            return

        def mutate(current: dict) -> None:
            current["reauthenticateIntervalHours"] = target

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_reauth_unit_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        new_unit = 1 if self._combo_reauth_unit.get_selected() == 1 else 0
        old_unit = self._last_unit_index
        value = max(1, _int(self._spin_reauth.get_value(), 1))
        if new_unit != old_unit:
            if old_unit == 0 and new_unit == 1:
                value = max(1, round(value / 24))
            elif old_unit == 1 and new_unit == 0:
                value = value * 24
            self._syncing = True
            try:
                self._set_reauth_range(new_unit)
                self._spin_reauth.set_value(value)
            finally:
                self._syncing = False
        self._last_unit_index = new_unit
        if not bool(self._switch_reauth.get_active()):
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        target = self._reauth_hours()
        if _int(settings.get("reauthenticateIntervalHours"), 0) == target:
            return

        def mutate(current: dict) -> None:
            current["reauthenticateIntervalHours"] = target

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_guard_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        active = bool(self._switch_guard.get_active())
        self._spin_threshold.set_visible(active)
        self._row_last_check.set_visible(active)
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        if bool(settings.get("deviceGuardEnabled")) == active:
            return

        def mutate(current: dict) -> None:
            current["deviceGuardEnabled"] = active

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_threshold_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        value = max(1, _int(self._spin_threshold.get_value(), 2))
        if _int(settings.get("deviceGuardThreshold"), 2) == value:
            return

        def mutate(current: dict) -> None:
            current["deviceGuardThreshold"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_failover_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        active = bool(self._switch_failover.get_active())
        self._spin_failover_rounds.set_visible(active)
        self._spin_failover_cooldown.set_visible(active)
        self._spin_failover_settle.set_visible(active)
        self._switch_failover_keep.set_visible(active)
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        if bool(settings.get("wifiFailoverEnabled")) == active:
            return

        def mutate(current: dict) -> None:
            current["wifiFailoverEnabled"] = active

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_failover_rounds_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        value = max(2, min(10, _int(self._spin_failover_rounds.get_value(), 3)))
        if _int(settings.get("wifiFailoverRounds"), 3) == value:
            return

        def mutate(current: dict) -> None:
            current["wifiFailoverRounds"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_failover_cooldown_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        value = max(1, min(60, _int(self._spin_failover_cooldown.get_value(), 10)))
        if _int(settings.get("wifiFailoverCooldownMinutes"), 10) == value:
            return

        def mutate(current: dict) -> None:
            current["wifiFailoverCooldownMinutes"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_failover_settle_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        value = max(15, min(120, _int(self._spin_failover_settle.get_value(), 45)))
        if _int(settings.get("wifiFailoverSettleTimeoutSeconds"), 45) == value:
            return

        def mutate(current: dict) -> None:
            current["wifiFailoverSettleTimeoutSeconds"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_failover_keep_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "wifiFailoverKeepFallback",
            bool(self._switch_failover_keep.get_active()),
            S.Main.settings_saved,
        )

    def _on_probe_proxy_toggled(self, *_args: Any) -> None:
        if self._syncing:
            return
        self._save_switch(
            "deviceGuardProbeUseProxyFallback",
            bool(self._switch_probe_proxy.get_active()),
            S.Main.settings_saved,
        )

    def _on_timeout_changed(self, *_args: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        value = max(1, _int(self._spin_probe_timeout.get_value(), 3))
        if _int(settings.get("deviceGuardProbeTimeoutSeconds"), 3) == value:
            return

        def mutate(current: dict) -> None:
            current["deviceGuardProbeTimeoutSeconds"] = value

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _commit_probe_entry(self, key: str, entry: Any) -> None:
        if self._syncing:
            return
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return
        text = entry.get_text().strip()
        if str(settings.get(key) or "").strip() == text:
            return

        def mutate(current: dict) -> None:
            current[key] = text

        self._parent.submit_settings(mutate, S.Main.settings_saved)

    def _on_check_now(self) -> None:
        self._row_last_check.set_subtitle(S.Settings.checking)

        def done(reply: dict) -> None:
            if reply.get("success"):
                probe = reply.get("probe") if isinstance(reply.get("probe"), dict) else {}
                detail = reply.get("message") or probe.get("detail") or S.Settings.check_passed
                self._row_last_check.set_subtitle(str(detail))
            else:
                self._row_last_check.set_subtitle(
                    reply.get("message") or S.Settings.check_failed
                )

        probe_fn = getattr(self._parent, "probe", None)
        if probe_fn is not None:
            probe_fn(done)

    # ---------------------------------------------------------------- 规则

    def _icon_button(
        self, candidates: tuple[str, ...], label: str, callback: Callable[..., None]
    ) -> Any:
        name = icons.pick_icon(self, candidates)
        button = Gtk.Button(icon_name=name)
        button.add_css_class("flat")
        button.set_valign(Gtk.Align.CENTER)
        button.set_tooltip_text(label)
        icons.set_accessible_label(button, label)
        button.connect("clicked", callback)
        return button

    def _render_rules(self, rules: list) -> None:
        for row in self._rule_rows:
            try:
                self._rules_group.remove(row)
            except Exception:
                pass
        self._rule_rows.clear()
        try:
            self._rules_group.remove(self._rules_footer_row)
        except Exception:
            pass

        if not rules:
            empty = Adw.ActionRow(title=S.Rules.no_rules, subtitle=S.Rules.empty)
            try:
                self._rules_group.add(empty)
            except Exception:
                pass
            self._rule_rows.append(empty)
        else:
            for index, rule in enumerate(rules):
                if not isinstance(rule, dict):
                    continue
                row = self._make_rule_row(index, rule)
                try:
                    self._rules_group.add(row)
                except Exception:
                    pass
                self._rule_rows.append(row)

        try:
            self._rules_group.add(self._rules_footer_row)
        except Exception:
            pass
        try:
            self._rules_add_button.set_sensitive(len(rules) < MAX_RULES)
        except Exception:
            pass

    def _make_rule_row(self, index: int, rule: dict) -> Any:
        match = S.Options.match_name(rule.get("matchType"))
        ssid = (
            str(rule.get("ssid") or "")
            if rule.get("matchType") == "WirelessSsid"
            else ""
        )
        subtitle = S.Rules.summary(
            str(rule.get("account") or ""),
            S.Options.operator_name(rule.get("operator")),
            not bool(rule.get("enabled", True)),
            ssid,
        )
        row = Adw.ActionRow(title=match, subtitle=subtitle)
        effective = False
        checker = getattr(self._parent, "is_rule_effective", None)
        if checker is not None:
            try:
                effective = bool(checker(rule))
            except Exception:
                effective = False
        if effective:
            tag = Gtk.Label(label=S.Rules.in_use)
            tag.add_css_class("dim-label")
            tag.set_valign(Gtk.Align.CENTER)
            row.add_suffix(tag)

        up = self._icon_button(
            ("go-up-symbolic", "pan-up-symbolic"),
            S.Rules.move_up,
            lambda *_, i=index: self._move_rule(i, -1),
        )
        down = self._icon_button(
            ("go-down-symbolic", "pan-down-symbolic"),
            S.Rules.move_down,
            lambda *_, i=index: self._move_rule(i, 1),
        )
        edit = self._icon_button(
            ("document-edit-symbolic", "edit-symbolic"),
            S.Common.edit,
            lambda *_, i=index: self._edit_rule(i),
        )
        delete = self._icon_button(
            ("user-trash-symbolic", "edit-delete-symbolic"),
            S.Common.delete,
            lambda *_, i=index: self._confirm_delete_rule(i),
        )
        for button in (up, down, edit, delete):
            row.add_suffix(button)
        try:
            row.set_activatable(True)
        except Exception:
            pass
        row.connect("activated", lambda *_, i=index: self._edit_rule(i))
        return row

    def _rules(self) -> list:
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return []
        rules = settings.get("connectionRules")
        return rules if isinstance(rules, list) else []

    def _add_rule(self) -> None:
        rules = self._rules()
        if len(rules) >= MAX_RULES:
            self._toast(S.Rules.max_rules)
            return
        self._open_editor(None, None)

    def _edit_rule(self, index: int) -> None:
        rules = self._rules()
        if not (0 <= index < len(rules)) or not isinstance(rules[index], dict):
            return
        self._open_editor(index, copy.deepcopy(rules[index]))

    def _open_editor(self, index: int | None, rule: dict | None) -> None:
        if self._rule_editor is not None:
            try:
                self._rule_editor.present()
                return
            except Exception:
                self._rule_editor = None
        editor = RuleEditorWindow(self, index, rule, self._save_rule)
        self._rule_editor = editor
        editor.connect("close-request", self._on_editor_closed)
        editor.present()

    def _on_editor_closed(self, *_args: Any) -> bool:
        self._rule_editor = None
        return False

    def _save_rule(self, index: int | None, rule: dict, password: str) -> bool:
        settings = self._parent.current_settings()
        if not isinstance(settings, dict):
            return False
        rules = settings.get("connectionRules")
        existing = rules if isinstance(rules, list) else []
        if index is None and len(existing) >= MAX_RULES:
            self._toast(S.Rules.max_rules)
            return False
        match_type = rule.get("matchType") or "Wired"
        ssid = str(rule.get("ssid") or "").strip()
        if match_type == "WirelessSsid" and not ssid:
            self._toast(S.Rules.ssid_required)
            return False
        account = str(rule.get("account") or "").strip()
        if not account:
            self._toast(S.Rules.account_required)
            return False
        operator = rule.get("operator") or "Campus"
        if operator not in S.Options.operators:
            operator = "Campus"
        enabled = bool(rule.get("enabled", True))
        rule_id = ""

        def mutate(current: dict) -> None:
            nonlocal rule_id
            target = current.setdefault("connectionRules", [])
            if not isinstance(target, list):
                target = []
                current["connectionRules"] = target
            if index is not None and 0 <= index < len(target) and isinstance(target[index], dict):
                entry = target[index]
            else:
                entry = {"id": str(uuid.uuid4()), "passwordRef": ""}
                target.append(entry)
            entry["matchType"] = match_type
            entry["ssid"] = ssid if match_type == "WirelessSsid" else ""
            entry["account"] = account
            entry["operator"] = operator
            entry["enabled"] = enabled
            rule_id = str(entry.get("id") or "")

        def extra(_current: dict) -> Any:
            if password and rule_id:
                return {
                    "command": "password",
                    "ruleId": rule_id,
                    "password": password,
                    "save": True,
                }
            return None

        return bool(self._parent.submit_settings(mutate, S.Rules.saved, extra))

    def _move_rule(self, index: int, delta: int) -> None:
        rules = self._rules()
        target = index + delta
        if not (0 <= index < len(rules)) or not (0 <= target < len(rules)):
            return

        def mutate(current: dict) -> None:
            items = current.get("connectionRules")
            if not isinstance(items, list):
                return
            if not (0 <= index < len(items)) or not (0 <= target < len(items)):
                return
            items[index], items[target] = items[target], items[index]

        self._parent.submit_settings(mutate, S.Rules.saved)

    def _confirm_delete_rule(self, index: int) -> None:
        rules = self._rules()
        if not (0 <= index < len(rules)):
            return
        dialogs.confirm(
            self,
            S.Rules.delete_confirm_title,
            S.Rules.delete_confirm_message,
            S.Common.delete,
            S.Common.cancel,
            lambda: self._delete_rule(index),
            destructive=True,
        )

    def _delete_rule(self, index: int) -> None:
        rules = self._rules()
        if not (0 <= index < len(rules)):
            return

        def mutate(current: dict) -> None:
            items = current.get("connectionRules")
            if isinstance(items, list) and 0 <= index < len(items):
                items.pop(index)

        self._parent.submit_settings(mutate, S.Rules.deleted)

    # ---------------------------------------------------------------- 同步

    def _sync_from_parent(self) -> None:
        parent = self._parent
        getter = getattr(parent, "current_settings", None)
        settings = getter() if getter is not None else None
        status_getter = getattr(parent, "current_status", None)
        status = status_getter() if status_getter is not None else None
        if not isinstance(settings, dict):
            return

        self._syncing = True
        try:
            account = str(settings.get("account") or "")
            if not _has_focus(self._entry_account) and self._entry_account.get_text() != account:
                self._entry_account.set_text(account)

            operator = settings.get("operator") or "Campus"
            index = (
                S.Options.operators.index(operator)
                if operator in S.Options.operators
                else 0
            )
            if self._combo_operator.get_selected() != index:
                self._combo_operator.set_selected(index)

            self._switch_reconnect.set_active(bool(settings.get("autoReconnect")))
            self._switch_unattended.set_active(bool(settings.get("unattendedRecoveryEnabled", False)))
            self._switch_maintenance.set_active(_int(settings.get("recoveryPauseUntilUnixSeconds"), 0) > int(time.time()))
            self._switch_autostart.set_active(bool(settings.get("autoStart")))
            self._switch_close.set_active(bool(settings.get("minimizeToTray", True)))
            notify_enabled = bool(
                parent.notifications_enabled()
                if hasattr(parent, "notifications_enabled")
                else False
            )
            self._switch_notify.set_active(notify_enabled)

            cred = str(status.get("credentialStatus") or "") if isinstance(status, dict) else ""
            self._row_credential.set_subtitle(cred or "—")
            self._row_keyring.set_visible(
                S.Protocol.keyring_marker in cred
                or S.Protocol.keyring_locked_marker in cred
            )

            interval = _int(settings.get("checkIntervalSeconds"), 8)
            if _int(self._spin_interval.get_value(), 0) != interval:
                self._spin_interval.set_value(interval)
            self._set_subtitle(self._spin_interval, S.Settings.seconds(interval))

            hours = _int(settings.get("reauthenticateIntervalHours"), 0)
            reauth_enabled = hours > 0
            self._switch_reauth.set_active(reauth_enabled)
            if reauth_enabled:
                if hours % 24 == 0:
                    unit_index, value = 1, hours // 24
                else:
                    unit_index, value = 0, hours
            else:
                unit_index, value = 0, REAUTH_DEFAULT_HOURS
            self._last_unit_index = unit_index
            self._combo_reauth_unit.set_selected(unit_index)
            self._set_reauth_range(unit_index)
            if _int(self._spin_reauth.get_value(), 0) != value:
                self._spin_reauth.set_value(value)
            self._spin_reauth.set_visible(reauth_enabled)
            self._combo_reauth_unit.set_visible(reauth_enabled)

            guard_enabled = bool(settings.get("deviceGuardEnabled"))
            self._switch_guard.set_active(guard_enabled)
            threshold = _int(settings.get("deviceGuardThreshold"), 2)
            if _int(self._spin_threshold.get_value(), 0) != threshold:
                self._spin_threshold.set_value(threshold)
            self._spin_threshold.set_visible(guard_enabled)
            self._row_last_check.set_visible(guard_enabled)

            failover_enabled = bool(settings.get("wifiFailoverEnabled"))
            self._switch_failover.set_active(failover_enabled)
            failover_rounds = max(2, min(10, _int(settings.get("wifiFailoverRounds"), 3)))
            if _int(self._spin_failover_rounds.get_value(), 0) != failover_rounds:
                self._spin_failover_rounds.set_value(failover_rounds)
            self._spin_failover_rounds.set_visible(failover_enabled)
            failover_cooldown = max(
                1, min(60, _int(settings.get("wifiFailoverCooldownMinutes"), 10))
            )
            if _int(self._spin_failover_cooldown.get_value(), 0) != failover_cooldown:
                self._spin_failover_cooldown.set_value(failover_cooldown)
            self._spin_failover_cooldown.set_visible(failover_enabled)
            failover_settle = max(
                15, min(120, _int(settings.get("wifiFailoverSettleTimeoutSeconds"), 45))
            )
            if _int(self._spin_failover_settle.get_value(), 0) != failover_settle:
                self._spin_failover_settle.set_value(failover_settle)
            self._spin_failover_settle.set_visible(failover_enabled)
            self._switch_failover_keep.set_active(
                bool(settings.get("wifiFailoverKeepFallback", True))
            )
            self._switch_failover_keep.set_visible(failover_enabled)

            guard = status.get("guard") if isinstance(status, dict) else None
            self._update_last_check(guard if isinstance(guard, dict) else {})

            campus = str(settings.get("deviceGuardProbeTarget") or "")
            if (
                not _has_focus(self._entry_probe_campus)
                and self._entry_probe_campus.get_text() != campus
            ):
                self._entry_probe_campus.set_text(campus)
            external = str(settings.get("deviceGuardExternalProbeTarget") or "")
            if (
                not _has_focus(self._entry_probe_external)
                and self._entry_probe_external.get_text() != external
            ):
                self._entry_probe_external.set_text(external)
            fallback_targets = str(
                settings.get("deviceGuardFallbackExternalProbeTargets") or ""
            )
            if (
                not _has_focus(self._entry_probe_fallback)
                and self._entry_probe_fallback.get_text() != fallback_targets
            ):
                self._entry_probe_fallback.set_text(fallback_targets)
            self._switch_probe_proxy.set_active(
                bool(settings.get("deviceGuardProbeUseProxyFallback", True))
            )
            timeout = _int(settings.get("deviceGuardProbeTimeoutSeconds"), 3)
            if _int(self._spin_probe_timeout.get_value(), 0) != timeout:
                self._spin_probe_timeout.set_value(timeout)

            context = None
            if hasattr(parent, "probe_target_context"):
                try:
                    context = parent.probe_target_context()
                except Exception:
                    context = None
            if isinstance(context, dict):
                port = context.get("port")
                port_int = _int(port, 0) if port is not None else 0
                self._row_probe_entry.set_title(
                    S.Settings.current_entry(port_int if port_int > 0 else None)
                )
                self._row_probe_entry.set_subtitle(
                    str(context.get("network_summary") or "—")
                )

            summary = network_summary(status) if isinstance(status, dict) else ""
            self._row_rules_current.set_subtitle(summary or S.Rules.reading)

            raw_rules = settings.get("connectionRules")
            rules = raw_rules if isinstance(raw_rules, list) else []
            checker = getattr(parent, "is_rule_effective", None)
            effective_flags = tuple(
                bool(checker(rule)) if checker is not None and isinstance(rule, dict) else False
                for rule in rules
            )
            signature = (copy.deepcopy(rules), effective_flags)
            if signature != self._rules_snapshot:
                self._rules_snapshot = signature
                self._render_rules(rules)
        finally:
            self._syncing = False

    def _update_last_check(self, guard: dict) -> None:
        if not guard:
            self._row_last_check.set_subtitle(S.Settings.never_checked)
            return
        last = str(guard.get("lastProbeAt") or "").strip()
        if not last:
            self._row_last_check.set_subtitle(S.Settings.never_checked)
            return
        detail = str(guard.get("lastMessage") or "").strip()
        if not detail:
            ok = guard.get("lastProbeOk")
            detail = S.Settings.check_passed if ok else S.Settings.check_failed
        self._row_last_check.set_subtitle(f"{last} · {detail}")


class RuleEditorWindow(Adw.Window):
    def __init__(
        self,
        settings_window: SettingsWindow,
        index: int | None,
        rule: dict | None,
        on_submit: Callable[[int | None, dict, str], bool],
    ) -> None:
        editing = isinstance(rule, dict)
        title = S.Rules.edit_title if editing else S.Rules.add_title
        super().__init__(
            title=title,
            transient_for=settings_window,
            modal=True,
            default_width=440,
            default_height=560,
        )
        self.set_size_request(340, 420)
        self._settings_window = settings_window
        self._index = index
        self._rule = rule if editing else {}
        self._on_submit = on_submit

        header = Adw.HeaderBar()
        header.set_title_widget(Adw.WindowTitle(title=title))
        cancel = Gtk.Button(label=S.Common.cancel)
        cancel.connect("clicked", lambda *_: self.close())
        header.pack_start(cancel)
        save = Gtk.Button(label=S.Common.save)
        save.add_css_class("suggested-action")
        save.connect("clicked", lambda *_: self._submit())
        header.pack_end(save)

        group = Adw.PreferencesGroup(title=S.Rules.section)

        self._combo_type = Adw.ComboRow(
            title=S.Rules.match_type,
            model=Gtk.StringList.new(
                [S.Options.match_name(name) for name in S.Options.match_types]
            ),
        )
        self._combo_type.connect("notify::selected", lambda *_: self._sync_visibility())
        group.add(self._combo_type)

        self._entry_ssid = Adw.EntryRow(title=S.Rules.ssid)
        group.add(self._entry_ssid)

        self._entry_account = Adw.EntryRow(title=S.Rules.account)
        group.add(self._entry_account)

        self._entry_password = Adw.PasswordEntryRow(title=S.Rules.password)
        group.add(self._entry_password)

        self._combo_operator = Adw.ComboRow(
            title=S.Rules.outlet,
            model=Gtk.StringList.new(
                [S.Options.operator_name(name) for name in S.Options.operators]
            ),
        )
        group.add(self._combo_operator)

        self._switch_enabled = Adw.SwitchRow(title=S.Rules.enabled)
        group.add(self._switch_enabled)

        self._error_label = Gtk.Label()
        self._error_label.add_css_class("error")
        self._error_label.set_wrap(True)
        self._error_label.set_halign(Gtk.Align.START)
        self._error_label.set_visible(False)

        box = Gtk.Box(
            orientation=Gtk.Orientation.VERTICAL,
            spacing=12,
            margin_top=18,
            margin_bottom=18,
            margin_start=18,
            margin_end=18,
        )
        box.append(group)
        box.append(self._error_label)
        clamp = Adw.Clamp(maximum_size=520, tightening_threshold=360)
        clamp.set_child(box)
        scrolled = Gtk.ScrolledWindow()
        scrolled.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        scrolled.set_child(clamp)
        view = Adw.ToolbarView()
        view.add_top_bar(header)
        view.set_content(scrolled)
        self.set_content(view)

        self._fill()
        self._sync_visibility()

    def _fill(self) -> None:
        match = self._rule.get("matchType") if isinstance(self._rule, dict) else None
        type_index = (
            S.Options.match_types.index(match)
            if match in S.Options.match_types
            else 0
        )
        self._combo_type.set_selected(type_index)
        self._entry_ssid.set_text(str(self._rule.get("ssid") or ""))
        account = str(self._rule.get("account") or "")
        if not account:
            getter = getattr(self._settings_window._parent, "current_settings", None)
            settings = getter() if getter is not None else None
            if isinstance(settings, dict):
                account = str(settings.get("account") or "")
        self._entry_account.set_text(account)
        operator = self._rule.get("operator") or "Campus"
        operator_index = (
            S.Options.operators.index(operator) if operator in S.Options.operators else 0
        )
        self._combo_operator.set_selected(operator_index)
        self._switch_enabled.set_active(bool(self._rule.get("enabled", True)))
        self._entry_password.set_text("")

    def _sync_visibility(self) -> None:
        index = self._combo_type.get_selected()
        match = (
            S.Options.match_types[index]
            if 0 <= index < len(S.Options.match_types)
            else "Wired"
        )
        self._entry_ssid.set_visible(match == "WirelessSsid")

    def _show_error(self, message: str) -> None:
        self._error_label.set_label(message)
        self._error_label.set_visible(True)

    def _submit(self) -> None:
        self._error_label.set_visible(False)
        type_index = self._combo_type.get_selected()
        match = (
            S.Options.match_types[type_index]
            if 0 <= type_index < len(S.Options.match_types)
            else "Wired"
        )
        ssid = self._entry_ssid.get_text().strip()
        account = self._entry_account.get_text().strip()
        if match == "WirelessSsid" and not ssid:
            self._show_error(S.Rules.ssid_required)
            return
        if not account:
            self._show_error(S.Rules.account_required)
            return
        operator_index = self._combo_operator.get_selected()
        operator = (
            S.Options.operators[operator_index]
            if 0 <= operator_index < len(S.Options.operators)
            else "Campus"
        )
        payload = {
            "matchType": match,
            "ssid": ssid if match == "WirelessSsid" else "",
            "account": account,
            "operator": operator,
            "enabled": bool(self._switch_enabled.get_active()),
        }
        if self._on_submit(self._index, payload, self._entry_password.get_text()):
            self.close()
