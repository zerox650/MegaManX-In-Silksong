#!/usr/bin/env python3
"""
把 Spriters Resource 的洛克人 X5/X6 角色精灵表切成逐行动作帧条带。

输入：tools/x6_work/sheets_clean/*.png  (蓝色背景+绿色块已转透明)
输出：tools/x6_work/sliced/<表名>/row_00.png ... (每个动作一行，横向帧条带)
      tools/x6_work/sliced/<表名>/_contact.png (带行号的核对联系表)

流程：
1. cv2 连通域找精灵帧（面积/尺寸过滤，排除文字与特效碎片）
2. 按 y 聚类成动作行
3. 每行帧按 x 排序，统一行高，横向拼接成条带
4. 生成核对联系表供人工读取动作名
"""
import cv2, numpy as np, sys, os
from PIL import Image, ImageDraw

SHEETS = 'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong/tools/x6_work/sheets_clean'
OUT = 'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong/tools/x6_work/sliced'


def find_frames(path):
    """返回 [(x,y,w,h,area), ...]，每个是一个精灵帧连通域。"""
    im = cv2.imread(path, cv2.IMREAD_UNCHANGED)
    alpha = im[:, :, 3]
    mask = (alpha > 0).astype(np.uint8)
    n, lab, stats, cent = cv2.connectedComponentsWithStats(mask, 8)
    frames = []
    for i in range(1, n):
        x, y, w, h, area = [int(v) for v in stats[i]]
        # 精灵帧：宽度 15~140，高度 20~140，面积 > 320
        # 排除文字(高<16)、特效碎片(面积极小)、整块背景
        if 15 <= w <= 140 and 20 <= h <= 140 and area > 320:
            frames.append((x, y, w, h, area))
    return im, frames


def cluster_rows(frames, ygap=20):
    """按 y 聚类成动作行，返回行的列表（每行是帧列表）。"""
    fs = sorted(frames, key=lambda f: f[1])
    rows, cur = [], []
    for f in fs:
        if cur and f[1] - cur[-1][1] > ygap:
            rows.append(cur); cur = []
        cur.append(f)
    if cur: rows.append(cur)
    return rows


def export(path, name):
    im, frames = find_frames(path)
    rows = cluster_rows(frames)
    d = os.path.join(OUT, name)
    os.makedirs(d, exist_ok=True)
    meta = []
    contact_rows = []
    for ri, row in enumerate(rows):
        row = sorted(row, key=lambda f: f[0])
        y_top = min(f[1] for f in row)
        y_bot = max(f[1] + f[3] for f in row)
        # 行统一高度 = 该行最大帧高
        rh = max(f[3] for f in row)
        # 逐帧裁切，居中到 rh 高
        tiles = []
        for (x, y, w, h, area) in row:
            tile = Image.fromarray(im[y:y+h, x:x+w])
            canvas = Image.new('RGBA', (w, rh), (0, 0, 0, 0))
            canvas.paste(tile, (0, (rh - h)//2))
            tiles.append(canvas)
        strip = Image.new('RGBA', (sum(t.width for t in tiles), rh), (0, 0, 0, 0))
        xx = 0
        for t in tiles:
            strip.paste(t, (xx, 0)); xx += t.width
        fn = 'row_%02d.png' % ri
        strip.save(os.path.join(d, fn))
        meta.append({'row': ri, 'name': fn, 'y0': y_top, 'y1': y_bot,
                     'frames': len(row), 'h': rh, 'w': strip.width})
        contact_rows.append((ri, y_top, y_bot, len(row), strip))
    # 核对联系表：每行一个条带，左侧标行号与 y
    cw = 900
    pad = 16
    ch = 0
    scaled = []
    for ri, y0, y1, nf, strip in contact_rows:
        sc = min(1.0, (cw - 120) / max(1, strip.width))
        s = strip.resize((max(1, int(strip.width*sc)), max(1, int(strip.height*sc))))
        scaled.append((ri, y0, y1, nf, s))
        ch += s.height + pad
    contact = Image.new('RGB', (cw, ch), (20, 30, 50))
    dr = ImageDraw.Draw(contact)
    yy = 0
    for ri, y0, y1, nf, s in scaled:
        dr.text((4, yy+4), 'r%02d' % ri, fill=(255, 255, 0))
        dr.text((4, yy+18), '%d-%d' % (y0, y1), fill=(255, 200, 200))
        dr.text((4, yy+32), 'x%d' % nf, fill=(200, 255, 200))
        contact.paste(s, (110, yy), s)
        yy += s.height + pad
    contact.save(os.path.join(d, '_contact.png'))
    import json
    with open(os.path.join(d, '_meta.json'), 'w') as f:
        json.dump(meta, f, indent=1)
    print('%-12s rows=%d frames=%d -> %s' % (name, len(rows), sum(len(r) for r in rows), d))
    return rows


if __name__ == '__main__':
    names = sys.argv[1:] or [os.path.splitext(f)[0] for f in sorted(os.listdir(SHEETS)) if f.endswith('.png')]
    for name in names:
        export(os.path.join(SHEETS, name + '.png'), name)
