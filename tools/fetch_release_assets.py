#!/usr/bin/env python
"""多线程分段下载 GitHub release 资产到本地缓存，并校验 sha256。

GitHub 直连只有 20~30 KB/s，单线程下一个 33MB 的包要二十分钟。
这里按 Range 切成若干段并发拉，实测能到 250 KB/s 以上。

用法：
    python tools/fetch_release_assets.py                # 补齐 2.0.x 全部 exe + 校验文件
    python tools/fetch_release_assets.py --threads 12
"""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor

GH_REPO = "mzh2077/SNNUAutoLogin-GUI"
CACHE = os.path.join(tempfile.gettempdir(), "snnu_gitee_cache")
_op = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def api(path, tries=4):
    last = None
    for i in range(tries):
        try:
            req = urllib.request.Request("https://api.github.com/repos/%s%s" % (GH_REPO, path))
            req.add_header("User-Agent", "snnu-fetch")
            tok = os.environ.get("GH_TOKEN")
            if tok:
                req.add_header("Authorization", "token " + tok)
            return json.load(_op.open(req, timeout=60))
        except Exception as e:  # 直连偶尔被 reset
            last = e
            time.sleep(2 + i * 3)
    raise RuntimeError("GitHub API 失败 %s: %s" % (path, last))


def curl_text(url, tries=8, headers=None):
    for i in range(tries):
        cmd = ["curl", "-sL", "--retry", "2", "--max-time", "120"]
        for h in (headers or []):
            cmd += ["-H", h]
        cmd.append(url)
        r = subprocess.run(cmd, capture_output=True)
        if r.returncode == 0 and r.stdout:
            return r.stdout
        time.sleep(2 + i * 2)
    raise RuntimeError("下载失败: " + url)


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for c in iter(lambda: fh.read(1 << 20), b""):
            h.update(c)
    return h.hexdigest()


def fetch_range(url, start, end, out, headers=None, tries=3):
    cmd = ["curl", "-sL", "--retry", "2", "-r", "%d-%d" % (start, end), "-o", out,
           "--max-time", "900"]
    for h in (headers or []):
        cmd += ["-H", h]
    cmd.append(url)
    for i in range(tries):
        r = subprocess.run(cmd, capture_output=True)
        if r.returncode == 0 and os.path.exists(out) and os.path.getsize(out) == end - start + 1:
            return True
        if os.path.exists(out):
            os.remove(out)
    return False


def download(url, size, dest, threads, headers=None):
    parts = []
    n = max(1, min(threads, size // (2 << 20) or 1))
    step = size // n
    ranges = []
    for i in range(n):
        s = i * step
        e = size - 1 if i == n - 1 else s + step - 1
        ranges.append((s, e))
    tmpdir = dest + ".parts"
    os.makedirs(tmpdir, exist_ok=True)
    with ThreadPoolExecutor(max_workers=n) as ex:
        futs = [ex.submit(fetch_range, url, s, e, os.path.join(tmpdir, "p%d" % i), headers) for i, (s, e) in enumerate(ranges)]
        if not all(f.result() for f in futs):
            raise RuntimeError("分段下载失败: %s" % os.path.basename(dest))
    with open(dest, "wb") as out:
        for i in range(n):
            p = os.path.join(tmpdir, "p%d" % i)
            with open(p, "rb") as fh:
                while True:
                    c = fh.read(1 << 20)
                    if not c:
                        break
                    out.write(c)
            os.remove(p)
    os.rmdir(tmpdir)
    return dest


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--threads", type=int, default=8)
    a = ap.parse_args()
    os.makedirs(CACHE, exist_ok=True)

    rels = [r for r in api("/releases?per_page=60") if r["tag_name"].startswith("2.0.")]
    rels.sort(key=lambda r: r["tag_name"])
    todo = 0
    for r in rels:
        sums = {}
        sf = [x for x in r["assets"] if x["name"].startswith("SHA256SUMS")]
        if sf:
            dest = os.path.join(CACHE, "SHA256SUMS-%s.txt" % r["tag_name"])
            if os.path.exists(dest) and os.path.getsize(dest) > 20:
                txt = open(dest, "rb").read()
            else:
                hd = ["Accept: application/octet-stream"]
                if os.environ.get("GH_TOKEN"):
                    hd.append("Authorization: token " + os.environ["GH_TOKEN"])
                txt = curl_text("https://api.github.com/repos/%s/releases/assets/%d" % (GH_REPO, sf[0]["id"]), headers=hd)
                open(dest, "wb").write(txt)
            for line in txt.decode("utf-8", "replace").splitlines():
                m = re.match(r"([0-9a-f]{64})\s+\*?(.+)", line.strip())
                if m:
                    sums[m.group(2).strip()] = m.group(1)
        for asset in [x for x in r["assets"] if x["name"].lower().endswith(".exe")]:
            dest = os.path.join(CACHE, asset["name"])
            want = sums.get(asset["name"])
            if os.path.exists(dest) and os.path.getsize(dest) == asset["size"]:
                if not want or sha256_of(dest) == want:
                    print("✓ 已有 %s" % asset["name"])
                    continue
            print("↓ %s (%.1f MB) ..." % (asset["name"], asset["size"] / 1048576.0), flush=True)
            # releases/download 的 CDN 偶尔 502，改走 API 资产地址
            api_url = "https://api.github.com/repos/%s/releases/assets/%d" % (GH_REPO, asset["id"])
            hdrs = ["Accept: application/octet-stream"]
            if os.environ.get("GH_TOKEN"):
                hdrs.append("Authorization: token " + os.environ["GH_TOKEN"])
            try:
                download(asset["browser_download_url"], asset["size"], dest, a.threads)
            except RuntimeError:
                print("   CDN 失败，改走 API 资产地址", flush=True)
                download(api_url, asset["size"], dest, a.threads, hdrs)
            got = sha256_of(dest)
            ok = (not want) or got == want
            print("  %s sha=%s%s" % ("OK" if ok else "校验不符", got[:12], "" if ok else " 期望 " + want[:12]))
            if not ok:
                os.remove(dest)
                return 2
            todo += 1
    print("\n完成，本次下载 %d 个文件，缓存目录 %s" % (todo, CACHE))
    return 0


if __name__ == "__main__":
    sys.exit(main())
