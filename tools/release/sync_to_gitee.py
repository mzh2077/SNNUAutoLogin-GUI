#!/usr/bin/env python
"""把 GitHub 仓库的代码、tag、2.x 系列 release 同步到 Gitee。

用法：
    GITEE_TOKEN=xxxx python tools/release/sync_to_gitee.py            # 完整执行
    GITEE_TOKEN=xxxx python tools/release/sync_to_gitee.py --dry-run  # 只打印计划
    GITEE_TOKEN=xxxx python tools/release/sync_to_gitee.py --skip-code # 只同步 release
    GITEE_TOKEN=xxxx python tools/release/sync_to_gitee.py --only 2.1.0 # 只同步指定版本

凭据只从环境变量读，不落盘。GitHub Release 发布后，`.github/workflows/beta_packages.yml`
在附完 Linux/macOS/Android beta 包后会调用本脚本（读取仓库 secret `GITEE_TOKEN`），
把 main、tag 和全部 Release 资产同步到 Gitee，无需手动执行。
"""

import argparse
import hashlib
import http.client
import json
import os
import re
import subprocess
import sys
import time
import tempfile
import urllib.error
import urllib.parse
import urllib.request

GH_REPO = "mzh2077/SNNUAutoLogin-GUI"
GITEE_OWNER = "marike_86"
GITEE_REPO = "SNNUAutoLogin-GUI"
GITEE_API = "https://gitee.com/api/v5"
GITEE_HTTPS = "https://gitee.com/%s/%s.git" % (GITEE_OWNER, GITEE_REPO)

# 只同步这些 tag 前缀的 release 资产（保留历史 2.0.x，并纳入 2.1.x）
TAG_PREFIXES = ("2.0.", "2.1.")
# 同步全部 release 资产（安装包、便携包、Linux/macOS/Android beta 包与校验文件）
# 不再过滤，Gitee 与 GitHub Release 保持一致
ASSET_KEEP = re.compile(r".+")

CACHE = os.path.join(tempfile.gettempdir(), "snnu_gitee_cache")
REPO_DIR = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

_opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def log(msg):
    print(msg, flush=True)


def gh_api(path):
    tok = os.environ.get("GH_TOKEN")
    req = urllib.request.Request("https://api.github.com" + path)
    req.add_header("User-Agent", "snnu-sync")
    if tok:
        req.add_header("Authorization", "token " + tok)
    return json.load(_opener.open(req, timeout=60))


def gitee_api(method, path, params=None, form=None, timeout=120, retries=4):
    tok = os.environ.get("GITEE_TOKEN")
    params = dict(params or {})
    if tok:
        params["access_token"] = tok
    elif method != "GET":
        raise RuntimeError("缺少环境变量 GITEE_TOKEN")
    url = GITEE_API + path
    data = None
    headers = {"User-Agent": "snnu-sync"}
    if form is not None:
        body, ctype = _multipart(form)
        data = body
        headers["Content-Type"] = ctype
        url += "?" + urllib.parse.urlencode(params)
    else:
        if method in ("GET", "DELETE"):
            url += "?" + urllib.parse.urlencode(params)
        else:
            data = json.dumps(params).encode()
            headers["Content-Type"] = "application/json;charset=UTF-8"

    last_err = None
    for attempt in range(1, max(1, retries) + 1):
        req = urllib.request.Request(url, data=data, method=method, headers=headers)
        try:
            raw = _opener.open(req, timeout=timeout).read()
            return json.loads(raw) if raw.strip() else {}
        except urllib.error.HTTPError as e:
            detail = e.read().decode("utf-8", "replace")[:400]
            if e.code in (429, 500, 502, 503, 504) and attempt < retries:
                wait = 5 * attempt
                log("        Gitee %s %s -> HTTP %d（第 %d/%d 次），%ds 后重试..." % (
                    method, path, e.code, attempt, retries, wait))
                time.sleep(wait)
                last_err = RuntimeError("Gitee %s %s -> HTTP %d: %s" % (method, path, e.code, detail))
                continue
            raise RuntimeError("Gitee %s %s -> HTTP %d: %s" % (method, path, e.code, detail))
        except (urllib.error.URLError, TimeoutError, OSError, http.client.HTTPException) as e:
            last_err = e
            if attempt < retries:
                wait = 5 * attempt
                log("        Gitee %s %s 网络超时/中断（第 %d/%d 次）：%s，%ds 后重试..." % (
                    method, path, attempt, retries, e, wait))
                time.sleep(wait)
                continue
            raise RuntimeError("Gitee %s %s 多次重试仍失败: %s" % (method, path, e)) from e
    raise last_err


