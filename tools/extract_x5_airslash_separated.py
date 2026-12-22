"""提取 X5 原版 X / Zero「空中挥剑」素材：身体动作帧 与 光剑帧 分开导出。

用途：用户自制「下劈(down slash)」动画效果，需要 X5 原版的身体帧 + 光剑帧，
两者分开的干净透明 PNG。

来源：
  Zero = tools/x6_work/sheets/X5_Zero.png  第 760 行带 (y=795..898)
         “Air Slash”：角色容器 x=1..1137 + 月牙剑光容器 x=1138..1489
  X    = tools/x6_work/sheets/X5_Falcon.png 的 "Jump Zero Saber [x6]" 行 (y≈651..731)

方法：
  - 按帧容器颜色连通域定位每一帧（X5_Zero 浅蓝容器 / X5_Falcon 绿容器）
  - 容器级分类：角色装甲像素占优 → body；饱和剑光像素占优 → saber
  - body：按容器底色 + 图纸蓝底抠透明，保留角色全部颜色（含黄发/白甲）
  - saber：用 X5 剑光精确调色板取色（绿边+白芯都保留），角色红蓝像素自动排除

输出：_diag/x5_airslash_separated/
  zero_body/frame_00.png ...   zero_saber/frame_00.png ...
  x_body/frame_00.png ...      x_saber/frame_00.png ...
  preview_{zero,x}_{body,saber}.png
"""
from pathlib import Path
import numpy as np
import cv2
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
X5ZERO = ROOT / "tools/x6_work/sheets/X5_Zero.png"
X5FALCON = ROOT / "tools/x6_work/sheets/X5_Falcon.png"
OUT = ROOT / "_diag/x5_airslash_separated"

CONTAINER_ZERO = np.array([147, 187, 236])
CONTAINER_FALCON = np.array([84, 165, 75])
SHEET_BLUE = np.array([27, 89, 153])
CELL = (144, 144)

# X5 剑光精确调色板（绿边 + 白芯），与 extract_x5_air_8frames.py 一致
SABER_COLORS = {
    (40, 184, 88), (80, 232, 144), (56, 200, 112),
    (248, 248, 248), (240, 240, 240),
    (152, 224, 184), (192, 240, 208),
}


def containers_in_band(img, y0, y1, container_rgb, min_area=90):
    a = np.asarray(img.convert("RGB")).astype(int)
    mask = (np.abs(a[y0:y1] - container_rgb).sum(axis=2) < 26).astype(np.uint8)
    n, _, stats, _ = cv2.connectedComponentsWithStats(mask, 8)
    boxes = []
    for i in range(1, n):
        x, y, w, h, area = stats[i]
        if area < min_area or w < 8 or h < 8:
            continue
        boxes.append((int(x), int(y0 + y), int(w), int(h)))
    boxes.sort(key=lambda b: b[0])
    keep = []
    for b in boxes:
        x, y, w, h = b
        if any((o[0] <= x and o[1] <= y and o[0] + o[2] >= x + w and o[1] + o[3] >= y + h)
               for o in boxes if o != b):
            continue
        keep.append(b)
    return keep


def classify(a, box, container_rgb):
    x, y, w, h = box
    sub = a[y:y + h, x:x + w, :3].astype(int)
    R, G, B = sub[:, :, 0], sub[:, :, 1], sub[:, :, 2]
    bg = (np.abs(sub - container_rgb).sum(axis=2) < 55) | \
         (np.abs(sub - SHEET_BLUE).sum(axis=2) < 55)
    fg = ~bg
    armor = fg & (((R > 105) & (R > G + 30) & (R > B + 25)) |
                  ((B > 105) & (B > R + 30) & (B > G + 20)))
    saber = fg & (G > 125) & (G > R + 32) & (G > B + 32)
    na, ns = int(armor.sum()), int(saber.sum())
    if na < 10 and ns < 10:
        return None
    return "body" if na >= ns * 0.6 else "saber"


