#!/usr/bin/env python
"""把本地领先 GitHub main 的提交，用 Git Data API 推上去（git push 在这台机器上常年不通）。

用法：
    GH_TOKEN=xxx python tools/release/push_github_api.py           # 执行
    GH_TOKEN=xxx python tools/release/push_github_api.py --dry-run
"""

import base64
import json
import os
import subprocess
import sys
import urllib.error
import urllib.request

REPO = "mzh2077/SNNUAutoLogin-GUI"
API = "https://api.github.com/repos/" + REPO
SELF = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
_op = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def gh(method, path, body=None):
    req = urllib.request.Request(API + path, method=method,
                                 data=json.dumps(body).encode() if body else None)
    req.add_header("Authorization", "token " + os.environ["GH_TOKEN"])
    req.add_header("User-Agent", "snnu-push")
    req.add_header("Accept", "application/vnd.github+json")
    if body:
        req.add_header("Content-Type", "application/json")
    try:
        raw = _op.open(req, timeout=90).read()
        return json.loads(raw) if raw.strip() else {}
    except urllib.error.HTTPError as e:
        raise RuntimeError("%s %s -> %d %s" % (method, path, e.code, e.read().decode()[:400]))


def git(*args):
    p = subprocess.run(["git"] + list(args), cwd=SELF, capture_output=True, text=True)
    if p.returncode:
        raise RuntimeError("git %s: %s" % (" ".join(args), p.stderr))
    return p.stdout


def main():
    dry = "--dry-run" in sys.argv

    remote = gh("GET", "/git/ref/heads/main")["object"]["sha"]
    # 远端 sha 可能不在本地（用 API 造的提交），此时用 --from 指定本地已知基线
    base = None
    for i, a in enumerate(sys.argv[1:]):
        if a == "--from":
            base = sys.argv[i + 2]
    if base is None:
        have = subprocess.run(["git", "cat-file", "-e", remote], cwd=SELF,
                              capture_output=True).returncode == 0
        if not have:
            print("远端 %s 不在本地，请用 --from <本地基线 sha> 指定" % remote[:8])
            return 1
        base = remote
    log = git("log", "--format=%H %aI", "--reverse", base + "..HEAD").strip().splitlines()
    if not log:
        print("本地没有领先 GitHub main 的提交")
        return 0
    print("GitHub main = %s，本地待推 %d 个提交" % (remote[:8], len(log)))

    parent = remote
    for line in log:
        sha, date = line.split(" ", 1)
        msg = git("log", "-1", "--format=%B", sha).rstrip()
        # 关闭重命名识别与路径转义：重命名要按「删除旧路径 + 新增新路径」提交，非 ASCII 路径保持原样
        files = [f for f in git("-c", "core.quotePath=false", "-c", "diff.renames=false", "show", "--name-only", "--format=", sha).splitlines() if f]
        stat = git("-c", "core.quotePath=false", "-c", "diff.renames=false", "show", "--name-status", "--format=", sha).splitlines()
        deleted = {p.split("\t", 1)[1] for p in stat if p.startswith("D")}
        print("\n%s  %s" % (sha[:8], msg.splitlines()[0][:60]))
        print("   文件: %s" % ", ".join(files))

        if dry:
            parent = sha
            continue

        entries = []
        for f in files:
            if f in deleted:
                entries.append({"path": f, "mode": "100644", "type": "blob", "sha": None})
                continue
            ls = git("-c", "core.quotePath=false", "ls-tree", sha, "--", f).strip()
            mode = ls.split(" ", 1)[0] if ls else "100644"
            # 从 git 对象读原始字节，不读工作区：core.autocrlf 会把工作区变成 CRLF
            p = subprocess.run(["git", "cat-file", "blob", "%s:%s" % (sha, f)],
                               cwd=SELF, capture_output=True)
            if p.returncode:
                raise RuntimeError("git cat-file %s:%s: %s" % (sha, f, p.stderr.decode("utf-8", "replace")))
            blob = gh("POST", "/git/blobs",
                      {"content": base64.b64encode(p.stdout).decode(), "encoding": "base64"})
            entries.append({"path": f, "mode": mode, "type": "blob", "sha": blob["sha"]})

        base_tree = gh("GET", "/git/commits/" + parent)["tree"]["sha"]
        tree = gh("POST", "/git/trees", {"base_tree": base_tree, "tree": entries})
        author = {"name": "SNNU", "email": "mzh2077@users.noreply.github.com", "date": date}
        commit = gh("POST", "/git/commits",
                    {"message": msg, "tree": tree["sha"], "parents": [parent],
                     "author": author, "committer": author})
        print("   -> commit %s" % commit["sha"][:8])
        parent = commit["sha"]

    if dry:
        print("\n[dry-run] 未写入")
        return 0

    gh("PATCH", "/git/refs/heads/main", {"sha": parent, "force": False})
    print("\nmain 已更新到 %s" % parent[:8])
    return 0


if __name__ == "__main__":
    sys.exit(main())
