"""从 X5 Zero 精灵表第 760 行精确提取 Air Slash / Land Slash 的 8 帧剑光。

关键改进（相对旧的 7 帧版本）：
  1. 用精灵表原生「浅蓝帧容器」(147,187,236) 的 2D 连通域定位 8 帧，而不是靠绿色像素阈值 ——
     之前的极小点帧（9px 绿）被阈值滤掉，导致少 2 帧。
  2. 每帧用「全局剑光色连通域」取完整月牙，而不是按绿色 bbox 开固定窗口 ——
     倒数第二帧（白芯宽、绿边窄）之前被窗口切断。

输出（候选，未部署）：
  _diag/dash_slash_editor/saber_x5_air8_mirror.png      393x390（3列x3行，8帧，左右翻转）
  _diag/dash_slash_editor/saber_x5_air8_noflip.png      同上，不翻转
  _diag/x5_assets/x5_air_slash_8frames_preview.png     8 帧放大预览
"""
from pathlib import Path
import cv2
import numpy as np
from PIL import Image, ImageOps, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
EDITOR = ROOT / "_diag/dash_slash_editor"
X5DIR = ROOT / "_diag/x5_assets"
SHEET = ROOT / "tools/x6_work/sheets/X5_Zero.png"

SFW, SFH = 131, 130
SABER_COLORS = {
    (40, 184, 88), (80, 232, 144), (56, 200, 112),
    (248, 248, 248), (240, 240, 240), (152, 224, 184), (192, 240, 208),
}
# 8 帧浅蓝容器（x, y, w, h），来自 2D 连通域；(1334,59,72,39) 是最大帧内部重叠容器，跳过。
FRAME_BOXES = [
    (1138, 67, 16, 16), (1155, 59, 32, 32), (1188, 59, 48, 48), (1237, 59, 80, 64),
    (1318, 59, 104, 64), (1423, 59, 32, 48), (1456, 59, 16, 32), (1473, 51, 16, 16),
]

raw = np.asarray(Image.open(SHEET).convert("RGBA"))[760:890]
mask = np.zeros(raw.shape[:2], dtype=np.uint8)
for col in SABER_COLORS:
    mask |= np.all(raw[:, :, :3] == np.array(col, dtype=np.uint8), axis=2).astype(np.uint8)
frames = []
for i, (x, y, w, h) in enumerate(FRAME_BOXES):
    # 每帧月牙都完整落在自己的浅蓝容器 bbox 内（已逐帧核对）。
    # 直接按容器切并取全部剑光色像素 —— 绿边与白芯都保留，且容器间有深蓝间隔不会串帧。
    # 不再用连通域筛选：白芯与绿边是两个独立连通域，筛选会把白芯丢掉。
    submask_full = mask[y:y + h, x:x + w]
    ys, xs = np.where(submask_full > 0)
    if len(xs) == 0:
        raise RuntimeError(f"frame {i}: no saber pixels")
    x0, x1, y0, y1 = int(xs.min()), int(xs.max()), int(ys.min()), int(ys.max())
    sub = raw[y + y0:y + y1 + 1, x + x0:x + x1 + 1]
    submask = (submask_full[y0:y1 + 1, x0:x1 + 1] * 255).astype(np.uint8)
    cell = Image.new("RGBA", (SFW, SFH), (0, 0, 0, 0))
    px = (SFW - sub.shape[1]) // 2
    py = (SFH - sub.shape[0]) // 2
    cell.paste(Image.fromarray(sub, "RGBA"), (px, py), Image.fromarray(submask, "L"))
    frames.append(cell)
    print(f"frame {i}: bbox=({x + x0},{y + y0})-({x + x1},{y + y1}) px={int(submask_full.sum())} cell_pos=({px},{py})")

def build(frames_, name, mirror):
    out = Image.new("RGBA", (SFW * 3, SFH * 3), (0, 0, 0, 0))
    for i, f in enumerate(frames_):
        ff = ImageOps.mirror(f) if mirror else f
        out.paste(ff, ((i % 3) * SFW, (i // 3) * SFH))
    p = EDITOR / name
    out.save(p)
    print("saved", p, out.size)
    return out

mir = build(frames, "saber_x5_air8_mirror.png", True)
noflip = build(frames, "saber_x5_air8_noflip.png", False)

prev = Image.new("RGB", (8 * 150, 160), (250, 250, 250))
d = ImageDraw.Draw(prev)
for i in range(8):
    f = mir.crop(((i % 3) * SFW, (i // 3) * SFH,
                  (i % 3 + 1) * SFW, (i // 3 + 1) * SFH))
    z = f.resize((131, 130), Image.NEAREST)
    prev.paste(z, (i * 150 + 9, 22), z)
    d.text((i * 150 + 10, 5), f"frame {i}", fill=(0, 0, 0))
p = X5DIR / "x5_air_slash_8frames_preview.png"
prev.save(p)
print("saved", p)
