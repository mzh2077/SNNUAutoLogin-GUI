#!/usr/bin/env python
"""给指定 tag 在 GitHub 与 Gitee 建 release 并上传资产。

用法：
    GH_TOKEN=xx GITEE_TOKEN=yy python tools/release/release_publish.py 2.1.0 --sha <commit> \
        --exe artifacts/SNNUAutoLogin-Setup-2.1.0.exe \
        --portable artifacts/SNNUAutoLogin-Portable-2.1.0-win-x64.zip --body-file /tmp/body.md

每次发布必须同时带上便携包（--portable），SHA256SUMS.txt 会同时列出安装包和便携包。
GitHub Release 发布后，.github/workflows/beta_packages.yml 会自动把该版本的 Linux、
macOS 与 Android 客户端包（文件名带 -beta）和 SHA256SUMS-beta.txt 附到同一个 Release 上，
随后调用 tools/release/sync_to_gitee.py 把代码、tag 和全部 Release 资产同步到 Gitee
（使用仓库 Actions secret GITEE_TOKEN；本脚本若检测到同一环境变量也会在发布时先建 Gitee release）。
"""

import argparse
import base64
import hashlib
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

GH_REPO = "mzh2077/SNNUAutoLogin-GUI"
GITEE_OWNER, GITEE_REPO = "marike_86", "SNNUAutoLogin-GUI"
SELF = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
_op = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def call(url, method="GET", body=None, headers=None, raw=False, timeout=600):
    data = None
    hd = {"User-Agent": "snnu-release"}
    if body is not None:
        if isinstance(body, bytes):
            data = body
            hd["Content-Type"] = "application/octet-stream"
        else:
            data = json.dumps(body).encode()
            hd["Content-Type"] = "application/json"
    hd.update(headers or {})
    req = urllib.request.Request(url, data=data, method=method, headers=hd)
    try:
        resp = _op.open(req, timeout=timeout)
        payload = resp.read()
        return payload if raw else (json.loads(payload) if payload.strip() else {})
    except urllib.error.HTTPError as e:
        raise RuntimeError("%s %s -> %d %s" % (method, url, e.code, e.read().decode("utf-8", "replace")[:400]))


def gh(path, method="GET", body=None, upload=False):
    base = "https://uploads.github.com/repos/" + GH_REPO if upload else "https://api.github.com/repos/" + GH_REPO
    return call(base + path, method, body, {"Authorization": "token " + os.environ["GH_TOKEN"]})


