"""确认对话框：优先 libadwaita 1.5 的 Adw.AlertDialog，否则降级到 Adw.MessageDialog（1.2）。"""

from __future__ import annotations

from typing import Callable

from gi.repository import Adw


def _set_appearance(dialog, response: str, destructive: bool) -> None:
    appearance = getattr(Adw, "ResponseAppearance", None)
    if appearance is None:
        return
    try:
        dialog.set_response_appearance(
            response,
            getattr(appearance, "DESTRUCTIVE" if destructive else "SUGGESTED"),
        )
    except Exception:
        pass


def confirm(
    parent,
    heading: str,
    body: str,
    confirm_label: str,
    cancel_label: str,
    on_confirm: Callable[[], None],
    *,
    destructive: bool = False,
    on_cancel: Callable[[], None] | None = None,
):
    """弹二次确认框；点确认才执行 on_confirm。返回对话框对象。"""
    if hasattr(Adw, "AlertDialog"):
        dialog = Adw.AlertDialog(heading=heading, body=body)
        dialog.add_response("cancel", cancel_label)
        dialog.add_response("confirm", confirm_label)
        _set_appearance(dialog, "confirm", destructive)
        default = "cancel" if destructive else "confirm"
        close = "confirm" if destructive else "cancel"
        try:
            dialog.set_default_response(default)
            dialog.set_close_response(close)
        except Exception:
            pass

        def on_response(_dialog, response: str) -> None:
            if response == "confirm":
                on_confirm()
            elif on_cancel is not None:
                on_cancel()

        dialog.connect("response", on_response)
        dialog.present(parent)
        return dialog

    dialog = Adw.MessageDialog(transient_for=parent, heading=heading, body=body)
    dialog.add_response("cancel", cancel_label)
    dialog.add_response("confirm", confirm_label)
    _set_appearance(dialog, "confirm", destructive)
    try:
        dialog.set_default_response("cancel" if destructive else "confirm")
        dialog.set_close_response("cancel")
    except Exception:
        pass

    def on_message_response(_dialog, response: str) -> None:
        if response == "confirm":
            on_confirm()
        elif on_cancel is not None:
            on_cancel()
        try:
            _dialog.close()
        except Exception:
            try:
                _dialog.destroy()
            except Exception:
                pass

    dialog.connect("response", on_message_response)
    dialog.present()
    return dialog
