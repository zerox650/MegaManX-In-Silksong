"""
【相位锁定临时素材】把用户画的 base.png 按原版 Run 播放序重排。
原理：base 每帧腿部是原版 Zero Run 图集的逐像素拷贝，但帧序和行走播放序
不一致（base f2..f13 = run_seq[0..11]，f0/f1/f6 错位）。
相位锁定代码让攻击帧号 = 当前行走相位，所以素材必须满足：
    base_new[i].腿部 == run_seq[i].腿部
本脚本把 14 帧按 run_seq 相位重排，输出临时长图供用户画正式腿部前测试。

注意：这是临时方案 —— 帧序变了，挥剑动作的节奏也会变。
用户画好腿部对齐的新 base 后，直接用新素材替换即可，无需改代码。
"""
from pathlib import Path
import numpy as np
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "_diag/canvas"
SRC = Path("C:/Users/Zero/Desktop/base.png")

CELL = 107
# base 帧号 → run_seq 相位（实测逐像素比对结果）
# base:  0   1   2   3   4   5   6   7   8   9  10  11  12  13
# run : 13  13   0   1   2   3 (10)  5   6   7   8   9  10  11
# 用 run_seq 相位反查 base 帧（缺相位 4/12，用最接近的替代）
BASE_TO_SEQ = [13, 13, 0, 1, 2, 3, 10, 5, 6, 7, 8, 9, 10, 11]
SEQ_TO_BASE = {}
for b, s in enumerate(BASE_TO_SEQ):
    SEQ_TO_BASE.setdefault(s, b)

a = np.array(Image.open(SRC).convert("RGBA"))

# 目标：new[i] = base[SEQ_TO_BASE[i]]，i=0..13
# 缺的相位用相邻帧补（保证连续）
order = []
for seq in range(14):
    if seq in SEQ_TO_BASE:
        order.append(SEQ_TO_BASE[seq])
    else:
        # 相位4 → 用 base4(seq2)/base5(seq3) 之间；相位12 → 用 base12(seq10)/base13(seq11)
        order.append(max(0, SEQ_TO_BASE.get(seq - 1, 0)))
print("重排帧序 (new frame -> old base frame):", order)

S = 2
strip = Image.new("RGBA", (CELL * 14, CELL), (0, 0, 0, 0))
for i, src_frame in enumerate(order):
    cell = Image.fromarray(a[:, src_frame * CELL:(src_frame + 1) * CELL])
    strip.alpha_composite(cell, (i * CELL, 0))

strip.save(OUT / "base_phaselocked.png")
print("saved", OUT / "base_phaselocked.png")

# 放大预览 + 相位标注
v = strip.resize((strip.width * S, strip.height * S), Image.NEAREST)
d = ImageDraw.Draw(v)
for i in range(14):
    x = i * CELL * S
    d.line([(x, 0), (x, v.height)], fill=(255, 60, 60, 255), width=1)
    d.text((x + 4, 2), f"seq{i}", fill=(255, 255, 0, 255))
v.save(OUT / "base_phaselocked_view.png")
print("saved", OUT / "base_phaselocked_view.png")
