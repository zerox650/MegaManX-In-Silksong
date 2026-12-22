"""生成 X6 角色音效「自动连播试听台」。

在 build_player_se_preview.py 转码出的 wav 基础上，把每个音效的包络波形
内联进单个 HTML，提供：自动连播 / 当前编号大字高亮 / 自动滚动 /
迷你波形 / 快捷键 / 动作标记与导出。

素材: _diag/x6_player_se/{pl01,pl00,common}/*.wav
用法: python tools/build_se_player.py
输出: _diag/x6_player_se/player.html
"""
import os, glob, wave, html, json
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, "_diag", "x6_player_se")
OUT = os.path.join(BASE, "player.html")

GROUPS = [
    ("pl01", "Zero (pl01)", "#e8a33d"),
    ("pl00", "X (pl00)", "#3da5e8"),
    ("common", "通用 (common)", "#7ac43d"),
]

# 用户实听已确认的映射（folder|code -> 动作名）
KNOWN = {
    "pl01|PG00_ID01": "跳跃",
    "pl01|PG00_ID03": "落地",
    "pl01|PG00_ID06": "冲刺",
    "pl01|PG00_ID07": "急停",
    "pl01|PG00_ID08": "挥剑 A",
    "pl01|PG00_ID09": "挥剑 B",
}

STRUCT = 80  # 波形点数


def envelope(path, n=STRUCT):
    try:
        w = wave.open(path, "rb")
        a = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(float) / 32768.0
        w.close()
    except Exception:
        return [0.0] * n
    if len(a) == 0:
        return [0.0] * n
    buckets = np.array_split(np.abs(a), n)
    env = [float(np.max(b)) if len(b) else 0.0 for b in buckets]
    mx = max(env) or 1.0
    return [round(e / mx, 3) for e in env]


def code_of(name):
    import re
    m = re.search(r"(PG\d+_ID\d+|ID\d+)", name)
    return m.group(1) if m else name


data = []
for folder, gtitle, gcolor in GROUPS:
    for p in sorted(glob.glob(os.path.join(BASE, folder, "*.wav"))):
        name = os.path.splitext(os.path.basename(p))[0]
        if name in ("BLANK", "ID01"):
            continue
        w = wave.open(p, "rb")
        dur = w.getnframes() / w.getframerate()
        w.close()
        if dur < 0.03:
            continue
        code = code_of(name)
        rel = os.path.relpath(p, BASE).replace("\\", "/")
        data.append({
            "code": code,
            "name": name,
            "group": folder,
            "gtitle": gtitle,
            "color": gcolor,
            "wav": rel,
            "dur": round(dur, 3),
            "env": envelope(p),
            "known": KNOWN.get(f"{folder}|{code}", ""),
        })

DATA_JSON = json.dumps(data, ensure_ascii=False, separators=(",", ":"))

