"""把用户在工作台调好的 8 帧偏移+旋转烘焙进 X5 剑光图集，生成游戏最终素材。

复现工作台 bakedSaberAtlas() 的 canvas 流程：
  for each frame:
    clip 到帧格
    translate(frameCenter + offset)
    rotate(angle)            # canvas  y-down，正角=顺时针
    drawImage(cell, -FW/2,-FH/2)
  → PIL 里用 -angle（PIL 正角=逆时针），最近邻，绕帧中心，平移 offset 后裁回帧格。

输入： _diag/dash_slash_editor/saber_x5_air8_mirror.png   (393x390, 3x3, 8 帧有效)
参数： _diag/dash_slash_editor/tune/dash_slash_tune_user_final.json
输出： _diag/dash_slash_editor/saber_final_baked.png            (393x390)
       并备份现有游戏 saber 后覆盖到 assets/baked/.../spr_pla_Zero_Saber_dash_slash.png
"""
import json
import os
import shutil
from PIL import Image

BASE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIAG = os.path.join(BASE, "_diag", "dash_slash_editor")
SRC = os.path.join(DIAG, "saber_x5_air8_mirror.png")
TUNE = os.path.join(DIAG, "tune", "dash_slash_tune_user_final.json")
OUT = os.path.join(DIAG, "saber_final_baked.png")
GAME = os.path.join(BASE, "assets", "baked", "zero", "Attacks", "Saber",
                    "spr_pla_Zero_Saber_dash_slash.png")
BACKUP = os.path.join(BASE, "_backup_saber_before_x5_20261202")

FW, FH, COLS, FRAMES = 131, 130, 3, 8
PAD = 120  # 放大画布留白，容纳旋转/平移后的完整帧


def bake_cell(cell, dx, dy, angle_deg):
    """Return FWxFH RGBA cell baked with offset+rotation, clipped to cell bounds."""
    # 大画布：把源帧按原样贴在正中
    W = FW + 2 * PAD
    H = FH + 2 * PAD
    big = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    big.alpha_composite(cell, (PAD, PAD))
    # canvas 正角=顺时针(y-down)，PIL 正角=逆时针 → 取负；绕大画布中心
    if angle_deg:
        big = big.rotate(-angle_deg, resample=Image.NEAREST, center=(W / 2.0, H / 2.0))
    # canvas 里 cell 中心落在「帧中心 + offset」，clip 窗口仍在帧中心。
    # 即最终帧格里内容相对中心应偏移 (+dx,+dy)。
    # 大画布中 cell 中心固定在 (W/2,H/2)，故裁剪窗口中心须反向移到 (W/2-dx, H/2-dy)，
    # 内容中心相对窗口中心才是 +dx,+dy。
    left = int(round(W / 2.0 - dx - FW / 2.0))
    top = int(round(H / 2.0 - dy - FH / 2.0))
    return big.crop((left, top, left + FW, top + FH))


def main():
    tune = json.load(open(TUNE, encoding="utf-8"))
    offs = tune["frameOffsets"]
    rots = tune["frameRotations"]
    assert len(offs) == FRAMES and len(rots) == FRAMES, (len(offs), len(rots))

    src = Image.open(SRC).convert("RGBA")
    print("src", src.size, "expect", (COLS * FW, 3 * FH))
    out = Image.new("RGBA", src.size, (0, 0, 0, 0))
    for i in range(FRAMES):
        c, r = i % COLS, i // COLS
        cell = src.crop((c * FW, r * FH, (c + 1) * FW, (r + 1) * FH))
        dx, dy = offs[i]
        rot = rots[i]
        baked = bake_cell(cell, dx, dy, rot)
        out.paste(baked, (c * FW, r * FH))
        nb = baked.getchannel("A").getbbox()
        print(f"frame {i}: offset=({dx},{dy:+d}) rot={rot:>3}°  alpha_bbox={nb}")

    out.save(OUT)
    print("saved", OUT)

    # 备份并覆盖游戏素材
    if os.path.exists(GAME):
        os.makedirs(BACKUP, exist_ok=True)
        dst = os.path.join(BACKUP, os.path.basename(GAME))
        if os.path.exists(dst):
            print("backup already exists, keep it:", dst)
        else:
            shutil.copy2(GAME, dst)
            print("backed up game saber ->", BACKUP)
    shutil.copy2(OUT, GAME)
    print("deployed ->", GAME)

    # 校验游戏图集尺寸必须是 393x390（3列3行）
    check = Image.open(GAME).convert("RGBA")
    assert check.size == (COLS * FW, 3 * FH), check.size
    print("verify game atlas size", check.size, "OK")


if __name__ == "__main__":
    main()
