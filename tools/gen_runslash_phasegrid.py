"""
【相位表】把用户画的两层素材预合成为 14(start_phase) x 8(swing_step) 网格。

单层图无法同时做到「挥剑顺序正确」和「腿相位连续」——
因为攻击帧号若=行走相位，按腿相位取帧时身体挥剑顺序必然被打乱。

相位表解决这个矛盾：
  行 p0 = 玩家点击攻击时的行走腿相位(0..13)
  列 t  = 挥剑进度(0..7，用户画的有效挥剑帧)
  帧(p0,t) = body[t] 叠加在 legs[(p0+t)%14] 上

运行时单层渲染：攻击从 (p0, 0) 播到 (p0, 7)：
  - 挥剑 body[0..7] 顺序正确（不再从随机帧开始）
  - 腿 legs[p0..p0+7] 从点击相位连续走，攻击结束切回行走零跳变

【2026-12-01 二次修复 / 12-02 修正】
  单格宽度从 107 扩到 136，body 与腿层都按原帧偏移贴 x=14：
    - 剑光最大右缘 < 136，彻底不再被切平
    - pivot.x 仍为 0.5，角色屏幕位置不变
  12-02 取消 body 质心强行居中：它让身体相对腿右移约 5px，
  改为与腿层同偏移后恢复原稿的腿身相对位置。

【2026-12-02 最终版：相位锁定 leg=t+2 + 收招固定过渡】
  尝试过相位连续 leg=(p0+t)%14，但原稿腿素材 leg0..13 里 leg12/13 是
  「收招回站姿」（正面双腿站姿，来自 Run region1/0），不是跑动帧。
  相位连续时若 p0+t 落在 12/13，攻击中途腿会突然变成正面站姿；
  把 leg12/13 换成 Run region14/15 又会把前倾冲刺的躯干切进来（横躺腿）。
  两条路都不行 → 唯一干净解是攻击只用 leg2..9（跑动帧，与 body 同源）。

  所以恢复相位锁定 leg = t + 2：
    - 攻击 8 帧腿固定 leg2..leg9，与 body[f2..f9] 同源，绝不出现 leg12/13
    - 14 列 p0 保留以兼容运行时索引，但每列内容相同
  副作用（起手/收招跳变）由运行时 HeroVisualController.cs 处理：
    - 起手：起手 1 帧从当前相位过渡到 leg2
    - 收招：末帧固定 leg9，_savedMoveFrame 锁定为 (leg9 的下一帧)，
            与 p0 无关，所以收招零跳变、不再随机抖动。
  第一轮「腿身不匹配」的真凶是 body 锚 x=68 / leg 锚 x=14 的 5px 水平偏移，
  已于 12-02 让两层同用 x=14 修正。
"""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "assets/baked/zero/Attacks"
OUT_DIR = ROOT / "_diag/canvas"
CELL_W = 136
CELL_H = 107
BODY_N = 8
LEG_N = 14
LEG_PHASE_OFFSET = 2  # body t 对应原稿帧 t+2，腿也锁定用同一帧
LEG_OFFSET_X = 14  # 腿层与 body 层都用原帧偏移 14，保持相对位置

# body 使用扩宽版（质心统一 68，剑光完整）
body = Image.open(OUT_DIR / "spr_pla_Zero_run_slash_body_wide.png").convert("RGBA")
legs = Image.open(ASSETS / "spr_pla_Zero_run_slash_legs.png").convert("RGBA")


def leg_cell(i):
    """取第 i 帧腿（107 宽），按原帧偏移放进 136 宽画布 x=14。"""
    raw = legs.crop((i * 107, 0, (i + 1) * 107, CELL_H))
    wide = Image.new("RGBA", (CELL_W, CELL_H), (0, 0, 0, 0))
    wide.alpha_composite(raw, (LEG_OFFSET_X, 0))
    return wide


def body_cell(t):
    return body.crop((t * CELL_W, 0, (t + 1) * CELL_W, CELL_H))


# 网格：14列(p0) x 8行(t)，每格136x107 → 1904 x 856
grid = Image.new("RGBA", (LEG_N * CELL_W, BODY_N * CELL_H), (0, 0, 0, 0))
for p0 in range(LEG_N):
    for t in range(BODY_N):
        # 相位锁定：腿帧 = body 原稿帧 t+2，与身体同源，绝不用 leg12/13 站姿帧
        leg = leg_cell((t + LEG_PHASE_OFFSET) % LEG_N)
        bod = body_cell(t)
        composed = Image.alpha_composite(leg, bod)   # 腿在下，身体在上
        grid.alpha_composite(composed, (p0 * CELL_W, t * CELL_H))

out_png = ASSETS / "spr_pla_Zero_run_slash_phasegrid.png"
grid.save(out_png)
print("saved", out_png, grid.size)

# 预览：放大2倍 + 行列标注
S = 2
v = grid.resize((grid.width * S, grid.height * S), Image.NEAREST)
d = ImageDraw.Draw(v)
for p0 in range(LEG_N):
    d.text((p0 * CELL_W * S + 2, 2), str(p0), fill=(255, 255, 0, 255))
    d.line([(p0 * CELL_W * S, 0), (p0 * CELL_W * S, v.height)], fill=(255, 60, 60, 90), width=1)
for t in range(BODY_N):
    d.text((2, t * CELL_H * S + 2), "t%d" % t, fill=(0, 255, 255, 255))
    d.line([(0, t * CELL_H * S), (v.width, t * CELL_H * S)], fill=(60, 180, 255, 70), width=1)
view = OUT_DIR / "runslash_phasegrid_view_phaselock.png"
v.save(view)
print("saved", view, v.size)
