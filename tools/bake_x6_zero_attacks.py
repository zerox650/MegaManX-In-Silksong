"""从 X6_Zero 原版精灵表烘焙 Zero 的两个缺失招式（行走斩 / 攀墙斩）。

【2026-12-01 根因修复】旧脚本只是把整行去蓝底后**整行保存**，从不切帧；
真正的切帧发生在 C# BakedSpriteSheet.Slice()，用固定帧宽（58/66）切。
但 X6 精灵表这两行是**变宽帧紧密排列**（实测帧宽 29~92px 不等，
帧间空白 2~18px），固定宽度切线会落在角色身体/大扇形中间 →
实机出现"矩形里滚动播放的错乱人偶 + 巨大纯白/纯绿扇形色块"（用户录屏铁证）。

正确做法：在烘焙阶段按**内容段**找出每一帧的真实 x 边界，逐帧去蓝底，
再居中 pad 到统一画布宽度。这样 C# 的固定宽度切片就能准确对齐每帧。

输出（每帧等宽，C# 用 TryFrameSizeForFile 的固定宽切分）：
  assets/baked/zero/Attacks/spr_pla_Zero_wall_slash.png   (92x72 x 15帧)
  assets/baked/zero/Attacks/spr_pla_Zero_run_slash.png    (92x64 x 18帧)
"""
from pathlib import Path
from PIL import Image
import numpy as np

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
X6 = ROOT / "tools" / "x6_work"
OUT = ROOT / "assets" / "baked" / "zero" / "Attacks"

# X6_Zero.png 的格子背景色（两个蓝色）；近白/绿色剑光与黄色头发必须保留
BG_DARK = (27, 89, 153)
BG_LIGHT = (147, 187, 236)

# 每行的真实帧边界（x0, x1 含端点），由下方 auto_segments() 自动检测后固化。
#
# 【2026-12-02 二次纠错·用户逐帧确认】
# 旧配置 row23/y1504 = LADDER SLASH（爬梯子攻击），完全错误。
# 第一次改成 y941..1014 仍是错的——用户实机指出那是 **Land Slash**（落地斩），
# 它下面那行才是 Wall Slash。原图标注带 y1024..1031 写着
#   "Wall Cling / Wall Kick / Wall Slash"，对应内容行 y1045..1115。
# 该行是**人物 + 白绿大扇形剑光合成帧**（X6Data.generated.cs 铁证：
#   Wall_slash 的 saberAnim="" 为空 —— 只有合成帧招式（Run_slash/Wall_slash）
#   才没有独立剑光层；分离招式 Saber_1/2/3 等都有 saberAnim="3_hit"）。
# 下面 y1139..1205 的 (Parts) 行是人物/剑光分离散件，原版 AnimationPlayer 不用它。
#
# 行的真实内容：15 帧，前 7 帧 = 贴墙起手(Wall Cling)，后 8 帧 = 挥剑(Wall Slash)。
# X6Data bodyFrames={0..14} 明确是全部 15 帧，故整行烘焙，不裁剪。
# 大扇形剑光会跨帧粘连，自动检测不可靠 → 直接固化逐帧实测边界。
ROW_WALL = dict(row=15, y0=1045, y1=1115, xmax=830, canvas_w=92, canvas_h=70,
                segs=[(2,45),(58,97),(106,140),(154,187),(198,241),(248,290),
                      (297,341),(344,384),(393,455),(460,525),(535,600),
                      (610,668),(677,724),(728,765),(779,813)])
ROW_RUN = dict(row=29, y0=1864, y1=1928, xmax=1220, canvas_w=92, canvas_h=64)

