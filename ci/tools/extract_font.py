"""从 openkylin-fonts 的 .deb 里取出指定字体文件。

镜像里没有华文中宋（STZhongsong），而 E2E 用的 hisdata/Settings.json
把 MainWindowFont 定成了「华文中宋」，不装就会掉回系统默认的无衬线。
openkylin 的字体包里带的是华文字库的原版 STZhongsong.ttf，直接从 deb 里抽出来装。

用法：python extract_font.py <deb 路径> <输出 ttf 路径> [成员名后缀]
"""
import lzma
import sys
import tarfile

WANTED = "STZhongsong.ttf"


def ar_members(data: bytes) -> dict[str, bytes]:
    if data[:8] != b"!<arch>\n":
        raise SystemExit("不是 ar 归档（.deb）")
    out, off = {}, 8
    while off + 60 <= len(data):
        hdr = data[off:off + 60]
        name = hdr[:16].decode("ascii", "ignore").strip().rstrip("/")
        size = int(hdr[48:58].decode("ascii").strip())
        out[name] = data[off + 60:off + 60 + size]
        off += 60 + size + (size & 1)
    return out


def main() -> None:
    src = sys.argv[1]
    dst = sys.argv[2]
    wanted = sys.argv[3] if len(sys.argv) > 3 else WANTED

    members = ar_members(open(src, "rb").read())
    payload = next(v for k, v in members.items() if k.startswith("data.tar"))
    if payload[:6] == b"\xfd7zXZ\x00":
        payload = lzma.decompress(payload)

    import io
    with tarfile.open(fileobj=io.BytesIO(payload)) as tar:
        for m in tar.getmembers():
            if m.name.endswith("/" + wanted) or m.name.endswith(wanted):
                with open(dst, "wb") as f:
                    f.write(tar.extractfile(m).read())
                print(f"[font] {m.name} -> {dst} ({m.size} bytes)")
                return
    raise SystemExit(f"没找到 {wanted}")


if __name__ == "__main__":
    main()
