#!/usr/bin/env python3
"""
bake_sprites.py - Bake indexed-color Mega Man X sprites into RGBA PNGs.

Code Red stores character sprites as 8-bit palette-indexed PNGs. Real colors
come from a separate palette PNG plus a Godot canvas_item shader that maps
R channel -> palette column and G channel -> palette row. Unity/tk2d cannot
run that shader, so we must bake final RGBA pixels offline.

Usage:
    python bake_sprites.py --src <CodeRed root> --out <output dir> [--char x|zero|all]

Output: one RGBA PNG per source sprite, same dimensions, in <out>/<char>/.
Also writes bake_report.json with per-sprite frame geometry.
"""

import argparse
import json
import os
import sys
from pathlib import Path

try:
    from PIL import Image
except ImportError:
    sys.exit("Pillow is required: pip install pillow")


# Character configuration: sprite dir, palette file, and the shader mapping
# parameters used by Code Red. R/G channels of the indexed sprite encode
# palette coordinates; frame_count and origin select the palette cell region.
CHAR_CONFIG = {
    "x": {
        "sprite_dir": Path("Godot Project/sprites/character/Player/X/sprite_sheet"),
        "palette": Path("Godot Project/sprites/character/Player/X/color_palette/color_pallete_x_standard.png"),
        # Color_Palette_Shader: uv = vec2(r,g)/(frame_count+1) + frame_coordinate
        # EntityPlayer_X.tscn:2435 -> (0.007, 0.054) is the STANDARD blue armor.
        # (0.004, 0.707) at :1236 is the ULTIMATE armor (purple) - do not use here.
        "frame_count": (9, 3),
        "frame_origin": (0.007, 0.054),
        "include_subdirs": ["Armor_parts"],
        # 【2026-12-03 终端机截图根因】Godot EntityPlayer_X.tscn 的 Ultimate Armor
        # 节点（SubResource 535）用独立调色板 color_pallete_x_ultimate_armor.png，
        # frame_coordinate 仍是 (0.007,0.054)。旧脚本让 Armor_parts 全部继承标准蓝甲
        # 调色板，烘焙出来是青绿/红蓝乱色，与用户截图完全一致。这里按路径分流。
        "overrides": [
            {
                "path_prefix": "Armor_parts/Ultimate_Armor/",
                "palette": Path("Godot Project/sprites/character/Player/X/color_palette/color_pallete_x_ultimate_armor.png"),
                "frame_count": (9, 3),
                "frame_origin": (0.007, 0.054),
            },
        ],
    },
    "zero": {
        "sprite_dir": Path("Godot Project/sprites/character/Player/Zero/Sprite_Sheet"),
        "palette": Path("Godot Project/sprites/character/Player/Zero/color_palette_zero.png"),
        # EntityPlayer_Zero.tscn:78-79 -> (5,0) / (0.01,0.01) with
        # color_palette_zero.png (20x4). This is the standard red/white Zero.
        "frame_count": (5, 0),
        "frame_origin": (0.01, 0.01),
        "include_subdirs": ["Attacks"],
        # 攻击精灵（Z_Saber_Manager/Saber_Content/AnimatedSprite）用的是另一套
        # 材质：EntityPlayer_Zero.tscn:1501-1504 -> color_palette_zero_saber.png
        # (8x4), frame_count (1,0), origin (-0.041,0.041)。用身体调色板烘焙
        # 攻击帧会得到红/绿/黄乱色（用户实机截图确认），必须分流。
        "overrides": [
            {
                "path_prefix": "Attacks/Saber/",
                "palette": Path("Godot Project/sprites/character/Player/Zero/color_palette_zero_saber.png"),
                "frame_count": (1, 0),
                "frame_origin": (-0.041, 0.041),
            },
        ],
    },
}


def load_palette(path: Path) -> Image.Image:
    """Load the palette texture as RGBA, no interpolation."""
    img = Image.open(path).convert("RGBA")
    return img


