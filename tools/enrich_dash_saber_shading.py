"""给冲刺斩剑光层补光影（白芯 + 绿色辉光描边），对齐 X6 兄弟招式风格。

现状：spr_pla_Zero_Saber_dash_slash.png 是纯色 #6ee7a8 占位（只有 1 色），
而 swing_1/air_slash 等兄弟招式是「白色实体 + 绿色描边 + 多层过渡」（5-8 色）。
本脚本不改形状/位置/帧数，只对每帧 alpha mask 施加分层着色：
  - 内部核心  = 白色 (248,248,248)
  - 主体      = 亮绿 (128,224,152)
  - 外缘 1px  = 中绿 (80,200,112)
  - 最外 1px  = 深绿 (64,184,96) 半透明（辉光）
颜色直接取自 swing_1 / air_slash 实测色板。

输出：_diag/dash_slash_editor/saber_glow.png（候选，用户可对比后覆盖原文件）
用法: python tools/enrich_dash_saber_shading.py
"""
from pathlib import Path
from PIL import Image, ImageFilter
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_dash_slash.png"
OUT = ROOT / "_diag/dash_slash_editor/saber_glow.png"

FW, FH = 131, 130
COLS = 3
# 实测自 swing_1 / air_slash 剑光色板
C_CORE = (248, 248, 248)   # 白色芯
C_BODY = (128, 224, 152)   # 亮绿主体
C_EDGE = (80, 200, 112)    # 中绿内缘
C_GLOW = (64, 184, 96)     # 深绿外辉光

im = Image.open(SRC).convert("RGBA")
out = Image.new("RGBA", im.size, (0, 0, 0, 0))
a = np.array(im)

for idx in range(9):
    c, r = idx % COLS, idx // COLS
    cell = im.crop((c*FW, r*FH, (c+1)*FW, (r+1)*FH))
    alpha = np.array(cell.getchannel("A"))
    if not (alpha > 20).any():
        continue

    mask = Image.fromarray((alpha > 20).astype(np.uint8) * 255, "L")
    # 腐蚀两次得到白色核心（保留形状中心）
    core = mask.filter(ImageFilter.MinFilter(3)).filter(ImageFilter.MinFilter(3))
    core_a = np.array(core) > 128
    # 一次腐蚀 = 主体亮绿区（核心之外的内部）
    inner = np.array(mask.filter(ImageFilter.MinFilter(3))) > 128
    # 原始 mask
    body_a = alpha > 20

    res = np.zeros((FH, FW, 4), dtype=np.uint8)
    # 外辉光：膨胀一圈，半透明深绿
    dil = np.array(mask.filter(ImageFilter.MaxFilter(3))) > 128
    glow = dil & ~body_a
    res[glow] = (*C_GLOW, 110)
    # 内缘：主体外圈 1px 中绿
    edge = body_a & ~inner
    res[edge] = (*C_EDGE, 255)
    # 主体：亮绿（保留原 alpha 做抗锯齿）
    main = inner & ~core_a
    res[main, 0:3] = C_BODY
    res[main, 3] = np.minimum(alpha[main], 255).astype(np.uint8)
    # 白芯：白色（保留原 alpha）
    res[core_a, 0:3] = C_CORE
    res[core_a, 3] = 255

    out.alpha_composite(Image.fromarray(res, "RGBA"), (c*FW, r*FH))

out.save(OUT)
print("generated", OUT, out.size)

# 报告颜色数
cols = set()
arr = np.array(out)
for y in range(arr.shape[0]):
    for x in range(arr.shape[1]):
        if arr[y, x, 3] > 30:
            cols.add(tuple(int(v)//16 for v in arr[y, x, :3]))
print("distinct colors:", len(cols))
