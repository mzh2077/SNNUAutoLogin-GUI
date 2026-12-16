"""从 docs/branding/icon-main.svg、icon-small.svg、icon-tiny.svg 生成 Windows/Assets 下的全部图标资源。

只依赖 Pillow + 本机 Edge（headless 渲染 SVG）。每个尺寸都从一张 2048px 的母版
LANCZOS 降采样，避免小尺寸各画一遍导致笔画粗细不一致。

三个源文件的分工（2026-12 起）：
  icon-main.svg   三层弧 + 学士帽   → 48px 以上（关于页 64、安装包、磁贴、256）
  icon-small.svg  两层弧 + 学士帽   → 32px（任务栏 / 窗口图标那一档）
  icon-tiny.svg   两层弧，无学士帽  → 16/20/24（标题栏、托盘）

产出：
  Windows/Assets/app.ico                          16/20/24 tiny、32 small、40/48/64/256 main
  Windows/Assets/app_16.png (tiny) app_32.png (small) app_64/256.png (main)
  Windows/Assets/titlebar/icon.scale-{100,125,150,200}.png   16/20/24/32，标题栏按 DPI 挑
  Windows/Assets/Square44x44.png 等 MSIX 磁贴                main，居中，四周 15% 边距
  Windows/Assets/tray/tray_{connected,disconnected,error}_{dark,light}.ico   单色，16/20/24

说明：源 SVG 的画布是 1024，图形本身只占左下约 66%。这里按「墨迹外框」等比裁切并
四周留 5% 空隙再缩放，图形的形状、比例、颜色都不动——不裁的话 16px 下会挤在角落里
只剩一小点。三个源各按自己的墨迹框裁切，所以没帽的 tiny 在 16px 下能占满画面。
"""
import os
import re
import struct
import subprocess
import tempfile
import pathlib

from PIL import Image

HERE = pathlib.Path(__file__).resolve().parent
ASSETS = HERE.parent.parent / "Windows" / "Assets"
BRANDING = HERE.parent.parent / "docs" / "branding"
TRAY = ASSETS / "tray"
TITLEBAR = ASSETS / "titlebar"

EDGE = r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
CHROME = r"C:\Program Files\Google\Chrome\Application\chrome.exe"

MASTER = 2048          # 母版边长
INK_PAD = 0.08         # 裁切后四周留白（占成品边长）；任务栏里和别家图标摆一起别顶满

ICO_TINY = [16, 20, 24]           # 无学士帽
ICO_SMALL = [32]                  # 简化版（带帽）
ICO_LARGE = [40, 48, 64, 256]     # 完整版（带帽）

# 托盘单色：深色墨（浅色任务栏）/ 白色（深色任务栏），即两种主题下的系统文字色
INK_LIGHT_TASKBAR = "#1A1A1A"
INK_DARK_TASKBAR = "#FFFFFF"

_browser = None


def browser():
    global _browser
    if _browser:
        return _browser
    for p in (EDGE, CHROME):
        if os.path.exists(p):
            _browser = p
            return p
    raise SystemExit("找不到 Edge / Chrome，无法渲染 SVG")


def read_svg(path):
    """取出 <svg> 内部的 defs/图形；顺手去掉 c2pa metadata（只是签名清单，不参与绘制）。"""
    s = pathlib.Path(path).read_text(encoding="utf-8")
    s = re.sub(r"<metadata>.*?</metadata>", "", s, flags=re.S)
    inner = re.sub(r"^.*?<svg[^>]*>", "", s, flags=re.S)
    inner = re.sub(r"</svg>\s*$", "", inner, flags=re.S)
    return inner.strip()


def _shot(inner, box, px, out):
    """把 svg 内部内容按 viewBox=box 渲染成 px×px 的 PNG（透明底）。"""
    vx, vy, vw, vh = box
    html = (
        '<!doctype html><html><head><meta charset="utf-8"><style>'
        "html,body{margin:0;padding:0;background:transparent;overflow:hidden}"
        f"svg{{display:block;width:{px}px;height:{px}px}}"
        "</style></head><body>"
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{vx} {vy} {vw} {vh}">{inner}</svg>'
        "</body></html>"
    )
    tmp = pathlib.Path(tempfile.mkdtemp(prefix="icon_"))
    page = tmp / "a.html"
    page.write_text(html, encoding="utf-8")
    cmd = [
        browser(), "--headless=new", "--disable-gpu", "--hide-scrollbars",
        "--force-device-scale-factor=1", f"--user-data-dir={tmp / 'prof'}",
        f"--window-size={px},{px}", "--default-background-color=00000000",
        f"--screenshot={out}", page.as_uri(),
    ]
    subprocess.run(cmd, capture_output=True, timeout=180)
    return Image.open(out).convert("RGBA")