HTML = r"""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>X6 角色音效 · 自动连播试听台</title>
<style>
*{box-sizing:border-box}
body{background:#121316;color:#e8eaef;font:14px/1.5 "Segoe UI","Microsoft YaHei",sans-serif;margin:0;padding:0 22px 60px}
h1{font-size:20px;margin:18px 0 2px;color:#fff}
.sub{color:#8b93a1;font-size:12px;margin-bottom:14px}
.bar{position:sticky;top:0;z-index:20;background:#1b1d22;border:1px solid #2c3038;border-radius:10px;
     padding:12px 14px;display:flex;gap:10px;align-items:center;flex-wrap:wrap;
     box-shadow:0 6px 24px rgba(0,0,0,.5)}
button{background:#2b2f37;color:#e8eaef;border:1px solid #414752;border-radius:7px;
       padding:7px 14px;cursor:pointer;font-size:13px}
button:hover{background:#373c46;border-color:#5b6472}
button.primary{background:#2f6fdb;border-color:#4b8bf0;color:#fff;font-weight:600;min-width:96px}
button.primary.on{background:#c0392b;border-color:#e05a4b}
.sep{width:1px;height:26px;background:#3a404a;margin:0 2px}
label{color:#9aa2b1;font-size:12px;display:flex;align-items:center;gap:6px}
input[type=range]{width:120px}
.now{flex:1;min-width:220px;text-align:right;font-size:12px;color:#9aa2b1}
.now b{color:#ffd479;font-family:Consolas,monospace;font-size:15px}
.hero{background:#1a1c21;border:1px solid #2c3038;border-radius:10px;margin:14px 0;
      padding:14px 18px;display:flex;gap:18px;align-items:center}
.hero .code{font:700 30px Consolas,monospace;color:#ffd479;min-width:190px}
.hero .meta{color:#9aa2b1;font-size:13px;min-width:90px}
#heroCv{flex:1;height:70px;background:#101216;border-radius:6px;border:1px solid #262a31}
table{border-collapse:collapse;width:100%;font-size:13px}
th,td{padding:6px 9px;border-bottom:1px solid #262a31;text-align:left;vertical-align:middle}
th{color:#888;font-weight:500;position:sticky;top:74px;background:#121316;z-index:10}
tr{cursor:pointer}
tr:hover{background:#1b1e24}
tr.cur{background:#253247;outline:1px solid #4b8bf0}
.code{font-family:Consolas,monospace;color:#8fd3ff;white-space:nowrap}
.dur{color:#8b93a1;font-variant-numeric:tabular-nums;width:56px}
.grp{width:74px;font-size:12px}
.badge{background:#1d4a2b;color:#8ef0a8;padding:2px 8px;border-radius:4px;font-size:12px}
.mini{display:flex;gap:1px;height:22px;align-items:flex-end;width:220px}
.mini i{flex:1;background:#4a7fd0;border-radius:1px 1px 0 0;min-height:1px}
.hint{color:#7b8493;font-size:12px;margin:8px 0 0}
kbd{background:#2b2f37;border:1px solid #454b56;border-bottom-width:2px;border-radius:4px;
    padding:1px 6px;font-size:11px;color:#cfd6e2}
.slots{display:flex;gap:8px;flex-wrap:wrap;margin-top:8px}
.slot{background:#20242b;border:1px solid #343a44;border-radius:6px;padding:5px 10px;font-size:12px}
.slot b{color:#ffd479;font-family:Consolas,monospace}
#out{margin-top:8px;background:#0e1014;border:1px solid #2c3038;border-radius:6px;
     color:#a8d8a8;font:12px Consolas,monospace;padding:8px;min-height:34px;white-space:pre-wrap}
</style></head><body>
<h1>X6 角色音效 · 自动连播试听台</h1>
<div class="sub">按一次播放，音效自动依次播放；当前编号大字高亮、自动滚动。空格=播放/暂停，← →=上一个/下一个，数字键 1-6=把当前音效标记为某动作。素材来自遗产合集原版 .xsew。</div>
<div class="bar">
  <button id="toggle" class="primary">▶ 连播</button>
  <button id="prev">◀ 上一个</button>
  <button id="next">下一个 ▶</button>
  <div class="sep"></div>
  <label>间隔 <input id="gap" type="range" min="0" max="1200" value="350"></label>
  <span id="gapv" class="dur">350ms</span>
  <div class="sep"></div>
  <label><input id="knownOnly" type="checkbox"> 只看未标注</label>
  <div class="now" id="counter">0 / 0</div>
</div>
<div class="hero">
  <div class="code" id="hcode">—</div>
  <div class="meta" id="hmeta">按 ▶ 开始</div>
  <canvas id="heroCv" width="900" height="70"></canvas>
</div>
<div class="slots">
  <span class="slot">1 跳跃 <b id="s1">—</b></span>
  <span class="slot">2 落地 <b id="s2">—</b></span>
  <span class="slot">3 冲刺 <b id="s3">—</b></span>
  <span class="slot">4 急停 <b id="s4">—</b></span>
  <span class="slot">5 挥剑A <b id="s5">—</b></span>
  <span class="slot">6 挥剑B <b id="s6">—</b></span>
  <button id="copy">复制映射</button>
</div>
<div id="out"></div>
<table><thead><tr><th style="width:120px">编号</th><th>波形</th><th class="dur">时长</th><th class="grp">组</th><th>已知</th></tr></thead>
<tbody id="tb"></tbody></table>
<p class="hint">提示：短促尖峰多为打击/挥剑，长而平缓多为蓄力/语音；LOOP 为循环音。听到合适的按对应数字键记录，最后点「复制映射」。</p>
<script>
const DATA = __DATA__;
const KNOWN_SLOTS = {1:'跳跃',2:'落地',3:'冲刺',4:'急停',5:'挥剑A',6:'挥剑B'};
const marks = {};
let idx = 0, playing = false, gap = 350, view = DATA.slice();
const audio = new Audio();
const $ = id => document.getElementById(id);

function miniBars(env){
  const step = env.length / 40;
  let s='';
  for(let k=0;k<40;k++){
    const v = env[Math.floor(k*step)] || 0;
    s += '<i style="height:'+Math.max(2,Math.round(v*22))+'px"></i>';
  }
  return s;
}
function buildRows(){
  const tb = $('tb'); tb.innerHTML='';
  view.forEach((it,vi)=>{
    const tr = document.createElement('tr');
    tr.id = 'row'+vi;
    const knew = it.known ? '<span class="badge">'+it.known+'</span>' : '';
    tr.innerHTML = '<td class="code">'+it.code+'</td>'
      + '<td><span class="mini">'+miniBars(it.env)+'</span></td>'
      + '<td class="dur">'+it.dur.toFixed(2)+'s</td>'
      + '<td class="grp" style="color:'+it.color+'">'+it.group+'</td>'
      + '<td>'+knew+'</td>';
    tr.onclick = ()=>{ playAt(vi); };
    tb.appendChild(tr);
  });
}
function drawHero(env, prog){
  const cv = $('heroCv'), g = cv.getContext('2d');
  const W = cv.width, H = cv.height; g.clearRect(0,0,W,H);
  const step = W / env.length;
  for(let i=0;i<env.length;i++){
    const h = Math.max(2, env[i]*(H-8));
    g.fillStyle = (i/env.length <= prog) ? '#5fa8ff' : '#39414d';
    g.fillRect(i*step, (H-h)/2, step-1, h);
  }
  const x = Math.max(0,Math.min(W, prog*W));
  g.fillStyle='#ffd479'; g.fillRect(x-1,0,2,H);
}
function render(){
  if(view.length===0) return;
  const it = view[idx];
  $('hcode').textContent = it.code;
  $('hmeta').innerHTML = '<span style="color:'+it.color+'">'+it.group+'</span> · '+it.dur.toFixed(2)+'s'
     + (it.known ? ' · <span class="badge">'+it.known+'</span>' : '');
  $('counter').textContent = (idx+1)+' / '+view.length;
  document.querySelectorAll('tr.cur').forEach(e=>e.classList.remove('cur'));
  const row = $('row'+idx); if(row){ row.classList.add('cur'); row.scrollIntoView({block:'nearest'}); }
  drawHero(it.env, 0);
}
function playAt(i){
  if(view.length===0) return;
  idx = ((i % view.length)+view.length)%view.length;
  const it = view[idx];
  audio.src = it.wav; audio.currentTime = 0;
  audio.play().catch(()=>{});
  render();
  if(!playing) $('toggle').textContent='▶ 连播';
}
audio.onended = ()=>{
  drawHero(view[idx].env, 1);
  if(playing) setTimeout(()=>{ if(playing) playAt(idx+1); }, gap);
};
audio.ontimeupdate = ()=>{
  if(!view.length) return;
  const d = audio.duration || view[idx].dur;
  if(d>0) drawHero(view[idx].env, Math.min(1,audio.currentTime/d));
};
function toggle(){
  playing = !playing;
  const b=$('toggle'); b.classList.toggle('on',playing);
  b.textContent = playing ? '⏸ 暂停' : '▶ 连播';
  if(playing) playAt(idx); else audio.pause();
}
$('toggle').onclick = toggle;
$('prev').onclick = ()=>playAt(idx-1);
$('next').onclick = ()=>playAt(idx+1);
$('gap').oninput = e=>{ gap=+e.target.value; $('gapv').textContent=gap+'ms'; };
$('knownOnly').onchange = e=>{
  view = e.target.checked ? DATA.filter(x=>!x.known) : DATA.slice();
  idx = 0; buildRows(); render();
};
function mark(n){
  if(!view.length) return;
  const code = view[idx].code;
  marks[n] = code;
  $('s'+n).textContent = code;
  const lines = Object.keys(marks).sort().map(k=>KNOWN_SLOTS[k]+' = '+marks[k]);
  $('out').textContent = lines.join('\n');
  if(playing) playAt(idx+1);
}
$('copy').onclick = ()=>{
  const lines = Object.keys(marks).sort().map(k=>KNOWN_SLOTS[k]+' = '+marks[k]);
  const t = lines.join('\n') || '(尚未标记)';
  navigator.clipboard ? navigator.clipboard.writeText(t).then(()=>{$('out').textContent='已复制:\n'+t;}) : ($('out').textContent=t);
};
document.onkeydown = e=>{
  if(e.target.tagName==='INPUT') return;
  if(e.code==='Space'){ e.preventDefault(); toggle(); }
  else if(e.code==='ArrowRight'){ e.preventDefault(); playAt(idx+1); }
  else if(e.code==='ArrowLeft'){ e.preventDefault(); playAt(idx-1); }
  else if(e.key>='1' && e.key<='6'){ mark(+e.key); }
};
buildRows(); render();
</script></body></html>
"""

HTML = HTML.replace("__DATA__", DATA_JSON)
with open(OUT, "w", encoding="utf-8") as f:
    f.write(HTML)
print("saved", OUT, "clips", len(data))
