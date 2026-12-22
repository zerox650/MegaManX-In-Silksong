"""
生成音效试听页：把 legacy_audio/library 下的 MS ADPCM WAV 转成浏览器可播的
标准 16-bit PCM WAV，并生成按编号标注的 HTML 试听页。

用法: python tools/build_audio_preview.py
输出: _diag/audio_preview/  (wav 文件 + index.html)
"""
from pathlib import Path
import csv
import subprocess
import wave
import html

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "assets" / "legacy_audio"
MANIFEST = SRC / "manifest.csv"
OUT = ROOT / "_diag" / "audio_preview"
OUT.mkdir(parents=True, exist_ok=True)

# 当前 mod 里已使用的映射（用于试听页上标注 ★）
CURRENT = {
    "weapon_X6/weaponSeX6_XC_WP_X6_24.wav": "X 普通弹",
    "weapon_X6/weaponSeX6_XC_WP_NEW_X6_20.wav": "X 蓄力炮",
    "weapon_X6/weaponSeX6_XC_WP_X6_26.wav": "Zero 普通斩",
    "weapon_X6/weaponSeX6_XC_WP_NEW_X6_18.wav": "Zero 攀墙斩",
    "weapon_X6/weaponSeX6_XC_WP_X6_21.wav": "Zero 行走斩",
    "weapon_X6/weaponSeX6_XC_WP_X6_28.wav": "冲刺",
}

CAT_LABEL = {
    "weapon_X6": "X6 武器音",
    "weapon_X5": "X5 武器音",
    "weapon_X4": "X4 武器音",
    "voice_char_x4": "X4 角色语音",
}


def short_code(cat, source, filename):
    """给出简短编号，便于用户回报。"""
    stem = Path(filename).stem
    if cat.startswith("weapon_"):
        # weaponSeX6_XC_WP_NEW_X6_20 -> "X6 NEW-20"
        # weaponSeX6_XC_WP_X6_24     -> "X6 STD-24"
        gen = cat.replace("weapon_", "")
        def extract_num(tail):
            parts = tail.split("_")
            # 取第一段纯数字（跳过 X6/X5/X4），忽略 _loop 后缀
            for p in parts:
                if p.isdigit():
                    return p
            return parts[-1]

        if "_NEW_" in stem:
            num = extract_num(stem.split("_NEW_")[-1])
            return f"{gen} NEW-{num}"
        num = extract_num(stem.split("_WP_")[-1])
        return f"{gen} STD-{num}"
    # voice_char_x4_VO_PL00_PG00_ID00 -> "V PL00-00"
    if cat == "voice_char_x4":
        parts = source.split("_")           # VO PL00 PG00 ID00
        if len(parts) >= 4:
            return f"V {parts[1]}-{parts[3].replace('ID', '')}"
    return f"{cat} {source}"


rows = []
with open(MANIFEST, encoding="utf-8-sig") as f:
    for r in csv.DictReader(f):
        rel = r["file"]  # library/weapon_X6/xxx.wav
        src_path = SRC / rel
        if not src_path.exists():
            print("MISSING", src_path)
            continue
        out_name = src_path.stem + ".pcm.wav"
        out_path = OUT / out_name
        # 转 PCM：如果目标已存在且非空则跳过
        if not out_path.exists() or out_path.stat().st_size == 0:
            subprocess.run(
                ["ffmpeg", "-y", "-loglevel", "error", "-i", str(src_path),
                 "-ar", "44100", "-ac", "1", "-c:a", "pcm_s16le", str(out_path)],
                check=True,
            )
        # 真实时长
        with wave.open(str(out_path), "rb") as w:
            dur = w.getnframes() / w.getframerate()
        key = rel.split("/", 1)[1]  # weapon_X6/xxx.wav
        rows.append({
            "cat": r["category"],
            "source": r["source"],
            "code": short_code(r["category"], r["source"], src_path.name),
            "dur": dur,
            "wav": out_name,
            "cur": CURRENT.get(key),
            "usage": r["usage"],
        })
        print(f"{r['category']:14s} {rows[-1]['code']:20s} {dur:.3f}s {out_name}")

# 排序：X6 STD 按数字、X6 NEW 按数字，其余按类别
def sort_key(r):
    cat = r["cat"]
    order = {"weapon_X6": 0, "weapon_X5": 1, "weapon_X4": 2, "voice_char_x4": 3}
    code = r["code"]
    try:
        num = int(code.split("-")[-1])
    except ValueError:
        num = 0
    is_new = "NEW" in code
    return (order.get(cat, 9), 1 if is_new else 0, num)

rows.sort(key=sort_key)

# ---- 生成 HTML ----
h = []
h.append("""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>X 系列音效试听（编号标注）</title>
<style>
body{background:#14161a;color:#e7e9ee;font:14px/1.5 "Segoe UI",sans-serif;margin:0;padding:24px;max-width:1100px;margin:0 auto}
h1{font-size:22px;margin-bottom:4px}h2{font-size:17px;margin-top:30px;color:#8ec6ff;border-bottom:1px solid #2a2e36;padding-bottom:6px}
.hint{color:#9aa2b1;margin-bottom:18px}
table{border-collapse:collapse;width:100%}td,th{padding:6px 8px;border-bottom:1px solid #2a2e36;text-align:left;vertical-align:middle}
.code{font-family:Consolas,monospace;color:#ffd479;font-weight:bold;width:130px;white-space:nowrap}
.dur{color:#8b93a1;width:58px;font-variant-numeric:tabular-nums}
.name{color:#c8d0dc}audio{width:260px;height:32px}
.cur{background:#1d4a2b;color:#8ef0a8;padding:2px 7px;border-radius:4px;font-size:12px;margin-left:8px}
.src{color:#6f7784;font-size:12px}
</style></head><body>
<h1>X 系列音效试听 · 编号标注</h1>
<p class="hint">全部为官方原版音效（X Legacy Collection 解包，已转成浏览器可播的 16-bit PCM）。
点播放试听，把你要用的编号告诉我，例如 <b>X6 NEW-24</b> 或 <b>X4 STD-8</b>。
绿色标签 ★ 是当前 mod 已用的映射。</p>
""")

cur_cat = None
for r in rows:
    if r["cat"] != cur_cat:
        cur_cat = r["cat"]
        h.append(f"<h2>{CAT_LABEL.get(cur_cat, cur_cat)}（{sum(1 for x in rows if x['cat']==cur_cat)} 个）</h2><table>")
    cur_tag = f'<span class="cur">★ {html.escape(r["cur"])}</span>' if r["cur"] else ""
    h.append(
        f'<tr><td class="code">{html.escape(r["code"])}</td>'
        f'<td><audio controls preload="none" src="{html.escape(r["wav"])}"></audio></td>'
        f'<td class="dur">{r["dur"]:.2f}s</td>'
        f'<td class="name">{html.escape(r["usage"])}{cur_tag}<br>'
        f'<span class="src">{html.escape(r["source"])}</span></td></tr>'
    )
h.append("</table></body></html>")

(OUT / "index.html").write_text("\n".join(h), encoding="utf-8")
print(f"\nOK: {len(rows)} clips -> {OUT / 'index.html'}")