def bake_sprite(sprite: Image.Image, palette: Image.Image,
                frame_count: tuple, origin: tuple) -> Image.Image:
    """
    Reproduce Color_Palette_Shader.tres in pure Python.

    Shader source (Godot canvas_item):
        vec4 rgba = texture(TEXTURE, UV);
        vec4 final_color = texture(palette,
            vec2(rgba.r, rgba.g)/(frame_count + vec2(1.0,1.0)) + frame_coordinate);
        final_color.a = rgba.a;
        COLOR = final_color;
    """
    # The indexed PNG's own palette encodes (r,g) as the palette-coordinate
    # pair. Convert to RGBA first so we can read those bytes directly.
    src = sprite.convert("RGBA")
    w, h = src.size
    pw, ph = palette.size
    pal_px = palette.load()
    out = Image.new("RGBA", (w, h))
    out_px = out.load()

    fc_x, fc_y = frame_count
    ox, oy = origin

    for y in range(h):
        for x in range(w):
            r, g, b, a = src.getpixel((x, y))
            if a == 0:
                out_px[x, y] = (0, 0, 0, 0)
                continue
            # Normalize encoded coordinate and apply shader mapping.
            u = (r / 255.0) / (fc_x + 1.0) + ox
            v = (g / 255.0) / (fc_y + 1.0) + oy
            px = min(pw - 1, max(0, int(u * pw)))
            py = min(ph - 1, max(0, int(v * ph)))
            cr, cg, cb, ca = pal_px[px, py]
            out_px[x, y] = (cr, cg, cb, a)

    return out


def iter_sprites(root: Path, cfg: dict):
    """Yield (relative_path, absolute_path) for every PNG under sprite_dir."""
    base = root / cfg["sprite_dir"]
    if not base.is_dir():
        return
    for dirpath, _, filenames in os.walk(base):
        for fn in sorted(filenames):
            if not fn.lower().endswith(".png"):
                continue
            full = Path(dirpath) / fn
            rel = full.relative_to(base)
            yield rel, full


# Effect sprites that are already final-color RGBA (no palette bake needed).
# Copied verbatim into assets/baked/fx/. Key = output filename, value = source path.
FX_FILES = {
    "zero_saber_slash.png": "Godot Project/sprites/Particles/projectiles/player/Zero/spr_par_z_saber_standard_slash.png",
    "zero_buster_charge.png": "Godot Project/sprites/projectile/Player/Zero/spr_proj_player_Z_buster_charge.png",
    "x_buster_intro.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_1_intro.png",
    "x_buster_charge.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_Charge_4.png",
    # 【炮口特效·2026-12-01 纠错】源码 fire_shot() 里各等级炮口 muzzleflash 用的是
    # EntityPlayer_X.tscn 的 buster_1/2/3/4 动画，对应 Buster_{1..4}_{front,back}_intro.png：
    #   普通弹=buster_1（x_buster_intro 已有）、Lv1=buster_2、Lv2=buster_3(front+back)、
    #   Lv3=buster_4(front+back)。旧实现把 x_buster_charge.png（Charge_4 蓄力光球）
    #   当炮口火花，与用户给的 X4 参考图（炮口是环状火花，不是光球）完全不符。
    "x_muzzle_l2.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_2_intro.png",
    "x_muzzle_l3_front.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_3_front_intro.png",
    "x_muzzle_l3_back.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_3_back_intro.png",
    "x_muzzle_l4_front.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_4_front_intro.png",
    "x_muzzle_l4_back.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_X_Buster_4_back_intro.png",
    "x_fire_wave.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_fire_wave.png",
    "x_wind_cutter.png": "Godot Project/sprites/projectile/Player/X/Weapons/spr_proj_player_wind_cutter.png",
    # 【原版子弹素材】Code Red 的 X Buster 真弹，来自 proj_x_buster_level_{1,2,3}.tscn
    # 的 ExtResource。之前用 x_charge_fx 绿光球当子弹是错的——那只是蓄力特效。
    # 一级=16x8橙黄横向弹(5帧)，二级=32x9，三级=64x20(需调色板)。
    "x_buster_l1.png": "Godot Project/sprites/projectile/x_buster_level_1.png",
    "x_buster_l2.png": "Godot Project/sprites/projectile/x_buster_level_2.png",
    "x_buster_l3.png": "Godot Project/sprites/projectile/x_buster_level_3.png",
    # Zero 手炮真弹（proj_z_buster.tscn）
    "z_buster.png": "Godot Project/sprites/projectile/Player/Zero/spr_proj_player_Z_buster.png",
    # 【冲刺喷射·2026-12-01 纠错】源码 X 与 Zero 用**不同图集**：
    #   EntityPlayer_X.tscn    Dash_jet_effect = ExtResource(43) spr_par_play_dash.png   (offset.x=-38)
    #   EntityPlayer_Zero.tscn Dash_jet_effect = ExtResource(48) spr_par_play_dash_z.png (offset.x=-50)
    # 旧实现两角色共用 X 的图，Zero 冲刺尾焰形状/颜色全错（用户 X4 截图铁证）。
    "dash_jet.png": "Godot Project/sprites/Particles/player/spr_par_play_dash.png",
    "dash_jet_z.png": "Godot Project/sprites/Particles/player/spr_par_play_dash_z.png",
}


