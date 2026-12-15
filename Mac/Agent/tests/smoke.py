#!/usr/bin/env python3
"""macOS 后台冒烟测试：连 Unix 域套接字发 status / settings，核对在线协议。

需要先启动 snnuautologin agent，并让两边使用同一个 SNNUAUTOLOGIN_HOME。
"""

from __future__ import annotations

import json
import os
import socket
import struct
import sys
import time
from pathlib import Path

MAX_MESSAGE = 1_048_576


def socket_path() -> str:
    if len(sys.argv) > 1:
        return sys.argv[1]
    home = os.environ.get("SNNUAUTOLOGIN_HOME")
    if not home:
        home = os.path.join(os.path.expanduser("~"), "Library", "Application Support", "SNNUAutoLogin")
    return os.path.join(home, "agent.sock")


def connect(path: str) -> socket.socket:
    last: Exception | None = None
    deadline = time.time() + 12
    while time.time() < deadline:
        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        sock.settimeout(10)
        try:
            sock.connect(path)
            return sock
        except OSError as exc:
            last = exc
            sock.close()
            time.sleep(0.15)
    raise SystemExit(f"无法连接后台套接字 {path}: {last}")


def read_exact(sock: socket.socket, size: int) -> bytes:
    data = bytearray()
    while len(data) < size:
        chunk = sock.recv(size - len(data))
        if not chunk:
            raise SystemExit("后台提前关闭连接")
        data.extend(chunk)
    return bytes(data)


def request(path: str, payload: dict) -> dict:
    body = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    if len(body) > MAX_MESSAGE:
        raise SystemExit("请求过大")
    with connect(path) as sock:
        sock.sendall(struct.pack(">I", len(body)) + body)
        (length,) = struct.unpack(">I", read_exact(sock, 4))
        if length == 0 or length > MAX_MESSAGE:
            raise SystemExit("回包长度无效")
        return json.loads(read_exact(sock, length).decode("utf-8"))


def main() -> int:
    path = socket_path()
    status = request(path, {"command": "status"})
    if not status.get("success") or not isinstance(status.get("status"), dict):
        raise SystemExit(f"status 失败: {status}")
    state = status["status"].get("state")
    if not isinstance(state, str) or not state:
        raise SystemExit(f"status 缺少 state: {status}")
    print(f"ok   status state={state} port={status['status'].get('port')}")

    settings = request(path, {"command": "settings"})
    if not settings.get("success") or not isinstance(settings.get("settings"), dict):
        raise SystemExit(f"settings 失败: {settings}")
    saved = settings["settings"]
    if "connectionRules" not in saved or "checkIntervalSeconds" not in saved:
        raise SystemExit(f"settings 字段不完整: {saved}")
    print(f"ok   settings version={settings.get('settingsVersion')}")

    # 保存一份合法设置，确认写入链路和版本校验正常。
    incoming = dict(saved)
    incoming["checkIntervalSeconds"] = 9
    reply = request(path, {
        "command": "save-settings",
        "settings": incoming,
        "settingsVersion": settings.get("settingsVersion"),
    })
    if not reply.get("success"):
        raise SystemExit(f"save-settings 失败: {reply}")
    reloaded = request(path, {"command": "settings"})
    if reloaded["settings"].get("checkIntervalSeconds") != 9:
        raise SystemExit(f"设置没有落盘: {reloaded}")
    print("ok   save-settings round trip")

    stale = request(path, {
        "command": "save-settings",
        "settings": incoming,
        "settingsVersion": settings.get("settingsVersion"),
    })
    if stale.get("success"):
        raise SystemExit("旧 settingsVersion 不应被接受")
    print("ok   stale settings version rejected")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
