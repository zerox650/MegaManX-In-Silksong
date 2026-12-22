"""补完 Code Red 版 Zero 冲刺斩剑光的光影（绿→白多层渐变，对齐 X6 色板）。

背景
----
Code Red 源图 spr_pla_Zero_Saber_dash_slash.png 只有 2 色：透明 + 纯色
(96,216,128) 实心月牙 —— 形状/帧数/位置都对，唯独没有绿→白光影层次。
X6 原版剑光有 9 层色阶（白芯→白绿→淡绿→浅绿→中绿→亮绿→深绿→外辉光）。

算法（距离分层，自适应月牙粗细）：
  对每帧 alpha mask 反复腐蚀，第 k 次仍存在的像素"到边缘距离"= k。
  按距离映射到 X6 实测色板：粗月牙(d>=8)中心白芯、边缘深绿 → 自然绿→白渐变；
  细月牙(d<=4)整体偏绿，与 X6 细帧表现一致（X6 细帧也是纯绿小月牙）。
  外圈加半透明深绿辉光。

颜色取 X6 剑光实测色板：
  d>=9 (248,248,248) 白芯 / d8 (224,240,216) / d7 (192,232,192)
  d6 (160,232,168) / d5 (128,224,152) / d4 (96,216,128)
  d3 (80,200,112) / d2 (64,184,96) / d1 (48,176,80)
  外辉光 (64,184,96) alpha 110

输出：_diag/dash_slash_editor/saber_codered_glow.png
用法：python tools/finish_codered_dash_saber.py
"""
from pathlib import Path
from PIL import Image, ImageFilter
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "_diag/dash_slash_editor/saber.png"   # Code Red 原始实心月牙（2 色）
OUT = ROOT / "_diag/dash_slash_editor/saber_codered_glow.png"

FW, FH = 131, 130
COLS, ROWS, N = 3, 3, 9

# X6 实测色板：按到边缘距离由内向外
PALETTE = [
    (248, 248, 248),  # d>=9 白芯
    (224, 240, 216),  # d8 白绿
    (192, 232, 192),  # d7 淡绿
    (160, 232, 168),  # d6 浅绿
    (128, 224, 152),  # d5 中绿
    (96, 216, 128),   # d4 亮绿
    (80, 200, 112),   # d3
    (64, 184, 96),    # d2
    (48, 176, 80),    # d1 最外
]
GLOW = (64, 184, 96)
GLOW_ALPHA = 110

im = Image.open(SRC).convert("RGBA")
out = Image.new("RGBA", im.size, (0, 0, 0, 0))


def erode(mask):
    m = Image.fromarray((mask * 255).astype(np.uint8), "L")
    return np.array(m.filter(ImageFilter.MinFilter(3))) > 128


for idx in range(N):
    c, r = idx % COLS, idx // COLS
    cell = im.crop((c * FW, r * FH, (c + 1) * FW, (r + 1) * FH))
    alpha = np.array(cell.getchannel("A"))
    if not (alpha > 20).any():
        continue

    body = alpha > 20
    mask_img = Image.fromarray(body.astype(np.uint8) * 255, "L")
    dil = np.array(mask_img.filter(ImageFilter.MaxFilter(3))) > 128

    # 距离分层：d = 该像素被连续腐蚀后仍存在的次数
    dist = np.zeros(body.shape, dtype=int)
    cur = body.copy()
    k = 0
    while cur.any() and k < 12:
        k += 1
        dist[cur] = k
        cur = erode(cur)
    maxd = int(dist.max())

    res = np.zeros((FH, FW, 4), dtype=np.uint8)
    glow = dil & ~body
    res[glow] = (*GLOW, GLOW_ALPHA)

    # X6 是"内部大片白芯 + 外缘薄渐变"。按每帧最大距离归一化：
    #   d >= maxd*0.62  -> 白芯（内部主体）
    #   外侧按距离递减映射到越来越深的绿
    core_start = max(1, int(maxd * 0.62))
    ramp = maxd - core_start  # 渐变带层数（通常 2~4 层）
    for y in range(FH):
        for x in range(FW):
            d = dist[y, x]
            if d == 0:
                continue
            if d >= core_start or ramp <= 0:
                col = PALETTE[0]                    # 白芯
            else:
                # d=1 -> 最外深绿, d=core_start-1 -> 最接近白
                t = (d - 1) / max(ramp - 1, 1)      # 0..1
                idxp = int(round((len(PALETTE) - 2) * (1 - t)))
                col = PALETTE[min(idxp + 1, len(PALETTE) - 1)]
            res[y, x] = (*col, 255)

    out.alpha_composite(Image.fromarray(res, "RGBA"), (c * FW, r * FH))

out.save(OUT)
print("generated", OUT, out.size)

# 报告各帧白芯/绿色占比，确认第4/5帧有渐变
arr = np.array(out)
for fi in [3, 4]:
    x0, y0 = (fi % 3) * FW, (fi // 3) * FH
    cell = arr[y0:y0+FH, x0:x0+FW]
    white = int(((cell[:,:,0] > 240) & (cell[:,:,1] > 240) & (cell[:,:,2] > 240) & (cell[:,:,3] > 30)).sum())
    green = int(((cell[:,:,1] > 150) & (cell[:,:,0] < 200) & (cell[:,:,3] > 30)).sum())
    total = int((cell[:,:,3] > 30).sum())
    print("frame", fi+1, "white", white, "green", green, "total", total,
          "white%", round(white/max(total,1)*100,1), "green%", round(green/max(total,1)*100,1))
