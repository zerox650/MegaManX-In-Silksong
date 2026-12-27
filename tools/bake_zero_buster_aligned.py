"""v201: 把 MMIF 338.png 的 Zero buster shoot 帧精确对齐到 Godot 常规 Zero 帧坐标系。

根因：MMIF 337/338 的 128x128 tile 与 Godot 常规 Zero 图集(107x107，pivot=(0.5,0.26))
是同一套像素画，但每个 motion 在 tile 内的绘制位置不同（dx 从 5 到 21、dy 从 -1 到 -10）。
v199/v200 只改 Sprite pivot，无法消除「切到 shoot 帧人偶位移 / 下落帧抽动」。

解法：逐帧按 buster_align.json 中 337 tile ↔ Godot 常规 Zero 帧的精确 (dx,dy)
（多数 IoU=1.000 像素完全一致）把 338 tile 平移到 107x107 画布，
再用与常规 Zero 帧完全相同的 pivot=(0.5, FootPivotY(Zero)=0.26) 加载 → 零位移。

同时按 338-337 差异像素测量每组炮口（枪口尖端）坐标，写入 muzzle.json。
"""
import json
import os
from PIL import Image, ImageDraw
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RESEARCH = os.path.join(ROOT, "_diag", "mmif_research")
OUT = os.path.join(ROOT, "assets", "baked", "zero", "mmif", "buster")

FW = FH = 107           # Godot 常规 Zero 帧画布
PIVOT_X = 0.5
PIVOT_Y = 0.26          # BakedSpriteSheet.FootPivotY(CharacterId.Zero)
PPU = 100.0
VISUAL_SCALE = 4.423    # 实测 [MMX][SCALE] visualScale（运行时由 HeroVisualController 提供）

img337 = np.array(Image.open(os.path.join(RESEARCH, "decrypted", "img", "337.png")).convert("RGBA"))
img338 = np.array(Image.open(os.path.join(RESEARCH, "decrypted", "img", "338.png")).convert("RGBA"))
frames = json.load(open(os.path.join(OUT, "frames.json"), encoding="utf-8"))
align = json.load(open(os.path.join(RESEARCH, "buster_align.json"), encoding="utf-8"))

# 实测 idle r0c0 ↔ tile(0,2)/(0,3) 的精确偏移；motion6 与 motion2 同为 offset(21,43)，共用。
STAND_OFFSET = (11, -8)


def shifted(tile_u8, dx, dy, w=FW, h=FH):
    canvas = np.zeros((h, w, 4), dtype=np.uint8)
    sx0 = max(0, -dx); sy0 = max(0, -dy)
    sx1 = min(tile_u8.shape[1], w - dx); sy1 = min(tile_u8.shape[0], h - dy)
    if sx1 <= sx0 or sy1 <= sy0:
        return canvas
    canvas[dy + sy0:dy + sy1, dx + sx0:dx + sx1] = tile_u8[sy0:sy1, sx0:sx1]
    return canvas