def ink_box(img):
    b = img.getbbox()
    if b is None:
        raise SystemExit("SVG 渲染为空")
    return b


def square_box(img, pad_ratio=INK_PAD):
    """把墨迹外框扩成正方形，四周加 pad_ratio 的留白，返回 (x,y,w,h)。"""
    x0, y0, x1, y1 = ink_box(img)
    w, h = x1 - x0, y1 - y0
    side = max(w, h) * (1 + 2 * pad_ratio)
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    return (cx - side / 2, cy - side / 2, side, side)


def master(inner, pad_ratio=INK_PAD, size=MASTER):
    """先按原画布渲一张，量出墨迹外框，再按外框裁一次。"""
    raw = _shot(inner, (0, 0, 1024, 1024), size, str(pathlib.Path(tempfile.mkdtemp()) / "raw.png"))
    x, y, side, _ = square_box(raw, pad_ratio)
    k = 1024 / size
    return _shot(inner, (x * k, y * k, side * k, side * k),
                 size, str(pathlib.Path(tempfile.mkdtemp()) / "crop.png"))


def scale(img, size):
    return img.resize((size, size), Image.LANCZOS) if img.size != (size, size) else img


# ─────────────────────────── ICO ───────────────────────────

def png_bytes(img):
    tmp = pathlib.Path(tempfile.mkdtemp()) / "x.png"
    img.save(tmp, format="PNG", optimize=True)
    return tmp.read_bytes()


def dib_bytes(img):
    """32bpp 的 BMP 帧（ICO 内部格式）：BITMAPINFOHEADER + 自下而上 BGRA + AND 掩码。

    256 以外的帧必须用这个。Windows 的图标索引服务（任务栏、资源管理器、
    开始菜单都走它）对 ico 里的 PNG 压缩帧支持不完整：PrivateExtractIcons /
    ExtractIconEx 能把图取出来，任务栏按钮却给一张白纸。只有 256×256 帧用 PNG
    是微软自己推荐的组合。
    """
    img = img.convert("RGBA")
    w, h = img.size
    px = img.load()
    rows = []
    for y in range(h - 1, -1, -1):          # DIB 自下而上
        row = bytearray()
        for x in range(w):
            r, g, b, a = px[x, y]
            row += bytes((b, g, r, a))
        rows.append(bytes(row))
    xor = b"".join(rows)
    stride = ((w + 31) // 32) * 4           # AND 掩码每行 4 字节对齐，全 0（透明看 alpha）
    and_mask = b"\x00" * (stride * h)
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0,
                         len(xor) + len(and_mask), 0, 0, 0, 0)
    return header + xor + and_mask


def write_ico(path, entries):
    """entries: [(size, PIL.Image)]；256 的目录项宽高记 0。

    小于 256 的帧走 BMP，256 才走 PNG 压缩——见 dib_bytes 上面的说明。
    """
    entries = sorted(entries, key=lambda e: e[0])
    blobs, dirs = b"", b""
    offset = 6 + 16 * len(entries)
    for size, img in entries:
        data = png_bytes(img) if size >= 256 else dib_bytes(img)
        w = 0 if size >= 256 else size
        dirs += struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(data), offset)
        blobs += data
        offset += len(data)
    pathlib.Path(path).write_bytes(struct.pack("<HHH", 0, 1, len(entries)) + dirs + blobs)


# ─────────────────────────── 托盘 ───────────────────────────

# icon-tiny 的两个扇形（原样抄自 icon-tiny.svg），单色版只换填充色，形状不动。
# 两层原来靠两种蓝色区分，压成单色后内层落在同一块实心里，轮廓就是外圈那个扇形；
# 16px 下再挖一道缝只会糊成噪点，所以按实心轮廓出一个剪影。
TRAY_SHAPE = "M220 805 L220 235.7 A569.3 569.3 0 0 1 789.3 805 Z"

# 斜线与感叹号角标（1024 画布右下角留白处 → 成品右下角）
BADGE_X, BADGE_Y, BADGE_R = 800, 800, 180
SLASH_GAP, SLASH_W = 140, 100
SLASH_D = "M120 100 L900 880"


