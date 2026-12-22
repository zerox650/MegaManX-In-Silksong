"""生成「Zero 行走斩」手绘画板。

从原版 spr_pla_Zero_run.png 切出 14 帧真实跑姿（107x107 / 格），
横向排成一行，透明底。用户在此基础上直接画/改挥剑手臂与剑光。

产出（_diag/canvas/）：
  base.png    14 帧纯净底图（透明底，只有真实 run 帧）—— 导入 Aseprite 当底层
  guide.png   带脚底 pivot 线 / 帧号 / 网格的参考图（仅供查看，勿导入游戏）
  blank.png   14 帧全透明空白模板（要另起层从零画时用）
  palette.png 15 色色卡
  palette.gpl GIMP/Aseprite 通用调色板

关键规格（与 C# BakedSpriteSheet 完全一致）：
  每帧 107x107，共 14 帧；脚底 pivot 在帧内图像 y=77（纹理 y=29，比例 0.271）。
  画的时候不要动第 0 帧的脚底最低不透明行，否则全序列 pivot 会漂。
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
import numpy as np

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
SRC = ROOT / "assets" / "baked" / "zero" / "spr_pla_Zero_run.png"
OUT = ROOT / "_diag" / "canvas"

FW = FH = 107
N = 14

# 原表实际可见的 15 色（已排除蓝色透明底），按使用频率排序
PAL = [
    (96, 0, 0), (232, 200, 56), (96, 104, 128), (240, 240, 240),
    (144, 0, 0), (168, 176, 200), (200, 128, 96), (240, 16, 0),
    (152, 88, 64), (32, 40, 72), (232, 104, 104), (64, 192, 112),
    (240, 192, 144), (0, 128, 248), (24, 120, 40),
]
FOOT_Y = 77  # 帧内图像坐标（从上往下）


def load_frames():
    im = Image.open(SRC).convert("RGBA")
    frames = []
    for i in range(N):
        gx, gy = i % 4, i // 4
        frames.append(im.crop((gx * FW, gy * FH, (gx + 1) * FW, (gy + 1) * FH)))
    return frames


def try_font(size):
    for p in ("C:/Windows/Fonts/consola.ttf", "C:/Windows/Fonts/arial.ttf"):
        if Path(p).exists():
            return ImageFont.truetype(p, size)
    return ImageFont.load_default()


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    frames = load_frames()
    W, H = FW * N, FH

    # 纯净底图
    base = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    for i, f in enumerate(frames):
        base.paste(f, (i * FW, 0))
    base.save(OUT / "base.png")

    # 空白模板
    Image.new("RGBA", (W, H), (0, 0, 0, 0)).save(OUT / "blank.png")

    # 参考图：放大 2 倍画网格/脚底线/帧号
    S = 2
    guide = Image.new("RGBA", (W * S, H * S + 40), (24, 24, 28, 255))
    guide.alpha_composite(base.resize((W * S, H * S), Image.NEAREST))
    d = ImageDraw.Draw(guide)
    font = try_font(18)
    for i in range(N):
        x0 = i * FW * S
        d.line([(x0, 0), (x0, H * S)], fill=(255, 255, 255, 90), width=1)
        d.text((x0 + 4, H * S + 8), str(i), fill=(255, 255, 255, 255), font=font)
    fy = FOOT_Y * S
    d.line([(0, fy), (W * S, fy)], fill=(0, 220, 255, 200), width=2)
    d.text((W * S - 210, fy - 20), "foot pivot y=77", fill=(0, 220, 255, 255), font=font)
    guide.convert("RGB").save(OUT / "guide.png")

    # 色卡
    sw = 48
    sh = 48
    card = Image.new("RGB", (sw * len(PAL), sh + 26), (24, 24, 28))
    dc = ImageDraw.Draw(card)
    small = try_font(11)
    for i, c in enumerate(PAL):
        dc.rectangle([i * sw, 0, (i + 1) * sw - 1, sh - 1], fill=c)
        dc.text((i * sw + 2, sh + 5), "%02X%02X%02X" % c, fill=(230, 230, 230), font=small)
    card.save(OUT / "palette.png")

    with open(OUT / "palette.gpl", "w", encoding="utf-8") as fp:
        fp.write("GIMP Palette\nName: X6 Zero (15 colors)\nColumns: 8\n#\n")
        for c in PAL:
            fp.write("%3d %3d %3d\t#%02X%02X%02X\n" % (*c, *c))

    print("base.png", base.size, "frames", N)
    print("palette", len(PAL), "colors")
    print("foot pivot image y =", FOOT_Y, " ratio =", round(FOOT_Y / FH, 4))


if __name__ == "__main__":
    main()
