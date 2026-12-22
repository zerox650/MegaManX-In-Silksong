"""给 Code Red 冲刺斩身体的"色块帧"补铠甲细节（沿用同一 15 色色板）。

CR 与 X6 用完全相同的调色板，但 CR 的 frame2/3 腿和手臂、frame5-7 身体/手
只用大块亮红/深红填充，没有分件。本脚本按 X6 的 Zero 腿甲画法在这些色块上
补：亮红高光带 + 深红分件线 + 黄色护膝环 + 青绿宝石 + 银白护足/护腕。

只改"色块像素"（原色属于 红系/透明），不动已有的头/披风/拳套细节。
用法：python tools/paint_dash_body_details.py
输出：_diag/dash_slash_editor/body_painted.png（候选，确认后覆盖游戏素材）
"""
from pathlib import Path
from PIL import Image
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "_diag/dash_slash_editor/body.png"
OUT = ROOT / "_diag/dash_slash_editor/body_painted.png"

# 同一色板
DARK = (96, 0, 0, 255)       # 深红 阴影/主体
MID = (144, 0, 0, 255)       # 中红
BRIGHT = (240, 16, 0, 255)   # 亮红 高光
YELLOW = (232, 200, 56, 255) # 黄 护甲/护膝
TEAL = (64, 192, 112, 255)   # 青绿 宝石
BLUE = (0, 128, 248, 255)    # 蓝 宝石高光
SILVER = (168, 176, 200, 255)# 银灰 关节
WHITE = (240, 240, 240, 255) # 白 护足/护腕
BROWN = (152, 88, 64, 255)   # 棕 分件线

im = Image.open(SRC).convert("RGBA")
a = np.array(im).copy()

REDSET = {(240, 16, 0, 255), (144, 0, 0, 255), (96, 0, 0, 255)}


def cell(fi):
    c, r = fi % 4, fi // 4
    return c * 107, r * 107


def put(fi, x, y, color, only_red=False):
    ox, oy = cell(fi)
    px = a[oy + y, ox + x]
    if only_red and tuple(px) not in REDSET and tuple(px) != (0, 0, 0, 0):
        return
    a[oy + y, ox + x] = color


def hline(fi, x0, x1, y, color, only_red=True):
    for x in range(x0, x1 + 1):
        put(fi, x, y, color, only_red)


def ring(fi, cx, cy, r, color, only_red=True):
    for x in range(cx - r, cx + r + 1):
        for y in range(cy - r, cy + r + 1):
            if max(abs(x - cx), abs(y - cy)) == r:
                put(fi, x, y, color, only_red)


def gem(fi, cx, cy):
    put(fi, cx, cy, TEAL, True)
    put(fi, cx + 1, cy, BLUE, True)
    put(fi, cx, cy + 1, TEAL, True)


# ---------------- frame2 (index1) ----------------
# 后腿(x29-44,y61-77)：深红主体 -> 上缘亮红高光 + 黄色护膝(小) + 银白护足
# 注意 CR 腿块比 X6 小，护膝用 3x3（r=1）而非 5x5，避免方块感
hline(1, 33, 43, 62, BRIGHT)         # 后腿上缘高光带
hline(1, 34, 42, 63, BRIGHT)
hline(1, 36, 40, 64, BRIGHT)
ring(1, 39, 68, 1, YELLOW)           # 护膝黄环 3x3
gem(1, 39, 68)                       # 青宝石
for yy in range(73, 76):             # 脚尖银白护足
    for xx in range(29, 33):
        put(1, xx, yy, WHITE if yy < 75 else SILVER, True)
hline(1, 31, 43, 71, DARK)           # 大腿/小腿分件线
hline(1, 33, 44, 66, DARK)           # 膝上分件线

# 前腿(x45-60,y61-71)：亮红 -> 背光侧深红阴影 + 黄护膝(小) + 银白护足
for yy in range(65, 71):
    for xx in range(45, 49):
        put(1, xx, yy, MID, True)
