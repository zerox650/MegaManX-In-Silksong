"""生成 X6 角色专属音效试听页（pl00=X / pl01=Zero / common=通用）。

素材来自遗产合集 nativeDX10/X6/sound/se，.xsew 实为 MS ADPCM WAVE，
已由本脚本前置步骤转成 44100Hz 单声道 16bit PCM 放于 _diag/x6_player_se/。
"""
import os, glob, wave, html
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, "_diag", "x6_player_se")
OUT = os.path.join(BASE, "index.html")

GROUPS = [
    ("pl01", "Zero 专属音效 (pl01)", "#e8a33d"),
    ("pl00", "X 专属音效 (pl00)", "#3da5e8"),
    ("common", "通用音效 (se_common)", "#7ac43d"),
]

# 当前 mod 已用音效的标记（来自 legacy weapon 音，待替换为角色音）
CURRENT_NOTE = "X6 遗产合集原版角色音效 —— 比之前的武器音更准确"


def duration(path):
    try:
        w = wave.open(path, "rb")
        d = w.getnframes() / w.getframerate()
        data = np.frombuffer(w.readframes(min(w.getnframes(), w.getframerate())),
                             dtype="<i2").astype(float) / 32768
        peak = float(np.max(np.abs(data))) if len(data) else 0
        return d, peak
    except Exception:
        return 0, 0


def rows(folder):
    items = []
    for p in sorted(glob.glob(os.path.join(BASE, folder, "*.wav"))):
        name = os.path.splitext(os.path.basename(p))[0]
        if name == "BLANK" or name == "ID01":
            continue
        d, peak = duration(p)
        if d < 0.03:
            continue
        items.append((name, d, peak, os.path.relpath(p, BASE).replace("\\", "/")))
    return items


parts = ["""<!DOCTYPE html><html lang="zh"><head><meta charset="utf-8">
<title>X6 角色专属音效试听</title>
<style>
body{background:#141414;color:#ddd;font-family:system-ui,"Microsoft YaHei",sans-serif;margin:0;padding:24px}
h1{font-size:20px;color:#fff;margin:0 0 6px}
.sub{color:#999;font-size:13px;margin-bottom:20px}
h2{font-size:16px;padding:8px 12px;border-radius:6px;color:#111;margin:24px 0 10px}
table{border-collapse:collapse;width:100%;font-size:13px}
th,td{padding:7px 10px;border-bottom:1px solid #2a2a2a;text-align:left}
th{color:#888;font-weight:500;position:sticky;top:0;background:#141414}
tr:hover{background:#1d1d1d}
.code{font-family:Consolas,monospace;color:#8fd3ff}
.dur{color:#888;font-variant-numeric:tabular-nums}
button{background:#2a2a2a;color:#ddd;border:1px solid #444;border-radius:4px;
       padding:4px 12px;cursor:pointer;font-size:12px}
button:hover{background:#3a3a3a;border-color:#666}
.note{background:#1a2a1a;border:1px solid #3a5a3a;padding:10px 14px;border-radius:6px;
      color:#a8d8a8;font-size:13px;margin-bottom:18px}
</style></head><body>
<h1>X6 角色专属音效试听（遗产合集原版）</h1>
<div class="sub">素材：E:\\MMX2\\...\\nativeDX10\\X6\\sound\\se\\pl00|pl01|se_common\\*.xsew（ADPCM→PCM）</div>
<div class="note">""" + CURRENT_NOTE + """。逐个点播放，按「编号」告诉我每个动作要哪个。</div>
"""]

for folder, title, color in GROUPS:
    items = rows(folder)
    parts.append(f'<h2 style="background:{color}">{title} — {len(items)} 个</h2>')
    parts.append('<table><thead><tr><th style="width:70px">编号</th><th style="width:80px">时长</th><th style="width:70px">峰值</th><th>播放</th><th>说明</th></tr></thead><tbody>')
    for name, d, peak, rel in items:
        # 提取 PGxx_IDxx
        import re
        m = re.search(r"(PG\d+_ID\d+|ID\d+)", name)
        code = m.group(1) if m else name
        parts.append(f'<tr><td class="code">{html.escape(code)}</td>'
                     f'<td class="dur">{d:.2f}s</td><td class="dur">{peak:.2f}</td>'
                     f'<td><button onclick="var a=new Audio(\'{html.escape(rel)}\');a.play()">▶ 播放</button></td>'
                     f'<td class="dur">{html.escape(name)}</td></tr>')
    parts.append('</tbody></table>')

parts.append('</body></html>')
with open(OUT, "w", encoding="utf-8") as f:
    f.write("\n".join(parts))
print("saved", OUT)
for folder, title, _ in GROUPS:
    print(f"  {title}: {len(rows(folder))}")
