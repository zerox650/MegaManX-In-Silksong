"""把用户手绘的 5x 身体图还原为游戏图集，并干净提取 X5 Air Slash 7 帧月牙。

输出：
  _diag/dash_slash_editor/original/body_user_detailed.png   428x214（4列x2行，107x107/帧）
  _diag/dash_slash_editor/saber_x5_air_clean_mirror.png     393x390（3列x3行，131x130/帧，左右翻转）
  _diag/dash_slash_editor/saber_x5_air_clean_noflip.png     同上，不翻转

身体图输入：_diag/dash_slash_editor/original/view_body_clean-1.png（2140x1070 = 4x2 格 x 535x535，5x 放大）
剑光来源：_diag/x5_assets/x5_air_slash_row_original.png（X5_Zero.png 第 760 行），右半段 7 个连续月牙帧。
"""
from pathlib import Path
import shutil
import cv2
import numpy as np
from PIL import Image, ImageOps, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
ORIG = ROOT / "_diag/dash_slash_editor/original"
EDITOR = ROOT / "_diag/dash_slash_editor"
X5DIR = ROOT / "_diag/x5_assets"
GAME_BODY = ROOT / "assets/baked/zero/Attacks/spr_pla_Zero_dash_slash.png"
BACKUP = ROOT / "_backup_before_userbody_20261202"

# ---------------------------------------------------------------- 身体层
SRC_BODY = ORIG / "view_body_clean-1.png"
CELL = 535
FW = FH = 107

def alpha_aware_resize(im: Image.Image, size=(107, 107), resample=Image.LANCZOS):
    a = np.asarray(im.convert("RGBA"), dtype=np.float32)
    alpha = a[:, :, 3:4] / 255.0
    premul = np.concatenate([a[:, :, :3] * alpha, a[:, :, 3:4]], axis=2)
    tmp = Image.fromarray(np.clip(premul, 0, 255).astype(np.uint8), "RGBA")
    out = np.asarray(tmp.resize(size, resample), dtype=np.float32)
    oa = out[:, :, 3:4]
    rgb = np.divide(out[:, :, :3], np.maximum(oa, 1.0)) * 255.0
    rgb = np.where(oa > 0, rgb, 0)
    return Image.fromarray(np.concatenate([np.clip(rgb, 0, 255), oa], axis=2).astype(np.uint8), "RGBA")

body = Image.open(SRC_BODY).convert("RGBA")
assert body.size == (2140, 1070), body.size
atlas = Image.new("RGBA", (FW * 4, FH * 2), (0, 0, 0, 0))
for i in range(7):
    c, r = i % 4, i // 4
    cell = body.crop((c * CELL, r * CELL, (c + 1) * CELL, (r + 1) * CELL))
    atlas.paste(alpha_aware_resize(cell), (c * FW, r * FH))

body_out = ORIG / "body_user_detailed.png"
atlas.save(body_out)
print("saved", body_out, atlas.size)

# 部署前备份原游戏身体层
if GAME_BODY.exists():
    BACKUP.mkdir(parents=True, exist_ok=True)
    dst = BACKUP / GAME_BODY.name
    if not dst.exists():
        shutil.copy2(GAME_BODY, dst)
        print("backup", dst)
shutil.copy2(body_out, GAME_BODY)
print("deployed", GAME_BODY)

# ---------------------------------------------------------------- 剑光层
ROW = X5DIR / "x5_air_slash_row_original.png"
row = np.asarray(Image.open(ROW).convert("RGBA"))
SABER_COLORS = {
    (40, 184, 88), (80, 232, 144), (56, 200, 112),
    (248, 248, 248), (240, 240, 240), (152, 224, 184), (192, 240, 208),
}
runs = [(1156, 1182), (1196, 1233), (1243, 1312), (1320, 1418),
        (1435, 1453), (1459, 1468), (1476, 1486)]
SFW, SFH = 131, 130

frames = []
for a, b in runs:
    x0, x1 = max(0, a - 12), min(row.shape[1], b + 13)
    crop = row[40:126, x0:x1].copy()
    rgba = crop[:, :, :3]
    keep = np.zeros(rgba.shape[:2], dtype=np.uint8)
    for col in SABER_COLORS:
        keep |= np.all(rgba == np.array(col, dtype=np.uint8), axis=2).astype(np.uint8)
    n, labels, stats, _ = cv2.connectedComponentsWithStats(keep, connectivity=8)
    if n <= 1:
        raise RuntimeError(f"no saber pixels in run {(a, b)}")
    largest = 1 + np.argmax(stats[1:, cv2.CC_STAT_AREA])
    mask = labels == largest
    ys, xs = np.where(mask)
    sub = crop[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
    submask = mask[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
    cell = Image.new("RGBA", (SFW, SFH), (0, 0, 0, 0))
    px = (SFW - sub.shape[1]) // 2
    py = (SFH - sub.shape[0]) // 2
    cell.paste(Image.fromarray(sub, "RGBA"), (px, py), Image.fromarray((submask * 255).astype(np.uint8), "L"))
    frames.append(cell)

def build(frames_, name, mirror):
    out = Image.new("RGBA", (SFW * 3, SFH * 3), (0, 0, 0, 0))
    for i, f in enumerate(frames_):
        ff = ImageOps.mirror(f) if mirror else f
        out.paste(ff, ((i % 3) * SFW, (i // 3) * SFH))
    p = EDITOR / name
    out.save(p)
    print("saved", p, out.size)
    return out

clean_mirror = build(frames, "saber_x5_air_clean_mirror.png", True)
clean_noflip = build(frames, "saber_x5_air_clean_noflip.png", False)

# 清掉旧的垂直翻转错误候选
old = EDITOR / "saber_x5_air_clean.png"
if old.exists():
    old.unlink()
    print("removed", old)

# 7 帧预览（4x，白底）
prev = Image.new("RGB", (7 * 150, 160), (250, 250, 250))
d = ImageDraw.Draw(prev)
for i in range(7):
    f = clean_mirror.crop(((i % 3) * SFW, (i // 3) * SFH,
                           (i % 3 + 1) * SFW, (i // 3 + 1) * SFH))
    z = f.resize((131, 130), Image.NEAREST)
    prev.paste(z, (i * 150 + 9, 22), z)
    d.text((i * 150 + 10, 5), f"frame {i}", fill=(0, 0, 0))
p = X5DIR / "x5_air_slash_clean_7frames_preview.png"
prev.save(p)
print("saved", p)
