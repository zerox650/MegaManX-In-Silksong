"""整理 Zero 冲刺斩的原始素材，供用户自己手绘。

读取备份/原始文件，复制到 _diag/dash_slash_editor/original/ 并生成逐帧放大网格图：
  body_codered_original.png   Code Red 原始身体（16色，未精绘的色块版）
  saber_codered_original.png  Code Red 原始剑光（2色实心月牙）
  body_x6.png / saber_x6.png  X6 原版参考（已在工作台目录）
  grid_body_original.png      原始身体逐帧放大带 10px 网格
  grid_saber_original.png     原始剑光逐帧放大带 10px 网格

用法: python tools/prepare_original_assets.py
"""
from pathlib import Path
from PIL import Image, ImageDraw
import shutil

ROOT = Path(__file__).resolve().parent.parent
D = ROOT / "_diag/dash_slash_editor"
OUT = D / "original"
OUT.mkdir(parents=True, exist_ok=True)

SRC_BODY = ROOT / "assets/baked/zero/Attacks/_backup_codered_v1_20261202/spr_pla_Zero_dash_slash.png"
SRC_SABER = D / "saber_original.png"

BODY = OUT / "body_codered_original.png"
SABER = OUT / "saber_codered_original.png"
shutil.copy(SRC_BODY, BODY)
shutil.copy(SRC_SABER, SABER)
print("copied", BODY, SABER)

def grid_sheet(path, fw, fh, cols, n, out, scale=5):
    im = Image.open(path).convert("RGBA")
    gw = fw * scale
    gh = fh * scale
    label_h = 28
    rows = (n + cols - 1) // cols
    sheet = Image.new("RGB", (gw * cols, (gh + label_h) * rows), (38, 38, 44))
    dr = ImageDraw.Draw(sheet)
    for i in range(n):
        c, r = i % cols, i // cols
        ox = c * gw
        oy = r * (gh + label_h)
        cell = im.crop((c*fw, r*fh, (c+1)*fw, (r+1)*fh))
        sheet.paste(cell.resize((gw, gh), Image.NEAREST).convert("RGB"), (ox, oy + label_h))
        # 10px 网格
        for x in range(0, fw+1, 10):
            dr.line([(ox + x*scale, oy + label_h), (ox + x*scale, oy + label_h + gh)], fill=(90, 90, 100))
            dr.text((ox + x*scale + 2, oy + 8), str(x), fill=(255, 255, 80))
        for y in range(0, fh+1, 10):
            dr.line([(ox, oy + label_h + y*scale), (ox + gw, oy + label_h + y*scale)], fill=(90, 90, 100))
            dr.text((ox + 2, oy + label_h + y*scale + 1), str(y), fill=(255, 255, 80))
        dr.text((ox + gw - 40, oy + 8), "f%d" % i, fill=(120, 220, 255))
    sheet.save(out)
    print("saved", out, sheet.size)

grid_sheet(BODY, 107, 107, 4, 7, OUT / "grid_body_original.png")
grid_sheet(SABER, 131, 130, 3, 7, OUT / "grid_saber_original.png")
print("done")