# 【2026-12-02 三次纠错·最终方案】回到 X6 原版合成帧，但只取后 8 帧挥剑部分。
# X6Data.generated.cs:394 铁证：Wall_slash 是 15 帧合成帧（saberAnim=""、saberPosition 空），
# 原版根本没有独立剑光层。ROW_WALL 前 7 帧是贴墙 idle（用户称"爬墙帧"），
# 把它们混进攻击序列才是实机"鬼畜"的根因；后 8 帧挥剑本身帧间连贯、剑光完美贴合手部
# （见 _diag/canvas/wall_composite8_check.png / zero_wallslash_A_composite_contact.png）。
# 分离 Parts 行（y1137..1207）是素材散件，AnimationPlayer 不用它；强行双层叠加时
# 剑光在素材表中是排版位置，不含相对人物的偏移，手工猜偏移必然对不齐
# （见 _diag/canvas/zero_wallslash_parts_v2_contact.png：剑光飘离手部）。
# 故最终：烘焙 ROW_WALL 的后 8 帧到 spr_pla_Zero_wall_slash.png（单层，无 overlay）。
ROW_WALL_8 = dict(row=15, y0=1045, y1=1115, xmax=830, canvas_w=92, canvas_h=70,
                  segs=[(344,384),(393,455),(460,525),(535,600),
                        (610,668),(677,724),(728,765),(779,813)])


def is_bg_np(strip):
    """返回 bool 数组：True=背景蓝。容差与旧逐像素 is_bg 一致。"""
    r = strip[:, :, 0].astype(int)
    g = strip[:, :, 1].astype(int)
    b = strip[:, :, 2].astype(int)
    d1 = np.abs(r - BG_DARK[0]) + np.abs(g - BG_DARK[1]) + np.abs(b - BG_DARK[2])
    d2 = np.abs(r - BG_LIGHT[0]) + np.abs(g - BG_LIGHT[1]) + np.abs(b - BG_LIGHT[2])
    return (d1 < 34) | (d2 < 34)


def auto_segments(sheet_array, cfg, min_gap=2, min_width=4):
    """按列内容检测每帧的真实 x 边界（帧间空白 >= min_gap）。"""
    # 攀墙斩行的大扇形剑光跨帧粘连，逐帧实测边界已固化在 cfg["segs"]，优先使用。
    if cfg.get("segs"):
        return [tuple(s) for s in cfg["segs"]]
    y0 = cfg.get("detect_y0", cfg["y0"])
    y1 = cfg.get("detect_y1", cfg["y1"])
    xmax = cfg["xmax"]
    strip = sheet_array[y0:y1, :xmax, :]
    present = (~is_bg_np(strip)).sum(axis=0) > 0

    gaps = []
    in_gap = False
    for x, p in enumerate(present):
        if not p and not in_gap:
            gs = x
            in_gap = True
        if p and in_gap:
            if x - gs >= min_gap:
                gaps.append((gs, x - 1))
            in_gap = False
    if in_gap:
        gaps.append((gs, xmax - 1))

    segs = []
    prev = 0
    for gs, ge in gaps:
        if gs - prev > min_width:
            segs.append((prev, gs - 1))
        prev = ge + 1
    if xmax - prev > min_width:
        segs.append((prev, xmax - 1))
    return segs


def is_body_np(rgb_strip):
    """红色铠甲身体像素 mask（R 明显大于 G/B），排除蓝底。"""
    r = rgb_strip[:, :, 0].astype(int)
    g = rgb_strip[:, :, 1].astype(int)
    b = rgb_strip[:, :, 2].astype(int)
    bg = (np.abs(r - BG_DARK[0]) + np.abs(g - BG_DARK[1]) + np.abs(b - BG_DARK[2]) < 34)
    bg |= (np.abs(r - BG_LIGHT[0]) + np.abs(g - BG_LIGHT[1]) + np.abs(b - BG_LIGHT[2]) < 34)
    return (~bg) & (r > 110) & (r > g + 25) & (r > b + 25)


