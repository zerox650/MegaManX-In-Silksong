#!/usr/bin/env python3
"""
按 MMIF 1.00 解密项目帧表，从 338.png（ゼロ動作2 / buster 资源集）提取
Zero 使用炮的全部动作帧，并从 064.png（渦弾）提取幻梦零炮弹帧。

数据源（均为用户提供的同人游戏解包素材）：
  _diag/mmif_research/project_decrypted.json
  _diag/mmif_research/decrypted/img/338.png   (8x42, 128x128/tile)
  _diag/mmif_research/decrypted/img/337.png   (8x42, 对照用：通常状态)
  _diag/mmif_research/decrypted/img/064.png   (3x3, 71x32/tile, 渦弾)

输出：
  assets/baked/zero/mmif/buster/<group>/fNN.png  (128x128 RGBA 原 tile 直切)
  assets/baked/zero/mmif/buster/frames.json      (帧表，含 300Hz 时长/原版 motion/差异标记)
  assets/baked/zero/mmif/buster_bullet/fNN.png   (71x32 RGBA，按行优先 0..8)
  assets/baked/zero/mmif/buster_bullet/frames.json
  _diag/mmif_research/zero_buster_preview.png    (分组预览)
  _diag/mmif_research/zero_buster_bullet_preview.png
"""
import json
import os
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RESEARCH = os.path.join(ROOT, "_diag", "mmif_research")
OUT = os.path.join(ROOT, "assets", "baked", "zero", "mmif")

proj = json.load(open(os.path.join(RESEARCH, "project_decrypted.json"), encoding="utf-8"))
img338 = Image.open(os.path.join(RESEARCH, "decrypted", "img", "338.png")).convert("RGBA")
img337 = Image.open(os.path.join(RESEARCH, "decrypted", "img", "337.png")).convert("RGBA")
img064 = Image.open(os.path.join(RESEARCH, "decrypted", "img", "064.png")).convert("RGBA")


def find_one(obj, pred):
    if isinstance(obj, dict):
        if pred(obj):
            return obj
        for v in obj.values():
            r = find_one(v, pred)
            if r is not None:
                return r
    elif isinstance(obj, list):
        for v in obj:
            r = find_one(v, pred)
            if r is not None:
                return r
    return None


anim114 = find_one(proj["animationList"], lambda o: o.get("id") == 114 and "motionList" in o)
anim242 = proj["animationList"][1]["children"][6]["children"][5]
assert anim114 and anim242 and anim242.get("name") == "渦弾"
obj320 = proj["objectList"][1]["children"][0]["children"][8]
assert obj320.get("id") == 320 and obj320.get("name") == "渦弾"

# 组名 -> (原版 motion id, 原版 motion 名)
GROUPS = [
    ("stand_buster", 6, "立ちバスター"),
    ("walk_start", 20, "歩き始"),
    ("walk_loop", 21, "歩きループ"),
    ("walk_end", 22, "歩き終"),
    ("jump_start", 23, "ジャンプ始"),
    ("jump_loop", 24, "ジャンプループ"),
    ("fall_start", 25, "落下始"),
    ("fall_loop", 26, "落下ループ"),
    ("land", 27, "着地"),
    ("dash_start", 3, "ダッシュ始"),
    ("dash_loop", 4, "ダッシュループ"),
    ("dash_end", 5, "ダッシュ終"),
    ("sheath", 10, "納刀"),
    ("wall_start", 14, "壁始"),
    ("wall_loop", 15, "壁ループ"),
    ("wall_end", 16, "壁終"),
]

TILE = 128
out_dir = os.path.join(OUT, "buster")
os.makedirs(out_dir, exist_ok=True)

manifest = {
    "source": {
        "project": "_diag/mmif_research/project_decrypted.json",
        "buster_sheet": "_diag/mmif_research/decrypted/img/338.png",
        "normal_sheet": "_diag/mmif_research/decrypted/img/337.png",
        "animation": {"id": 114, "name": "基本動作", "resourceSetIdImageIdList": [1, 337, 2, 338]},
        "mechanism": "ZERO管理(objectId=44) 以 commandType=58 resourceSetChange 把 ZERO(objectId=35) 的资源集在 1(337,通常) / 2(338,buster) 间切换；buster 动作 takeOverMotion=true 时沿用当前 motion 帧。",
        "tile_size": [TILE, TILE],
        "tile_grid": [8, 42],
        "frame_time_unit": "1/300 s (frameCount300)",
    },
    "groups": {},
}

