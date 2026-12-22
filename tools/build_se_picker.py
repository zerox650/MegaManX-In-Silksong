"""生成音效分配器网页：给每个动作槽位指定候选音效，导出配置供脚本消费。

候选来源：
  _diag/x6_player_se/{pl00,pl01,common}/*.wav   角色专属音
  _diag/x6_zero_voice/*.wav                      Zero 招式人声
  _diag/audio_preview/*.pcm.wav                  武器音(STD/NEW)
输出: _diag/se_picker/index.html
"""
import os, glob, wave, json, shutil
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIAG = os.path.join(ROOT, "_diag")
OUTDIR = os.path.join(DIAG, "se_picker")
os.makedirs(OUTDIR, exist_ok=True)
OUT = os.path.join(OUTDIR, "index.html")
N = 80

SOURCES = [
    ("pl00", "X (pl00)", "#3da5e8", os.path.join(DIAG, "x6_player_se", "pl00", "*.wav")),
    ("pl01", "Zero (pl01)", "#e8a33d", os.path.join(DIAG, "x6_player_se", "pl01", "*.wav")),
    ("common", "通用 (common)", "#7ac43d", os.path.join(DIAG, "x6_player_se", "common", "*.wav")),
    ("voice", "Zero 人声", "#c078e0", os.path.join(DIAG, "x6_zero_voice", "*.wav")),
    ("weapon", "武器音", "#d08c5a", os.path.join(DIAG, "audio_preview", "*.wav")),
]

# 动作槽位：key -> (显示名, 当前音效的匹配标识 group|code)
SLOTS = [
    ("XBuster",       "X 普通弹",            "weapon|X6 STD-24"),
    ("XChargeShot",   "X 一段蓄力发射",       "weapon|X6 STD-33"),  # 用户已确认 STD-33

    ("XChargeLoop",   "X 蓄力持续音(LOOP)",   "pl00|PG00_ID07"),
    ("XChargeShot2",  "X 二段蓄力发射",       "pl00|PG00_ID09"),
    ("Dash",          "冲刺",                "pl00|PG00_ID05"),
    ("DashStop",      "急停",                "pl01|PG00_ID07"),
    ("ZeroJump",      "Zero 跳跃",            "pl01|PG00_ID01"),
    ("ZeroLand",      "Zero 落地",            "pl01|PG00_ID03"),
    ("ZeroSlash",     "Zero 普通斩",          "pl01|PG00_ID08"),
    ("ZeroWallSlash", "Zero 攀墙斩",          "pl01|PG00_ID09"),
    ("ZeroRunSlash",  "Zero 行走斩",          "pl01|PG00_ID09"),
    ("ZeroVoice",     "Zero 挥剑人声",        ""),
]


def envelope(path, n=N):
    try:
        w = wave.open(path, "rb")
        a = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(float) / 32768.0
        w.close()
    except Exception:
        return [0.0] * n
    if len(a) == 0:
        return [0.0] * n
    env = [float(np.max(b)) if len(b) else 0.0 for b in np.array_split(np.abs(a), n)]
    mx = max(env) or 1.0
    return [round(e / mx, 3) for e in env]


def code_of(name, group):
    import re
    name = name[:-4] if name.endswith(".pcm") else name
    if group == "voice":
        return name
    if group == "weapon":
        # weaponSeX6_XC_WP_X6_33     -> X6 STD-33
        # weaponSeX6_XC_WP_NEW_X6_33 -> X6 NEW-33
        # voice_char_x4_VO_PL00_PG00_ID00 -> X4 V PL00-00
        m = re.search(r"(?:weapon|voice_char_)(X\d|XC)", name)
        gen = "X6"
        gm = re.search(r"(X[456])", name)
        if gm:
            gen = gm.group(1)
        if "voice_char" in name:
            pm = re.search(r"VO_(PL\d+)_PG\d+_ID(\d+)", name)
            if pm:
                return f"{gen} V {pm.group(1)}-{pm.group(2)}"
            return name
        num_m = re.search(r"_(\d+)$", name)
        num = num_m.group(1) if num_m else "?"
        if "_NEW_" in name:
            return f"{gen} NEW-{num}"
        return f"{gen} STD-{num}"
    m = re.search(r"(PG\d+_ID\d+|ID\d+)", name)
    return m.group(1) if m else name


