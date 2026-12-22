"""
修复行走斩 body 层 t2/t3 帧剑光被 107 格子右缘平切的问题。

根因：用户桌面原稿 base.png 里这两帧的剑光宽约 90px，本身就比人偶格宽。
recut_base_saber.py 把人偶质心钉在 x=52 时，剑光右缘落在 111/110（超出 107 格），
被切掉 4~5px → 实机"第3帧剑光被截断"。

修复：从桌面原稿重新取这两帧，把人偶质心左移到 46/47（仅 5~6px，肉眼几乎无感），
完整剑光右缘落在 105~106，不再被切。其余帧与腿层完全不动。

输出：直接改写 assets/baked/zero/Attacks/spr_pla_Zero_run_slash_body.png 的 t2/t3 格。
随后需重跑 gen_runslash_phasegrid.py 重建相位表。
"""
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
SRC = Path("C:/Users/Zero/Desktop/base.png")
BODY = ROOT / "assets/baked/zero/Attacks/spr_pla_Zero_run_slash_body.png"
OUT_DIR = ROOT / "_diag/canvas"

CELL = 107
BOUNDS = [0, 107, 214, 321, 428, 550, 653, 749, 856, 963, 1070, 1177, 1284, 1391, 1498]
# body[t] 对应 base_recut 帧: t0->2, t1->3, t2->4, t3->5, t4->6, t5->6, t6->7, t7->6
# 只需修 base f4/f5（剑光贴边），新质心目标
FIX = {4: 46, 5: 47}
# body 帧只保留上半身+剑光（腿透明）。当前 body 可见 y 范围约 20..71
TOP_KEEP = 72


def body_mask(arr):
    r, g, b, al = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    return (al > 128) & (((r > 110) & (r > g + 40) & (r > b + 20)) |
                         ((r > 180) & (g > 130) & (b < 130) & (r > b + 40)))


def main():
    src = np.array(Image.open(SRC).convert("RGBA")).astype(int)
    body_img = Image.open(BODY).convert("RGBA")
    body_arr = np.array(body_img).astype(int)

    r, g, b, al = src[:, :, 0], src[:, :, 1], src[:, :, 2], src[:, :, 3]
    bd_all = body_mask(src)

    for f, target_cx in FIX.items():
        x0, x1 = BOUNDS[f], BOUNDS[f + 1]
        raw = src[:, x0:x1]
        bd = bd_all[:, x0:x1]
        by, bx = np.where(bd)
        cx = bx.mean()
        shift = int(round(cx - target_cx))  # 左移量
        # 从原稿取 107 宽窗口（起点随 shift 左移）
        win_x0 = x0 + shift
        win_x1 = win_x0 + CELL
        cell = src[:, win_x0:win_x1].copy()

        # 只保留上半身+剑光：切掉腿部（y>=TOP_KEEP 且非剑光）
        # 用颜色掩码识别剑光，剑光即使在 y>=72 也保留
        saber = (al[:, win_x0:win_x1] > 100) & \
                (((g[:, win_x0:win_x1] > r[:, win_x0:win_x1] + 25) &
                  (g[:, win_x0:win_x1] > b[:, win_x0:win_x1] + 15)) |
                 ((r[:, win_x0:win_x1] > 240) & (g[:, win_x0:win_x1] > 240) &
                  (b[:, win_x0:win_x1] > 240)))
        keep = (np.arange(src.shape[0])[:, None] < TOP_KEEP) | saber
        cell[~keep, 3] = 0

        # body[t] 对应 base f: t = f-2
        t = f - 2
        body_arr[:, t * CELL:(t + 1) * CELL, :] = cell
        print(f"f{f}->t{t}: cx {cx:.1f}->{target_cx}, shift={shift}, "
              f"剑光右缘 {int(np.where(saber)[1].max()) if saber.any() else -1}")

    Image.fromarray(body_arr.astype('uint8'), 'RGBA').save(BODY)
    print("saved", BODY)

    # 预览：8帧放大
    canvas = Image.new('RGBA', (CELL * 8, CELL), (24, 24, 28, 255))
    for t in range(8):
        canvas.alpha_composite(
            Image.fromarray(body_arr[:, t * CELL:(t + 1) * CELL, :].astype('uint8'), 'RGBA'),
            (t * CELL, 0))
    canvas.resize((CELL * 8 * 2, CELL * 2), Image.NEAREST).save(
        OUT_DIR / "body8_saber_fixed.png")
    print("saved preview")


if __name__ == "__main__":
    main()
