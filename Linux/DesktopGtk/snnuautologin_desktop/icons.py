"""图标选择：界面只用 symbolic 图标，并优先挑当前主题里真正存在的名字。"""

from __future__ import annotations

from typing import Iterable

from gi.repository import Gtk


def icon_theme(widget):
    try:
        display = widget.get_display()
        if display is None:
            return None
        return Gtk.IconTheme.get_for_display(display)
    except Exception:
        return None


def has_icon(theme, name: str) -> bool:
    if theme is None:
        return False
    try:
        return bool(theme.has_icon(name))
    except Exception:
        return False


def pick_icon(widget, candidates: Iterable[str]) -> str:
    names = tuple(candidates)
    if not names:
        return ""
    theme = icon_theme(widget)
    if theme is not None:
        for name in names:
            if has_icon(theme, name):
                return name
        for name in names:
            try:
                if theme.has_icon(name):
                    return name
            except Exception:
                return names[-1]
        # 主题里一个都没有时仍然给最后一个通用名字，至少保持 -symbolic 约定。
        return names[-1]
    return names[0]


def apply_icon(widget, image, candidates: Iterable[str]) -> str:
    """给 Gtk.Image 挑一个存在的图标名；返回最终名字，方便测试。"""
    name = pick_icon(widget, candidates)
    try:
        image.set_from_icon_name(name)
    except Exception:
        pass
    return name


def set_accessible_label(widget, label: str) -> None:
    """给图标按钮等没有文字的控件补可访问名称。"""
    if not label:
        return
    try:
        widget.update_property([Gtk.AccessibleProperty.LABEL], [label])
    except Exception:
        try:
            widget.set_tooltip_text(label)
        except Exception:
            pass