data = []
for group, title, color, pattern in SOURCES:
    for p in sorted(glob.glob(pattern)):
        name = os.path.splitext(os.path.basename(p))[0]
        if name in ("BLANK", "ID01"):
            continue
        try:
            w = wave.open(p, "rb")
        except Exception:
            continue
        dur = w.getnframes() / w.getframerate()
        w.close()
        if dur < 0.03:
            continue
        # 预览服务器只映射 HTML 所在目录，跨目录 ../ 音频会 404。
        # 把所有 wav 硬链接/复制到 OUTDIR/clips/ 下，用同目录相对路径。
        clips_dir = os.path.join(OUTDIR, "clips")
        os.makedirs(clips_dir, exist_ok=True)
        local = os.path.join(clips_dir, f"{group}__{os.path.basename(p)}")
        if not os.path.exists(local):
            try:
                os.link(p, local)          # 同盘硬链接，不占空间
            except OSError:
                shutil.copyfile(p, local)
        rel = "clips/" + os.path.basename(local)
        # src 用原始分组路径，便于导出后脚本精确还原素材
        src = f"{group}/{os.path.basename(p)}"
        data.append({
            "code": code_of(name, group),
            "name": name,
            "group": group,
            "gtitle": title,
            "color": color,
            "wav": rel,      # 网页播放用（同目录 clips/）
            "src": src,      # 导出配置用（原始来源）
            "dur": round(dur, 3),
            "env": envelope(p),
        })

# 预填当前映射：group|code -> 索引
lookup = {}
for i, d in enumerate(data):
    lookup.setdefault(f"{d['group']}|{d['code']}", i)
presets = {}
for key, label, cur in SLOTS:
    if cur and cur in lookup:
        presets[key] = lookup[cur]

DATA_JSON = json.dumps(data, ensure_ascii=False, separators=(",", ":"))
SLOTS_JSON = json.dumps(SLOTS, ensure_ascii=False, separators=(",", ":"))
PRESETS_JSON = json.dumps(presets, separators=(",", ":"))