preview_rows = []
for group, mid, mname in GROUPS:
    m = next((x for x in anim114["motionList"] if x["id"] == mid), None)
    assert m is not None and m["name"] == mname, (group, mid, mname)
    dd = next(d for d in m["directionList"] if d["name"] == "右")
    frames = dd["frameList"]
    gdir = os.path.join(out_dir, group)
    os.makedirs(gdir, exist_ok=True)
    entries = []
    for i, f in enumerate(frames):
        tx, ty = f["imageTileX"], f["imageTileY"]
        tile338 = img338.crop((tx * TILE, ty * TILE, (tx + 1) * TILE, (ty + 1) * TILE))
        tile337 = img337.crop((tx * TILE, ty * TILE, (tx + 1) * TILE, (ty + 1) * TILE))
        diff = tile338.tobytes() != tile337.tobytes()
        fn = f"f{i:02d}.png"
        tile338.save(os.path.join(gdir, fn))
        entries.append({
            "file": f"{group}/{fn}",
            "tile": [tx, ty],
            "frameCount300": f["frameCount300"],
            "durationSec": round(f["frameCount300"] / 300.0, 4),
            "offset": [f["offsetX"], f["offsetY"]],
            "buster_pose_diff_from_337": diff,
        })
    manifest["groups"][group] = {
        "motionId": mid,
        "motionName": mname,
        "dispFrameCount300": m.get("dispFrameCount300"),
        "loopCount": m.get("loopCount"),
        "frames": entries,
    }
    preview_rows.append((group, mname, entries, os.path.join(gdir, "f00.png")))
    ndiff = sum(1 for e in entries if e["buster_pose_diff_from_337"])
    print(f"{group:14s} m{mid:02d} {mname:10s} {len(entries):2d} frames  diff_from_337={ndiff}")

with open(os.path.join(out_dir, "frames.json"), "w", encoding="utf-8") as fp:
    json.dump(manifest, fp, ensure_ascii=False, indent=2)

# ---- 炮弹 064.png（渦弾，用户指定幻梦零状态下炮弹素材） ----
# imageList/64「渦弾」3x3 (71x32/tile) -> animationList/242「渦弾」
#   motion 1「発射」: (0,0),(1,0),(2,0),(0,1),(1,1),(2,1),(2,1) 7 帧
#   motion 2「渦弾」: (0,2),(1,2),(2,2) 3 帧（飞行循环段）
# 输出按行优先 f00..f08，与 GetGenmuFrames("buster_bullet") 连续编号一致。
BW, BH = 71, 32
bullet_dir = os.path.join(OUT, "buster_bullet")
# 清理旧 288.png 弹体帧（11 张），避免残留混进连续编号加载
for old in os.listdir(bullet_dir):
    if old.startswith("f") and old.endswith(".png"):
        os.remove(os.path.join(bullet_dir, old))
for r in range(3):
    for c in range(3):
        idx = r * 3 + c
        img064.crop((c * BW, r * BH, (c + 1) * BW, (r + 1) * BH)).save(
            os.path.join(bullet_dir, f"f{idx:02d}.png"))

bullet_motions = {}
for m in anim242["motionList"]:
    dd = next(d for d in m["directionList"] if d["name"] == "右")
    bullet_motions[f"{m['id']}_{m['name']}"] = [
        {"tile": [f["imageTileX"], f["imageTileY"]],
         "file": f"{f['imageTileY'] * 3 + f['imageTileX']:02d}.png",
         "frameIndex": f["imageTileY"] * 3 + f["imageTileX"],
         "frameCount300": f["frameCount300"],
         "durationSec": round(f["frameCount300"] / 300.0, 4)}
        for f in dd["frameList"]
    ]
launch_cmd = next((c for a in obj320["actionList"]
                   for c in a.get("objCommandList") or [] if c.get("soundPlay")), None)
