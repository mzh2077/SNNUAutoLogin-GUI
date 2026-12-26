#!/usr/bin/env python
"""只读检查各平台版本号是否与 Directory.Build.props 中的 <SnnuVersion> 一致。

用法：
    python tools/release/check_versions.py
退出码 0 表示全部一致，1 表示存在不一致。脚本不修改任何文件。
"""

import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8")


def first(pattern, text, rel):
    m = re.search(pattern, text, re.M)
    if not m:
        raise ValueError(f"{rel}: 未找到 {pattern}")
    return m.group(1).strip()


def version_code(version):
    nums = [int(x) for x in re.findall(r"\d+", version)[:3]]
    while len(nums) < 3:
        nums.append(0)
    return nums[0] * 10000 + nums[1] * 100 + nums[2]


def main():
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    checks = []

    def add(label, actual, expected):
        checks.append((label, str(actual), str(expected), str(actual) == str(expected)))

    props_rel = "Directory.Build.props"
    props = read(props_rel)
    base = first(r"<SnnuVersion>([^<]+)</SnnuVersion>", props, props_rel)
    full = base + ".0" if base.count(".") == 2 else base

    add(f"{props_rel}: SnnuVersion", base, base)

    def resolve_msbuild_ver(raw):
        return raw.replace("$(SnnuVersionFull)", full).replace("$(SnnuVersion)", base)

    win_rel = "Windows/SNNUAutoLogin.csproj"
    win = read(win_rel)
    add(f"{win_rel}: Version", resolve_msbuild_ver(first(r"<Version>([^<]+)</Version>", win, win_rel)), base)
    add(f"{win_rel}: FileVersion", resolve_msbuild_ver(first(r"<FileVersion>([^<]+)</FileVersion>", win, win_rel)), full)
    add(f"{win_rel}: AssemblyVersion", resolve_msbuild_ver(first(r"<AssemblyVersion>([^<]+)</AssemblyVersion>", win, win_rel)), full)

    iss_rel = "installer/SNNUAutoLogin.iss"
    iss = read(iss_rel)
    add(f"{iss_rel}: AppVer", first(r'#define\s+AppVer\s+"([^"]+)"', iss, iss_rel), base)
    add(f"{iss_rel}: AppVerFull", first(r'#define\s+AppVerFull\s+"([^"]+)"', iss, iss_rel), full)

    mac_rel = "Mac/Agent/SNNUAutoLogin.Mac.Agent.csproj"
    mac = read(mac_rel)
    add(f"{mac_rel}: Version", resolve_msbuild_ver(first(r"<Version>([^<]+)</Version>", mac, mac_rel)), base)
    add(f"{mac_rel}: FileVersion", resolve_msbuild_ver(first(r"<FileVersion>([^<]+)</FileVersion>", mac, mac_rel)), full)
    add(f"{mac_rel}: AssemblyVersion", resolve_msbuild_ver(first(r"<AssemblyVersion>([^<]+)</AssemblyVersion>", mac, mac_rel)), full)

    plist_rel = "Mac/packaging/Info.plist"
    plist = read(plist_rel)
    for key in ("CFBundleShortVersionString", "CFBundleVersion"):
        m = re.search(rf"<key>{key}</key>\s*<string>([^<]+)</string>", plist)
        add(f"{plist_rel}: {key}", m.group(1).strip() if m else "缺失", "__VERSION__")

    linux_rel = "Linux/DesktopGtk/snnuautologin_desktop/__init__.py"
    linux = read(linux_rel)
    add(f"{linux_rel}: __version__", first(r'__version__\s*=\s*"([^"]+)"', linux, linux_rel), base)

    linux_readme_rel = "Linux/README.md"
    linux_readme = read(linux_readme_rel)
    add(
        f"{linux_readme_rel}: 安装示例 version",
        first(r"^version=([^\s]+)$", linux_readme, linux_readme_rel),
        base,
    )

    meta_rel = "Linux/packaging/cn.edu.snnu.SNNUAutoLogin.metainfo.xml"
    meta = ET.parse(ROOT / meta_rel).getroot()
    releases = meta.findall(".//release")
    if not releases:
        add(f"{meta_rel}: release", "缺失", base)
    else:
        add(f"{meta_rel}: 最新 release", releases[0].get("version", ""), base)

    android_rel = "Android/SnnuAndroid.csproj"
    android = read(android_rel)
    add(
        f"{android_rel}: ApplicationDisplayVersion",
        first(r"<ApplicationDisplayVersion>([^<]+)</ApplicationDisplayVersion>", android, android_rel),
        base,
    )
    add(
        f"{android_rel}: ApplicationVersion",
        first(r"<ApplicationVersion>([^<]+)</ApplicationVersion>", android, android_rel),
        version_code(base),
    )

    width = max(len(c[0]) for c in checks)
    bad = 0
    for label, actual, expected, ok in checks:
        mark = "OK  " if ok else "FAIL"
        extra = "" if ok else f" (期望 {expected})"
        print(f"[{mark}] {label.ljust(width)} = {actual}{extra}")
        if not ok:
            bad += 1

    print(f"\n基准版本 {base}（versionCode {version_code(base)}）：{len(checks)} 项检查，{bad} 项不一致。")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
