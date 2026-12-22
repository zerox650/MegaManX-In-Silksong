"""生成「Zero 跳跃人声」候选对照试听页（精简版）。

背景：挥剑人声已实听锁定 zero_01_01（组01）。跳跃人声需从剩余候选里确认。
候选按 X6 voice 命名规律排序：02/06 组最可能是跳跃/落地类短喊。
素材同目录 _diag/x6_zero_voice/*.wav（ADPCM→PCM），硬链接到本目录保证预览服务器可访问。
用法: python tools/build_jump_voice_pick.py
输出: _diag/zero_jump_pick/index.html
"""
import os, glob, wave, json, shutil
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "_diag", "x6_zero_voice")
OUTD = os.path.join(ROOT, "_diag", "zero_jump_pick")
CLIPS = os.path.join(OUTD, "clips")
os.makedirs(CLIPS, exist_ok=True)

# 顺序：参照(挥剑已确认) + 候选。02/06 组优先，其余压后。
ORDER = [
    "zero_01_01",  # 参照：已确认挥剑
    "zero_02_01", "zero_06-02", "zero_06_04",  # 跳跃高概率候选
    "zero_01_02", "zero_01_03", "zero_01_04",  # 挥剑组其它变体（排除用）
    "zero_03_02", "zero_03_03", "zero_03_04",  # 冲刺组
    "zero_04_01", "zero_05c_01", "zero_07_01",  # 特殊
]


def envelope(path, n=80):
    w = wave.open(path, "rb")
    a = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(float) / 32768.0
    w.close()
    if len(a) == 0:
        return [0.0] * n
    idx = np.linspace(0, len(a) - 1, n).astype(int)
    segs = np.array_split(a, n)
    return [round(float(np.max(np.abs(s))) if len(s) else 0.0, 3) for s in segs]


data = []
for name in ORDER:
    src = os.path.join(SRC, name + ".wav")
    if not os.path.exists(src):
        continue
    w = wave.open(src, "rb")
    dur = w.getnframes() / w.getframerate()
    w.close()
    dst = os.path.join(CLIPS, name + ".wav")
    if not os.path.exists(dst):
        try:
            os.link(src, dst)
        except OSError:
            shutil.copyfile(src, dst)
    role = "参照(挥剑已确认)" if name == "zero_01_01" else (
        "跳跃候选" if name in ("zero_02_01", "zero_06-02", "zero_06_04") else "其它")
    data.append({"name": name, "wav": "clips/" + name + ".wav",
                 "dur": round(dur, 3), "env": envelope(src), "role": role})

