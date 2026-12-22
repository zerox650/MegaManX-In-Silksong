#!/usr/bin/env python3
"""
【2026-12-09】影甲(Shadow Armor)人物帧：从 PS1 权威原图重切全套。

权威源：PlayStation - Mega Man X6 - Playable Characters - X (Shadow Armor).png
  1395x3599 RGB，蓝底(27,89,153)，人物脚下绿块(84,165,75)是背景标记。
  上半 sheet y0-1750 带官方英文标注 = 完整角色（本脚本用这个）。
  下半 sheet y1753-3514 = ARMOR ONLY（仅盔甲层，不用）。

关键修正（对齐用户铁律）：
  1. 配色：连通域只删「连到边缘的蓝底/绿块」，人物身上的绿晶石(84,165,75)
     若不连边缘则保留 —— 旧 sheets_clean 把绿色整色删掉，丢了绿晶石。
  2. 截断：用绿块行带(g00-g15)定位完整角色高度，不用固定黑橙扫描行带，
     修复 crouch/墙跳/蓄力被上下切掉的问题。
  3. 帧偏移：不动组内选帧顺序，整行按 x 顺序全切（月牙特效帧按用户要求保持原样）。

输出：assets/baked/armors/shadow/<anim>.png（96x96 格、脚底对齐网格底边）
"""
import numpy as np
from collections import deque
from PIL import Image

SRC = r'C:/Users/Zero/Downloads/PlayStation - Mega Man X6 - Playable Characters - X (Shadow Armor).png'
OUT = r'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong/assets/baked/armors/shadow'
CELL = 96

BLUE = np.array([27, 89, 153])
GREEN = np.array([84, 165, 75])

# 绿块锚点行带 + 官方标注名 + 映射到游戏动画名
# 一个官方行可能对应多个游戏动画（如 Dash 行含 start/loop/end）。
# 这里按官方标注整行切，组名用官方名；游戏侧映射见 HeroVisualController/ArmorProfile。
ROWS = [
    (33,   104,  'enter'),           # Enter / Intro
    (117,  164,  'idle'),            # Idle
    (177,  240,  'shoot'),           # Shoot
    (253,  325,  'shoot_charged'),   # Shoot (Charged)
    (339,  411,  'run'),             # Walk Start / Loop
    (424,  484,  'run_shoot'),       # Shoot + Walk
    (497,  584,  'dash'),            # Dash Start / Loop / End
    (598,  667,  'dash_shoot'),      # Shoot + Dash
    (681,  761,  'jump'),            # Jump / Land / Shoot+Jump / Shoot+Land
    (774,  846,  'wallkick'),        # Wall Cling / Wall Kick
    (860,  940,  'wallcling_shoot'), # Shoot + Wall Cling / Kick
    (953,  1025, 'crouch'),          # (Unfolded) Crouch / +Shoot / Charged
    (1038, 1246, 'giga_saber'),      # Giga Saber 円月輪蓄力（月牙为主）
    (1279, 1366, 'nova_strike'),     # Zero Saber
    (1398, 1469, 'jump_zero_saber'), # Jump Zero Saber / Wall Zero Saber
    (1481, 1557, 'magna_blade'),     # Magna Blade
]


def load():
    return np.array(Image.open(SRC).convert('RGB')).astype(int)


def cut_row(a, y0, y1, x0=0, x1=1395, minw=12, gap=3):
    """连通域抠掉连边缘的蓝绿背景，按 alpha 列投影切帧，返回 [(x,y,w,h,alpha_rgba)]."""
    crop = a[y0:y1 + 1, x0:x1].copy()
    h, w = crop.shape[:2]
    bg = (np.abs(crop - BLUE).sum(2) < 40) | (np.abs(crop - GREEN).sum(2) < 40)

    # flood fill 从四边出发，只标记连到边缘的背景
    seen = np.zeros((h, w), bool)
    q = deque()
    for x in range(w):
        for y in (0, h - 1):
            if bg[y, x] and not seen[y, x]:
                seen[y, x] = True; q.append((y, x))
    for y in range(h):
        for x in (0, w - 1):
            if bg[y, x] and not seen[y, x]:
                seen[y, x] = True; q.append((y, x))
    while q:
        y, x = q.popleft()
        for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            ny, nx = y + dy, x + dx
            if 0 <= ny < h and 0 <= nx < w and bg[ny, nx] and not seen[ny, nx]:
                seen[ny, nx] = True; q.append((ny, nx))
    alpha = np.where(seen, 0, 255).astype(np.uint8)
    rgba = np.dstack([crop.astype(np.uint8), alpha])

    col = (alpha > 25).sum(0)
    runs = []; s = None; g = 0
    for x, v in enumerate(col):
        if v > 0:
            if s is None: s = x
            g = 0
        else:
            if s is not None:
                g += 1
                if g >= gap:
                    if x - g - s + 1 >= minw: runs.append((s, x - g))
                    s = None; g = 0
    if s is not None and x1 - s >= minw: runs.append((s, w - 1))

    out = []
    for x0r, x1r in runs:
        sub = rgba[:, x0r:x1r + 1]
        ys, xs = np.where(sub[:, :, 3] > 25)
        if len(xs) == 0: continue
        tile = sub[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
        out.append(tile)
    return out


def bake(a, y0, y1):
    tiles = cut_row(a, y0, y1)
    if not tiles: return None, 0
    strip = Image.new('RGBA', (CELL * len(tiles), CELL), (0, 0, 0, 0))
    for i, t in enumerate(tiles):
        th, tw = t.shape[:2]
        ox = (CELL - tw) // 2
        oy = CELL - th  # 脚底对齐网格底边
        strip.paste(Image.fromarray(t, 'RGBA'), (i * CELL + ox, oy))
    return strip, len(tiles)


def main():
    a = load()
    print('SRC', a.shape)
    for y0, y1, name in ROWS:
        strip, nf = bake(a, y0, y1)
        if strip is None:
            print('  WARN empty', name); continue
        strip.save(f'{OUT}/{name}.png')
        print(f'  {name:20s} y{y0}-{y1} -> {nf:2d} frames')


if __name__ == '__main__':
    main()
