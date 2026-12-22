"""把 Air Slash 剑光的几种变换合成到冲刺斩身体上，输出对比图。

输出 _diag/dash_slash_editor/air_candidates.png
每行一个候选，7 帧横排：
  original        : 未变换（竖向月牙）
  flipV           : 每帧垂直镜像
  rot90CW         : 每帧顺时针 90°
  rot90CCW        : 每帧逆时针 90°
  flipV+rot90CCW  : 先垂直镜像再逆时针 90°

身体用当前部署的 Code Red 身体（body.png），合成参数与游戏 1:1。
用法: python tools/preview_air_candidates.py
"""
from pathlib import Path
from PIL import Image, ImageOps, ImageDraw
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
D = ROOT / "_diag/dash_slash_editor"
BODY = D / "body.png"
AIR = ROOT / "assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_air_slash.png"

BFW = BFH = 107
AFW, AFH = 138, 130
SFW, SFH = 131, 130
N = 7
PIVOT_X = 0.443925
SCALE = 3
CELL_W, CELL_H = 200, 200
GROUND_Y = 165
CENTER_X = 100
PX_X, PX_Y, OFFSET_Y = 19, -7, -2
MAP = [0, 1, 2, 3, 3, 4, 5]

body_im = Image.open(BODY).convert("RGBA")
ba = np.array(body_im)
body_foot = []
for i in range(N):
    c, r = i % 4, i // 4
    cell = ba[r*BFH:(r+1)*BFH, c*BFW:(c+1)*BFW, 3]
    ys, xs = np.where(cell > 20)
    body_foot.append(int(ys.max()) if len(ys) else BFH - 1)

air = Image.open(AIR).convert("RGBA")
frames = []
for i in range(6):
    c, r = i % 3, i // 3
    frames.append(air.crop((c*AFW, r*AFH, (c+1)*AFW, (r+1)*AFH)))

TRANSFORMS = {
    "original":       lambda f: f,
    "flipV":          lambda f: ImageOps.flip(f),
    "rot90CW":        lambda f: f.transpose(Image.ROTATE_270),
    "rot90CCW":       lambda f: f.transpose(Image.ROTATE_90),
    "flipV+rot90CCW": lambda f: ImageOps.flip(f).transpose(Image.ROTATE_90),
}

def compose(trans):
    # 先变换每帧，再 138->131 居中裁，重排 7 帧
    tf = [trans(f) for f in frames]
    atlas = Image.new("RGBA", (SFW*3, SFH*3), (0, 0, 0, 0))
    for di, ai in enumerate(MAP):
        f = tf[ai]
        # 变换后尺寸可能变成 130x138，居中放到 131x130
        fx = (f.width - SFW) // 2
        fy = (f.height - SFH) // 2
        if fx < 0 or fy < 0:
            pad = Image.new("RGBA", (SFW, SFH), (0, 0, 0, 0))
            pad.paste(f, (max(0, fx), max(0, fy)))
            f = pad
        else:
            f = f.crop((fx, fy, fx+SFW, fy+SFH))
        atlas.paste(f, ((di % 3)*SFW, (di // 3)*SFH))

    sheet = Image.new("RGBA", (CELL_W*N, CELL_H), (43, 43, 48, 255))
    dr = ImageDraw.Draw(sheet)
    for i in range(N):
        ox = i * CELL_W
        dr.line([(ox, GROUND_Y), (ox+CELL_W, GROUND_Y)], fill=(90, 90, 96, 255))
        c, r = i % 4, i // 4
        bcell = body_im.crop((c*BFW, r*BFH, (c+1)*BFW, (r+1)*BFH))
        bx = ox + CENTER_X - PIVOT_X * BFW * SCALE
        by = GROUND_Y - body_foot[i] * SCALE
        sheet.alpha_composite(bcell.resize((BFW*SCALE, BFH*SCALE), Image.NEAREST), (int(bx), int(by)))
        sc = atlas.crop(((i % 3)*SFW, (i // 3)*SFH, (i % 3 + 1)*SFW, (i // 3 + 1)*SFH))
        up = 23 - (PX_Y - OFFSET_Y)
        sx = ox + CENTER_X + PX_X * SCALE - SFW*SCALE/2
        sy = GROUND_Y - up * SCALE - SFH*SCALE/2
        sheet.alpha_composite(sc.resize((SFW*SCALE, SFH*SCALE), Image.NEAREST), (int(sx), int(sy)))
    return sheet

names = list(TRANSFORMS.keys())
rows = [compose(TRANSFORMS[n]) for n in names]
out = Image.new("RGB", (CELL_W*N, CELL_H*len(rows) + 26*len(rows)), (35, 35, 40))
d = ImageDraw.Draw(out)
for i, (n, row) in enumerate(zip(names, rows)):
    y = i * (CELL_H + 26)
    d.text((8, y+6), n, fill=(255, 255, 80))
    out.paste(row.convert("RGB"), (0, y+26))
p = D / "air_candidates.png"
out.save(p)
print("saved", p, out.size)
