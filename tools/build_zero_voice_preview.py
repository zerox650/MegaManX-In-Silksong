"""生成 Zero 角色语音（人声）自动连播试听页。

素材：遗产合集 vo_pl01/wav/zero_*.xsew（ADPCM→PCM），已转于 _diag/x6_zero_voice/。
用途：听出 Zero 挥剑时随机叠加的人声对应哪段，回报编号后接入。
用法: python tools/build_zero_voice_preview.py
输出: _diag/x6_zero_voice/index.html
"""
import os, glob, wave, json
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, "_diag", "x6_zero_voice")
OUT = os.path.join(BASE, "index.html")
N = 100


def envelope(path, n=N):
    w = wave.open(path, "rb")
    a = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(float) / 32768.0
    w.close()
    if len(a) == 0:
        return [0.0] * n
    env = [float(np.max(b)) if len(b) else 0.0 for b in np.array_split(np.abs(a), n)]
    mx = max(env) or 1.0
    return [round(e / mx, 3) for e in env]


data = []
for p in sorted(glob.glob(os.path.join(BASE, "*.wav"))):
    name = os.path.splitext(os.path.basename(p))[0]
    w = wave.open(p, "rb")
    dur = w.getnframes() / w.getframerate()
    w.close()
    data.append({"name": name, "wav": name + ".wav", "dur": round(dur, 3),
                 "env": envelope(p)})

DATA_JSON = json.dumps(data, ensure_ascii=False, separators=(",", ":"))

