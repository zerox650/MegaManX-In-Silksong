"""把 X5 Air Slash 剑光垂直翻转后重排成冲刺斩 7 帧图集（候选，不部署）。

来源: assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_air_slash.png
      414x260 = 3列x2行, 每帧 138x130, 共 6 帧, 白芯绿边 8 色。
目标: 131x130 x 3列3行, 游戏用 0..6 共 7 帧。

生成两个候选:
  saber_air_flipEach.png : 每帧单独垂直镜像（帧序不变）
  saber_air_flipAll.png  : 整体垂直翻转（帧序反转 + 每帧镜像）

6->7 帧映射: 复制最大帧一次（index3），保持"小→大→小"节奏。
用法: python tools/make_airslash_dash_candidate.py
"""
from pathlib import Path
from PIL import Image, ImageOps

ROOT = Path(__file__).resolve().parent.parent
D = ROOT / "_diag/dash_slash_editor"
AIR = ROOT / "assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_air_slash.png"

AFW, AFH = 138, 130
SFW, SFH = 131, 130
MAP = [0, 1, 2, 3, 3, 4, 5]   # 6 帧 -> 7 帧（重复最大帧）

air = Image.open(AIR).convert("RGBA")
frames = []
for i in range(6):
    c, r = i % 3, i // 3
    frames.append(air.crop((c*AFW, r*AFH, (c+1)*AFW, (r+1)*AFH)))

def build(atlas_frames, name):
    out = Image.new("RGBA", (SFW*3, SFH*3), (0, 0, 0, 0))
    for di, ai in enumerate(MAP):
        f = atlas_frames[ai]
        # 138 -> 131 居中裁（左右各 3/4 px）
        f = f.crop((3, 0, 3+SFW, SFH))
        out.paste(f, ((di % 3)*SFW, (di // 3)*SFH))
    p = D / name
    out.save(p)
    print("saved", p)

# A: 每帧垂直镜像，帧序不变
flip_each = [ImageOps.flip(f) for f in frames]
build(flip_each, "saber_air_flipEach.png")

# B: 整体垂直翻转（帧序反转 + 每帧镜像）
build(list(reversed(flip_each)), "saber_air_flipAll.png")

# 同时导出未翻转版作对照
build(frames, "saber_air_original.png")
print("done")
