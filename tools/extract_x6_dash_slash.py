#!/usr/bin/env python3
"""
从 X6 原版精灵表提取 Zero 冲刺斩（Sentsuizan）的 7 帧，分离成与
Code Red 同规格的 body / saber 两层，供素材工作台对比与替换。

【来源证据】
  tools/x6_work/sheets_clean/X6_Zero.png row32 (y2048..2112)
  帧 0 带原版标注 "Sentsuizan"，帧 3/4 是完整白芯+绿边大扇形剑光。
  X6Data.generated.cs:230 Dash_slash bodyFrames=0..6（7 帧），
  hitPositions/hitExtents 的 4 个判定关键帧落在 t=0.0556..0.1389
  （正好是帧 1..4），与提取的 7 帧时间轴一致。

【为什么需要】
  Code Red 项目里冲刺斩剑光层 spr_pla_Zero_Saber_dash_slash.png 的所有
  非透明像素都是同一个索引 RG=(80,80) → bake 后只有 1 色纯 #6ee7a8，
  是从原版合成帧拆层时留下的纯色占位，没有真实光影。
  身体层帧 1/2 也是纯红色块占位。本脚本直接从原版合成帧重新拆两层，
  保留原版铠甲细节 + 白芯绿边剑光，不需要手绘。

【分离方法】
  剑光 mask = 近白(R,G,B>190 且互差<30) 或 绿色(G>140 且 G>R+35, G>B+20)
            ∩ 非蓝底，再按 8 连通域只保留 >=60px 的块（去掉铠甲白色高光碎点）。
  身体 mask = 非蓝底 & ~剑光 mask。
  帧 0 顶部 15px 的 x<100 区域清成蓝底（去原版 "Sentsuizan" 标注文字）。
  两层各自按 bbox 居中 pad 到 107x107 / 131x130，与 Code Red 格子一致。

输出：
  _diag/dash_slash_editor/body_x6.png    428x214 (4x2, 107x107)
  _diag/dash_slash_editor/saber_x6.png   393x390 (3x3, 131x130)
  _diag/dash_slash_editor/body_x6_zoom.png / saber_x6_zoom.png  (3x 放大预览)

用法：python tools/extract_x6_dash_slash.py
"""
from pathlib import Path
from collections import deque
from PIL import Image
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "tools/x6_work/sheets_clean/X6_Zero.png"
OUT = ROOT / "_diag/dash_slash_editor"
OUT.mkdir(parents=True, exist_ok=True)

BG_DARK = (27, 89, 153)
BG_LIGHT = (147, 187, 236)
Y0, Y1 = 2048, 2112
SEGS = [(0, 64), (70, 125), (133, 225), (229, 344),
        (355, 462), (471, 543), (557, 618)]
BFW = BFH = 107
SFW, SFH = 131, 130


def fg_mask(a):
    r, g, b = a[:, :, 0].astype(int), a[:, :, 1].astype(int), a[:, :, 2].astype(int)
    d1 = np.abs(r - BG_DARK[0]) + np.abs(g - BG_DARK[1]) + np.abs(b - BG_DARK[2])
    d2 = np.abs(r - BG_LIGHT[0]) + np.abs(g - BG_LIGHT[1]) + np.abs(b - BG_LIGHT[2])
    return (d1 >= 34) & (d2 >= 34)


def saber_mask(a):
    r, g, b = a[:, :, 0].astype(int), a[:, :, 1].astype(int), a[:, :, 2].astype(int)
    white = (r > 190) & (g > 190) & (b > 190) & (np.abs(r - g) < 30) & (np.abs(g - b) < 30)
    green = (g > 140) & (g > r + 35) & (g > b + 20)
    return white | green


def keep_big(mask, min_size=60):
    """8 连通域，只保留面积 >= min_size 的块。"""
    h, w = mask.shape
    seen = np.zeros_like(mask)
    out = np.zeros_like(mask)
    for sy in range(h):
        for sx in range(w):
            if not mask[sy, sx] or seen[sy, sx]:
                continue
            q = deque([(sy, sx)])
            seen[sy, sx] = True
            comp = []
            while q:
                y, x = q.popleft()
                comp.append((y, x))
                for dy in (-1, 0, 1):
                    for dx in (-1, 0, 1):
                        ny, nx = y + dy, x + dx
                        if 0 <= ny < h and 0 <= nx < w and mask[ny, nx] and not seen[ny, nx]:
                            seen[ny, nx] = True
                            q.append((ny, nx))
            if len(comp) >= min_size:
                for y, x in comp:
                    out[y, x] = True
    return out


