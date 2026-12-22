#!/usr/bin/env python3
"""Organize extracted Legacy Collection WAVs into a browseable library + manifest."""
import csv
import shutil
import struct
from collections import Counter
from pathlib import Path

ROOT = Path(r'C:/Users/Zero/WorkBuddy/2026-11-29-22-58-18/MegaManX-In-Silksong/assets/legacy_audio')
RAW = ROOT / '_raw'
LIB = ROOT / 'library'


def wav_info(path: Path):
    b = path.read_bytes()
    if b[:4] != b'RIFF':
        return None
    ch = sr = bits = None
    i = 12
    while i + 8 <= len(b):
        cid = b[i:i + 4]
        sz = struct.unpack_from('<I', b, i + 4)[0]
        if cid == b'fmt ':
            ch, _, sr, _, _, bits = struct.unpack_from('<HHIIHH', b, i + 8)
        elif cid == b'data':
            dur = sz / (sr * ch * bits / 8) if (sr and ch and bits) else 0
            return dict(ch=ch, sr=sr, bits=bits, dur=round(dur, 3), bytes=len(b))
        i += 8 + sz + (sz & 1)
    return None


def classify(p: Path):
    s = str(p).replace('\\', '/')
    name = p.stem.upper()
    low = s.lower()
    if 'weaponse' in low:
        game = 'X5' if 'X5' in s else ('X4' if 'X4' in s else 'X6')
        variant = 'NEW' if 'NEW' in name else 'STD'
        idx = name.split('_')[-1]
        return (f'weapon_{game}', f'{game} 武器音 {variant}-{idx}')
    if 'vo_pl' in name.lower() or '/pl00/' in low or '/pl01/' in low or '/pl02/' in low:
        return ('voice_char_x4', 'X4 角色语音')
    if 'x4_voice' in name.lower():
        return ('voice_story_x4', 'X4 剧情语音')
    return ('other', '')


rows = []
for src in sorted(RAW.rglob('*')):
    if not src.is_file() or src.suffix.lower() != '':
        continue
    info = wav_info(src)
    if not info:
        continue
    cat, usage = classify(src)
    arc = src.relative_to(RAW).parts[0]
    dest_dir = LIB / cat
    dest_dir.mkdir(parents=True, exist_ok=True)
    dest = dest_dir / f'{arc}_{src.name}.wav'
    if not dest.exists():
        shutil.copyfile(src, dest)
    rows.append(dict(
        category=cat, arc=arc, source=src.name,
        file=str(dest.relative_to(ROOT)).replace('\\', '/'),
        duration=info['dur'], sr=info['sr'], ch=info['ch'],
        bits=info['bits'], size=info['bytes'], usage=usage,
    ))

fields = ['category', 'arc', 'source', 'file', 'duration', 'sr', 'ch', 'bits', 'size', 'usage']
with (ROOT / 'manifest.csv').open('w', newline='', encoding='utf-8-sig') as f:
    w = csv.DictWriter(f, fieldnames=fields)
    w.writeheader()
    w.writerows(rows)

counts = Counter(r['category'] for r in rows)
print(f'total {len(rows)} wav files -> {LIB}')
for cat, n in sorted(counts.items()):
    print(f'  {cat}: {n}')

lines = [
    '# Legacy Collection 音效试听清单',
    '',
    '全部文件为 48kHz 立体声 RIFF WAV，可直接用播放器打开试听。',
    '路径以 `assets/legacy_audio/` 为基准。',
    '',
]
for cat in sorted(counts):
    cat_rows = [r for r in rows if r['category'] == cat]
    cat_rows.sort(key=lambda r: (r['source'], r['duration']))
    lines.append(f'## {cat} ({len(cat_rows)} 个)')
    lines.append('')
    lines.append('| 文件 | 时长 | 说明 |')
    lines.append('|---|---:|---|')
    for r in cat_rows:
        lines.append(f"| `{r['file']}` | {r['duration']:.2f}s | {r['usage']} |")
    lines.append('')

(ROOT / 'README.md').write_text('\n'.join(lines), encoding='utf-8')

# 生成可直接点播的试听页（相对路径引用 library/）
html = ['''<!DOCTYPE html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>Legacy Collection 音效试听</title>
<style>
body{background:#14161a;color:#e7e9ee;font:14px/1.5 "Segoe UI",sans-serif;margin:24px;max-width:960px}
h1{font-size:20px}h2{font-size:16px;margin-top:28px;color:#8ec6ff}
table{border-collapse:collapse;width:100%%}td,th{padding:5px 8px;border-bottom:1px solid #2a2e36;text-align:left}
.dur{color:#8b93a1;font-variant-numeric:tabular-nums;width:64px}
audio{width:280px;height:32px}
.info{color:#9aa2b1}
</style></head><body>
<h1>Legacy Collection 音效试听</h1>
<p class="info">点播放按钮试听。文件路径相对本页，可直接用浏览器打开。</p>''']
for cat in sorted(counts):
    cat_rows = [r for r in rows if r['category'] == cat]
    cat_rows.sort(key=lambda r: (r['source'], r['duration']))
    html.append(f'<h2>{cat} ({len(cat_rows)} 个)</h2><table>')
    for r in cat_rows:
        html.append(f'<tr><td class="dur">{r["duration"]:.2f}s</td>'
                    f'<td><audio controls preload="none" src="{r["file"]}"></audio></td>'
                    f'<td class="info">{r["usage"]}<br><small>{r["source"]}</small></td></tr>')
    html.append('</table>')
html.append('</body></html>')
(ROOT / 'index.html').write_text('\n'.join(html), encoding='utf-8')
print('manifest.csv + README.md + index.html written')