ring(1, 51, 65, 1, YELLOW)
gem(1, 51, 65)
for xx in range(58, 61):
    put(1, xx, 61, WHITE, True)
    put(1, xx, 62, SILVER, True)
hline(1, 46, 58, 69, DARK)           # 小腿分件线

# 手臂红块(x56-63,y53-60) -> 银灰分件 + 深红关节线
hline(1, 57, 62, 56, SILVER)
hline(1, 58, 62, 59, DARK)

# ---------------- frame3 (index2) ----------------
# 后腿(x28-45,y62-78)
hline(2, 32, 42, 63, BRIGHT)
hline(2, 33, 41, 64, BRIGHT)
hline(2, 35, 39, 65, BRIGHT)
ring(2, 37, 69, 1, YELLOW)
gem(2, 37, 69)
for yy in range(74, 77):
    for xx in range(28, 32):
        put(2, xx, yy, WHITE if yy < 76 else SILVER, True)
hline(2, 30, 43, 72, DARK)
hline(2, 32, 44, 67, DARK)

# 前腿(x44-62,y61-72)
for yy in range(66, 72):
    for xx in range(44, 49):
        put(2, xx, yy, MID, True)
ring(2, 50, 66, 1, YELLOW)
gem(2, 50, 66)
for xx in range(59, 62):
    put(2, xx, 62, WHITE, True)
    put(2, xx, 63, SILVER, True)
hline(2, 45, 58, 70, DARK)

# 手臂红块(x53-64,y50-62)
hline(2, 54, 60, 54, SILVER)
hline(2, 55, 61, 58, DARK)

# ---------------- frame5/6/7 (index4/5/6) ----------------
# 这三帧腿已有细节，但躯干/手臂是大片纯亮红(R)。只替换精确匹配 BRIGHT 的像素
# （保留已有的蓝B/白W/银s/黄Y细节），做"上高光、下阴影 + 分件线 + 银灰关节"。
def shade_torso(fi, x0, x1, y0, y1, split, seam_ys):
    for y in range(y0, y1 + 1):
        for x in range(x0, x1 + 1):
            ox, oy = cell(fi)
            if tuple(a[oy + y, ox + x]) != BRIGHT:
                continue
            # 上高光、下阴影
            if y > y0 + (y1 - y0) * split:
                a[oy + y, ox + x] = MID
    # 分件线（深红），只改红系像素
    for sy in seam_ys:
        hline(fi, x0, x1, sy, DARK)
    # 银灰关节短横（躯干中部）
    jy = y0 + int((y1 - y0) * 0.35)
    hline(fi, x0 + 2, x0 + 7, jy, SILVER)


# frame5: 躯干红块 x54-68 y56-66
shade_torso(4, 54, 68, 56, 66, 0.45, [61, 64])
# frame6: 躯干红块 x54-70 y59-67
shade_torso(5, 54, 70, 59, 67, 0.45, [63, 66])
# frame7: 躯干红块 x55-72 y59-67
shade_torso(6, 55, 72, 59, 67, 0.45, [63, 66])

Image.fromarray(a).save(OUT)
print("generated", OUT)

# 放大对照图
S = 6
for fi in [1, 2]:
    c, r = fi % 4, fi // 4
    before = Image.open(SRC).convert("RGBA").crop((c*107, r*107, (c+1)*107, (r+1)*107))
    after = Image.fromarray(a).crop((c*107, r*107, (c+1)*107, (r+1)*107))
    cmp = Image.new("RGB", (107*S*2 + 10, 107*S), (40, 40, 45))
    cmp.paste(before.convert("RGB").resize((107*S, 107*S), Image.NEAREST), (0, 0))
    cmp.paste(after.convert("RGB").resize((107*S, 107*S), Image.NEAREST), (107*S+10, 0))
    cmp.save(ROOT / "_diag/dash_slash_editor" / ("_tmp_paint_f%d_cmp.png" % (fi+1)))
print("comparison images generated")
