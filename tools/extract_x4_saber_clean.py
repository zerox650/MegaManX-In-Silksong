#!/usr/bin/env python3
"""
从 X4 终极甲表 Jump Zero Saber 行提取「纯月牙剑光层」——通用剑影，供裸X/甲X/Zero 下劈共用。

目标行：X4_Ultimate.png row_09, y=817..890 —— "Jump Zero Saber [X6] (*)"

【2026-12-03 两次纠错】
- 一版用宽泛颜色判据把装甲青绿高光误判成剑光，左组混入蓝紫碎片。
  改为精确调色板(白芯/绿月牙/绿边) + 连通域清理。
- 二版发现右组18帧含两段挥剑(#1-6 和 #9-14)，中间/尾部是纯角色帧(无剑光)。
  下劈只需一段完整轨迹，取第一段 #1..#6（小月牙→白月牙→绿月牙→收尾），6 帧。

剑影与角色/朝向无关，三套角色(X/甲X/Zero)通用；朝左由使用者水平翻转。

输出：_diag/x4_jump_saber_v2/saber/frame_00..05.png + preview.png
"""
import os
import cv2
import numpy as np
from PIL import Image, ImageDraw

ROOT = 'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong'
SRC = ROOT + '/tools/x6_work/sheets_clean/X4_Ultimate.png'
OUT = ROOT + '/_diag/x4_jump_saber_v2'
Y0, Y1 = 817, 890
MIN_BLOB = 24
PICK = list(range(1, 7))  # 第一段完整挥剑 #1..#6

os.makedirs(OUT, exist_ok=True)
os.makedirs(os.path.join(OUT, 'saber'), exist_ok=True)

SABER_COLORS = np.array([
    (248,248,248), (232,224,248), (216,224,240), (64,240,208),
    (80,232,144),  (192,240,208), (152,224,184), (56,200,112), (40,184,88),
], dtype=int)
TOL = 26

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
right = boxes[:18]

def clean_saber(f):
    rgb = f[:, :, :3].astype(int)
    m = np.zeros(rgb.shape[:2], bool)
    for col in SABER_COLORS:
        m |= np.abs(rgb - col).sum(2) < TOL
    m &= f[:, :, 3] > 0
    nn, ll, ss, _ = cv2.connectedComponentsWithStats(m.astype(np.uint8), 8)
    out = np.zeros_like(m)
    for j in range(1, nn):
        if ss[j, cv2.CC_STAT_AREA] >= MIN_BLOB:
            out |= ll == j
    return out

frames = []
for idx in PICK:
    x, y, w, h, area = right[idx]
    f = strip[y:y+h, x:x+w]
    sm = clean_saber(f)
    if sm.sum() == 0:
        continue
    out = f.copy()
    out[:, :, 3] = np.where(sm, f[:, :, 3], 0).astype(np.uint8)
    k = len(frames)
    Image.fromarray(out.astype(np.uint8), 'RGBA').save(
        os.path.join(OUT, 'saber', f'frame_{k:02d}.png'))
    frames.append(out)

cell = 160
preview = Image.new('RGB', (cell*len(frames), cell+22), (18,18,22))
d = ImageDraw.Draw(preview)
d.text((4,2), 'Pure saber trail - one slash, %d frames (mirror horizontally for left)' % len(frames),
       fill=(255,220,80))
for i, arr in enumerate(frames):
    t = Image.fromarray(arr.astype(np.uint8),'RGBA')
    t.thumbnail((cell-8,cell-8), Image.NEAREST)
    bg = Image.new('RGBA',(cell,cell),(18,18,22,255))
    bg.alpha_composite(t,((cell-t.width)//2,(cell-t.height)//2))
    preview.paste(bg.convert('RGB'),(i*cell,20))
preview.save(os.path.join(OUT,'preview.png'))
print('extracted', len(frames), 'clean saber frames ->', OUT)