def masked_rgba(crop, mask):
    """把 crop 按 mask 抠成 RGBA（同 crop 尺寸，mask 外全透明）。"""
    rgba = np.zeros((crop.shape[0], crop.shape[1], 4), dtype=np.uint8)
    rgba[:, :, :3] = crop
    rgba[:, :, 3] = np.where(mask, 255, 0).astype(np.uint8)
    return Image.fromarray(rgba)


def target_foot_y():
    """当前占位 body 层首帧脚底（从上往下 y），原版层必须对齐到它。"""
    cur = OUT / "body.png"
    if not cur.exists():
        return 75
    a = np.array(Image.open(cur).convert("RGBA"))[0:BFH, 0:BFW, 3]
    ys, xs = np.where(a > 20)
    return int(ys.max()) if len(ys) else 75


def main():
    im = Image.open(SRC).convert("RGB")
    body_atlas = Image.new("RGBA", (BFW * 4, BFH * 2), (0, 0, 0, 0))
    saber_atlas = Image.new("RGBA", (SFW * 3, SFH * 3), (0, 0, 0, 0))
    body_feet = []
    foot_target = target_foot_y()
    print(f"foot target (from current body layer) = {foot_target}")
    for i, (x0, x1) in enumerate(SEGS):
        crop = np.array(im.crop((x0, Y0, x1 + 1, Y1))).copy()
        if i == 0:
            # 去原版 "Sentsuizan" 标注（顶部 15px、左侧 100px）
            crop[0:15, 0:min(100, crop.shape[1])] = BG_DARK
        fg = fg_mask(crop)
        sab = keep_big(saber_mask(crop) & fg, 60)
        body = fg & ~sab

        # 身体：脚底对齐占位层基准；水平按 body 内容右缘对齐（帧3/4 原宽 116px，
        # 居中会裁掉角色右缘）。角色在原版帧右侧，保住右缘=保住角色完整。
        bys, bxs = np.where(body)
        foot_src = int(bys.max()) if len(bys) else 0
        body_right = int(bxs.max()) if len(bxs) else 0
        dx = min((BFW - crop.shape[1]) // 2, BFW - 2 - body_right)
        dy = foot_target - foot_src
        bc = Image.new("RGBA", (BFW, BFH), (0, 0, 0, 0))
        bp = masked_rgba(crop, body)
        bc.paste(bp, (dx, dy), bp)
        c, r = i % 4, i // 4
        body_atlas.paste(bc, (c * BFW, r * BFH))
        body_feet.append(foot_target)

        # 剑光：按自身 bbox 居中到 131x130。游戏里剑光相对身体的位置由
        # HeroVisualController 的 (19,-7)+saberPosition 时间轴控制，
        # 与图集内两层相对位置无关（Code Red 原图集也是各自居中）。
        sc = Image.new("RGBA", (SFW, SFH), (0, 0, 0, 0))
        sys_, sxs = np.where(sab)
        if len(sys_):
            rgba = np.zeros((sys_.max()-sys_.min()+1, sxs.max()-sxs.min()+1, 4), dtype=np.uint8)
            rgba[:, :, :3] = crop[sys_.min():sys_.max()+1, sxs.min():sxs.max()+1]
            rgba[:, :, 3] = np.where(sab[sys_.min():sys_.max()+1, sxs.min():sxs.max()+1],255,0).astype(np.uint8)
            sp = Image.fromarray(rgba)
            if sp.width > SFW or sp.height > SFH:
                sp.thumbnail((SFW, SFH), Image.Resampling.NEAREST)
            sc.paste(sp, ((SFW-sp.width)//2, (SFH-sp.height)//2), sp)
        c2, r2 = i % 3, i // 3
        saber_atlas.paste(sc, (c2 * SFW, r2 * SFH))
        print(f"frame {i}: body={int(body.sum())}px saber={int(sab.sum())}px foot={foot_src}->{foot_target} dx={dx}")

    body_atlas.save(OUT / "body_x6.png")
    saber_atlas.save(OUT / "saber_x6.png")
    for tag, atlas in [("body_x6", body_atlas), ("saber_x6", saber_atlas)]:
        bg = Image.new("RGBA", atlas.size, (45, 45, 45, 255))
        bg.paste(atlas, (0, 0), atlas)
        bg.convert("RGB").resize((atlas.width * 3, atlas.height * 3),
                                 Image.Resampling.NEAREST).save(OUT / f"{tag}_zoom.png")
    print("body_feet =", body_feet)
    print("saved:", OUT / "body_x6.png", OUT / "saber_x6.png")


if __name__ == "__main__":
    main()