muzzle = {}
preview_rows = []
for group, info in frames["groups"].items():
    mxs, mys = [], []
    for i, f in enumerate(info["frames"]):
        x, y = f["tile"]
        a = align[group][i]
        dx, dy = STAND_OFFSET if group == "stand_buster" else (int(a[1]), int(a[2]))
        t337 = img337[y * 128:(y + 1) * 128, x * 128:(x + 1) * 128]
        t338 = img338[y * 128:(y + 1) * 128, x * 128:(x + 1) * 128]
        s337 = shifted(t337, dx, dy)
        s338 = shifted(t338, dx, dy)
        Image.fromarray(s338, "RGBA").save(os.path.join(OUT, group, f"f{i:02d}.png"))
        f["alignment"] = {"dx": dx, "dy": dy, "iou337": a[0], "godotRef": a[3]}
        f["file"] = f"f{i:02d}.png"

        # 炮口 = 338 相对 337 新增的枪管像素尖端（普通组向右、wall_* 组在贴图内向左）
        diff = (s338[:, :, 3] > 20) & ((s337[:, :, 3] <= 20) |
                                       (np.abs(s338[:, :, :3].astype(int) - s337[:, :, :3].astype(int)).sum(axis=2) > 24))
        ys, xs = np.where(diff)
        if len(xs):
            wall_group = group.startswith("wall_")
            tip_col = int(xs.min()) if wall_group else int(xs.max())
            mxs.append(tip_col)
            sel = ys[xs <= tip_col + 3] if wall_group else ys[xs >= tip_col - 3]
            mys.append(float(np.median(sel)))
        if i == 0:
            preview_rows.append((group, s337, s338))

    # 相对 Godot pivot (53.5, (1-0.26)*107=79.18) 的像素偏移
    if mxs:
        tip_x = float(np.median(mxs))
        tip_y = float(np.median(mys))
        px = tip_x - FW * PIVOT_X
        py = (FH - 1 - tip_y) - FH * PIVOT_Y
        # 【v202】wall_* 组贴图内枪口朝左，运行时还会乘 dirSign(ShotFacingRight)
        # （右墙 dirSign=-1），若这里保留负 px 会双重取反 → 炮口落进墙里。
        # 统一为「沿射击方向（背墙）到枪口尖端的正距离」口径。
        if group.startswith("wall_"):
            px = -px
        muzzle[group] = {
            "px_from_pivot": [round(px, 2), round(py, 2)],
            "world_offset_at_vscale": [round(px / PPU * VISUAL_SCALE, 4),
                                       round(py / PPU * VISUAL_SCALE, 4)],
            "tip_in_frame": [round(tip_x, 1), round(tip_y, 1)],
            "frames_sampled": len(mxs),
        }
    else:
        muzzle[group] = {"px_from_pivot": [23.0, 28.0],
                         "world_offset_at_vscale": [1.0173, 1.2384],
                         "tip_in_frame": [76.5, 51.0], "frames_sampled": 0}

frames["alignment"] = {
    "target": "Godot normal Zero frame 107x107",
    "pivot": [PIVOT_X, PIVOT_Y],
    "method": "per-frame (dx,dy) from 337 tile -> Godot frame (IoU=1.000 for dynamic poses)",
}
with open(os.path.join(OUT, "frames.json"), "w", encoding="utf-8") as fp:
    json.dump(frames, fp, ensure_ascii=False, indent=2)
with open(os.path.join(OUT, "muzzle.json"), "w", encoding="utf-8") as fp:
    json.dump(muzzle, fp, ensure_ascii=False, indent=2)

print("=== muzzle (px relative to pivot / world offset at VisualScale=4.423) ===")
for g, m in muzzle.items():
    print(f"  {g:<14} {m['px_from_pivot']} -> {m['world_offset_at_vscale']}  samples={m['frames_sampled']}")

# 对照预览：337 对齐 vs 338 对齐（首帧），确认身体不位移、只有手臂变炮
cell = 140
prev = Image.new("RGB", (cell * 4, cell * len(preview_rows)), (236, 239, 245))
d = ImageDraw.Draw(prev)
for r, (g, s337, s338) in enumerate(preview_rows):
    for j, (arr, tag) in enumerate([(s337, "337"), (s338, "338")]):
        bg = Image.new("RGBA", (FW, FH), (236, 239, 245, 255))
        bg.alpha_composite(Image.fromarray(arr, "RGBA"))
        prev.paste(bg.convert("RGB").resize((cell - 8, cell - 8), Image.NEAREST), (8 + j * cell, r * cell + 18))
    d.text((8, r * cell + 2), g + " 337(normal) | 338(buster)", fill=(20, 20, 20))
prev.save(os.path.join(RESEARCH, "zero_buster_aligned_preview.png"))
print("done")
