#!/usr/bin/env python3
"""Push a QQ Markdown message to the group when a GitHub Release is published."""

import hashlib
import json
import os
import re
import struct
import sys
import urllib.error
import urllib.parse
import urllib.request

from markdown_it import MarkdownIt

TOKEN_URL = "https://bots.qq.com/app/getAppAccessToken"
API_BASE = "https://api.sgroup.qq.com"
MEDIA_API_BASE = "https://api.bot.qq.com"
GITHUB_API = "https://api.github.com"
MAX_MARKDOWN_LENGTH = 1800
MAX_IMAGE_BYTES = 10 * 1024 * 1024
MAX_IMAGE_WIDTH = 600

MD = MarkdownIt("commonmark").enable("table")
# 发布正文里的图片：原始 URL -> {url（QQ 素材引用或原 URL）, width, height}
IMAGE_META = {}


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


def sniff_image_type(data, url):
    """按文件头判断图片类型，返回 (content_type, 扩展名)。"""
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image/png", "png"
    if data.startswith(b"\xff\xd8"):
        return "image/jpeg", "jpg"
    if data[:6] in (b"GIF87a", b"GIF89a"):
        return "image/gif", "gif"
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp", "webp"
    path = urllib.parse.urlparse(url).path.lower()
    for ext, ctype in ((".png", "image/png"), (".jpg", "image/jpeg"),
                       (".jpeg", "image/jpeg"), (".gif", "image/gif"),
                       (".webp", "image/webp")):
        if path.endswith(ext):
            return ctype, ext.lstrip(".")
    return "", ""


def image_dimensions(data):
    """解析常见图片格式的宽高，失败返回 None。"""
    try:
        if data.startswith(b"\x89PNG\r\n\x1a\n") and len(data) >= 24:
            return struct.unpack(">II", data[16:24])
        if data[:6] in (b"GIF87a", b"GIF89a") and len(data) >= 10:
            return struct.unpack("<HH", data[6:10])
        if data.startswith(b"\xff\xd8"):
            i = 2
            while i + 9 < len(data):
                if data[i] != 0xFF:
                    i += 1
                    continue
                marker = data[i + 1]
                i += 2
                while marker == 0xFF and i < len(data):
                    marker = data[i]
                    i += 1
                if marker in (0xD8, 0xD9) or 0xD0 <= marker <= 0xD7:
                    continue
                if i + 2 > len(data):
                    break
                seg_len = struct.unpack(">H", data[i:i + 2])[0]
                if marker in (0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7,
                              0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF):
                    if i + 7 <= len(data):
                        h, w = struct.unpack(">HH", data[i + 3:i + 7])
                        return w, h
                    break
                i += seg_len
    except (struct.error, IndexError):
        pass
    return None


def display_dimensions(size):
    """按 QQ Markdown 图片建议宽度缩放，返回 (#宽px #高px) 文本。"""
    if not size:
        return ""
    w, h = size
    if w <= 0 or h <= 0:
        return ""
    if w > MAX_IMAGE_WIDTH:
        h = max(1, round(h * MAX_IMAGE_WIDTH / w))
        w = MAX_IMAGE_WIDTH
    return f" #{w}px #{h}px"


