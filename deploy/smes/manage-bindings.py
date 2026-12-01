#!/usr/bin/env python3
"""Maintain the current Shimo assignee for a verified ChronoIsle account."""
import argparse
import fcntl
import json
import os
from pathlib import Path
import subprocess
import tempfile
import uuid


def account_id(email):
    result = subprocess.run(
        ["docker", "exec", "-i", "project-accounts-postgres", "psql", "-X", "-Atq",
         "-v", "ON_ERROR_STOP=1", "-v", "mail=" + email.strip(), "-U", "postgres", "-d", "identity_db"],
        input="select id from email_users where lower(email)=lower(:'mail') and verified_at is not null;",
        text=True, check=True, capture_output=True)
    if not result.stdout.strip():
        raise SystemExit("未找到已验证的时屿账号")
    return str(uuid.UUID(result.stdout.strip()))


def main():
    parser = argparse.ArgumentParser(description="按时屿登录邮箱维护服务器上的石墨执行人绑定")
    actions = parser.add_subparsers(dest="action", required=True)
    for name in ("get", "set", "remove"):
        sub = actions.add_parser(name)
        sub.add_argument("email")
        if name == "set":
            sub.add_argument("assignee", help="与石墨「任务执行人」完全相同的姓名")
    args = parser.parse_args()
    owner = account_id(args.email)
    path = Path("/opt/1panel/www/private/chronoisle-smes/bindings.json")
    with path.with_suffix(".lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        config = json.loads(path.read_text(encoding="utf-8"))
        accounts = config["accounts"]
        before = accounts.get(owner)
        if args.action == "set":
            name = args.assignee.strip()
            if not name:
                parser.error("请填写执行人")
            accounts[owner] = name
        elif args.action == "remove":
            accounts.pop(owner, None)
        if before != accounts.get(owner):
            with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as out:
                try:
                    json.dump(config, out, ensure_ascii=False, indent=2)
                    out.flush()
                    os.fsync(out.fileno())
                    os.fchown(out.fileno(), path.stat().st_uid, path.stat().st_gid)
                    os.fchmod(out.fileno(), path.stat().st_mode & 0o777)
                    os.replace(out.name, path)
                finally:
                    if os.path.exists(out.name):
                        os.unlink(out.name)
        print(args.email, accounts.get(owner, "未绑定"))


if __name__ == "__main__":
    main()
