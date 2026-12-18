"""Linux 界面自己的小偏好（与 Shared/AppSettings 无关）。"""

from __future__ import annotations

import json
import os
from pathlib import Path

from .client import config_dir

DEFAULT_PREFS = {"notifications": False}


def prefs_path() -> Path:
    return config_dir() / "ui.json"


def load_prefs() -> dict:
    result = dict(DEFAULT_PREFS)
    try:
        data = json.loads(prefs_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return result
    if isinstance(data, dict):
        result["notifications"] = bool(data.get("notifications", False))
    return result


def save_prefs(prefs: dict) -> bool:
    target = prefs_path()
    temp = target.with_name(target.name + ".tmp-" + str(os.getpid()))
    try:
        target.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        temp.write_text(
            json.dumps({"notifications": bool(prefs.get("notifications", False))}),
            encoding="utf-8",
        )
        os.chmod(temp, 0o600)
        os.replace(temp, target)
        return True
    except OSError:
        try:
            temp.unlink()
        except OSError:
            pass
        return False