html = r"""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>Zero 跳跃人声候选对照</title>
<style>
body{background:#f5f5f7;color:#1d1d1f;font:14px/1.5 -apple-system,"Segoe UI",sans-serif;margin:0;padding:20px 26px}
h1{font-size:20px;margin:0 0 6px}.sub{color:#6e6e73;margin-bottom:14px;font-size:13px}
.bar{position:sticky;top:0;background:#f5f5f7;padding:10px 0;border-bottom:1px solid #d2d2d7;z-index:5;margin-bottom:10px}
button{font:13px inherit;padding:7px 14px;border:1px solid #d2d2d7;background:#fff;border-radius:7px;cursor:pointer;margin-right:6px}
button:hover{background:#ebebe f}button.primary{background:#0071e3;color:#fff;border-color:#0071e3}
.row{display:flex;align-items:center;gap:12px;background:#fff;border:1px solid #e5e5ea;border-radius:9px;padding:9px 13px;margin-bottom:7px}
.row.cur{border-color:#0071e3;box-shadow:0 0 0 2px rgba(0,113,227,.18)}
.no{width:26px;color:#8e8e93;font-variant-numeric:tabular-nums;text-align:right}
.nm{width:110px;font-weight:600;font-family:ui-monospace,monospace}
.role{width:110px;font-size:12px;color:#6e6e73}
.role.ref{color:#0071e3;font-weight:600}.role.cand{color:#c2410c;font-weight:600}
.wave{flex:1;height:30px;display:flex;align-items:center;gap:1px;cursor:pointer}
.wave i{flex:1;background:#8e8e93;border-radius:1px;min-height:2px}
.dur{width:48px;text-align:right;color:#6e6e73;font-variant-numeric:tabular-nums}
.pick{margin-left:6px;font-size:12px;color:#c2410c;font-weight:700;min-width:56px}
.tip{background:#fffbe6;border:1px solid #ffe58f;border-radius:8px;padding:10px 13px;margin:12px 0;font-size:13px}
.out{background:#fff;border:1px solid #d2d2d7;border-radius:8px;padding:10px 13px;font:12px ui-monospace,monospace;white-space:pre-wrap;margin-top:10px}
</style></head><body>
<h1>Zero 跳跃人声候选对照</h1>
<div class="sub">第 1 行是已确认的挥剑人声（参照）。请听第 2~4 行，哪句是跳跃时喊的，点该行右侧「选它为跳跃」。</div>
<div class="bar">
<button class="primary" id="playall">▶ 连播全部</button>
<button id="stop">■ 停止</button>
<span style="color:#6e6e73;margin-left:10px">空格=播放/暂停　↑↓=切换　数字键=直接选</span>
</div>
<div class="tip">提示：跳跃人声通常是短促上扬的「喝/嘿」；挥剑组(zero_01_*)偏短促干脆。02/06 组最可能是跳跃/落地类。</div>
<div id="list"></div>
<div class="out" id="out">选择结果：尚未选择</div>
<script>
const DATA=__DATA__;
let cur=-1, picked=null, audio=null;
const list=document.getElementById('list'), out=document.getElementById('out');
DATA.forEach((d,i)=>{
  const r=document.createElement('div'); r.className='row'; r.id='r'+i;
  const roleCls=d.role==='参照(挥剑已确认)'?'ref':(d.role==='跳跃候选'?'cand':'');
  r.innerHTML=`<span class="no">${i+1}</span><span class="nm">${d.name}</span>`+
    `<span class="role ${roleCls}">${d.role}</span>`+
    `<span class="wave">${d.env.map(v=>`<i style="height:${Math.max(2,v*28)}px"></i>`).join('')}</span>`+
    `<span class="dur">${d.dur.toFixed(2)}s</span>`+
    (i>0&&i<=3?`<button class="pick" onclick="pick(${i})">选它为跳跃</button>`:`<span class="pick"></span>`);
  r.querySelector('.wave').onclick=()=>play(i);
  list.appendChild(r);
});
function play(i){
  if(audio){audio.pause();}
  cur=i; document.querySelectorAll('.row').forEach((e,j)=>e.classList.toggle('cur',j===i));
  audio=new Audio(DATA[i].wav); audio.volume=0.9; audio.play();
  audio.onended=()=>{ if(cur===i && seq){ i++; if(i<DATA.length) play(i); else seq=false; } };
}
let seq=false;
document.getElementById('playall').onclick=()=>{seq=true;play(0);};
document.getElementById('stop').onclick=()=>{seq=false;if(audio)audio.pause();};
function pick(i){
  picked=DATA[i].name;
  out.textContent='选择结果：跳跃人声 = '+picked+'（把这行文字贴给我即可）';
  document.querySelectorAll('.pick').forEach((e,j)=>e.textContent = j===i?'✓已选':(j>0&&j<=3?'选它为跳跃':''));
}
document.addEventListener('keydown',e=>{
  if(e.code==='Space'){e.preventDefault(); if(audio&&!seq){ if(audio.paused)audio.play(); else audio.pause(); } else {seq=true;play(cur<0?0:cur);} }
  else if(e.code==='ArrowDown'){e.preventDefault();play(Math.min(DATA.length-1,cur+1));seq=false;}
  else if(e.code==='ArrowUp'){e.preventDefault();play(Math.max(0,cur-1));seq=false;}
  else if(/^[1-9]$/.test(e.key)){const i=+e.key-1; if(i<DATA.length){ if(i>0&&i<=3)pick(i); else play(i); }}
});
</script></body></html>"""

html = html.replace("__DATA__", json.dumps(data, ensure_ascii=False))
outp = os.path.join(OUTD, "index.html")
open(outp, "w", encoding="utf-8").write(html)
print("生成", outp, "共", len(data), "条")
