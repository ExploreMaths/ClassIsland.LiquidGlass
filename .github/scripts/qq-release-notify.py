#!/usr/bin/env python3
"""Push a QQ group message when a GitHub Release is published."""

import json
import os
import sys
import urllib.error
import urllib.request

TOKEN_URL = "https://bots.qq.com/app/getAppAccessToken"
API_BASE = "https://api.sgroup.qq.com"


def post_json(url, payload, headers, timeout=15):
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(
        url,
        data=data,
        headers={"Content-Type": "application/json", **headers},
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", "replace")
            try:
                return resp.status, json.loads(raw)
            except json.JSONDecodeError:
                return resp.status, {"raw": raw}
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            body = json.loads(raw)
        except json.JSONDecodeError:
            body = {"raw": raw}
        return e.code, body


def require_env(name):
    value = os.environ.get(name, "").strip()
    if not value:
        print(f"::error::missing required secret/env: {name}", file=sys.stderr)
        sys.exit(1)
    return value


def main():
    app_id = require_env("QQ_BOT_APP_ID")
    app_secret = require_env("QQ_BOT_APP_SECRET")
    group_openid = require_env("QQ_GROUP_OPENID")

    tag = os.environ.get("RELEASE_TAG", "").strip() or "未知版本"
    name = os.environ.get("RELEASE_NAME", "").strip()
    url = os.environ.get("RELEASE_URL", "").strip()
    body = os.environ.get("RELEASE_BODY", "").strip()
    prerelease = os.environ.get("RELEASE_PRERELEASE", "").strip().lower() == "true"

    status, token_resp = post_json(
        TOKEN_URL,
        {"appId": app_id, "clientSecret": app_secret},
        {},
        timeout=15,
    )
    access_token = token_resp.get("access_token", "") if isinstance(token_resp, dict) else ""
    if status != 200 or not access_token:
        print(f"::error::failed to get QQ access token (HTTP {status}): {token_resp}", file=sys.stderr)
        sys.exit(1)

    title = name if name and name != tag else f"ClassIsland.LiquidGlass {tag}"
    lines = [f"【{'预发布' if prerelease else '新版本发布'}】{title}"]
    if name and name != tag:
        lines.append(f"版本：{tag}")
    if body:
        summary = " ".join(body.split())
        if len(summary) > 360:
            summary = summary[:360].rstrip() + "…"
        lines.append(summary)
    if url:
        lines.append(url)

    def send(content):
        return post_json(
            f"{API_BASE}/v2/groups/{group_openid}/messages",
            {"content": content, "msg_type": 0},
            {"Authorization": f"QQBot {access_token}"},
            timeout=15,
        )

    content = "\n".join(lines)
    status, resp = send(content)
    ok = status == 200 and isinstance(resp, dict) and bool(resp.get("id"))
    if not ok and url:
        # QQ 官方要求消息内 URL 先在控制台配置白名单；未配置时退回纯文本，至少把发版消息送达。
        print(f"::warning::send with URL failed (HTTP {status}): {resp}; retrying without URL", file=sys.stderr)
        lines = [line for line in lines if line != url]
        status, resp = send("\n".join(lines))
        ok = status == 200 and isinstance(resp, dict) and bool(resp.get("id"))

    if not ok:
        print(f"::error::failed to send QQ group message (HTTP {status}): {resp}", file=sys.stderr)
        sys.exit(1)
    print(f"QQ group release notification sent: message_id={resp.get('id')}")


if __name__ == "__main__":
    main()
