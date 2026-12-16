#!/usr/bin/env python3
"""从仓库根 README.md 生成插件包内的 src/README.md。

单一源：手写的只有根 README.md；插件内说明由宿主按本地文件渲染，
其中的图片与文件链接必须是绝对 URL，因此这里把相对资源链接替换为
GitHub 绝对地址，其余内容保持与根 README 完全一致。

用法：python3 tools/sync-readme.py [--check]
  不带参数：重新生成 src/README.md。
  --check  ：只校验 src/README.md 是否与根 README 同步（CI 用），不一致返回 1。
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
SRC = ROOT / "README.md"
DST = ROOT / "src" / "README.md"
RAW = "https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/"
BLOB = "https://github.com/ExploreMaths/ClassIsland.LiquidGlass/blob/main/"

HEADER = (
    "<!-- 本文件由 tools/sync-readme.py 从根 README.md 自动生成，请勿手改；"
    "修改请编辑根 README.md 后运行该脚本重新生成。 -->\n\n"
)


def convert(text: str) -> str:
    """把根 README 的相对资源链接替换为插件内可用的 GitHub 绝对 URL。"""
    text = re.sub(r"\]\(docs/", "](" + RAW + "docs/", text)
    text = re.sub(r"\]\(LICENSE\)", "](" + BLOB + "LICENSE)", text)
    return text


def main() -> int:
    body = HEADER + convert(SRC.read_text(encoding="utf-8"))
    if "--check" in sys.argv:
        current = DST.read_text(encoding="utf-8") if DST.exists() else ""
        if current != body:
            print("src/README.md 与根 README.md 不同步，请运行 tools/sync-readme.py 重新生成")
            return 1
        print("src/README.md 与根 README.md 同步")
        return 0
    DST.write_text(body, encoding="utf-8")
    print(f"已生成 {DST.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
