"""把后台 status 折算成界面唯一可信的状态（纯 Python，不依赖 gi）。

文案全部取自 strings.py，判定规则与 Windows 的 DescribeState /
LoginActionLabelFor / IsPortalDownMessage 对齐。
"""

from __future__ import annotations

from dataclasses import dataclass

from .strings import Protocol, Status, Options

KIND_ONLINE = "online"
KIND_AUTHENTICATING = "authenticating"
KIND_OFFLINE = "offline"
KIND_PORTAL_DOWN = "portal_down"
KIND_FAILED = "failed"
KIND_IDLE = "idle"
KIND_CHECKING = "checking"

ACTION_CONNECT = "connect"
ACTION_RELOGIN = "relogin"
ACTION_RECHECK = "recheck"
ACTION_NONE = "none"

# 全部是 -symbolic 图标，按常见程度排序，运行时挑主题里存在的那个。
STATUS_ICONS = {
    KIND_ONLINE: (
        "object-select-symbolic",
        "emblem-ok-symbolic",
        "dialog-information-symbolic",
    ),
    KIND_AUTHENTICATING: (
        "emblem-synchronizing-symbolic",
        "view-refresh-symbolic",
        "process-working-symbolic",
    ),
    KIND_CHECKING: (
        "view-refresh-symbolic",
        "emblem-synchronizing-symbolic",
    ),
    KIND_OFFLINE: (
        "network-offline-symbolic",
        "dialog-warning-symbolic",
        "network-wireless-symbolic",
    ),
    KIND_PORTAL_DOWN: (
        "network-error-symbolic",
        "network-offline-symbolic",
        "dialog-warning-symbolic",
    ),
    KIND_FAILED: (
        "dialog-error-symbolic",
        "process-stop-symbolic",
        "dialog-warning-symbolic",
    ),
    KIND_IDLE: (
        "dialog-information-symbolic",
        "view-refresh-symbolic",
    ),
}

TONES = {
    KIND_ONLINE: "success",
    KIND_AUTHENTICATING: "accent",
    KIND_CHECKING: "accent",
    KIND_OFFLINE: "warning",
    KIND_PORTAL_DOWN: "neutral",
    KIND_FAILED: "error",
    KIND_IDLE: "neutral",
}

TONE_CSS = {
    "success": "success",
    "accent": "accent",
    "warning": "warning",
    "error": "error",
    "neutral": "dim-label",
}


@dataclass(frozen=True)
class Presentation:
    kind: str
    title: str
    detail: str
    tone: str
    icon: tuple[str, ...]
    action_label: str
    action: str
    enabled: bool
    busy: bool


def is_portal_down(detail: str | None) -> bool:
    text = detail or ""
    return Protocol.portal_down_marker in text or Protocol.timeout_marker in text


def _idle(enabled: bool) -> Presentation:
    return Presentation(
        kind=KIND_IDLE,
        title=Status.idle,
        detail=Status.idle_hint,
        tone=TONES[KIND_IDLE],
        icon=STATUS_ICONS[KIND_IDLE],
        action_label=Status.action_connect,
        action=ACTION_CONNECT,
        enabled=enabled,
        busy=False,
    )


def _portal_down() -> Presentation:
    return Presentation(
        kind=KIND_PORTAL_DOWN,
        title=Status.portal_down,
        detail=Status.portal_down_hint,
        tone=TONES[KIND_PORTAL_DOWN],
        icon=STATUS_ICONS[KIND_PORTAL_DOWN],
        action_label=Status.action_recheck,
        action=ACTION_RECHECK,
        enabled=True,
        busy=False,
    )