def multipart(name, blob):
    boundary = "----snnu" + hashlib.md5(os.urandom(8)).hexdigest()
    parts = [("--" + boundary + "\r\n").encode(),
             ('Content-Disposition: form-data; name="file"; filename="%s"\r\n' % name).encode(),
             b"Content-Type: application/octet-stream\r\n\r\n", blob, b"\r\n",
             ("--" + boundary + "--\r\n").encode()]
    return b"".join(parts), "multipart/form-data; boundary=" + boundary


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("tag")
    ap.add_argument("--sha", required=True, help="GitHub 侧 tag 指向的 commit")
    ap.add_argument("--exe", required=True, help="Windows 安装包路径")
    ap.add_argument("--portable", required=True, help="Windows 便携包 zip 路径（每次发布都必须带上）")
    ap.add_argument("--body-file", required=True)
    a = ap.parse_args()
    body = open(a.body_file, encoding="utf-8").read().strip()
    beta_note = (
        "\n\n### Linux、macOS 与 Android 客户端（Beta）\n\n"
        "Linux 桌面 / 命令行、macOS 和 Android 客户端目前还是 beta，包名带 `-beta`，"
        "由 CI 自动附在同一个 GitHub Release 下，校验和见 `SHA256SUMS-beta.txt`。"
        "安装说明见仓库里的 `Linux/README.md`、`Mac/README.md` 与 `Android/README.md`。"
    )
    gh_body = body if "Beta）" in body else body + beta_note

    exe_name = os.path.basename(a.exe)
    portable_name = os.path.basename(a.portable)
    exe_blob = open(os.path.join(SELF, a.exe), "rb").read()
    portable_blob = open(os.path.join(SELF, a.portable), "rb").read()
    sums_text = "".join(
        "%s  %s\n" % (hashlib.sha256(data).hexdigest(), name)
        for name, data in ((exe_name, exe_blob), (portable_name, portable_blob))
    )
    sums_blob = sums_text.encode()

    # --- GitHub: tag ---
    # 未确认 tag 指向候选提交前禁止上传；创建冲突只在实际目标一致时允许重试。
    try:
        gh("/git/refs", "POST", {"ref": "refs/tags/" + a.tag, "sha": a.sha})
    except RuntimeError:
        pass
    actual_sha = gh("/commits/" + urllib.parse.quote(a.tag, safe=""))["sha"]
    if actual_sha != a.sha:
        raise RuntimeError("Tag %s points to %s, expected %s" % (a.tag, actual_sha, a.sha))
    print("GitHub tag %s -> %s" % (a.tag, a.sha[:8]))

    rels = {r["tag_name"]: r for r in gh("/releases?per_page=100")}
    if a.tag in rels:
        rid = rels[a.tag]["id"]
        gh("/releases/%d" % rid, "PATCH", {"name": a.tag, "body": gh_body, "prerelease": False})
        print("GitHub release 已存在，更新说明 id=%d" % rid)
        assets = {x["name"]: x for x in gh("/releases/%d/assets" % rid)}
    else:
        r = gh("/releases", "POST", {"tag_name": a.tag, "name": a.tag, "body": gh_body,
                                     "prerelease": False, "draft": True})
        rid, assets = r["id"], {}
        print("GitHub release 已创建 id=%d" % rid)

    # 同名资产必须与本次构建一致；不能给旧资产生成新哈希，也不能盲目覆盖公开版本。
    for name, data in ((exe_name, exe_blob), (portable_name, portable_blob), ("SHA256SUMS.txt", sums_blob)):
        digest = "sha256:" + hashlib.sha256(data).hexdigest()
        if name in assets:
            if assets[name].get("digest") != digest:
                raise RuntimeError("Existing asset differs or has no verifiable digest: " + name)
            print("  已验证（已存在）%s" % name)
            continue
        up = gh("/releases/%d/assets?name=%s" % (rid, urllib.parse.quote(name)),
                "POST", data, upload=True)
        if up.get("size") != len(data) or up.get("digest") != digest:
            raise RuntimeError("Uploaded asset could not be verified: " + name)
        print("  上传 %s -> %d bytes" % (name, up.get("size", 0)))
    # 必要资产完整且校验通过后，才让草稿成为公开 release。
    gh("/releases/%d" % rid, "PATCH", {"draft": False, "prerelease": False})

    # --- Gitee ---
    tok = os.environ.get("GITEE_TOKEN")
    if not tok:
        print("无 GITEE_TOKEN，跳过 Gitee")
        return 0
    api = "https://gitee.com/api/v5/repos/%s/%s" % (GITEE_OWNER, GITEE_REPO)
    tok_q = urllib.parse.quote(tok, safe="")
    q = "?access_token=" + tok_q
    grels = {r["tag_name"]: r for r in call(api + "/releases?per_page=100&access_token=" + tok_q)}
    if a.tag in grels:
        gid = grels[a.tag]["id"]
        call(api + "/releases/%d" % gid, "PATCH",
             {"name": a.tag, "body": body, "target_commitish": a.sha, "prerelease": "false",
              "access_token": tok})
        print("Gitee release 已存在，更新说明 id=%d" % gid)
    else:
        r = call(api + "/releases" + q, "POST",
                 {"tag_name": a.tag, "name": a.tag, "body": body,
                  "target_commitish": a.sha, "prerelease": "false"})
        gid = r["id"]
        print("Gitee release 已创建 id=%d" % gid)

    ghave = {}
    try:
        for x in call(api + "/releases/%d/attach_files?access_token=%s" % (gid, tok_q)):
            ghave[x.get("title") or x.get("name") or ""] = x.get("id")
    except RuntimeError:
        pass
    for name, data in ((exe_name, exe_blob), (portable_name, portable_blob), ("SHA256SUMS.txt", sums_blob)):
        if name in ghave:
            if name == "SHA256SUMS.txt" and ghave[name]:
                call(api + "/releases/%d/attach_files/%d?access_token=%s" % (gid, ghave[name], tok_q), "DELETE")
            else:
                print("  跳过（已上传）%s" % name)
                continue
        mp, ct = multipart(name, data)
        out = call(api + "/releases/%d/attach_files?access_token=%s" % (gid, tok_q),
                   "POST", mp, {"Content-Type": ct}, timeout=1800)
        print("  上传 %s" % name)
    print("\n完成：https://gitee.com/%s/%s/releases/tag/%s" % (GITEE_OWNER, GITEE_REPO, a.tag))
    return 0


if __name__ == "__main__":
    sys.exit(main())
