"""
合成 X6 Zero 三段斩的身体帧 + 剑光帧 = 游戏实际画面（合到一起的单帧）。
【对齐依据】HeroVisualController.UpdateSaberOverlay 的实机公式（已验证正确）：
  - 身体人偶原点在脚底，身体帧107x107脚底在图像y=77，帧中心(53.5,53.5)
  - 剑光帧 centered=true，帧矩形中心为节点原点；Saber_1/2/3 轨道 position=(9,-8)，
    AnimatedSprite.offset=(0,-2) → 净 godotY = -8 + (-2) = -10
  - Unity局部: x = px.x*0.01, y = (23 - godotY)*0.01 = (23-(-10))*0.01 = 0.33米
  - 1像素=0.01米 → 剑光帧中心相对身体脚底: X +9px, Y 上方33px
  - 身体脚底在图像(?,77) → 剑光帧中心在图像 y = 77-33 = 44, x = 身体中心x+9
  - 剑光帧138x130 中心(69,65) → 帧左上角 = 中心-(69,65)
帧配对：严格按动画时间轴，身体 ../Sprite:frame 与剑光 Saber_Content/AnimatedSprite:frame
分别采样各自轨道，visible=false 的时刻不画剑光。
输出 _diag/saber3/composed/ 下合成 PNG + 横排参考图。
"""
import json
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
DATA = json.load(open(ROOT / "assets/data/x6_zero.json", encoding="utf-8"))
SF = DATA["spriteFrames"]
ANIM = DATA["animations"]
BAKED = ROOT / "assets/baked/zero/Attacks"
OUT = ROOT / "_diag/saber3/composed"
OUT.mkdir(parents=True, exist_ok=True)

BODY_SHEET = Image.open(BAKED / "spr_pla_Zero_3_hit.png").convert("RGBA")
FX_SHEET = Image.open(BAKED / "Saber" / "spr_pla_Zero_Saber_3_hit.png").convert("RGBA")
BODY_FRAMES = SF["16"]["3_hit_combo"]["frames"]
FX_FRAMES = SF["106"]["3_hit"]["frames"]

# 画布与锚点（图像像素坐标）
BODY_FOOT_Y = 77          # 身体帧脚底在 107x107 帧内的 y
BODY_CENTER_X = 53.5      # 身体帧水平中心
FX_CENTER_X, FX_CENTER_Y = 69, 65   # 剑光帧 138x130 的中心
PX_X = 9                  # 剑光轨道 position.x
GODOT_Y = -8 + (-2)       # position.y + offset.y = -10
# Unity Y(米) = (23 - godotY)*0.01 → 相对脚底上方位移像素 = 23 - godotY = 33
FX_UP_PX = 23 - GODOT_Y   # 33

MARGIN_X, MARGIN_TOP, MARGIN_BOTTOM = 80, 80, 40
CW = 107 + MARGIN_X * 2
CH = 107 + MARGIN_TOP + MARGIN_BOTTOM
BODY_OX = MARGIN_X
BODY_OY = MARGIN_TOP
# 剑光帧左上角（画布坐标）
FX_OX = BODY_OX + BODY_CENTER_X + PX_X - FX_CENTER_X
FX_OY = BODY_OY + BODY_FOOT_Y - FX_UP_PX - FX_CENTER_Y


def region_frame(sheet, f):
    x, y, w, h = f["region"]
    return sheet.crop((x, y, x + w, y + h))


def get_track(anim, path):
    for t in anim["tracks"]:
        if t["path"] == path:
            return t
    return None


def sample(track, t, default=0):
    val = default
    for tt, vv in zip(track["times"], track["values"]):
        if t + 1e-6 >= tt:
            val = vv
        else:
            break
    return val


all_rows = []
for name in ["Saber_1", "Saber_2", "Saber_3"]:
    a = ANIM[name]
    body_tr = get_track(a, "../Sprite:frame")
    fx_tr = get_track(a, "Saber_Content/AnimatedSprite:frame")
    vis_tr = get_track(a, "Saber_Content/AnimatedSprite:visible")
    times = sorted(set(body_tr["times"]) | set(fx_tr["times"]))

    composed = []
    for k, t in enumerate(times):
        body_idx = int(sample(body_tr, t, body_tr["values"][0]))
        fx_idx = int(sample(fx_tr, t, fx_tr["values"][0]))
        visible = bool(sample(vis_tr, t, True)) if vis_tr else True
        canvas = Image.new("RGBA", (CW, CH), (0, 0, 0, 0))
        body = region_frame(BODY_SHEET, BODY_FRAMES[body_idx])
        canvas.alpha_composite(body, (BODY_OX, BODY_OY))
        if visible:
            fx = region_frame(FX_SHEET, FX_FRAMES[fx_idx])
            canvas.alpha_composite(fx, (int(round(FX_OX)), int(round(FX_OY))))
        fn = f"{name}_t{k:02d}.png"
        canvas.save(OUT / fn)
        composed.append((canvas, t, body_idx, fx_idx, visible))
    all_rows.append((name, composed))
    print(f"{name}: {len(composed)} frames, FX origin=({FX_OX:.1f},{FX_OY:.1f})")

# 横排参考图（每段一行，原尺寸显示）
try:
    font = ImageFont.truetype("C:/Windows/Fonts/consola.ttf", 15)
except Exception:
    font = ImageFont.load_default()
STEP = 120
LABEL_W = 110
for name, frames in all_rows:
    n = len(frames)
    W = LABEL_W + STEP * n
    H = CH + 26
    sheet = Image.new("RGBA", (W, H), (28, 30, 38, 255))
    d = ImageDraw.Draw(sheet)
    d.text((6, 6), name, fill=(255, 220, 140, 255), font=font)
    for i, (fr, t, bi, fi, vis) in enumerate(frames):
        x0 = LABEL_W + i * STEP
        # 让身体帧中心对准 cell 中心
        ox = x0 - BODY_OX - 6
        sheet.alpha_composite(fr, (ox, 22 - BODY_OY))
        d.text((x0 + 4, H - 14), f"{i}", fill=(255, 255, 255, 255), font=font)
    rgb = Image.new("RGB", sheet.size, (28, 30, 38))
    rgb.paste(sheet, (0, 0), sheet)
    p = OUT / f"guide_{name}.png"
    rgb.save(p)
    print("guide", p.name, rgb.size)

print("DONE ->", OUT)