def center_cell(crop, mask):
    ys, xs = np.where(mask)
    if len(xs) == 0:
        return None
    x0, x1, y0, y1 = xs.min(), xs.max(), ys.min(), ys.max()
    c = crop[y0:y1 + 1, x0:x1 + 1].copy()
    m = mask[y0:y1 + 1, x0:x1 + 1].astype(np.uint8) * 255
    c[:, :, 3] = np.minimum(c[:, :, 3].astype(np.uint8), m)
    cw, ch = CELL
    out = Image.new("RGBA", (cw, ch), (0, 0, 0, 0))
    out.paste(Image.fromarray(c, "RGBA"), ((cw - c.shape[1]) // 2, (ch - c.shape[0]) // 2))
    return out


def make_body(sub_rgba, container_rgb):
    rgb = sub_rgba[:, :, :3].astype(int)
    a0 = sub_rgba[:, :, 3]
    bg = (np.abs(rgb - container_rgb).sum(axis=2) < 50) | \
         (np.abs(rgb - SHEET_BLUE).sum(axis=2) < 50)
    mask = (~bg) & (a0 > 0)
    # 只保留角色：去掉纯剑光绿
    R, G, B = rgb[:, :, 0], rgb[:, :, 1], rgb[:, :, 2]
    green = (G > 125) & (G > R + 32) & (G > B + 32)
    mask &= ~green
    # 去小杂点
    n, lab, st, _ = cv2.connectedComponentsWithStats(mask.astype(np.uint8), 8)
    keep = np.zeros_like(mask)
    for i in range(1, n):
        if st[i, cv2.CC_STAT_AREA] >= 18:
            keep |= (lab == i)
    if keep.sum() < 30:
        return None
    return center_cell(sub_rgba, keep)


def make_saber(sub_rgba):
    rgb = sub_rgba[:, :, :3].astype(np.uint8)
    m = np.zeros(rgb.shape[:2], bool)
    for c in SABER_COLORS:
        m |= np.all(rgb == np.array(c, dtype=np.uint8), axis=2)
    # 补进相邻抗锯齿：对 mask 做轻微膨胀再与原色求交，保留绿边白芯主体
    if m.sum() < 4:
        return None
    return center_cell(sub_rgba, m)


def make_contact(frames, label, scale=1):
    if not frames:
        return None
    cw, ch = CELL
    cols = 8
    rows = (len(frames) + cols - 1) // cols
    img = Image.new("RGB", (cols * cw * scale, (rows * ch + 22) * scale), (248, 248, 248))
    dr = ImageDraw.Draw(img)
    dr.text((4 * scale, 3 * scale), label + f"  ({len(frames)} frames)", fill=(20, 20, 20))
    for i, fr in enumerate(frames):
        if fr is None:
            continue
        z = fr.resize((cw * scale, ch * scale), Image.NEAREST)
        px, py = (i % cols) * cw * scale, (22 + (i // cols) * ch) * scale
        img.paste(z, (px, py), z)
        dr.text((px + 2, py + 2), str(i), fill=(255, 0, 0))
    return img


def save_frames(frames, folder):
    d = OUT / folder
    d.mkdir(parents=True, exist_ok=True)
    for f in d.glob("frame_*.png"):
        f.unlink()
    for i, fr in enumerate(frames):
        if fr is not None:
            fr.save(d / f"frame_{i:02d}.png")
    return d


def process(name, img_path, y0, y1, container_rgb, min_area, force_saber_x=()):
    img = Image.open(img_path).convert("RGBA")
    arr = np.asarray(img)
    boxes = containers_in_band(img, y0, y1, container_rgb, min_area)
    print(f"[{name}] {len(boxes)} containers")
    bodies, sabers = [], []
    for b in boxes:
        x, y, w, h = b
        sub = arr[y:y + h, x:x + w]
        kind = classify(arr, b, container_rgb)
        # 已知纯剑光容器（X5_Falcon 月牙在 x≈164..510）：强制按剑光处理，
        # 因为月牙容器里常叠着 X 的小人手臂，装甲色会误压过剑光色。
        if any(lo <= x <= hi for lo, hi in force_saber_x):
            kind = "saber"
        if kind is None:
            continue
        if kind == "body":
            fr = make_body(sub, container_rgb)
            if fr is not None:
                bodies.append(fr)
        else:
            fr = make_saber(sub)
            if fr is not None:
                sabers.append(fr)
        print(f"  {kind}: {b}")
    save_frames(bodies, f"{name}_body")
    save_frames(sabers, f"{name}_saber")
    return bodies, sabers


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    for name, body, saber in [
        ("zero", *process("zero", X5ZERO, 795, 898, CONTAINER_ZERO, 90,
                          force_saber_x=((1130, 1490),))),
        ("x", *process("x", X5FALCON, 651, 731, CONTAINER_FALCON, 70,
                       force_saber_x=((160, 510),))),
    ]:
        cb = make_contact(body, name.upper() + " BODY (character only)")
        cs = make_contact(saber, name.upper() + " SABER (green+white crescent)")
        if cb:
            cb.save(OUT / f"preview_{name}_body.png")
        if cs:
            cs.save(OUT / f"preview_{name}_saber.png")
    print("Done:", OUT)


if __name__ == "__main__":
    main()
