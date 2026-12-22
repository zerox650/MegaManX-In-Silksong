"""
修复用户画的 base.png 里剑光被 107 切帧线劈断的问题。
原理：剑光在长图上是连续画的，原 107 网格切在剑光中间（frame 4/5/6 边界）。
找出剑光空档列作为新切点，把每帧内容【按身体质心】居中到 107x107 格子。

【2026-12-01 第2次纠错】上一版按"脚底中心"对齐到 53.5，但用户画的行走
动画里脚底本来就在 x=47..68 之间自然前后摆动（跑步抬脚/跨步），强行把
脚底钉死会让人物在相邻帧被来回推 6~14px → 实机"走动攻击前后抽搐"。
原图按 107 网格切时人物质心其实很稳（52.4→49.8），所以改用：
  - 水平：身体像素质心 → TARGET_CX=52（只修正切点移动带来的偏移）
  - 垂直：完全不动（保留原图跑步抬脚的自然起伏）
新切点：x=550（原535）、x=653（原642）——都在剑光空档中。
输出：_diag/canvas/base_recut.png（14x107=1498x107，与 base.png 同规格）
    + _diag/canvas/base_recut_XX.png 独立帧
"""
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
SRC = Path("C:/Users/Zero/Desktop/base.png")
OUT = ROOT / "_diag/canvas"

a = np.array(Image.open(SRC).convert("RGBA")).astype(int)
# 新切边界（14帧）；只有 frame4/5/6 的边界挪到剑光空档
BOUNDS = [0, 107, 214, 321, 428, 550, 653, 749, 856, 963, 1070, 1177, 1284, 1391, 1498]
CELL = 107
TARGET_CX = 52.0   # 原 107 网格切出来的人物质心（52.4..49.8 的中值）
PAD = 60           # 左右留白，保证平移后不被裁


def body_mask(arr):
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 128) & (((r > 110) & (r > g + 40) & (r > b + 20)) |
                         ((r > 180) & (g > 130) & (b < 130) & (r > b + 40)))


def saber_mask(arr):
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 100) & (((g > r + 25) & (g > b + 15)) |
                         ((r > 240) & (g > 240) & (b > 240)))


strip = Image.new("RGBA", (CELL * 14, CELL), (0, 0, 0, 0))
prev_cx = None
for i in range(14):
    x0, x1 = BOUNDS[i], BOUNDS[i + 1]
    raw = a[:, x0:x1]
    ys, xs = np.where(body_mask(raw))
    cx = xs.mean() if len(xs) else TARGET_CX
    # 只修水平偏移：切点移动后人物在段内的位置会变，把它拉回原 107 网格的质心
    dx = int(round(cx - TARGET_CX))
    tmp = Image.new("RGBA", (raw.shape[1] + PAD * 2, CELL + 40), (0, 0, 0, 0))
    tmp.alpha_composite(Image.fromarray(raw.astype(np.uint8), "RGBA"), (PAD, 20))
    # 纵向固定 y=20 起裁，保留原图抬脚起伏
    cell = tmp.crop((PAD + dx, 20, PAD + dx + CELL, 20 + CELL))
    strip.alpha_composite(cell, (i * CELL, 0))
    cell.save(OUT / f"base_recut_{i:02d}.png")

    ca = np.array(cell).astype(int)
    bd = body_mask(ca)
    sb = saber_mask(ca)
    by, bx = np.where(bd)
    now_cx = bx.mean() if len(bx) else -1
    ss = sb.sum(axis=0)
    touch = int(ss[0]) + int(ss[-1])
    jump = now_cx - prev_cx if prev_cx is not None else 0.0
    print(f"f{i:2d}: src[{x0},{x1}) w={x1-x0} dx={dx:3d} bodycx={now_cx:5.1f} "
          f"jump={jump:+5.1f} saber-edge-px={touch}")
    prev_cx = now_cx

strip.save(OUT / "base_recut.png")
print("saved", OUT / "base_recut.png", strip.size)