def describe_status(status: dict | None, settings: dict | None) -> Presentation:
    if not isinstance(status, dict):
        return _idle(False)

    state = status.get("state") or "Idle"
    detail = status.get("detail")
    detail = detail.strip() if isinstance(detail, str) else ""
    can_auth = bool(status.get("canAuthenticate", True))
    health_detail = status.get("healthDetail")
    health_detail = health_detail if isinstance(health_detail, str) else ""

    if state == "Online":
        auto = bool((settings or {}).get("autoReconnect", True))
        return Presentation(
            kind=KIND_ONLINE,
            title=Status.connected,
            detail=health_detail or (Status.connected_auto if auto else Status.connected_manual),
            tone=TONES[KIND_ONLINE],
            icon=STATUS_ICONS[KIND_ONLINE],
            action_label=Status.action_relogin,
            action=ACTION_RELOGIN,
            enabled=can_auth,
            busy=False,
        )

    if state == "Connecting":
        return Presentation(
            kind=KIND_AUTHENTICATING,
            title=Status.authenticating,
            detail=detail or Status.submitting,
            tone=TONES[KIND_AUTHENTICATING],
            icon=STATUS_ICONS[KIND_AUTHENTICATING],
            action_label=Status.action_authenticating,
            action=ACTION_NONE,
            enabled=False,
            busy=True,
        )

    if state == "CaptchaRequired":
        return Presentation(
            kind=KIND_AUTHENTICATING,
            title=Status.authenticating,
            detail=Status.captcha_required,
            tone="warning",
            icon=STATUS_ICONS[KIND_AUTHENTICATING],
            action_label=Status.action_connect,
            action=ACTION_CONNECT,
            enabled=False,
            busy=False,
        )

    if state == "Checking":
        return Presentation(
            kind=KIND_CHECKING,
            title=Status.checking,
            detail=health_detail or Status.checking_hint,
            tone=TONES[KIND_CHECKING],
            icon=STATUS_ICONS[KIND_CHECKING],
            action_label=Status.action_connect,
            action=ACTION_CONNECT,
            enabled=False,
            busy=True,
        )

    if state == "Offline":
        if is_portal_down(detail):
            return _portal_down()
        return Presentation(
            kind=KIND_OFFLINE,
            title=Status.offline,
            detail=Status.offline_hint,
            tone=TONES[KIND_OFFLINE],
            icon=STATUS_ICONS[KIND_OFFLINE],
            action_label=Status.action_connect,
            action=ACTION_CONNECT,
            enabled=can_auth,
            busy=False,
        )

    if state == "Failed":
        if is_portal_down(detail):
            return _portal_down()
        message = detail
        if not message or message == Protocol.unauthenticated:
            message = Status.failed_fallback
        return Presentation(
            kind=KIND_FAILED,
            title=Status.failed,
            detail=message,
            tone=TONES[KIND_FAILED],
            icon=STATUS_ICONS[KIND_FAILED],
            action_label=Status.action_connect,
            action=ACTION_CONNECT,
            enabled=can_auth,
            busy=False,
        )

    return _idle(True)


def tone_class(tone: str) -> str:
    return TONE_CSS.get(tone, "dim-label")


def effective_rule_label(status: dict | None) -> str:
    if not isinstance(status, dict):
        return ""
    rule = str(status.get("effectiveRule") or "").strip()
    if not rule:
        return ""
    if rule == Protocol.default_rule:
        return rule
    match_types = set(Options.match_types)
    if rule in match_types:
        return Options.match_name(rule)
    return rule


def network_summary(status: dict | None) -> str:
    if not isinstance(status, dict):
        return ""
    network = status.get("network") or {}
    kind = network.get("kind") or "Unknown"
    parts = [Options.kind_name(kind)]
    ssid = network.get("ssid") or ""
    if ssid:
        parts.append(ssid)
    elif kind == "Wireless":
        parts.append(Options.ssid_unavailable)
    return " · ".join(parts)


def is_rule_effective(rule: dict, status: dict | None) -> bool:
    if not isinstance(status, dict):
        return False
    effective = str(status.get("effectiveRule") or "")
    if not effective or effective == Protocol.default_rule:
        return False
    match_type = rule.get("matchType") or "Wired"
    ssid = rule.get("ssid") or ""
    if match_type == "WirelessSsid" and ssid:
        return effective == ssid
    return effective == match_type
