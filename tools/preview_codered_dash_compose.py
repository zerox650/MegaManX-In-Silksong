"""按游戏真实渲染参数合成 Code Red 身体 + 补完剑光，验证对齐。

输出 _diag/dash_slash_editor/codered_compose.png（7 帧横排）。
对齐公式与 tools/build_dash_slash_editor.py 的网页预览 1:1：
  - 身体：每帧真实脚底行对齐基线（不用 pivot.y）
  - 剑光：中心 pivot=(0.5,0.5)，overlay=(19,-7)，offset.y=-2
          → 距脚底 X=19px，上方 = 23-(-7-2) = 32px
用法：python tools/preview_codered_dash_compose.py
"""
from pathlib import Path
from PIL import Image
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
D = ROOT / "_diag/dash_slash_editor"
BODY = D / "body.png"                       # Code Red 身体
SABER = D / "saber_codered_glow.png"        # 补完光影的 Code Red 剑光
OUT = D / "codered_compose.png"

BFW = BFH = 107
SFW, SFH = 131, 130
N = 7
PIVOT_X = 0.443925
SCALE = 3
CELL_W, CELL_H = 200, 200
GROUND_Y = 165          # 每格脚底基线（局部坐标）
CENTER_X = 100          # 每格角色中心 x
PX_X, PX_Y, OFFSET_Y = 19, -7, -2

body_im = Image.open(BODY).convert("RGBA")
saber_im = Image.open(SABER).convert("RGBA")
ba = np.array(body_im)


def feet():
    out = []
    for i in range(N):
        c, r = i % 4, i // 4
        cell = ba[r*BFH:(r+1)*BFH, c*BFW:(c+1)*BFW, 3]
        ys, xs = np.where(cell > 20)
        out.append(int(ys.max()) if len(ys) else BFH - 1)
    return out


body_foot = feet()
sheet = Image.new("RGBA", (CELL_W * N, CELL_H), (43, 43, 48, 255))

for i in range(N):
    ox = i * CELL_W
    # 基线网格
    from PIL import ImageDraw
    dr = ImageDraw.Draw(sheet)
    dr.line([(ox, GROUND_Y), (ox + CELL_W, GROUND_Y)], fill=(90, 90, 96, 255), width=1)

    # 身体帧：脚底对齐基线
    c, r = i % 4, i // 4
    bcell = body_im.crop((c*BFW, r*BFH, (c+1)*BFW, (r+1)*BFH))
    bx = ox + CENTER_X - PIVOT_X * BFW * SCALE
    by = GROUND_Y - body_foot[i] * SCALE
    sheet.alpha_composite(bcell.resize((BFW*SCALE, BFH*SCALE), Image.NEAREST), (int(bx), int(by)))

    # 剑光帧：中心距脚底 X=19px、上方 32px
    sc = saber_im.crop(((i % 3)*SFW, (i // 3)*SFH, (i % 3 + 1)*SFW, (i // 3 + 1)*SFH))
    up = 23 - (PX_Y - OFFSET_Y)   # 32
    sx = ox + CENTER_X + PX_X * SCALE - SFW*SCALE/2
    sy = GROUND_Y - up * SCALE - SFH*SCALE/2
    sheet.alpha_composite(sc.resize((SFW*SCALE, SFH*SCALE), Image.NEAREST), (int(sx), int(sy)))

sheet.convert("RGB").save(OUT)
print("generated", OUT, sheet.size)
print("body foot rows:", body_foot)