def _multipart(fields):
    """fields: [(name, value, filename, content_type)]，value 为 bytes 或 str。"""
    boundary = "----snnu" + hashlib.md5(os.urandom(8)).hexdigest()
    out = []
    for name, value, filename, ctype in fields:
        out.append(("--" + boundary + "\r\n").encode())
        if filename:
            out.append(
                ('Content-Disposition: form-data; name="%s"; filename="%s"\r\n' % (name, filename)).encode()
            )
            out.append(("Content-Type: %s\r\n\r\n" % ctype).encode())
            out.append(value if isinstance(value, bytes) else value.encode())
        else:
            out.append(('Content-Disposition: form-data; name="%s"\r\n\r\n' % name).encode())
            out.append(value if isinstance(value, bytes) else str(value).encode())
        out.append(b"\r\n")
    out.append(("--" + boundary + "--\r\n").encode())
    return b"".join(out), "multipart/form-data; boundary=" + boundary


def _mask(s):
    return re.sub(r"://[^@/]+@", "://***@", str(s))


def run_git(args, cwd):
    log("  $ git " + " ".join(_mask(a) for a in args))
    p = subprocess.run(["git"] + args, cwd=cwd, capture_output=True, text=True)
    if p.returncode != 0:
        raise RuntimeError("git 失败: %s\n%s\n%s" % (_mask(" ".join(args)), _mask(p.stdout), _mask(p.stderr)))
    return (p.stdout or "").strip()


def remote_url_with_token():
    """把 token 拼进 URL；只在本进程内存里用，不写入 git config。"""
    tok = os.environ["GITEE_TOKEN"]
    user = os.environ.get("GITEE_USER", "ifm2077")
    return "https://%s:%s@gitee.com/%s/%s.git" % (
        user,
        urllib.parse.quote(tok, safe=""),
        GITEE_OWNER,
        GITEE_REPO,
    )


def sync_code(repo, dry, only_tags=None, ref="HEAD"):
    log("\n[1/3] 代码与 tag")
    local_tags = set(run_git(["tag", "-l"], repo).split())
    if only_tags:
        local_tags &= set(only_tags)
    remote = run_git(["ls-remote", GITEE_HTTPS], repo)
    remote_tags = set()
    remote_main = None
    for line in remote.splitlines():
        sha, _, refname = line.partition("\t")
        if refname == "refs/heads/main":
            remote_main = sha
        if refname.startswith("refs/tags/"):
            remote_tags.add(refname[len("refs/tags/"):].rstrip("^{}"))
    missing = sorted(local_tags - remote_tags)
    log("  本地 tag %d 个，Gitee 已有 %d 个，缺 %d 个" % (len(local_tags), len(remote_tags), len(missing)))
    log("  缺失: " + (", ".join(missing) if missing else "无"))

    if dry:
        log("  [dry-run] 会推送 %s -> main 与 %d 个 tag" % (ref, len(missing)))
        return

    url = remote_url_with_token()
    # 本机用 GitHub API 推送时提交号会和 local 不同，但内容树完全一致；
    # 这里内容树相同时用 --force-with-lease 对齐 Gitee main，避免无意义的 non-fast-forward。
    align = False
    if remote_main:
        run_git(["fetch", url, "refs/heads/main:refs/remotes/gitee/sync-main"], repo)
        local_tree = run_git(["rev-parse", ref + "^{tree}"], repo)
        remote_tree = run_git(["rev-parse", "refs/remotes/gitee/sync-main^{tree}"], repo)
        local_sha = run_git(["rev-parse", ref], repo)
        if local_tree == remote_tree and local_sha != remote_main:
            log("  Gitee main 与待推内容树一致但提交号不同，安全对齐 Gitee main")
            align = True
    if align:
        run_git(["push", "--force-with-lease=refs/heads/main:%s" % remote_main,
                 url, "%s:refs/heads/main" % ref], repo)
    else:
        run_git(["push", url, "%s:refs/heads/main" % ref], repo)
    if missing:
        run_git(["push", url] + ["refs/tags/%s:refs/tags/%s" % (t, t) for t in missing], repo)
    log("  代码与 tag 推送完成")


