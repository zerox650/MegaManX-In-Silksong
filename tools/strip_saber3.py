"""
把三段斩合成帧导出成 base.png 那种形式：人物按 107px 步长横向排列的长图。
【对齐规格】与 base.png 一致：格子 107x107、人物步长 107px、脚底锚点 (53.5,77)。
【出界策略】原版剑光 content bbox 相对身体帧 x[17,124] y[-8,80]，超出 107 格右侧17/上方8。
  为了不裁断剑光弧线：每帧画布用 128x117 容纳完整剑光，长图按 STEP=107 排列
  （相邻画布重叠 21px，剑光侵入的是下一帧左侧空白区，不覆盖人物）。
  若你更想要严格 107 不越界（剑光会被切成直边），把 CW/CH 改成 107 即可。
【逐帧锚点补正】原版身体帧脚底锚点在格子内浮动(footX 44~65.5)，
  逐帧测身体暖色像素的脚底中心，平移补正到固定 (53.5,87)。
输入：_diag/saber3/composed/Saber_N_tNN.png（267x227，身体帧左上角在 (80,80)）
输出：_diag/saber3/strip/{Saber_1,2,3}.png 长图 + Saber_N_<i>.png 独立帧
"""
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "_diag/saber3/composed"
OUT = ROOT / "_diag/saber3/strip"
OUT.mkdir(parents=True, exist_ok=True)

SRC_BODY_OX, SRC_BODY_OY = 80, 80
CW, CH = 128, 117                 # 帧画布（容纳剑光，不裁切）
STEP = 107                        # 人物间隔，与 base.png 一致
ANCHOR_X, ANCHOR_Y = 53.5, 87     # 脚底锚点（Y=77+10顶部留白）


def body_anchor(cell):
    a = np.array(cell)[SRC_BODY_OY:SRC_BODY_OY + 107, SRC_BODY_OX:SRC_BODY_OX + 107].astype(int)
    r, g, b, al = a[:, :, 0], a[:, :, 1], a[:, :, 2], a[:, :, 3]
    body = (al > 128) & (((r > 110) & (r > g + 40) & (r > b + 20)) |
                         ((r > 180) & (g > 130) & (b < 130) & (r > b + 40)))
    ys, xs = np.where(body)
    if len(xs) == 0:
        return None
    foot_row = int(ys.max())
    fxs = np.where(body[foot_row])[0]
    return (fxs.min() + fxs.max()) / 2.0, foot_row


for name in ["Saber_1", "Saber_2", "Saber_3"]:
    files = sorted(p for p in SRC.glob(f"{name}_t*.png") if "_zoom" not in p.stem)
    cells = []
    for p in files:
        src = Image.open(p).convert("RGBA")
        anchor = body_anchor(src)
        sx, sy = (SRC_BODY_OX + anchor[0], SRC_BODY_OY + anchor[1]) if anchor else (0, 0)
        dx = int(round(ANCHOR_X - sx))
        dy = int(round(ANCHOR_Y - sy))
        cell = Image.new("RGBA", (CW, CH), (0, 0, 0, 0))
        cell.alpha_composite(src, (dx, dy))
        cells.append(cell)
        cell.save(OUT / f"{name}_{len(cells)-1:02d}.png")
    strip_w = STEP * (len(cells) - 1) + CW
    strip = Image.new("RGBA", (strip_w, CH), (0, 0, 0, 0))
    for i, c in enumerate(cells):
        strip.alpha_composite(c, (i * STEP, 0))
    strip.save(OUT / f"{name}.png")
    print(f"{name}: {len(cells)} frames -> {name}.png {strip.size} (STEP={STEP}, cell {CW}x{CH})")
print("DONE ->", OUT)