def download_image(url, timeout=30):
    req = urllib.request.Request(url, headers={"User-Agent": "ClassIsland.LiquidGlass-release-notify"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = resp.read(MAX_IMAGE_BYTES + 1)
    if len(data) > MAX_IMAGE_BYTES:
        raise ValueError(f"图片超过 10MB 限制：{url}")
    return data


def put_binary(url, data, content_type, timeout=30):
    req = urllib.request.Request(
        url,
        data=data,
        headers={"Content-Type": content_type},
        method="PUT",
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.status, (resp.headers.get("ETag") or "").strip().strip('"')


def upload_markdown_image(access_token, src):
    """把公网图片上传为 QQ Markdown 素材，失败时回退到公网 URL。"""
    size = None
    try:
        data = download_image(src)
        content_type, ext = sniff_image_type(data, src)
        if not content_type:
            raise ValueError("不是 QQ Markdown 支持的图片格式")
        size = image_dimensions(data)
        md5 = hashlib.md5(data).hexdigest()
        sha1 = hashlib.sha1(data).hexdigest()
        base = os.path.basename(urllib.parse.urlparse(src).path) or "release-image"
        stem = os.path.splitext(base)[0] or "release-image"
        file_name = f"{stem}.{ext}"
        headers = {"Authorization": f"QQBot {access_token}"}

        status, prepared = post_json(
            f"{MEDIA_API_BASE}/v2/media-images/prepare",
            {
                "file_name": file_name,
                "file_size": len(data),
                "content_type": content_type,
                "md5": md5,
                "sha1": sha1,
            },
            headers,
            timeout=20,
        )
        if status != 200 or not isinstance(prepared, dict) or not prepared.get("presigned_url"):
            raise RuntimeError(f"prepare 失败（HTTP {status}）: {prepared}")

        put_status, etag = put_binary(prepared["presigned_url"], data, content_type)
        if put_status not in (200, 201, 204):
            raise RuntimeError(f"上传图片失败（HTTP {put_status}）")

        status, completed = post_json(
            f"{MEDIA_API_BASE}/v2/media-images/complete",
            {"upload_id": prepared.get("upload_id", ""), "md5": etag or md5},
            headers,
            timeout=20,
        )
        if status != 200 or not isinstance(completed, dict) or not completed.get("url"):
            raise RuntimeError(f"complete 失败（HTTP {status}）: {completed}")

        print(f"QQ Markdown 图片已上传：{file_name} -> {completed.get('image_id', '')}", flush=True)
        return {"url": completed["url"], "size": size}
    except Exception as exc:
        print(f"::warning::QQ Markdown 图片素材上传失败，回退使用公网 URL：{src}：{exc}", file=sys.stderr)
        return {"url": src, "size": size}


def collect_image_srcs(tokens):
    result = []
    for token in tokens:
        if token.type == "image":
            src = token.attrGet("src") or ""
            if src and src not in result:
                result.append(src)
        if token.children:
            for src in collect_image_srcs(token.children):
                if src not in result:
                    result.append(src)
    return result


def render_inline(children):
    out = []
    links = []
    for token in children or []:
        t = token.type
        if t == "text":
            out.append(token.content)
        elif t == "code_inline":
            # QQ Markdown 不支持行内代码高亮，保留文字但去掉反引号。
            out.append(token.content)
        elif t in ("strong_open", "strong_close"):
            out.append("**")
        elif t in ("em_open", "em_close"):
            out.append("*")
        elif t in ("s_open", "s_close"):
            out.append("~~")
        elif t == "link_open":
            href = token.attrGet("href") or ""
            links.append(href)
            # QQ 要求链接文字以 🔗 开头才会渲染成可点击链接。
            out.append("[🔗")
        elif t == "link_close":
            href = links.pop() if links else ""
            out.append(f"]({href})")
        elif t == "image":
            alt = re.sub(r"\s+", " ", (token.content or "")).strip() or "图片"
            alt = alt.replace("[", "（").replace("]", "）")
            src = token.attrGet("src") or ""
            meta = IMAGE_META.get(src, {})
            final_src = meta.get("url") or src
            size_hint = display_dimensions(meta.get("size"))
            if final_src:
                out.append(f"![{alt}{size_hint}]({final_src})")
            else:
                out.append(alt)
        elif t == "softbreak":
            out.append(" ")
        elif t == "hardbreak":
            out.append("\n")
        elif token.content and t not in ("html_inline",):
            out.append(token.content)
    return "".join(out).strip()


def parse_blocks(tokens, i=0, stop_type=None):
    blocks = []
    while i < len(tokens):
        token = tokens[i]
        if stop_type and token.type == stop_type:
            return blocks, i + 1
        t = token.type
        if t == "heading_open":
            inline = tokens[i + 1] if i + 1 < len(tokens) else None
            text = render_inline(inline.children if inline else None)
            if text:
                # QQ Markdown 所有标题字号相同，正文小标题改成加粗，保证 Release 标题最醒目。
                blocks.append(f"**{text}**")
            i += 3
        elif t == "paragraph_open":
            inline = tokens[i + 1] if i + 1 < len(tokens) else None
            text = render_inline(inline.children if inline else None)
            if text:
                blocks.append(text)
            i += 3
        elif t in ("bullet_list_open", "ordered_list_open"):
            ordered = t == "ordered_list_open"
            close_type = "ordered_list_close" if ordered else "bullet_list_close"
            i += 1
            lines = []
            index = 0
            while i < len(tokens) and tokens[i].type != close_type:
                if tokens[i].type == "list_item_open":
                    i += 1
                    item_blocks, i = parse_blocks(tokens, i, "list_item_close")
                    if ordered:
                        index += 1
                        prefix = f"{index}. "
                    else:
                        prefix = "- "
                    if item_blocks:
                        lines.append(prefix + item_blocks[0])
                        for extra in item_blocks[1:]:
                            for line in extra.splitlines():
                                lines.append(("    " + line) if line else "")
                    else:
                        lines.append(prefix.rstrip())
                else:
                    i += 1
            if lines:
                blocks.append("\n".join(lines))
            i += 1
        elif t == "blockquote_open":
            inner, i = parse_blocks(tokens, i + 1, "blockquote_close")
            quoted = []
            for block in inner:
                for line in block.splitlines():
                    quoted.append(("> " + line) if line else ">")
            if quoted:
                blocks.append("\n".join(quoted))
        elif t in ("fence", "code_block"):
            content = token.content.rstrip("\n")
            if content:
                # QQ Markdown 不支持代码块，按普通文本段落输出。
                blocks.append(content)
            i += 1
        elif t == "table_open":
            rows = []
            row = None
            i += 1
            while i < len(tokens) and tokens[i].type != "table_close":
                cur = tokens[i]
                if cur.type == "tr_open":
                    row = []
                elif cur.type == "tr_close" and row is not None:
                    if row:
                        rows.append(" | ".join(row))
                    row = None
                elif cur.type == "inline":
                    cell = render_inline(cur.children)
                    if row is not None and cell:
                        row.append(cell)
                i += 1
            if rows:
                blocks.append("\n".join(rows))
            i += 1
        elif t == "hr":
            blocks.append("***")
            i += 1
        else:
            i += 1
    return blocks, i


def convert_markdown_body(text):
    tokens = MD.parse(text)
    blocks, _ = parse_blocks(tokens)
    return "\n\n".join(block for block in blocks if block.strip())


def extract_version(tag, name):
    for candidate in (tag, name):
        match = re.search(r"\d+\.\d+\.\d+\.\d+", candidate or "")
        if match:
            return match.group(0)
    return (tag or name or "").strip().lstrip("vV")


def build_markdown_content(tag, name, url, body, prerelease):
    version = extract_version(tag, name)
    heading = f"Release {version}" if version else "Release"
    if prerelease:
        heading += " prerelease"
    lines = [f"# {heading}"]
    if body.strip():
        body_md = convert_markdown_body(body.strip())
        if body_md:
            lines.append(body_md)
    else:
        lines.append(f"{name or 'ClassIsland.LiquidGlass'} {tag}".strip())
    content = "\n".join(lines)
    if url:
        content += f"\n\n[🔗点击前往 Release 页面]({url})"
    if len(content) > MAX_MARKDOWN_LENGTH:
        cut = content[:MAX_MARKDOWN_LENGTH]
        if "\n" in cut:
            cut = cut.rsplit("\n", 1)[0]
        content = cut.rstrip() + "…"
    return content


def build_plain_fallback(markdown_content):
    text = re.sub(r"^#{1,6}\s*", "", markdown_content, flags=re.M)
    text = re.sub(
        r"!?\[([^\]]*)\]\([^)]*\)",
        lambda m: re.sub(r"\s*#\d+px\s+#\d+px", "", m.group(1)),
        text,
    )
    text = text.replace("**", "").replace("__", "").replace("`", "")
    return text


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

    # 发布正文带图片时，先转存为 QQ Markdown 素材；失败则回退到原公网 URL。
    global IMAGE_META
    IMAGE_META = {}
    if body.strip():
        for src in collect_image_srcs(MD.parse(body.strip())):
            if src.startswith(("http://", "https://")):
                IMAGE_META[src] = upload_markdown_image(access_token, src)

    markdown_content = build_markdown_content(tag, name, url, body, prerelease)
    print("QQ markdown preview:\n" + markdown_content, flush=True)

    def send_markdown(content):
        return post_json(
            f"{API_BASE}/v2/groups/{group_openid}/messages",
            {"msg_type": 2, "markdown": {"content": content}},
            {"Authorization": f"QQBot {access_token}"},
            timeout=15,
        )

    def send_plain(content):
        return post_json(
            f"{API_BASE}/v2/groups/{group_openid}/messages",
            {"msg_type": 0, "content": content},
            {"Authorization": f"QQBot {access_token}"},
            timeout=15,
        )

    status, resp = send_markdown(markdown_content)
    ok = status == 200 and isinstance(resp, dict) and bool(resp.get("id"))
    if not ok:
        print(
            f"::warning::QQ markdown send failed (HTTP {status}): {resp}; falling back to plain text",
            file=sys.stderr,
        )
        status, resp = send_plain(build_plain_fallback(markdown_content))
        ok = status == 200 and isinstance(resp, dict) and bool(resp.get("id"))

    if not ok:
        print(f"::error::failed to send QQ group message (HTTP {status}): {resp}", file=sys.stderr)
        sys.exit(1)
    print(f"QQ group release notification sent: message_id={resp.get('id')}")


if __name__ == "__main__":
    main()
