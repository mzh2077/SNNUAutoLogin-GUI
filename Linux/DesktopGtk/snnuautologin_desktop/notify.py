"""系统通知：失败时静默忽略，不影响界面。"""

from __future__ import annotations

from gi.repository import Gio

from . import strings as S


def send_notification(app, title: str, body: str) -> bool:
    if app is None:
        return False
    try:
        notification = Gio.Notification.new(title)
        notification.set_body(body)
        app.send_notification(S.Notifications.channel_id, notification)
        return True
    except Exception:
        return False
