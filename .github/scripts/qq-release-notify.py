#!/usr/bin/env python3
"""Push a QQ group message when a GitHub Release is published."""

import json
import os
import re
import sys
import urllib.error
import urllib.request

TOKEN_URL = "https://bots.qq.com/app/getAppAccessToken"
API_BASE = "https://api.sgroup.qq.com"
GITHUB_API = "https://api.github.com"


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


def get_json(url, headers, timeout=15):
    req = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8", "replace"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            return e.code, json.loads(raw)
        except json.JSONDecodeError:
            return e.code, {"raw": raw}


def require_env(name):
    value = os.environ.get(name, "").strip()
    if not value:
        print(f"::error::missing required secret/env: {name}", file=sys.stderr)
        sys.exit(1)
    return value


def clean_markdown(text):
    """把 Release 说明转成适合 QQ 文本消息的可读摘要，保留原有换行与分段。"""
    lines = []
    in_code = False
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith("```"):
            in_code = not in_code
            continue
        if in_code:
            continue
        if not line:
            if lines and lines[-1] != "":
                lines.append("")
            continue
        if line.startswith("#"):
            heading = line.lstrip("#").strip()
            if heading:
                if lines and lines[-1] != "":
                    lines.append("")
                lines.append(heading)
            continue
        line = re.sub(r"^[-*+]\s+", "• ", line)
        line = re.sub(r"!\[([^\]]*)\]\([^)]*\)", r"\1", line)
        line = re.sub(r"\[([^\]]+)\]\([^)]*\)", r"\1", line)
        line = line.replace("**", "").replace("__", "").replace("`", "")
        line = re.sub(r"\s+", " ", line).strip()
        if line:
            lines.append(line)
    while lines and lines[-1] == "":
        lines.pop()
    return "\n".join(lines)


def main():
    app_id = require_env("QQ_BOT_APP_ID")
    app_secret = require_env("QQ_BOT_APP_SECRET")
    group_openid = require_env("QQ_GROUP_OPENID")

    tag = os.environ.get("RELEASE_TAG", "").strip() or "未知版本"
    name = os.environ.get("RELEASE_NAME", "").strip()
    url = os.environ.get("RELEASE_URL", "").strip()
    body = os.environ.get("RELEASE_BODY", "").strip()
    prerelease = os.environ.get("RELEASE_PRERELEASE", "").strip().lower() == "true"

    # 手动 workflow_dispatch 测试时事件里没有 Release 详情，按 tag 补查一次。
    if (not url or not body) and tag != "未知版本":
        gh_token = os.environ.get("GITHUB_TOKEN", "").strip()
        gh_repo = os.environ.get("GITHUB_REPOSITORY", "").strip()
        if gh_token and gh_repo:
            status, release = get_json(
                f"{GITHUB_API}/repos/{gh_repo}/releases/tags/{tag}",
                {
                    "Authorization": f"Bearer {gh_token}",
                    "Accept": "application/vnd.github+json",
                    "X-GitHub-Api-Version": "2022-11-28",
                },
            )
            if status == 200 and isinstance(release, dict):
                name = name or (release.get("name") or "").strip()
                url = url or (release.get("html_url") or "").strip()
                body = body or (release.get("body") or "").strip()
                prerelease = prerelease or bool(release.get("prerelease"))
            else:
                print(f"::warning::failed to fetch release {tag} (HTTP {status}): {release}", file=sys.stderr)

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
    summary = clean_markdown(body) if body else ""
    if summary:
        if len(summary) > 600:
            cut = summary[:600]
            if "\n" in cut:
                cut = cut.rsplit("\n", 1)[0]
            summary = cut.rstrip() + "…"
        lines.append(f"摘要：{summary}")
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
    print("QQ message preview:\n" + content, flush=True)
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
