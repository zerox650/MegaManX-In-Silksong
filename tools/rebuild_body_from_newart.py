"""
【2026-12-01 用户优化素材换装】用桌面「攻击身体.png」重建行走斩 body 层。

用户新素材相比旧 base.png：
  - 人物身体整体左移约 1px（用户手工优化，保留不改）
  - 提高清晰度
  - 已去掉腿部（y>=72 几乎全空）—— 正好是 body 层需要的纯上身+剑光

关键：新素材 f4 剑光右缘到 110，超出 107 帧宽。旧链路先把 base 切成
107 宽 body.png 再 widen，会在这一步把剑光右侧 3px 切掉。
本脚本直接从原稿的【变宽段】(BOUNDS) 取像素，贴到 136 宽画布 x=14，
全程不经过 107 宽中间步骤，剑光完整保留。

【2026-12-02 修正】旧版把 body 质心强行锚到 x=68，而腿层是原帧贴 x=14，
导致 body 相对腿整体右移约 5px（t0/t1 尤其明显）。改为与原帧同偏移 x=14。

【2026-12-02 二次修正】固定 x=14 暴露了原稿变宽段的隐患：f5/f6 段宽只有
103/96（其他帧 107），且红色躯干在段内质心是 39/44（其他帧约 55），
导致合成动图 t3 身体猛左移 15px、t4 猛右移 9px（用户 PS 逐帧确认）。
改为按【纯红色躯干质心】逐帧锚定到 TARGET_CX=68：
  - t0/t1 shift 仍为 14，与之前用户确认正常的版本完全一致
  - t3 shift 29（+15px）、t4 shift 23（+9px），正是需要的修正
  - 剑光最宽帧 t2 右缘 123，136 画布仍有 12px 余量，不会截断
不能用红+金 body_mask 做锚点：金色像素逐帧分布不均，质心跳动 6px。

帧映射：body t0..t7 = 原稿 f2..f9（与既有链路一致，不会打乱挥剑顺序）。

输出：_diag/canvas/spr_pla_Zero_run_slash_body_wide.png (8帧, 136x107)
随后 gen_runslash_phasegrid.py 用它重建相位表。
"""
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
SRC = Path("C:/Users/Zero/Desktop/攻击身体.png")
OUT_DIR = ROOT / "_diag/canvas"
OUT = OUT_DIR / "spr_pla_Zero_run_slash_body_wide.png"

# 原稿 14 帧变宽段切点（与 recut_base_saber.py 一致）
BOUNDS = [0, 107, 214, 321, 428, 550, 653, 749, 856, 963, 1070, 1177, 1284, 1391, 1498]
FRAME_MAP = [2, 3, 4, 5, 6, 7, 8, 9]  # body t -> 原稿 f

CELL_W = 136
CELL_H = 107
TARGET_CX = 68  # 纯红色躯干质心锚点 = 腿层质心（腿贴 x=14 后约 68）


def torso_anchor_mask(arr):
    """纯红色躯干像素：逐帧分布稳定，用作水平锚点（不能用红+金，金色不稳定）。"""
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 128) & (r > 110) & (r > g + 40) & (r > b + 20)


def body_mask(arr):
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 128) & (((r > 110) & (r > g + 40) & (r > b + 20)) |
                         ((r > 180) & (g > 130) & (b < 130) & (r > b + 40)))


def saber_mask(arr):
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 100) & (((g > r + 25) & (g > b + 15)) |
                         ((r > 240) & (g > 240) & (b > 240)))


def main():
    src_img = Image.open(SRC).convert("RGBA")
    src = np.array(src_img).astype(int)
    h = src.shape[0]
    dst = np.zeros((h, CELL_W * len(FRAME_MAP), 4), dtype=np.uint8)

    for t, f in enumerate(FRAME_MAP):
        x0, x1 = BOUNDS[f], BOUNDS[f + 1]
        cell = src[:, x0:x1]                      # 变宽原段（可能 >107）

        # 按纯红色躯干质心逐帧锚定到 TARGET_CX，消除 f5/f6 变宽段造成的跳变
        ay, ax = np.where(torso_anchor_mask(cell))
        torso_cx = ax.mean() if len(ax) else cell.shape[1] / 2.0
        shift = int(round(TARGET_CX - torso_cx))
        x0d = max(0, shift)
        x1d = min(CELL_W, shift + cell.shape[1])
        sx0, sx1 = x0d - shift, x1d - shift
        dst[:, t * CELL_W + x0d:t * CELL_W + x1d] = cell[:, sx0:sx1].astype(np.uint8)

        sb = saber_mask(cell)
        sy, sx = np.where(sb)
        s_left = sx.min() + shift if len(sx) else -1
        s_right = sx.max() + shift if len(sx) else -1
        print(f"t{t}<=f{f}: src_w={cell.shape[1]} torso_cx={torso_cx:.1f} "
              f"shift={shift:+d} saber_x=[{s_left},{s_right}] "
              f"margin_r={CELL_W - 1 - s_right}")

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    Image.fromarray(dst, "RGBA").save(OUT)
    print("saved", OUT, Image.open(OUT).size)

    # 预览（深底放大 2x）
    canvas = Image.new("RGBA", (CELL_W * len(FRAME_MAP), h), (24, 24, 28, 255))
    for t in range(len(FRAME_MAP)):
        canvas.alpha_composite(
            Image.fromarray(dst[:, t * CELL_W:(t + 1) * CELL_W], "RGBA"),
            (t * CELL_W, 0))
    canvas.resize((CELL_W * len(FRAME_MAP) * 2, h * 2), Image.NEAREST).save(
        OUT_DIR / "body8_newart_view.png")
    print("saved preview body8_newart_view.png")


if __name__ == "__main__":
    main()