HTML = r"""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>X6 音效分配器</title>
<style>
*{box-sizing:border-box}
body{background:#121316;color:#e8eaef;font:14px/1.5 "Segoe UI","Microsoft YaHei",sans-serif;margin:0;padding:0 20px 60px}
h1{font-size:20px;margin:16px 0 2px;color:#fff}
.sub{color:#8b93a1;font-size:12px;margin-bottom:12px}
.slots{display:grid;grid-template-columns:repeat(auto-fill,minmax(230px,1fr));gap:8px;margin:12px 0}
.slot{background:#1a1c21;border:1px solid #2c3038;border-radius:8px;padding:9px 11px}
.slot.assigning{border-color:#e05a4b;box-shadow:0 0 0 1px #e05a4b}
.slot .lab{color:#9aa2b1;font-size:12px}
.slot .val{font:600 14px Consolas,monospace;color:#ffd479;margin:3px 0;min-height:20px}
.slot .val.empty{color:#5b6472;font-weight:400}
.slot button{background:#2b2f37;color:#cfd6e2;border:1px solid #414752;border-radius:5px;
 padding:3px 10px;cursor:pointer;font-size:11px}
.slot button:hover{background:#373c46}
.assignbar{position:sticky;top:0;z-index:30;background:#3a1d1d;border:1px solid #6b3030;border-radius:8px;
 padding:9px 14px;margin:8px 0;color:#ffb0a0;display:none}
.assignbar.on{display:block}
.actions{display:flex;gap:10px;align-items:center;margin:8px 0;flex-wrap:wrap}
button{background:#2b2f37;color:#e8eaef;border:1px solid #414752;border-radius:7px;padding:7px 14px;cursor:pointer;font-size:13px}
button:hover{background:#373c46;border-color:#5b6472}
button.primary{background:#2f6fdb;border-color:#4b8bf0;color:#fff;font-weight:600}
.bar{position:sticky;top:0;z-index:20;background:#1b1d22;border:1px solid #2c3038;border-radius:10px;
 padding:10px 14px;display:flex;gap:10px;align-items:center;flex-wrap:wrap;box-shadow:0 6px 24px rgba(0,0,0,.5)}
.sep{width:1px;height:24px;background:#3a404a;margin:0 2px}
label{color:#9aa2b1;font-size:12px;display:flex;align-items:center;gap:6px}
input[type=range]{width:110px}
.msg{color:#8ef0a8;font-size:12px}
#out{width:100%;height:150px;background:#0e1014;border:1px solid #2c3038;border-radius:6px;
 color:#a8d8a8;font:12px Consolas,monospace;padding:8px;margin-top:8px;display:none}
table{border-collapse:collapse;width:100%;font-size:13px}
th,td{padding:5px 9px;border-bottom:1px solid #262a31;text-align:left;vertical-align:middle}
th{color:#888;font-weight:500;position:sticky;top:0;background:#121316;z-index:10}
tr{cursor:pointer} tr:hover{background:#1b1e24} tr.sel{background:#253247;outline:1px solid #4b8bf0}
.code{font-family:Consolas,monospace;color:#8fd3ff;white-space:nowrap}
.dur{color:#8b93a1;width:52px;font-variant-numeric:tabular-nums}
.grp{width:70px;font-size:12px}
.mini{display:flex;gap:1px;height:18px;align-items:flex-end;width:150px}
.mini i{flex:1;background:#4a7fd0;border-radius:1px 1px 0 0;min-height:1px}
.hint{color:#7b8493;font-size:12px;margin:8px 0}
kbd{background:#2b2f37;border:1px solid #454b56;border-bottom-width:2px;border-radius:4px;padding:1px 6px;font-size:11px;color:#cfd6e2}
</style></head><body>
<h1>X6 音效分配器</h1>
<div class="sub">给每个动作指定音效：点动作的「指定」→ 在下方列表点一个音效（会试听并分配）。全部选好后点「导出配置」，把结果贴给我，我按配置生成 raw 并改代码。</div>

<div class="assignbar" id="assignbar">分配模式：现在点击下方列表里的任意音效，分配给 <b id="assignName"></b> （按 Esc 取消）</div>

<div class="slots" id="slots"></div>

<div class="actions">
 <button class="primary" id="export">导出配置</button>
 <button id="copy">复制</button>
 <span class="msg" id="msg"></span>
</div>
<textarea id="out" readonly></textarea>

<div class="bar">
 <button id="toggle">▶ 连播</button>
 <button id="prev">◀</button><button id="next">▶</button>
 <div class="sep"></div>
 <label>间隔 <input id="gap" type="range" min="0" max="1000" value="250"></label>
 <span id="gapv" class="dur">250ms</span>
 <div class="sep"></div>
 <label><input id="filter" type="text" placeholder="筛选编号/名称" style="width:150px;background:#101216;color:#e8eaef;border:1px solid #3a404a;border-radius:4px;padding:4px 8px"></label>
 <div style="flex:1;text-align:right;color:#9aa2b1;font-size:12px" id="counter">0</div>
</div>

<table><thead><tr><th style="width:150px">编号</th><th>波形</th><th class="dur">时长</th><th class="grp">组</th><th>用途(已分配动作)</th></tr></thead>
<tbody id="tb"></tbody></table>
<p class="hint">连播：点「▶ 连播」自动依次播放；听到合适的在分配模式下点它即可。当前预填的是已生效映射。</p>

<script>
const DATA=__DATA__;
const SLOTS=__SLOTS__;
const PRESETS=__PRESETS__;
const state=Object.assign({},PRESETS);
let assigning=null,idx=0,playing=false,gap=250,view=DATA.slice();
const audio=new Audio(); const $=id=>document.getElementById(id);
const slotName=k=>{const s=SLOTS.find(x=>x[0]===k);return s?s[1]:k;};
const usedBy=i=>SLOTS.filter(s=>state[s[0]]===i).map(s=>s[1]).join(', ');

function miniBars(env){const step=env.length/40;let s='';for(let k=0;k<40;k++){const v=env[Math.floor(k*step)]||0;s+='<i style="height:'+Math.max(2,Math.round(v*18))+'px"></i>';}return s;}

function renderSlots(){
 const box=$('slots');box.innerHTML='';
 SLOTS.forEach((s,i)=>{
  const key=s[0],label=s[1],vi=state[key];
  const val=(vi!==undefined&&DATA[vi])?DATA[vi].code:'';
  const d=document.createElement('div');d.className='slot'+(assigning===key?' assigning':'');
  d.innerHTML='<div class="lab">'+label+'</div><div class="val'+(val?'':' empty')+'">'+(val||'（未指定）')+'</div>'
   +'<button data-k="'+key+'">指定</button>';
  d.querySelector('button').onclick=()=>beginAssign(key);
  box.appendChild(d);
 });
 if(assigning){$('assignbar').classList.add('on');$('assignName').textContent=slotName(assigning);}
 else $('assignbar').classList.remove('on');
}

function beginAssign(key){assigning=key;renderSlots();renderRows();}
function assignClip(i){
 if(!assigning){return;}
 state[assigning]=i;
 const nm=slotName(assigning); assigning=null;
 $('msg').textContent='已为 '+nm+' 指定 '+DATA[i].code;
 renderSlots();renderRows();
}

function buildView(){
 const q=$('filter').value.trim().toLowerCase();
 view=q?DATA.map((d,i)=>({d,i})).filter(o=>o.d.code.toLowerCase().includes(q)||o.d.name.toLowerCase().includes(q)).map(o=>o.i):DATA.map((d,i)=>i);
 idx=0;
}

function renderRows(){
 const tb=$('tb');tb.innerHTML='';
 view.forEach(vi=>{
  const it=DATA[vi];const tr=document.createElement('tr');tr.id='row'+vi;
  if(state&&Object.values(state).includes(vi))tr.style.background='#1c2a20';
  const used=usedBy(vi);
  tr.innerHTML='<td class="code">'+it.code+'</td><td><span class="mini">'+miniBars(it.env)+'</span></td>'
   +'<td class="dur">'+it.dur.toFixed(2)+'s</td>'
   +'<td class="grp" style="color:'+it.color+'">'+it.group+'</td>'
   +'<td>'+(used?'<span style="color:#8ef0a8">'+used+'</span>':'')+'</td>';
  tr.onclick=()=>{assignClip(vi);playAt(vi);};
  tb.appendChild(tr);
 });
 $('counter').textContent=view.length+' 个';
}

function playAt(i){
 if(view.length===0)return;
 const pos=view.indexOf(i); if(pos<0)return;
 idx=pos; const it=DATA[i];
 audio.src=it.wav;audio.currentTime=0;audio.play().catch(()=>{});
 document.querySelectorAll('tr.sel').forEach(e=>e.classList.remove('sel'));
 const row=$('row'+i);if(row){row.classList.add('sel');row.scrollIntoView({block:'nearest'});}
 if(!playing)$('toggle').textContent='▶ 连播';
}
audio.onended=()=>{if(playing)setTimeout(()=>{if(playing)playAt(view[(idx+1)%view.length]);},gap);};
function toggle(){playing=!playing;$('toggle').textContent=playing?'⏸ 暂停':'▶ 连播';if(playing)playAt(view[idx]);else audio.pause();}
$('toggle').onclick=toggle;
$('prev').onclick=()=>playAt(view[(idx-1+view.length)%view.length]);
$('next').onclick=()=>playAt(view[(idx+1)%view.length]);
$('gap').oninput=e=>{gap=+e.target.value;$('gapv').textContent=gap+'ms';};
$('filter').oninput=()=>{buildView();renderRows();};

function exportCfg(){
 const lines=[];const cfg={};
 SLOTS.forEach(s=>{
  const vi=state[s[0]];
  if(vi!==undefined&&DATA[vi]){
   const d=DATA[vi];
   cfg[s[0]]={src:d.src,group:d.group,code:d.code};
   lines.push(s[0]+' = '+d.group+'|'+d.code+'  ('+d.src+')');
  }else{lines.push(s[0]+' = (未指定)');}
 });
 const text='=== 可读 ===\n'+lines.join('\n')+'\n\n=== JSON ===\n'+JSON.stringify(cfg,null,2);
 $('out').value=text;$('out').style.display='block';$('msg').textContent='已导出，请复制贴给我';
}
$('export').onclick=exportCfg;
$('copy').onclick=()=>{if(!$('out').value)exportCfg();navigator.clipboard?navigator.clipboard.writeText($('out').value).then(()=>{$('msg').textContent='已复制';}):$('msg').textContent='请手动复制';};
document.onkeydown=e=>{if(e.target.tagName==='INPUT'||e.target.tagName==='TEXTAREA')return;
 if(e.code==='Escape'){assigning=null;renderSlots();}
 else if(e.code==='Space'){e.preventDefault();toggle();}
 else if(e.code==='ArrowRight'){e.preventDefault();playAt(view[(idx+1)%view.length]);}
 else if(e.code==='ArrowLeft'){e.preventDefault();playAt(view[(idx-1+view.length)%view.length]);}};

buildView();renderSlots();renderRows();
</script></body></html>
"""

HTML = (HTML.replace("__DATA__", DATA_JSON)
             .replace("__SLOTS__", SLOTS_JSON)
             .replace("__PRESETS__", PRESETS_JSON))
with open(OUT, "w", encoding="utf-8") as f:
    f.write(HTML)
print("saved", OUT, "clips", len(data), "presets", presets)