# 需要先烘焙调色板再放入 fx/ 的特效。X 蓄力光球用 x_fx 调色板。
# 【源码铁证】EntityPlayer_X.tscn 的 Charge_fxs 节点 material = SubResource(612)：
#   shader_param/frame_count = (9,3)
#   shader_param/frame_coordinate = (0.007, 0.054)   <-- 不是 (0.92, 0.056)
#   shader_param/palette = color_pallete_x_fx.png
# 旧值 (0.92,0.056) 会把索引图映射到调色板橙色区，烘焙结果是橙色 (232,176,72)；
# 源码值烘焙结果是蓝色 (48,88,200)，与原版蓄力光球一致（用户实机指出颜色错误）。
BAKE_FX = {
    "x_charge_fx.png": (
        Path("Godot Project/sprites/character/Player/X/FX/spr_pla_X_charge_fx.png"),
        Path("Godot Project/sprites/character/Player/X/color_palette/color_pallete_x_fx.png"),
        (9, 3),
        (0.007, 0.054),
    ),
}


def copy_fx(root: Path, out_root: Path):
    """Copy final-color RGBA effect sprites into assets/baked/fx/."""
    fx_out = out_root / "fx"
    fx_out.mkdir(parents=True, exist_ok=True)
    copied = []
    for name, rel in FX_FILES.items():
        src = root / rel
        if not src.exists():
            print(f"[fx] MISSING {rel}")
            continue
        with Image.open(src) as im:
            im.convert("RGBA").save(fx_out / name)
        copied.append(name)

    for name, (rel, pal_rel, fc, org) in BAKE_FX.items():
        src = root / rel
        if not src.exists():
            print(f"[fx] MISSING (bake) {rel}")
            continue
        pal = load_palette(root / pal_rel)
        with Image.open(src) as im:
            baked = bake_sprite(im, pal, fc, org)
        baked.save(fx_out / name)
        copied.append(name)

    print(f"[fx] copied {len(copied)} effects -> {fx_out}")
    return copied


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", required=True, help="Code Red repository root")
    ap.add_argument("--out", required=True, help="Output directory for baked PNGs")
    ap.add_argument("--char", choices=["x", "zero", "all", "fx"], default="all")
    args = ap.parse_args()

    root = Path(args.src).resolve()
    out_root = Path(args.out).resolve()

    if args.char == "fx":
        copy_fx(root, out_root)
        return

    chars = ["x", "zero"] if args.char == "all" else [args.char]

    report = {}

    for char in chars:
        cfg = CHAR_CONFIG[char]
        char_out = out_root / char
        char_out.mkdir(parents=True, exist_ok=True)
        entries = []

        # 缓存每种调色板配置，避免每张图重复解码。
        palette_cache = {}
        default_palette = load_palette(root / cfg["palette"])
        palette_cache[str(cfg["palette"])] = default_palette

        for rel, src_path in iter_sprites(root, cfg):
            rel_str = str(rel).replace("\\", "/")

            # 选择材质配置：override 按 path_prefix 匹配（如 Attacks/Saber/）。
            active = cfg
            for ov in cfg.get("overrides", []):
                if rel_str.startswith(ov["path_prefix"]):
                    active = ov
                    break

            pal_path = active["palette"]
            if str(pal_path) not in palette_cache:
                palette_cache[str(pal_path)] = load_palette(root / pal_path)
            palette = palette_cache[str(pal_path)]

            with Image.open(src_path) as im:
                baked = bake_sprite(im, palette, active["frame_count"], active["frame_origin"])
            dest = char_out / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            baked.save(dest)

            entries.append({
                "source": rel_str,
                "output": str(dest.relative_to(out_root)).replace("\\", "/"),
                "size": list(baked.size),
                "palette": str(pal_path).replace("\\", "/"),
                "frame_count": list(active["frame_count"]),
                "frame_origin": list(active["frame_origin"]),
            })

        report[char] = {
            "palette": str(cfg["palette"]).replace("\\", "/"),
            "palette_size": list(default_palette.size),
            "frame_count": list(cfg["frame_count"]),
            "frame_origin": list(cfg["frame_origin"]),
            "overrides": [
                {
                    "path_prefix": ov["path_prefix"],
                    "palette": str(ov["palette"]).replace("\\", "/"),
                    "frame_count": list(ov["frame_count"]),
                    "frame_origin": list(ov["frame_origin"]),
                }
                for ov in cfg.get("overrides", [])
            ],
            "sprite_count": len(entries),
            "sprites": entries,
        }
        print(f"[{char}] baked {len(entries)} sprites -> {char_out}")

    report_path = out_root / "bake_report.json"
    report_path.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"Report written: {report_path}")


if __name__ == "__main__":
    main()