def tray_svg(color, state):
    """单色托盘图标：icon-tiny 的扇形剪影（无学士帽），
    state = connected / disconnected / error。

    角标都用 mask 挖透明缝，不依赖托盘背景色，浅色/深色任务栏都能贴。
    """
    shape = f'<path d="{TRAY_SHAPE}" fill="{color}"/>'
    mask = ""
    overlay = ""

    if state == "disconnected":
        # 一道斜线把扇形划开，两侧挖一条透明缝
        mask = (f'<mask id="cut"><rect width="1024" height="1024" fill="#fff"/>'
                f'<path d="{SLASH_D}" stroke="#000" stroke-width="{SLASH_GAP}" '
                'stroke-linecap="round"/></mask>')
        overlay = (f'<path d="{SLASH_D}" stroke="{color}" stroke-width="{SLASH_W}" '
                   'stroke-linecap="round"/>')
        shape = f'<g mask="url(#cut)">{shape}</g>'

    elif state == "error":
        # 右下角实心圆，感叹号挖透明；圆外再挖一圈缝，不压住扇形
        cx, cy, r = BADGE_X, BADGE_Y, BADGE_R
        bar_w, bar_h = int(r * 0.32), int(r * 0.58)
        mask = (f'<mask id="cut"><rect width="1024" height="1024" fill="#fff"/>'
                f'<circle cx="{cx}" cy="{cy}" r="{int(r * 1.32)}" fill="#000"/></mask>')
        badge_mask = ('<mask id="bm"><rect width="1024" height="1024" fill="#fff"/>'
                      f'<rect x="{cx - bar_w // 2}" y="{cy - int(r * 0.44)}" width="{bar_w}" '
                      f'height="{bar_h}" rx="{bar_w // 2}" fill="#000"/>'
                      f'<circle cx="{cx}" cy="{cy + int(r * 0.40)}" r="{int(r * 0.16)}" fill="#000"/></mask>')
        overlay = (badge_mask + f'<circle cx="{cx}" cy="{cy}" r="{r}" '
                   f'fill="{color}" mask="url(#bm)"/>')
        shape = f'<g mask="url(#cut)">{shape}</g>'

    return f"<defs>{mask}</defs>{shape}{overlay}"


# ─────────────────────────── 磁贴 ───────────────────────────

def tile(img, w, h, content=0.70):
    """把图标居中放进 w×h 的透明画布，短边占 content，四周留 15% 边距。"""
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    side = int(round(min(w, h) * content))
    ic = scale(img, side)
    out.alpha_composite(ic, ((w - side) // 2, (h - side) // 2))
    return out


def main():
    ASSETS.mkdir(exist_ok=True)
    TRAY.mkdir(exist_ok=True)
    TITLEBAR.mkdir(exist_ok=True)

    print("渲染母版…")
    big = master(read_svg(BRANDING / "icon-main.svg"))
    small = master(read_svg(BRANDING / "icon-small.svg"))
    tiny = master(read_svg(BRANDING / "icon-tiny.svg"))

    # app.ico：小两档用没帽的 tiny，32 用 small，40 以上用 main
    entries = ([(s, scale(tiny, s)) for s in ICO_TINY]
               + [(s, scale(small, s)) for s in ICO_SMALL]
               + [(s, scale(big, s)) for s in ICO_LARGE])
    write_ico(ASSETS / "app.ico", entries)
    print("app.ico", (ASSETS / "app.ico").stat().st_size, "bytes", [s for s, _ in entries])

    # 单独 PNG
    scale(tiny, 16).save(ASSETS / "app_16.png")
    scale(small, 32).save(ASSETS / "app_32.png")
    scale(big, 64).save(ASSETS / "app_64.png")
    scale(big, 256).save(ASSETS / "app_256.png")
    print("app_16(tiny) / app_32(small) / app_64,256(main)")

    # 标题栏：按系统缩放给 16/20/24/32 各一张
    for suffix, s in ((100, 16), (125, 20), (150, 24), (200, 32)):
        scale(tiny, s).save(TITLEBAR / f"icon.scale-{suffix}.png")
    print("titlebar icon.scale-100/125/150/200 = 16/20/24/32")

    # MSIX 磁贴
    tile(big, 44, 44).save(ASSETS / "Square44x44.png")
    tile(big, 44, 44).save(ASSETS / "Square44x44.targetsize-44_altform-unplated.png")
    tile(big, 150, 150).save(ASSETS / "Square150x150.png")
    tile(big, 310, 150).save(ASSETS / "Wide310x150.png")
    tile(big, 256, 256).save(ASSETS / "StoreLogo-256.png")
    print("tiles 44/150/310x150/256")

    # 托盘：tiny 的单色版，三态 × 两种任务栏主题
    # 帧要覆盖各档缩放下的 SM_CXSMICON：100%→16、125%→20、150%→24、175%→28、200%→32。
    # 少一帧 ExtractIconEx 就会拿邻近那帧拉伸，175% 下原来从 24 拉到 28，糊得很明显。
    for state in ("connected", "disconnected", "error"):
        for theme, color in (("dark", INK_LIGHT_TASKBAR), ("light", INK_DARK_TASKBAR)):
            mono = master(tray_svg(color, state), pad_ratio=0.06, size=1024)
            write_ico(TRAY / f"tray_{state}_{theme}.ico",
                      [(s, scale(mono, s)) for s in (16, 20, 24, 28, 32, 40)])
    print("tray 6 个 ico（16/20/24/28/32/40，单色）")


if __name__ == "__main__":
    main()