def _file_sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def download(asset, tag=None):
    os.makedirs(CACHE, exist_ok=True)
    name = asset["name"]
    # 本地构建产物优先，用 GitHub 返回的 sha256 digest 校验，省去从 GitHub 下载
    local = os.path.join(REPO_DIR, "artifacts", name)
    digest = (asset.get("digest") or "").lower()
    if os.path.exists(local) and os.path.getsize(local) == asset["size"]:
        if not digest.startswith("sha256:") or _file_sha256(local) == digest[len("sha256:"):]:
            log("  （本地产物）%s" % name)
            return local
        log("  （本地产物校验不符，跳过）%s" % name)
    # 每个版本都有同名 SHA256SUMS*.txt，按 tag 分开缓存，避免互相覆盖
    if tag and not name.lower().endswith(".exe"):
        dest = os.path.join(CACHE, "%s_%s" % (tag, name))
    else:
        dest = os.path.join(CACHE, name)
    if os.path.exists(dest) and os.path.getsize(dest) == asset["size"]:
        if not digest.startswith("sha256:") or _file_sha256(dest) == digest[len("sha256:"):]:
            log("  （缓存命中）%s" % name)
            return dest
        os.remove(dest)
    req = urllib.request.Request(asset["browser_download_url"])
    req.add_header("User-Agent", "snnu-sync")
    tok = os.environ.get("GH_TOKEN")
    if tok and asset.get("id"):
        # 走 API 资产接口，避免 github.com 下载域名在部分网络被拦
        req = urllib.request.Request(
            "https://api.github.com/repos/%s/releases/assets/%s" % (GH_REPO, asset["id"]))
        req.add_header("User-Agent", "snnu-sync")
        req.add_header("Accept", "application/octet-stream")
        req.add_header("Authorization", "token " + tok)
    with _opener.open(req, timeout=600) as resp, open(dest, "wb") as fh:
        while True:
            chunk = resp.read(1 << 20)
            if not chunk:
                break
            fh.write(chunk)
    got = os.path.getsize(dest)
    if asset["size"] and got != asset["size"]:
        raise RuntimeError("下载大小不符 %s: %d != %d" % (asset["name"], got, asset["size"]))
    return dest


def _gitee_asset_same(asset, old):
    """Gitee 附件列表只有大小没有摘要：大小不同直接判不同；
    校验和这类小文本再下载回来按 GitHub 的 sha256 digest 比对一遍。"""
    if int(old.get("size") or -1) != int(asset.get("size") or 0):
        return False
    digest = (asset.get("digest") or "").lower()
    if digest.startswith("sha256:") and asset["name"].lower().endswith(".txt") and asset["size"] <= (1 << 20):
        try:
            req = urllib.request.Request(old["browser_download_url"])
            req.add_header("User-Agent", "snnu-sync")
            data = _opener.open(req, timeout=30).read()
            return hashlib.sha256(data).hexdigest() == digest[len("sha256:"):]
        except Exception:
            return False
    return True


