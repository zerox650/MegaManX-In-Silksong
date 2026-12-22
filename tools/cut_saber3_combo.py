"""
切出 X6 Zero 三段斩（Saber_1/2/3）的全部帧：身体帧 + 剑光帧。
源：assets/baked/zero/Attacks/ 下已烘焙好的透明底表，帧坐标严格取 x6_zero.json 的 region。
输出：_diag/saber3/ 下按帧切好的透明底独立 PNG + 带帧号的横排参考图。
"""
import json
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
DATA = json.load(open(ROOT / "assets/data/x6_zero.json", encoding="utf-8"))
SF = DATA["spriteFrames"]
BAKED = ROOT / "assets/baked/zero/Attacks"
OUT = ROOT / "_diag/saber3"
OUT.mkdir(parents=True, exist_ok=True)

# 每组: (spriteFrames 组键, 动画名, 标签)
GROUPS = [
    ("16", "Saber_1", "body1"),
    ("16", "Saber_2", "body2"),
    ("16", "Saber_3", "body3"),
    ("106", "Saber_1", "fx1"),
    ("106", "Saber_2", "fx2"),
    ("106", "Saber_3", "fx3"),
]

# 独立帧 + 参考图
all_sets = []
for grp, anim, tag in GROUPS:
    frames = SF[grp][anim]["frames"]
    sliced = []
    for i, f in enumerate(frames):
        src_name = f["file"].split("/")[-1]
        x, y, w, h = f["region"]
        src_path = BAKED / src_name
        if not src_path.exists():
            # 剑光帧在子目录
            src_path = BAKED / "Saber" / src_name
        sheet = Image.open(src_path).convert("RGBA")
        cell = sheet.crop((x, y, x + w, y + h))
        # 按 alpha 裁到最小包围盒（保留透明底），空帧跳过
        alpha = cell.getchannel("A")
        bbox = alpha.getbbox()
        if bbox:
            tight = cell.crop(bbox)
        else:
            tight = cell
        name = f"{tag}_{i:02d}.png"
        tight.save(OUT / name)
        sliced.append((tight, (x, y, w, h)))
    all_sets.append((tag, anim, sliced))
    print(f"{tag:6s} {anim}: {len(sliced)} frames -> {tag}_00.png ...")

# 横排参考图：每 set 一行，帧居中于等大 cell，放大 2x，深色背景
try:
    font = ImageFont.truetype("C:/Windows/Fonts/consola.ttf", 16)
except Exception:
    font = ImageFont.load_default()

S = 2
CELL = 150  # 参考图每格（放大后）边长上限
GAP = 6
LABEL_W = 90
for tag, anim, sliced in all_sets:
    if not sliced:
        continue
    # 用该组最大帧尺寸定 cell
    maxw = max(f.width for f, _ in sliced)
    maxh = max(f.height for f, _ in sliced)
    cw = min(CELL, maxw * S) + GAP
    ch = min(CELL, maxh * S) + GAP
    W = LABEL_W + cw * len(sliced)
    H = ch + 24
    sheet = Image.new("RGBA", (W, H), (28, 30, 38, 255))
    d = ImageDraw.Draw(sheet)
    d.text((6, 6), f"{tag} {anim}", fill=(255, 220, 140, 255), font=font)
    for i, (fr, region) in enumerate(sliced):
        x0 = LABEL_W + i * cw
        d.line([(x0, 0), (x0, H)], fill=(255, 255, 255, 45), width=1)
        tmp = fr.resize((fr.width * S, fr.height * S), Image.NEAREST)
        ox = x0 + (cw - tmp.width) // 2
        oy = (ch - tmp.height) // 2
        sheet.alpha_composite(tmp, (ox, oy))
        d.text((x0 + 4, ch + 2), str(i), fill=(255, 255, 255, 255), font=font)
    rgb = Image.new("RGB", sheet.size, (28, 30, 38))
    rgb.paste(sheet, (0, 0), sheet)
    guide = OUT / f"guide_{tag}.png"
    rgb.save(guide)
    print("guide", guide.name, rgb.size)

print("DONE ->", OUT)
