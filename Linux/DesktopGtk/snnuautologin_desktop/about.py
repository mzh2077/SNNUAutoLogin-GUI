"""关于窗口：显示许可证、项目地址、Fluent 图标署名。"""

from __future__ import annotations

from gi.repository import Adw, Gtk

from . import __version__
from . import strings as S


def _fields() -> dict:
    return {
        "application_name": S.App.name,
        "application_icon": S.APP_ID,
        "version": __version__,
        "developer_name": S.About.developer_name,
        "comments": S.About.comments,
        "website": S.About.website,
        "issue_url": S.About.issue_url,
        "license_type": Gtk.License.CUSTOM,
        "license": S.About.license_name,
    }


def present_about(parent, *, force_window: bool = False):
    """展示关于窗口；force_window 用于截图（AdwDialog 不是 Gtk.Window，无法自渲染）。"""
    fields = _fields()
    if hasattr(Adw, "AboutDialog") and not force_window:
        try:
            dialog = Adw.AboutDialog(**fields)
        except TypeError:
            fields.pop("license", None)
            dialog = Adw.AboutDialog(**fields)
        dialog.present(parent)
        return dialog

    fields["transient_for"] = parent
    try:
        window = Adw.AboutWindow(**fields)
    except TypeError:
        fields.pop("license", None)
        window = Adw.AboutWindow(**fields)
    window.present()
    return window
