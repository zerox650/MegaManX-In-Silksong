"""
【2026-12-01 二次修复】把行走斩 body 帧从 107 宽扩展到 136 宽画布，
人偶质心统一锚定到画布中心 x=68。

根因：
  上一轮 fix_runslash_saber_trunc.py 用「整帧左右平移」来避开剑光贴边，
  导致 t2/t3 质心左移到 43、t4 右移到 59 —— 帧间质心跳变 16px，
  实机表现就是「人物轻微左右抖动」。
  而 107 宽画布本身就装不下最宽剑光（原始 f4 剑光宽约 90px，
  质心靠右时右缘落在 111），平移只是拆东墙补西墙。

正解：
  扩大单格画布到 136 宽，人偶质心统一到正中 68px（不再逐帧平移求生），
  剑光自然获得左右各 68px 余量，最宽剑光右缘仅 125 < 136，彻底不截断。
  pivot.x 保持 0.5（= 68/136），角色屏幕位置与 107 宽版本完全一致。

输出：_diag/canvas/spr_pla_Zero_run_slash_body_wide.png (8 帧, 136x107)
随后 gen_runslash_phasegrid.py 会用这个宽版 body 重建相位表。
"""
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
BODY = ROOT / "assets/baked/zero/Attacks/spr_pla_Zero_run_slash_body.png"
OUT_DIR = ROOT / "_diag/canvas"
OUT = OUT_DIR / "spr_pla_Zero_run_slash_body_wide.png"

CELL_SRC = 107
CELL_DST = 136
ANCHOR = CELL_DST // 2  # 68
N = 8


def body_mask(sub):
    r, g, b, al = sub[:, :, 0], sub[:, :, 1], sub[:, :, 2], sub[:, :, 3]
    return (al > 128) & (((r > 110) & (r > g + 40) & (r > b + 20)) |
                         ((r > 180) & (g > 130) & (b < 130) & (r > b + 40)))


def main():
    src_img = Image.open(BODY).convert("RGBA")
    src = np.array(src_img).astype(int)
    h = src.shape[0]
    dst = np.zeros((h, CELL_DST * N, 4), dtype=np.uint8)

    for t in range(N):
        cell = src[:, t * CELL_SRC:(t + 1) * CELL_SRC]
        m = body_mask(cell)
        ys, xs = np.where(m)
        cx = xs.mean() if len(xs) else CELL_SRC / 2
        shift = int(round(ANCHOR - cx))

        # 把整帧（含剑光）平移到宽画布；越界部分截断（本例不会出现）
        x0 = max(0, shift)
        x1 = min(CELL_DST, shift + CELL_SRC)
        sx0, sx1 = x0 - shift, x1 - shift
        dst[:, t * CELL_DST + x0:t * CELL_DST + x1] = cell[:, sx0:sx1].astype(np.uint8)

        # 剑光范围检查
        r, g, b, al = cell[:, :, 0], cell[:, :, 1], cell[:, :, 2], cell[:, :, 3]
        saber = (al > 100) & (((g > r + 25) & (g > b + 15)) |
                              ((r > 240) & (g > 240) & (b > 240)))
        sy, sx = np.where(saber)
        print(f"t{t}: cx {cx:.1f}->{ANCHOR}, shift={shift:+d}, "
              f"saber x=[{sx.min() + x0 if len(sx) else '-'},{sx.max() + x0 if len(sx) else '-'}]")

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    Image.fromarray(dst, "RGBA").save(OUT)
    print("saved", OUT, Image.open(OUT).size)

    # 预览
    canvas = Image.new("RGBA", (CELL_DST * N, h), (24, 24, 28, 255))
    for t in range(N):
        canvas.alpha_composite(
            Image.fromarray(dst[:, t * CELL_DST:(t + 1) * CELL_DST], "RGBA"),
            (t * CELL_DST, 0))
    canvas.resize((CELL_DST * N * 2, h * 2), Image.NEAREST).save(
        OUT_DIR / "body8_wide_view.png")


if __name__ == "__main__":
    main()