def sync_releases(dry, only=None):
    log("\n[2/3] 读取 GitHub release")
    rels = gh_api("/repos/%s/releases?per_page=60" % GH_REPO)
    if only:
        targets = [r for r in rels if not r["draft"] and r["tag_name"] in only]
        if not targets:
            raise RuntimeError("未找到指定 release tag: %s" % ", ".join(sorted(only)))
    else:
        targets = [r for r in rels if r["tag_name"].startswith(TAG_PREFIXES) and not r["draft"]]
    targets.sort(key=lambda r: [int(x) for x in re.findall(r"\d+", r["tag_name"])])
    log("  命中 %d 个版本: %s" % (len(targets), ", ".join(r["tag_name"] for r in targets)))

    existing = {r["tag_name"]: r for r in gitee_api("GET", "/repos/%s/%s/releases" % (GITEE_OWNER, GITEE_REPO),
                                                    {"page": 1, "per_page": 100})}
    log("  Gitee 现有 release %d 个" % len(existing))

    for r in targets:
        keep = [a for a in r["assets"] if ASSET_KEEP.search(a["name"])]
        size = sum(a["size"] for a in keep) / 1048576.0
        state = "已存在" if r["tag_name"] in existing else "新建"
        log("  %-8s %-6s body=%d字 资产=%d (%.1f MB)" % (r["tag_name"], state, len(r["body"] or ""), len(keep), size))
        if dry:
            for a in keep:
                log("        + %s" % a["name"])
            continue

        gid = existing.get(r["tag_name"])
        if gid:
            gid = gid["id"]
            gitee_api("PATCH", "/repos/%s/%s/releases/%d" % (GITEE_OWNER, GITEE_REPO, gid),
                      {"tag_name": r["tag_name"],
                       "name": r["name"] or r["tag_name"], "body": r["body"] or "",
                       "prerelease": "true" if r["prerelease"] else "false"})
            log("        更新说明")
        else:
            tip = run_git(["rev-parse", r["tag_name"] + "^{commit}"], REPO_DIR)
            created = gitee_api("POST", "/repos/%s/%s/releases" % (GITEE_OWNER, GITEE_REPO),
                                {"tag_name": r["tag_name"],
                                 "name": r["name"] or r["tag_name"],
                                 "body": r["body"] or "",
                                 "target_commitish": tip,
                                 "prerelease": "true" if r["prerelease"] else "false"})
            gid = created["id"]
            log("        已创建 release id=%s" % gid)

        have = {a["name"]: a for a in gitee_api("GET",
                "/repos/%s/%s/releases/%d/attach_files" % (GITEE_OWNER, GITEE_REPO, gid))}
        for a in keep:
            old = have.get(a["name"])
            if old is not None:
                # 同名附件一致才跳过；重打的包内容变了就删掉旧附件再传（Gitee 没有覆盖接口）
                if _gitee_asset_same(a, old):
                    log("        跳过（已上传）%s" % a["name"])
                    continue
                log("        替换 %s（Gitee %s 字节 → GitHub %s 字节）" % (a["name"], old.get("size"), a["size"]))
                gitee_api("DELETE", "/repos/%s/%s/releases/%d/attach_files/%s" % (
                    GITEE_OWNER, GITEE_REPO, gid, old["id"]))
                time.sleep(1)
            path = download(a, r["tag_name"])
            log("        上传 %s (%.1f MB) ..." % (a["name"], a["size"] / 1048576.0))
            with open(path, "rb") as fh:
                blob = fh.read()
            gitee_api("POST", "/repos/%s/%s/releases/%d/attach_files" % (GITEE_OWNER, GITEE_REPO, gid),
                      form=[("file", blob, a["name"], "application/octet-stream")], timeout=1200)
            log("        完成 %s" % a["name"])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--skip-code", action="store_true")
    ap.add_argument("--only", default="", help="只同步指定 tag，多个用逗号分隔，例如 2.1.0")
    ap.add_argument("--ref", default="HEAD", help="推送到 Gitee main 的本地引用，默认 HEAD")
    args = ap.parse_args()
    only = {t.strip() for t in args.only.split(",") if t.strip()}

    if not args.dry_run and not os.environ.get("GITEE_TOKEN"):
        log("缺少环境变量 GITEE_TOKEN")
        return 2
    repo = REPO_DIR
    log("仓库: %s" % repo)
    if not args.skip_code:
        sync_code(repo, args.dry_run, only or None, args.ref)
    sync_releases(args.dry_run, only)
    log("\n[3/3] 完成")
    return 0


if __name__ == "__main__":
    sys.exit(main())
