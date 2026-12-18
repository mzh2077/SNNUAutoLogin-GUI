"""`--demo` 用的纯内存假后台。

不建 socket、不读写磁盘、不联网；协议字段和真实后台一致，供界面预览、
截图和离线冒烟测试使用。
"""

from __future__ import annotations

import base64
import copy
import random
import struct
import uuid
import zlib

from . import strings as S

DEMO_STATES = ("connected", "connecting", "offline", "portal-down", "failed", "captcha")

RULES = [
    {
        "id": "11111111-1111-1111-1111-111111111111",
        "matchType": "Wired",
        "ssid": "",
        "account": "demo-user",
        "operator": "Campus",
        "enabled": True,
        "passwordRef": "",
    },
    {
        "id": "22222222-2222-2222-2222-222222222222",
        "matchType": "WirelessSsid",
        "ssid": "SNNU",
        "account": "demo-user",
        "operator": "Mobile",
        "enabled": True,
        "passwordRef": "",
    },
    {
        "id": "33333333-3333-3333-3333-333333333333",
        "matchType": "WirelessAny",
        "ssid": "",
        "account": "",
        "operator": "Campus",
        "enabled": False,
        "passwordRef": "",
    },
]

SETTINGS = {
    "account": "demo-user",
    "operator": "Mobile",
    "autoStart": True,
    "autoReconnect": True,
    "minimizeToTray": True,
    "keepAliveOnLock": True,
    "checkIntervalSeconds": 8,
    "reauthenticateIntervalHours": 0,
    "deviceGuardEnabled": True,
    "deviceGuardThreshold": 2,
    "deviceGuardProbeTarget": "202.117.144.205",
    "deviceGuardExternalProbeTarget": "www.baidu.com",
    "deviceGuardProbeTimeoutSeconds": 3,
    "defaultPort": 8603,
    "connectionRules": RULES,
}

DEVICES = [
    {
        "id": "tok-1",
        "name": S.Demo.device_names[0],
        "ip": "10.138.47.91",
        "mac": "8c:aa:b5:3f:11:02",
        "loginTime": "12-17 18:20",
        "isCurrent": False,
        "canForceOffline": True,
        "status": S.Demo.device_online,
    },
    {
        "id": "tok-2",
        "name": S.Demo.device_names[1],
        "ip": "10.138.47.56",
        "mac": "a4:1b:3c:22:9e:71",
        "loginTime": "12-17 19:02",
        "isCurrent": True,
        "canForceOffline": False,
        "status": S.Demo.device_online,
    },
    {
        "id": "tok-3",
        "name": S.Demo.device_names[2],
        "ip": "10.138.48.13",
        "mac": "1c:9e:cc:07:aa:35",
        "loginTime": "12-16 09:41",
        "isCurrent": False,
        "canForceOffline": True,
        "status": S.Demo.device_online,
    },
]


def _png(width: int, height: int, seed: int = 7) -> bytes:
    """画一张噪声图当验证码，不依赖 PIL。"""
    rng = random.Random(seed)
    rows = bytearray()
    for _y in range(height):
        rows.append(0)
        for _x in range(width):
            if rng.random() < 0.16:
                rows += bytes((rng.randrange(40), rng.randrange(40), rng.randrange(60)))
            else:
                rows += b"\xff\xff\xff"

    def chunk(tag: bytes, data: bytes) -> bytes:
        return (
            struct.pack(">I", len(data))
            + tag
            + data
            + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
        )

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", header)
        + chunk(b"IDAT", zlib.compress(bytes(rows), 9))
        + chunk(b"IEND", b"")
    )