bullet_manifest = {
    "source": {
        "sheet": "_diag/mmif_research/decrypted/img/064.png",
        "imageList": {"id": 64, "name": "渦弾", "horzDivCount": 3, "vertDivCount": 3},
        "animation": {"id": anim242["id"], "name": anim242["name"],
                      "originX": anim242.get("originX"), "originY": anim242.get("originY")},
        "object": {"id": obj320["id"], "name": obj320["name"],
                   "minAttack": obj320.get("minAttack"), "maxAttack": obj320.get("maxAttack"),
                   "collideWithTile": obj320.get("collideWithTile")},
        "se": launch_cmd["soundPlay"]["seId"] if launch_cmd else None,
        "tile_size": [BW, BH],
        "tile_grid": [3, 3],
        "naming": "行优先 f00..f08；motion1 発射=indices [0,1,2,3,4,5,5]，motion2 渦弾(飞行)=indices [6,7,8]",
    },
    "motions": bullet_motions,
}
with open(os.path.join(bullet_dir, "frames.json"), "w", encoding="utf-8") as fp:
    json.dump(bullet_manifest, fp, ensure_ascii=False, indent=2)
print("064.png 渦弾 bullet frames:", bullet_motions)

# ---- 预览图：每组一行，最多 14 帧 ----
cell = 64
maxn = max(len(e) for _, _, e, _ in preview_rows)
label_w = 190
W = label_w + maxn * cell
H = len(preview_rows) * cell + 40
prev = Image.new("RGB", (W, H), (240, 242, 246))
d = ImageDraw.Draw(prev)
try:
    from PIL import ImageFont
    _font_path = "C:/Windows/Fonts/msyh.ttc"
    font = ImageFont.truetype(_font_path, 12)
except Exception:
    font = None
d.text((6, 4), "MMIF 1.00 338.png -> Zero Buster Shoot Frames (128x128 tile, red dot = differs from 337)", fill=(20, 20, 20), font=font)
for r, (group, mname, entries, _) in enumerate(preview_rows):
    y = 28 + r * cell
    d.text((4, y + 22), f"{group} / {mname}", fill=(20, 20, 20), font=font)
    for i, e in enumerate(entries):
        tx, ty = e["tile"]
        tile = img338.crop((tx * TILE, ty * TILE, (tx + 1) * TILE, (ty + 1) * TILE))
        bg = Image.new("RGBA", tile.size, (240, 242, 246, 255))
        bg.alpha_composite(tile)
        x = label_w + i * cell
        prev.paste(bg.convert("RGB").resize((cell - 2, cell - 2)), (x, y))
        d.text((x + 2, y + 1), f"{i:02d}", fill=(0, 0, 200))
        if e["buster_pose_diff_from_337"]:
            d.ellipse((x + cell - 12, y + cell - 12, x + cell - 7, y + cell - 7), fill=(220, 40, 40))
        d.text((x + 2, y + cell - 11), f"{tx},{ty}", fill=(90, 90, 90))
prev.save(os.path.join(RESEARCH, "zero_buster_preview.png"))

# 炮弹预览（064.png 渦弾 3x3）
bprev = Image.new("RGB", (3 * 160 + 40, 3 * 96 + 40), (240, 242, 246))
bd = ImageDraw.Draw(bprev)
bd.text((4, 4), "064.png 渦弾 -> Genmu Zero buster bullet (3x3, 71x32/tile; row0-1=launch, row2=flight)", fill=(20, 20, 20))
for r in range(3):
    for c in range(3):
        t = img064.crop((c * BW, r * BH, (c + 1) * BW, (r + 1) * BH))
        bg = Image.new("RGBA", t.size, (240, 242, 246, 255))
        bg.alpha_composite(t)
        bprev.paste(bg.convert("RGB").resize((142, 64)), (8 + c * 160, 26 + r * 96))
        bd.text((10 + c * 160, 26 + r * 96), f"f{r*3+c:02d} ({c},{r})", fill=(0, 0, 200))
bprev.save(os.path.join(RESEARCH, "zero_buster_bullet_preview.png"))
print("done")
