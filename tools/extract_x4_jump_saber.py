#!/usr/bin/env python3
"""
从 PlayStation X4「X (Ultimate Armor)」精灵表提取 Jump Zero Saber 动作帧（X 的素材，用于下劈）。

原表：C:/Users/Zero/Downloads/PlayStation - Mega Man X4 - Playable Characters - X (Ultimate Armor).png
抠色表：tools/x6_work/sheets_clean/X4_Ultimate.png（蓝底27,89,153 + 绿块84,165,75/58,111,51 转透明）
目标行：row_09, y=817..890 —— 原表标注 "Jump Zero Saber [X6] (*)"

输出（_diag/x4_jump_saber/）：
  composite_right/frame_00..17.png   朝右 18 帧（原表合成帧，身体+剑光）
  composite_left/frame_00..17.png    朝左 18 帧（镜像方向，原表独立帧，非程序生成）
  saber_right/frame_00..17.png       朝右剑光层（从合成帧按颜色抠出，透明底）
  saber_left/frame_00..17.png        朝左剑光层
  body_right/frame_00..17.png        朝右身体层（去掉剑光像素）
  body_left/frame_00..17.png         朝左身体层
  preview_composite.png / preview_layers.png

剑光颜色（X4 终极甲 Jump Saber）：白月牙(248,248,248)、浅绿边(152,224,184)、
深绿月牙(40,184,88)/(56,200,112)/(80,232,144)。身体装甲色偏蓝紫/橙，
绿色判定用 g > r*1.3 且 g > b*1.1 且 g>140，白色判定用三通道>230 且接近相等。
"""
import os
import cv2
import numpy as np
from PIL import Image, ImageDraw

ROOT = 'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong'
SRC = ROOT + '/tools/x6_work/sheets_clean/X4_Ultimate.png'
OUT = ROOT + '/_diag/x4_jump_saber'
Y0, Y1 = 817, 890

os.makedirs(OUT, exist_ok=True)
for d in ['composite_right','composite_left','saber_right','saber_left','body_right','body_left']:
    os.makedirs(os.path.join(OUT, d), exist_ok=True)

im = np.array(Image.open(SRC).convert('RGBA'))
strip = im[Y0:Y1, :]
alpha = strip[:, :, 3]
n, lab, stats, cent = cv2.connectedComponentsWithStats(alpha, 8)
boxes = []
for i in range(1, n):
    x, y, w, h, area = [int(v) for v in stats[i]]
    if area > 200 and 8 <= w <= 160 and 8 <= h <= 80:
        boxes.append((x, y, w, h, area))
boxes.sort()

# 36 帧：0-17 朝右，18-35 朝左（原表左右两套独立帧，不是程序镜像）
groups = {'right': boxes[:18], 'left': boxes[18:36]}

def classify_saber(rgb):
    """返回 bool 数组：像素是否属于剑光（白月牙/绿月牙/绿边）。"""
    r = rgb[:, :, 0].astype(int)
    g = rgb[:, :, 1].astype(int)
    b = rgb[:, :, 2].astype(int)
    green = (g > 140) & (g > r * 1.28) & (g > b * 1.08)
    white = (r > 232) & (g > 232) & (b > 232) & (np.abs(r-g) < 18) & (np.abs(g-b) < 18)
    return green | white

def save_rgba(arr, path):
    Image.fromarray(arr.astype(np.uint8), 'RGBA').save(path)

counts = {}
for side, blist in groups.items():
    for i, (x, y, w, h, area) in enumerate(blist):
        f = strip[y:y+h, x:x+w].copy()
        a = f[:, :, 3]
        saber_mask = classify_saber(f[:, :, :3]) & (a > 0)
        # 剑光层：只留剑光像素
        saber = f.copy()
        saber[:, :, 3] = np.where(saber_mask, a, 0).astype(np.uint8)
        # 身体层：去掉剑光像素
        body = f.copy()
        body[:, :, 3] = np.where(saber_mask, 0, a).astype(np.uint8)
        save_rgba(f, os.path.join(OUT, f'composite_{side}', f'frame_{i:02d}.png'))
        save_rgba(saber, os.path.join(OUT, f'saber_{side}', f'frame_{i:02d}.png'))
        save_rgba(body, os.path.join(OUT, f'body_{side}', f'frame_{i:02d}.png'))
    counts[side] = len(blist)

# 预览：合成帧两行 + 分层对照
cell, cols = 100, 18
preview = Image.new('RGB', (cell*cols, 3*(cell+18)+20), (18,18,22))
d = ImageDraw.Draw(preview)
for row, (kind, title) in enumerate([('composite','Composite (body+saber)'),('body','Body only'),('saber','Saber only')]):
    d.text((4, row*(cell+18)+2), title, fill=(255,220,80))
    for side, base in [('right',0),('left',0)]:
        for i in range(18):
            p = os.path.join(OUT, f'{kind}_{side}', f'frame_{i:02d}.png')
            t = Image.open(p).convert('RGBA')
            t.thumbnail((cell-4, cell-4), Image.NEAREST)
            bg = Image.new('RGBA', (cell, cell), (18,18,22,255))
            bg.alpha_composite(t, ((cell-t.width)//2,(cell-t.height)//2))
            preview.paste(bg.convert('RGB'), (base*cell + i*cell, row*(cell+18)+18))
preview.save(os.path.join(OUT, 'preview_layers.png'))

print('extracted', counts)
print('output:', OUT)
