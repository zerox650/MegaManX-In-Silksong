#!/usr/bin/env python3
"""
把 Spriters Resource 角色表切成 mod 可直接加载的逐帧 PNG。

与 slice_armor_sheets.py 的区别：本脚本直接按连通域原始 bbox 从透明底图裁每一帧，
不是均分条带，因此对 Zero / X5 双套表也准确。

输出：assets/baked/armors/<armor>/<anim>.png
  每个文件是一张横向帧条带，每帧固定在 CELL x CELL 网格内，角色脚底对齐网格底边。
  manifest.json 记录每套盔甲每个动作的：文件、帧数、fps、行来源。

动作映射来自对带标注原表的肉眼核对（见 docs/DESIGN.md），不是猜。
"""
import cv2, numpy as np, os, json, sys
from PIL import Image

ROOT = 'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong'
SHEETS = ROOT + '/tools/x6_work/sheets_clean'
OUT = ROOT + '/assets/baked/armors'
SLICED = ROOT + '/tools/x6_work/sliced'
CELL = 96  # 统一帧画布边长

# 盔甲 -> (源表, 动作 -> 切帧行号 rNN)
# X6 四表布局一致；X5 Fourth/Ultimate 布局见各自 meta；Zero 表单独映射。
ARMORS = {
    'x':         ('X6_X',        {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    'falcon':    ('X6_Falcon',   {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    'shadow':    ('X6_Shadow',   {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    'blade':     ('X6_Blade',    {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    'gaea':      ('X5_Gaea',     {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    'fourth':    ('X5_Fourth',   {'idle':1, 'run':5, 'dash_start':6, 'dash':7, 'jump':8, 'shoot':2}),
    # 【2026-12-03 用户确认】终极甲用 X4 表（PlayStation - Mega Man X4 -
    # Playable Characters - X (Ultimate Armor)）：深蓝紫甲+橙金边+肉色脸完整人物。
    # X4/X5 Ultimate 表布局完全一致（49行、帧数逐一相同），仅配色不同：
    # X4 更接近用户截图的蓝紫金配色。旧值 'X5_Ultimate' 偏纯蓝，已改。
    'ultimate':  ('X4_Ultimate', {'idle':1, 'run':6, 'dash_start':7, 'dash':8, 'jump':9, 'shoot':2}),
    'zero_x6':   ('X6_Zero',     {'idle':2, 'run':8, 'dash':11, 'jump':7, 'attack':16}),
    'zero_x5':   ('X5_Zero',     {'idle':2, 'run':9, 'dash':11, 'jump':7, 'attack':16}),
}

# 每个动作的帧率（沿用 Anim.Fps，特殊覆盖可加这里）
FPS = {'idle':5, 'run':24, 'dash_start':40, 'dash':16, 'jump':20, 'shoot':12, 'attack':30}


def row_bboxes(sheet, row_idx):
    """从切帧 meta + 原图，返回该行每个帧的 (x,y,w,h) 原始 bbox。"""
    meta = json.load(open(SLICED + '/' + sheet + '/_meta.json'))
    if row_idx >= len(meta):
        return []
    im = cv2.imread(SHEETS + '/' + sheet + '.png', cv2.IMREAD_UNCHANGED)
    # 【2026-12-03 颜色根治】cv2.imread 读出的是 BGR[A]，下面 Image.fromarray
    # 会把它当 RGB[A] 存盘 → R/B 通道互换，导致全部盔甲偏棕/偏青。
    # sheets_clean 源表是 RGBA PNG，转回 RGB 后再交给 PIL。
    im = cv2.cvtColor(im, cv2.COLOR_BGRA2RGBA)
    alpha = im[:, :, 3]
    mask = (alpha > 0).astype(np.uint8)
    n, lab, stats, cent = cv2.connectedComponentsWithStats(mask, 8)
    y0 = meta[row_idx]['y0']; y1 = meta[row_idx]['y1']
    boxes = []
    for i in range(1, n):
        x, y, w, h, area = [int(v) for v in stats[i]]
        # 帧必须完整落在这一行的 y 区间内（允许上下2px容差）
        if y0 - 2 <= y and y + h <= y1 + 2 and area > 320 and 15 <= w <= 150 and 20 <= h <= 150:
            boxes.append((x, y, w, h, area))
    boxes.sort(key=lambda b: b[0])
    return im, boxes


def bake_row(sheet, row_idx):
    """返回该行动作帧拼成的条带 PIL 图（每帧 CELLxCELL，脚底对齐）。"""
    res = row_bboxes(sheet, row_idx)
    if not res:
        return None, 0
    im, boxes = res
    if not boxes:
        return None, 0
    strip = Image.new('RGBA', (CELL * len(boxes), CELL), (0, 0, 0, 0))
    for i, (x, y, w, h, area) in enumerate(boxes):
        tile = Image.fromarray(im[y:y+h, x:x+w])
        # 脚底对齐：帧底贴 CELL 底边，水平居中
        ox = (CELL - w) // 2
        oy = CELL - h
        strip.paste(tile, (i * CELL + ox, oy))
    return strip, len(boxes)


def main():
    os.makedirs(OUT, exist_ok=True)
    manifest = {}
    for armor, (sheet, anims) in ARMORS.items():
        d = os.path.join(OUT, armor)
        os.makedirs(d, exist_ok=True)
        manifest[armor] = {'sheet': sheet, 'anims': {}}
        for anim, row in anims.items():
            strip, nf = bake_row(sheet, row)
            if strip is None or nf == 0:
                print('  WARN %s/%s row%d empty' % (armor, anim, row))
                continue
            strip.save(os.path.join(d, anim + '.png'))
            manifest[armor]['anims'][anim] = {'file': armor + '/' + anim + '.png',
                                              'frames': nf, 'fps': FPS.get(anim, 8), 'row': row}
            print('%-10s %-11s row%02d -> %2d frames' % (armor, anim, row, nf))
    with open(os.path.join(OUT, 'manifest.json'), 'w', encoding='utf-8') as f:
        json.dump(manifest, f, indent=1, ensure_ascii=False)
    print('\nmanifest written:', OUT + '/manifest.json')


if __name__ == '__main__':
    main()