def bake(cfg, out_name, body_anchor_x=None, wall_edge_anchor_x=None):
    """烘焙条目。攀墙斩专用两种对齐：

    body_anchor_x      : 按【身体质心】对齐（质心固定，但贴墙侧边缘会随姿势摆动）
    wall_edge_anchor_x : 按【贴墙侧身体左缘】对齐（质心可微动，但贴墙轮廓逐帧固定）

    【2026-12-02 纠错历史】
    - 旧版"整帧内容段居中"：内容段含剑光，剑光从41px到66px逐帧变，
      身体被带偏17px → 挥剑左右抖动。改用身体质心对齐消除。
    - 质心对齐后用户反馈"中间帧轻微离墙、首尾帧贴墙"：数据实测身体左缘
      12→14→12（中间帧缩2px），翻转后左缘正是贴墙侧轮廓。软件锚点锁定
      首帧内容左缘，故中间帧贴墙侧缩进 → 轻微离墙。正解：按贴墙侧边缘
      (身体左缘)对齐，让所有帧的贴墙轮廓完全一致。
    """
    sheet = Image.open(X6 / "sheets_clean" / "X6_Zero.png").convert("RGBA")
    arr = np.array(sheet)
    segs = auto_segments(arr, cfg)

    y0, y1 = cfg["y0"], cfg["y1"]
    cw, ch = cfg["canvas_w"], cfg["canvas_h"]
    strip_bg = is_bg_np(arr[y0:y1, :arr.shape[1], :])

    # 输出图：所有帧等宽 cw，横向排列，供 C# 固定宽度切分
    out = Image.new("RGBA", (cw * len(segs), ch), (0, 0, 0, 0))
    for i, (x0, x1) in enumerate(segs):
        # 逐像素去蓝底
        frame = Image.new("RGBA", (x1 - x0 + 1, ch), (0, 0, 0, 0))
        src = sheet.crop((x0, y0, x1 + 1, y1))
        src_px = src.load()
        dst_px = frame.load()
        local_bg = strip_bg[:, x0:x1 + 1]
        for yy in range(ch):
            for xx in range(frame.width):
                if not local_bg[yy, xx]:
                    dst_px[xx, yy] = src_px[xx, yy]
        body_mask = None
        if body_anchor_x is not None or wall_edge_anchor_x is not None:
            body_mask = is_body_np(np.array(sheet.crop((x0, y0, x1 + 1, y1)).convert("RGB")))
            ys, xs = np.where(body_mask)
        if wall_edge_anchor_x is not None:
            # 【贴墙侧边缘对齐】翻转后素材左缘贴墙，固定每帧身体最左像素到锚点，
            # 保证贴墙轮廓逐帧一致（消除中间帧缩2px导致的"轻微离墙"）。
            body_left = xs.min() if len(xs) > 0 else 0
            paste_x = int(round(wall_edge_anchor_x - body_left))
        elif body_anchor_x is not None:
            body_cx = xs.mean() if len(xs) > 0 else frame.width / 2
            paste_x = int(round(body_anchor_x - body_cx))
        else:
            paste_x = (cw - frame.width) // 2
        out.paste(frame, (i * cw + paste_x, 0), frame)

    out.save(OUT / out_name)
    print(f"{out_name}: size={out.size} frames={len(segs)} "
          f"widths={[e - s + 1 for s, e in segs]}"
          f"{' body_anchor=' + str(body_anchor_x) if body_anchor_x is not None else ''}"
          f"{' wall_edge_anchor=' + str(wall_edge_anchor_x) if wall_edge_anchor_x is not None else ''}")
    return len(segs)


if __name__ == "__main__":
    OUT.mkdir(parents=True, exist_ok=True)
    # 攀墙斩按【贴墙侧身体左缘】对齐（wall_edge_anchor_x=12）：
    # 翻转后左缘贴墙，固定左缘逐帧一致，消除"中间帧轻微离墙、首尾贴墙"。
    bake(ROW_WALL_8, "spr_pla_Zero_wall_slash.png", wall_edge_anchor_x=12)
    bake(ROW_RUN, "spr_pla_Zero_run_slash.png")
