"""
生成"腿部相位参考图"：原版 Zero Run 播放序 14 帧，供用户重画 base 腿部时对照。

相位锁定机制要求：base 帧 i 的腿部 == run_seq[i] 的腿部。
用户画新 base 时，每帧保持剑光/上半身动作不变，只把腿部换成此参考图对应 seq 的姿势。

输出：_diag/canvas/run_leg_ref.png（14帧长图）
      _diag/canvas/run_leg_ref_view.png（放大+seq标注+腿部区域高亮线）
"""
from pathlib import Path
import json
import numpy as np
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "_diag/canvas"
CELL = 107

run = Image.open(ROOT / "assets/baked/zero/spr_pla_Zero_run.png").convert("RGBA")
d = json.load(open(ROOT / "assets/data/x6_zero.json", encoding="utf-8"))
order = [(f["region"][1] // CELL) * 4 + (f["region"][0] // CELL)
         for f in d["spriteFrames"]["16"]["Run"]["frames"]]

strip = Image.new("RGBA", (CELL * 14, CELL), (0, 0, 0, 0))
for i, idx in enumerate(order):
    cell = run.crop(((idx % 4) * CELL, (idx // 4) * CELL,
                     (idx % 4 + 1) * CELL, (idx // 4 + 1) * CELL))
    strip.alpha_composite(cell, (i * CELL, 0))
strip.save(OUT / "run_leg_ref.png")
print("saved", OUT / "run_leg_ref.png", "order", order)

S = 2
v = strip.resize((strip.width * S, strip.height * S), Image.NEAREST)
dv = ImageDraw.Draw(v)
for i in range(14):
    x = i * CELL * S
    dv.line([(x, 0), (x, v.height)], fill=(255, 60, 60, 255), width=1)
    dv.text((x + 4, 2), f"seq{i:02d}", fill=(255, 255, 0, 255))
    # 腿部参考线 y=60
    dv.line([(x, 60 * S), (x + CELL * S, 60 * S)], fill=(60, 200, 255, 180), width=1)
v.save(OUT / "run_leg_ref_view.png")
print("saved", OUT / "run_leg_ref_view.png")