HTML = r"""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>Zero 人声（招式语音）试听</title>
<style>
*{box-sizing:border-box}
body{background:#121316;color:#e8eaef;font:14px/1.5 "Segoe UI","Microsoft YaHei",sans-serif;margin:0;padding:0 22px 60px}
h1{font-size:20px;margin:18px 0 2px;color:#fff}
.sub{color:#8b93a1;font-size:12px;margin-bottom:14px}
.bar{position:sticky;top:0;z-index:20;background:#1b1d22;border:1px solid #2c3038;border-radius:10px;
 padding:12px 14px;display:flex;gap:10px;align-items:center;flex-wrap:wrap;box-shadow:0 6px 24px rgba(0,0,0,.5)}
button{background:#2b2f37;color:#e8eaef;border:1px solid #414752;border-radius:7px;padding:7px 14px;cursor:pointer;font-size:13px}
button:hover{background:#373c46;border-color:#5b6472}
button.primary{background:#2f6fdb;border-color:#4b8bf0;color:#fff;font-weight:600;min-width:96px}
button.primary.on{background:#c0392b;border-color:#e05a4b}
.sep{width:1px;height:26px;background:#3a404a;margin:0 2px}
label{color:#9aa2b1;font-size:12px;display:flex;align-items:center;gap:6px}
input[type=range]{width:120px}
.now{flex:1;min-width:180px;text-align:right;font-size:12px;color:#9aa2b1}
.now b{color:#ffd479;font-family:Consolas,monospace;font-size:15px}
.hero{background:#1a1c21;border:1px solid #2c3038;border-radius:10px;margin:14px 0;padding:14px 18px;display:flex;gap:18px;align-items:center}
.hero .code{font:700 24px Consolas,monospace;color:#ffd479;min-width:190px}
.hero .meta{color:#9aa2b1;font-size:13px;min-width:80px}
#heroCv{flex:1;height:64px;background:#101216;border-radius:6px;border:1px solid #262a31}
table{border-collapse:collapse;width:100%;font-size:13px}
th,td{padding:7px 9px;border-bottom:1px solid #262a31;text-align:left;vertical-align:middle}
th{color:#888;font-weight:500;position:sticky;top:74px;background:#121316;z-index:10}
tr{cursor:pointer} tr:hover{background:#1b1e24} tr.cur{background:#253247;outline:1px solid #4b8bf0}
.code{font-family:Consolas,monospace;color:#8fd3ff;white-space:nowrap}
.dur{color:#8b93a1;font-variant-numeric:tabular-nums;width:56px}
.mini{display:flex;gap:1px;height:22px;align-items:flex-end;width:240px}
.mini i{flex:1;background:#b06fd0;border-radius:1px 1px 0 0;min-height:1px}
.hint{color:#7b8493;font-size:12px;margin:10px 0}
.pick{background:#1d4a2b;color:#8ef0a8;border-radius:4px;padding:2px 8px;font-size:12px}
</style></head><body>
<h1>Zero 人声（招式语音）试听</h1>
<div class="sub">素材：遗产合集 X6 sound/se/vo_pl01/wav/zero_*.xsew。连播后听到「挥剑时随机叠加的那句人声」按 P 标记编号，回报给我即可。</div>
<div class="bar">
 <button id="toggle" class="primary">▶ 连播</button>
 <button id="prev">◀ 上一个</button><button id="next">下一个 ▶</button>
 <div class="sep"></div>
 <label>间隔 <input id="gap" type="range" min="0" max="1200" value="250"></label>
 <span id="gapv" class="dur">250ms</span>
 <div class="now" id="counter">0 / 0</div>
</div>
<div class="hero">
 <div class="code" id="hcode">—</div><div class="meta" id="hmeta">按 ▶ 开始</div>
 <canvas id="heroCv" width="900" height="64"></canvas>
</div>
<p class="hint">标记结果：<span id="picked" class="code">（按 P 标记当前）</span></p>
<table><thead><tr><th style="width:150px">编号</th><th>波形</th><th class="dur">时长</th><th>状态</th></tr></thead>
<tbody id="tb"></tbody></table>
<p class="hint">提示：-zero_XX_YY 中 XX 为招式组。挥剑随机人声多为短促的 0.15~0.6s 喊声。</p>
<script>
const DATA=__DATA__;
let idx=0,playing=false,gap=250; const audio=new Audio(); const $=id=>document.getElementById(id);
function miniBars(env){const step=env.length/40;let s='';for(let k=0;k<40;k++){const v=env[Math.floor(k*step)]||0;s+='<i style="height:'+Math.max(2,Math.round(v*22))+'px"></i>';}return s;}
function buildRows(){const tb=$('tb');tb.innerHTML='';DATA.forEach((it,i)=>{const tr=document.createElement('tr');tr.id='row'+i;
 tr.innerHTML='<td class="code">'+it.name+'</td><td><span class="mini">'+miniBars(it.env)+'</span></td><td class="dur">'+it.dur.toFixed(2)+'s</td><td id="st'+i+'"></td>';
 tr.onclick=()=>playAt(i);tb.appendChild(tr);});}
function drawHero(env,prog){const cv=$('heroCv'),g=cv.getContext('2d'),W=cv.width,H=cv.height;g.clearRect(0,0,W,H);
 const step=W/env.length;for(let i=0;i<env.length;i++){const h=Math.max(2,env[i]*(H-8));g.fillStyle=(i/env.length<=prog)?'#c078e0':'#39414d';g.fillRect(i*step,(H-h)/2,step-1,h);}
 const x=Math.max(0,Math.min(W,prog*W));g.fillStyle='#ffd479';g.fillRect(x-1,0,2,H);}
function render(){const it=DATA[idx];$('hcode').textContent=it.name;$('hmeta').textContent=it.dur.toFixed(2)+'s';
 $('counter').textContent=(idx+1)+' / '+DATA.length;
 document.querySelectorAll('tr.cur').forEach(e=>e.classList.remove('cur'));
 const row=$('row'+idx);if(row){row.classList.add('cur');row.scrollIntoView({block:'nearest'});}
 drawHero(it.env,0);}
function playAt(i){idx=((i%DATA.length)+DATA.length)%DATA.length;const it=DATA[idx];audio.src=it.wav;audio.currentTime=0;audio.play().catch(()=>{});
 render();if(!playing)$('toggle').textContent='▶ 连播';}
audio.onended=()=>{drawHero(DATA[idx].env,1);if(playing)setTimeout(()=>{if(playing)playAt(idx+1);},gap);};
audio.ontimeupdate=()=>{const d=audio.duration||DATA[idx].dur;if(d>0)drawHero(DATA[idx].env,Math.min(1,audio.currentTime/d));};
function toggle(){playing=!playing;const b=$('toggle');b.classList.toggle('on',playing);b.textContent=playing?'⏸ 暂停':'▶ 连播';if(playing)playAt(idx);else audio.pause();}
$('toggle').onclick=toggle;$('prev').onclick=()=>playAt(idx-1);$('next').onclick=()=>playAt(idx+1);
$('gap').oninput=e=>{gap=+e.target.value;$('gapv').textContent=gap+'ms';};
function pick(){const name=DATA[idx].name;$('picked').textContent=name;const el=$('st'+idx);if(el)el.innerHTML='<span class="pick">★ 挥剑人声?</span>';}
document.onkeydown=e=>{if(e.target.tagName==='INPUT')return;
 if(e.code==='Space'){e.preventDefault();toggle();}
 else if(e.code==='ArrowRight'){e.preventDefault();playAt(idx+1);}
 else if(e.code==='ArrowLeft'){e.preventDefault();playAt(idx-1);}
 else if(e.key==='p'||e.key==='P'){pick();}};
buildRows();render();
</script></body></html>
"""
HTML = HTML.replace("__DATA__", DATA_JSON)
with open(OUT, "w", encoding="utf-8") as f:
    f.write(HTML)
print("saved", OUT, "clips", len(data))