class DemoAgent:
    """和真实后台同样一问一答的假实现，状态可随命令变化。"""

    def __init__(self, state: str = "connected") -> None:
        self.state_name = state if state in DEMO_STATES else "connected"
        self.settings = copy.deepcopy(SETTINGS)
        self.version = str(uuid.uuid4())
        self.network_version = 3
        self.port = 8603
        self.devices = copy.deepcopy(DEVICES)
        self._captcha = _png(120, 40)
        self._captcha_seed = 7

    # ------------------------------------------------------------------ 状态
    def status(self) -> dict:
        state = self.state_name
        conn_state = "Online"
        detail = S.Demo.detail_connected
        if state == "connecting":
            conn_state, detail = "Connecting", S.Demo.detail_connecting
        elif state == "offline":
            conn_state, detail = "Offline", S.Demo.detail_offline
        elif state == "portal-down":
            conn_state, detail = "Offline", S.Demo.detail_portal_down
        elif state == "failed":
            conn_state, detail = "Failed", S.Demo.detail_failed
        elif state == "captcha":
            conn_state, detail = "CaptchaRequired", S.Demo.detail_captcha

        awaiting = state == "captcha"
        network = {
            "kind": "Wireless",
            "ssid": "SNNU" if state != "portal-down" else "",
            "ssidReliable": state != "portal-down",
            "ssidAccessDenied": False,
            "interfaceDescription": S.Demo.network_interface,
            "at": "2026-12-17T19:00:00",
        }
        return {
            "state": conn_state,
            "detail": detail,
            "effectiveRule": "SNNU",
            "network": network,
            "networkVersion": self.network_version,
            "port": self.port,
            "guard": {
                "state": "Idle",
                "deviceCount": 3,
                "threshold": int(self.settings.get("deviceGuardThreshold", 2)),
                "statisticPort": self.port,
                "lastProbeAt": S.Demo.last_probe_at,
                "lastProbeOk": True,
                "lastMessage": S.Demo.guard_message,
            },
            "awaitingCaptcha": awaiting,
            "canAuthenticate": True,
            "credentialStatus": S.Protocol.credential_available,
        }

    # ------------------------------------------------------------------ 命令
    def dispatch(self, request: dict) -> dict:
        command = (request or {}).get("command")
        if command == "status":
            return {"success": True, "status": self.status()}
        if command == "settings":
            return {
                "success": True,
                "settings": copy.deepcopy(self.settings),
                "settingsVersion": self.version,
                "status": self.status(),
            }
        if command == "save-settings":
            if request.get("settingsVersion") != self.version:
                return {
                    "success": False,
                    "message": S.Settings.conflict_message,
                    "status": self.status(),
                }
            incoming = request.get("settings")
            if not isinstance(incoming, dict):
                return {"success": False, "message": S.Errors.save_failed, "status": self.status()}
            self.settings = copy.deepcopy(incoming)
            self.version = str(uuid.uuid4())
            return {
                "success": True,
                "message": "",
                "settingsVersion": self.version,
                "status": self.status(),
            }
        if command == "password":
            return {
                "success": True,
                "message": S.Demo.password_saved,
                "status": self.status(),
            }
        if command == "login":
            self.state_name = "connected"
            return {"success": True, "message": S.Demo.logged_in, "status": self.status()}
        if command == "disconnect":
            self.state_name = "offline"
            self.devices = []
            return {"success": True, "message": S.Demo.disconnected, "status": self.status()}
        if command == "captcha":
            return {
                "success": True,
                "captcha": base64.b64encode(self._captcha).decode("ascii"),
                "status": self.status(),
            }
        if command == "captcha-refresh":
            self._captcha_seed += 1
            self._captcha = _png(120, 40, seed=self._captcha_seed)
            return {
                "success": True,
                "captcha": base64.b64encode(self._captcha).decode("ascii"),
                "status": self.status(),
            }
        if command == "captcha-submit":
            self.state_name = "connected"
            return {"success": True, "message": S.Demo.captcha_accepted, "status": self.status()}
        if command == "devices":
            return {"success": True, "devices": copy.deepcopy(self.devices), "status": self.status()}
        if command == "device-offline":
            token = request.get("device") or ""
            remaining = [d for d in self.devices if d.get("id") != token]
            if len(remaining) == len(self.devices):
                return {
                    "success": False,
                    "message": S.Demo.device_offline_failed,
                    "devices": copy.deepcopy(self.devices),
                    "status": self.status(),
                }
            self.devices = remaining
            return {
                "success": True,
                "message": S.Demo.device_offline,
                "devices": copy.deepcopy(self.devices),
                "status": self.status(),
            }
        if command == "probe":
            return {
                "success": True,
                "message": S.Demo.probe_detail,
                "probe": {"success": True, "detail": S.Demo.probe_detail, "elapsedMs": 38},
                "status": self.status(),
            }
        if command == "unlock":
            return {"success": True, "message": S.Demo.unlocked, "status": self.status()}
        if command == "guard-reconnect":
            self.state_name = "connected"
            return {"success": True, "status": self.status()}
        return {"success": False, "message": S.Errors.unknown_command, "status": self.status()}
