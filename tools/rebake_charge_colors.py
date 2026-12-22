"""用用户提供的 PS1 原版配色参考，把 Code Red 调色板烘焙错的
洋红/蓝色蓄力特效重映射回原版绿/黄白。

只改 3 个文件（其余蓝像素属于 Zero 手炮 / 特武，用户未反馈，保持不动）：
  x_buster_l3.png     三级蓄力弹（20.8% 洋红）—— 实机截图里的大洋红光球
  x_buster_charge.png 蓄力特效（70.7% 洋红）
  x_charge_fx.png     蓄力光球/粒子（84.2% 蓝）—— 原版应为绿/黄白

保持 PNG 尺寸、帧布局、alpha 完全不变，因此 BakedSpriteSheet 的
ProjectileRegions / TryEffectFrameSize 一行都不用改。
"""
from pathlib import Path
import shutil
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
REF = Path(r"C:/Users/Zero/.workbuddy/clipboard-images/"
           r"clipboard-2026-11-30T14-49-54-359Z-8155a730.png")
FX = ROOT / "assets/baked/fx"
BACKUP = ROOT / "tools/x6_work/backup_fx"
OUT_PREVIEW = ROOT / "_diag/fix2210/charge_color_before_after.png"

TARGETS = ["x_buster_l3.png", "x_buster_charge.png", "x_charge_fx.png"]


def build_palette():
    """从 PS1 参考图抠掉蓝底 (27,89,153)，按亮度分桶取中位色。"""
    a = np.array(Image.open(REF).convert("RGB")).astype(float)
    bg = np.array([27.0, 89.0, 153.0])
    d = np.abs(a - bg).sum(axis=2)
    fg = d > 90
    cols = a[fg]
    lum = cols @ np.array([0.299, 0.587, 0.114])
    buckets = np.linspace(lum.min(), lum.max(), 17)
    pal = []
    for i in range(16):
        m = (lum >= buckets[i]) & (lum < buckets[i + 1] if i < 15 else lum <= buckets[i + 1])
        if m.sum() < 5:
            pal.append(None)
        else:
            pal.append(np.median(cols[m], axis=0))
    # 缺口用最近的有效桶补齐
    valid = [i for i, p in enumerate(pal) if p is not None]
    for i in range(16):
        if pal[i] is None:
            pal[i] = pal[min(valid, key=lambda j: abs(j - i))]
    print(f"palette from {len(cols)} px: dark={pal[0].astype(int)} "
          f"mid={pal[8].astype(int)} bright={pal[15].astype(int)}")
    return np.array(pal, dtype=float), float(lum.min()), float(lum.max())


def remap(path, pal, lmin, lmax, radial_ball=False):
    a = np.array(Image.open(path).convert("RGBA"))
    rgb = a[:, :, :3].astype(float)
    alpha = a[:, :, 3]
    vis = alpha > 20
    r, g, b = rgb[:, :, 0], rgb[:, :, 1], rgb[:, :, 2]
    n = 255.0
    # Code Red 错误调色板产物：洋红/紫 与 蓄力蓝
    magenta = (r > 0.42 * n) & (b > 0.35 * n) & (g < r * 0.78) & (g < b * 0.95)
    blue = (b > r * 1.25) & (b > g * 1.15) & (b > 0.35 * n)
    mask = (magenta | blue) & vis
    if not mask.any():
        print(f"  {path.name}: no target pixels, skipped")
        return None

    lum = rgb @ np.array([0.299, 0.587, 0.114])
    idx = np.clip(((lum - lmin) / max(1e-6, lmax - lmin) * 15).astype(int), 0, 15)
    new = pal[idx]
    # 保留原始明暗起伏：以参考色为基准，叠加原亮度相对中值的微小偏移
    delta = (lum - (lmin + lmax) * 0.5) * 0.12
    new = np.clip(new + delta[:, :, None], 0, 255)
    if radial_ball:
        # 蓄力光球：原版是「黄白核心 + 绿色外环」。按到每个 72x75 帧中心的
        # 归一化距离做径向渐变，避免整颗球变成一块死板的纯绿实心圆。
        h, w = lum.shape
        ys, xs = np.mgrid[0:h, 0:w]
        cx = (xs % 72) - 36.0
        cy = (ys % 75) - 37.5
        radial = np.clip(np.sqrt(cx * cx + cy * cy) / 34.0, 0.0, 1.0)
        # 固定用原版「黄白核心 → 绿色外环」，不从参考图调色板桶取色：
        # 参考图里混有橙色小火花，按亮度分桶会把中低亮度桶染成橙色，
        # 上一版实测把最后一颗大光球变成了橙红实心球。
        core = np.array([250.0, 250.0, 205.0])   # 黄白
        edge = np.array([70.0, 210.0, 95.0])     # 绿
        grad = core[None, None, :] * (1 - radial[:, :, None]) + edge[None, None, :] * radial[:, :, None]
        # 只在原本是蓝色大圆/粒子的位置套渐变，保留已有白边高光
        new = np.where(blue[:, :, None] & vis[:, :, None], grad, new)
    out = rgb.copy()
    out[mask] = new[mask]
    res = np.dstack([out.astype(np.uint8), alpha])
    return Image.fromarray(res, "RGBA"), int(mask.sum())


def main():
    BACKUP.mkdir(parents=True, exist_ok=True)
    pal, lmin, lmax = build_palette()
    previews = []
    for name in TARGETS:
        p = FX / name
        bak = BACKUP / name
        if not bak.exists():
            shutil.copy2(p, bak)
        # 幂等：始终从原始备份重烘焙，重复运行不会二次染色
        src = bak
        before = Image.open(src).convert("RGBA")
        result = remap(src, pal, lmin, lmax, radial_ball=(name == "x_charge_fx.png"))
        if result is None:
            continue
        img, count = result
        img.save(p)
        print(f"  {name}: remapped {count} px -> {p}")
        # 预览：4 倍放大并排
        z = 4
        b = before.resize((before.width * z, before.height * z), Image.Resampling.NEAREST)
        a = img.resize((img.width * z, img.height * z), Image.Resampling.NEAREST)
        previews.append((b, a))

    if previews:
        W = max(max(b.width, a.width) for b, a in previews) * 2 + 30
        H = sum(max(b.height, a.height) for b, a in previews) + 20 * len(previews)
        sheet = Image.new("RGB", (W, H), (36, 38, 46))
        y = 10
        for b, a in previews:
            sheet.paste(b.convert("RGB"), (10, y), b.convert("RGBA"))
            sheet.paste(a.convert("RGB"), (b.width + 20, y), a.convert("RGBA"))
            y += max(b.height, a.height) + 20
        sheet.save(OUT_PREVIEW)
        print("preview:", OUT_PREVIEW)


if __name__ == "__main__":
    main()
