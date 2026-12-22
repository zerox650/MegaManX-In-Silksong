"""生成 Zero 冲刺斩素材工作台页面。

素材：
  assets/baked/zero/Attacks/spr_pla_Zero_dash_slash.png          身体层 107x107 x 4列2行（0..6）
  assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_dash_slash.png 剑光层 131x130 x 3列3行（游戏当前 0..6，X5 候选 0..7）

页面功能：
  - 逐帧放大查看 + 每帧内容像素统计，标出"未完成"的残缺帧
  - 身体+剑光按游戏真实参数合成（pivot=(0.4439,0.4112)、overlay=(19,-7)、sprite offset y=-2）
  - 判定盒叠加（X6 源码 Dash_slash hitPositions/hitExtents 逐帧）
  - 手绘/橡皮/吸管编辑剑光层，导出 393x390 图集 PNG（直接覆盖原文件即可生效）
  - 载入自定义图集 PNG 预览

用法: python tools/build_dash_slash_editor.py
输出: _diag/dash_slash_editor/index.html + 两张源图 copy
"""
import os, shutil, json
from pathlib import Path
from PIL import Image
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
BODY = ROOT / "assets/baked/zero/Attacks/spr_pla_Zero_dash_slash.png"
SABER = ROOT / "assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_dash_slash.png"
OUT = ROOT / "_diag/dash_slash_editor"
OUT.mkdir(parents=True, exist_ok=True)
shutil.copy(BODY, OUT / "body.png")
shutil.copy(SABER, OUT / "saber.png")

# X6 原版冲刺斩（ROCK_X6.DAT → X6_Zero.png row32, y2048..2112）已由
# tools/extract_x6_dash_slash.py 分离成同规格两层，供「原版」按钮一键对比。
X6_BODY = OUT / "body_x6.png"
X6_SABER = OUT / "saber_x6.png"
if not X6_BODY.exists() or not X6_SABER.exists():
    print("WARN: x6 original layers missing, run tools/extract_x6_dash_slash.py first")

BFW = BFH = 107
SFW, SFH = 131, 130
BODY_FRAMES = 7   # 身体 0..6
SABER_FRAMES = 8  # X5 Air Slash 完整 8 帧（游戏当前只播 7 帧，部署时再改）
# 剑光帧 0..7 对应的身体帧：帧 0 对应身体帧 1（身体帧 0 不参与），
# 身体末帧 6 重复两次补齐第 8 帧。
BODY_FOR_SABER = [1, 2, 3, 4, 5, 6, 6, 6]
assert len(BODY_FOR_SABER) == SABER_FRAMES
BODY_PIVOT = [0.443925, 0.411215]   # 游戏固定 pivot（第一帧脚底）

# 每帧脚底（逐帧 107 网格内 y，从上往下取最后一个不透明行）
# 注意：Unity Sprite.pivot.y 是从「底部」算的，页面里不能直接用 pivot.y 当距顶部像素，
# 否则身体整体画高约 19px（用户反馈"合成动画光剑和人物偏了"）。改用每帧真实脚底对齐。
body_im = Image.open(BODY).convert("RGBA")
ba = np.array(body_im)
def feet_of(path, fw, fh, n):
    a = np.array(Image.open(path).convert("RGBA"))
    out = []
    for i in range(n):
        c, r = i % 4, i // 4
        cell = a[r*fh:(r+1)*fh, c*fw:(c+1)*fw, 3]
        ys, xs = np.where(cell > 20)
        out.append(int(ys.max()) if len(ys) else fh - 1)
    return out

body_foot = feet_of(BODY, BFW, BFH, BODY_FRAMES)
# X6 原版层的每帧脚底（从实际生成的图算，pad 后的真实行号）
x6_body_foot = feet_of(X6_BODY, BFW, BFH, BODY_FRAMES) if X6_BODY.exists() else body_foot

# 每帧内容像素数（标记未完成）
def pix_stats(path, fw, fh, n):
    a = np.array(Image.open(path).convert("RGBA"))
    cols = a.shape[1] // fw
    out = []
    for i in range(n):
        c, r = i % cols, i // cols
        cell = a[r*fh:(r+1)*fh, c*fw:(c+1)*fw, 3]
        out.append(int((cell > 20).sum()))
    return out

body_px = pix_stats(BODY, BFW, BFH, BODY_FRAMES)
saber_px = pix_stats(SABER, SFW, SFH, SABER_FRAMES)
x6_body_px = pix_stats(X6_BODY, BFW, BFH, BODY_FRAMES) if X6_BODY.exists() else body_px
x6_saber_px = pix_stats(X6_SABER, SFW, SFH, SABER_FRAMES) if X6_SABER.exists() else saber_px

# X6 源码 Dash_slash 判定（X6Data.generated.cs:230）
# hitPositions / hitExtents 是 Godot 34x46 坐标（px），渲染 pivot 换算见页面 JS
HITS = [
    dict(t=0.055556, pos=[16.75, -21.75], ext=[15.25, 14.75]),
    dict(t=0.083333, pos=[37.0, -13.5],   ext=[19.0, 23.5]),
    dict(t=0.111111, pos=[44.5, 1.75],    ext=[20.5, 23.75]),
    dict(t=0.138889, pos=[45.0, 13.25],   ext=[20.0, 12.25]),
]
# clip length 0.333333, bodyFrames 0..6 等分 7 帧
CLIP_LEN = 0.333333

# ===== 用户 2026-12-02 在工作台逐帧调好的最终参数（导出自 dash_slash_tune.json）=====
# 备份：_diag/dash_slash_editor/tune/dash_slash_tune_user_final.json
# 逐帧剑光偏移（帧内 131x130 像素，dx右/dy下），导出时烘焙进图集。
FRAME_OFFSETS = [[-12, 9], [-18, 0], [3, 4], [18, 4], [14, 6], [-31, 17], [-33, 7], [-33, 4]]
# 逐帧旋转角（度，顺时针为正）
FRAME_ROTATIONS = [0, -14, 3, -1, -23, 0, 0, 0]
# 遮挡标记（true=剑光画在身体下层）：用户把前 3 帧设为被身体挡住
FRAME_BEHIND = [True, True, True, False, False, False, False, False]

DATA = dict(
    bodyFW=BFW, bodyFH=BFH, saberFW=SFW, saberFH=SFH,
    bodyFrames=BODY_FRAMES, saberFrames=SABER_FRAMES,
    bodyMap=BODY_FOR_SABER,
    bodyPivot=BODY_PIVOT, bodyFoot=body_foot,
    bodyPx=body_px, saberPx=saber_px,
    x6BodyFoot=x6_body_foot, x6BodyPx=x6_body_px, x6SaberPx=x6_saber_px,
    hits=HITS, clipLen=CLIP_LEN, frameOffsets=FRAME_OFFSETS,
    frameRotations=FRAME_ROTATIONS, frameBehind=FRAME_BEHIND,
)

HTML = r"""<!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8">
<title>Zero 冲刺斩 · 素材工作台</title>
<style>
*{box-sizing:border-box}
body{background:#f5f5f7;color:#1d1d1f;font:14px/1.55 -apple-system,"Segoe UI","Microsoft YaHei",sans-serif;margin:0;padding:18px 24px 60px}
h1{font-size:20px;margin:0 0 4px}h2{font-size:15px;margin:0 0 10px}
.sub{color:#6e6e73;font-size:12px;margin-bottom:12px}
.card{background:#fff;border:1px solid #e5e5ea;border-radius:10px;padding:14px 16px;margin-bottom:14px}
.row{display:flex;gap:14px;flex-wrap:wrap;align-items:flex-start}
button{font:13px inherit;padding:6px 12px;border:1px solid #d2d2d7;background:#fff;border-radius:7px;cursor:pointer;margin:0 5px 5px 0}
button:hover{background:#f2f2f7}button.primary{background:#0071e3;color:#fff;border-color:#0071e3}
button.on{background:#ff3b30;color:#fff;border-color:#ff3b30}
label{font-size:12px;color:#6e6e73;display:inline-flex;align-items:center;gap:5px;margin-right:12px}
input[type=range]{width:110px}input[type=number]{width:56px}
.note{background:#fffbe6;border:1px solid #ffe58f;border-radius:8px;padding:9px 12px;font-size:12px;margin:8px 0}
.bad{color:#c2410c;font-weight:700}.ok{color:#1a7f37;font-weight:700}
table{border-collapse:collapse;width:100%;font-size:12px}
th,td{border:1px solid #e5e5ea;padding:5px 8px;text-align:center}
th{background:#f2f2f7;font-weight:600}
canvas{image-rendering:pixelated;background:#2b2b30;border-radius:8px}
.frame{display:inline-block;text-align:center;margin:0 10px 12px 0;vertical-align:top}
.frame canvas{display:block;background:#3a3a40;border:1px solid #d2d2d7}
.frame .cap{font-size:11px;color:#6e6e73;margin-top:3px}
.frame.sel canvas{border:2px solid #ff3b30;box-shadow:0 0 0 2px #ff3b30 inset}
.frame.sel .cap{color:#c2410c;font-weight:700}
#editWrap{display:none}
#penCv{background:#1c1c1e;border:1px solid #d2d2d7;cursor:crosshair}
.tools{display:flex;gap:6px;align-items:center;flex-wrap:wrap;margin-bottom:8px}
.out{font:12px ui-monospace,Consolas,monospace;background:#f2f2f7;border-radius:6px;padding:8px 10px;margin-top:8px;white-space:pre-wrap}
.small{font-size:11px;color:#8e8e93}
</style></head><body>
<h1>Zero 冲刺斩 · 素材工作台</h1>
<div class="sub">身体层 107×107×7 帧 ｜ 剑光层 131×130×8 帧 ｜ 剑光帧 0→身体帧 1，身体末帧重复 2 次补齐第 8 帧；剑光前两帧画在身体下层。页面预览参数与游戏渲染 1:1，导出的 PNG 直接覆盖原路径即可进游戏。</div>

<div class="card">
<h2>① 当前素材逐帧（放大 3×，标出未完成帧）</h2>
<div class="note">剑光层残缺帧：内容像素 &lt; 200 的基本是没画完（第 0/1/2/5/6 帧）。第 3/4 帧虽然像素多，但形状散、没有连贯弧线，也需要重画。</div>
<div class="row">
<div><b>身体层</b><div id="bodyFrames" style="margin-top:6px"></div></div>
<div style="border-left:1px solid #e5e5ea;padding-left:14px"><b>剑光层</b><div id="saberFrames" style="margin-top:6px"></div></div>
</div>
</div>

<div class="card">
<h2>② 合成动画（与游戏一致）</h2>
<div class="tools">
<button class="primary" id="play">▶ 播放</button>
<button id="prev">◀ 上一帧</button><button id="next">下一帧 ▶</button>
<label>速度 <input type="range" id="speed" min="0.25" max="2" step="0.05" value="0.5"></label>
<label><input type="checkbox" id="showHit" checked> 显示判定盒</label>
<label><input type="checkbox" id="mirror"> 镜像(朝左)</label>
<span class="small" id="frameInfo"></span>
</div>
<div class="tools" style="background:#fff8e1;border:1px solid #ffe082;border-radius:8px;padding:8px 10px">
<b style="color:#a05a00">逐帧剑光微调</b>
<span class="small">每帧独立，先选帧再拖；X/Y 正值 = 右/下，角度正值 = 顺时针。</span>
<label>当前帧剑光 X <input type="range" id="foX" min="-60" max="60" step="1" value="0" style="width:150px"> <input type="number" id="foXn" value="0" step="1"></label>
<label>当前帧剑光 Y <input type="range" id="foY" min="-60" max="60" step="1" value="0" style="width:150px"> <input type="number" id="foYn" value="0" step="1"></label>
<label>旋转角(°) <input type="range" id="frAng" min="-180" max="180" step="1" value="0" style="width:150px"> <input type="number" id="frAngn" value="0" step="1"></label>
<label><input type="checkbox" id="frBehind"> 置于身体后（前两帧默认勾选）</label>
<button id="foReset">重置本帧</button>
<button id="foResetAll">全部归零</button>
<button id="foInit">载入质心对齐初值</button>
<span class="small" id="foStatus"></span>
</div>
<div class="row"><canvas id="preview" width="840" height="460"></canvas>
<div style="font-size:12px;color:#6e6e73;max-width:240px">
<b>对齐参数（游戏原值）</b><br>
身体 pivot = (0.4439, 0.4112)<br>
剑光 overlay = (19, -7)<br>
AnimatedSprite offset.y = -2<br>
判定盒 = X6 源码逐帧 pos/ext<br>
<hr style="border:0;border-top:1px solid #e5e5ea">
红框=判定盒；青点=判定中心；身体帧脚底固定在基线。逐帧 X/Y/旋转会<b>烘焙进导出的剑光图集</b>（覆盖游戏文件后重编译生效）；「置于身体后」只影响预览，游戏里还需要改 SpriteRenderer 层级。剑光 8 帧 ↔ 身体帧 [1,2,3,4,5,6,6,6]，上方缩略图红框为当前对应帧。
</div></div>
</div>

<div class="card">
<h2>③ 判定盒逐帧数据（改攻击距离前先看这里）</h2>
<div class="sub" style="margin:0 0 8px">冲刺斩 X6 原版：最远判定中心 X=45px、半宽 20px → 最远触及约 65px。提高距离就是放大下面这些 pos/ext 或设 meleeHitboxScale。</div>
<table id="hitTable"></table>
</div>

<div class="card">
<h2>④ 编辑剑光层（画完导出，直接覆盖原文件）</h2>
<div class="tools">
<button id="openEdit">打开编辑器</button>
<span class="small">选中帧 → 画布放大 4× 手绘。笔刷画浅绿 #6ee7a8（游戏里是绿色光弧）。</span>
</div>
<div id="editWrap">
<div class="tools">
<label>帧 <select id="editFrame"></select></label>
<button id="toolPen" class="primary">笔刷</button>
<button id="toolEraser">橡皮</button>
<button id="toolClear">清空本帧</button>
<label>粗细 <input type="range" id="brush" min="1" max="14" value="5"></label>
<button id="copyPrev">复制上一帧到第 N 帧</button>
<button id="applyEdit" class="primary">应用到预览</button>
</div>
<div class="row"><canvas id="penCv" width="524" height="520"></canvas>
<div><div class="small">左键画 / 右键擦。画的是剑光层完整 131×130 帧。<br>完成后点「应用到预览」，再点下方「导出剑光图集」。</div>
<div class="out" id="editInfo"></div></div></div>
</div>
</div>

<div class="card">
<h2>⑤ 导入 / 导出</h2>
<div class="tools">
<button id="loadUserBody" class="primary">载入你画好的身体（带细节，107x107）</button>
<button id="loadOrigBoth">载入 Code Red 原始素材（身体+剑光，未完成）</button>
<button id="loadOrigBody">仅载入原始身体(色块版)</button>
<button id="loadOrigSaber">仅载入原始剑光(2色)</button>
<button id="loadX6Both">载入 X6 原版（身体+剑光，参考）</button>
<button id="loadX6Body">仅载入 X6 原版身体</button>
<button id="loadX6Saber">仅载入 X6 原版剑光</button>
<button id="loadAirFlip" class="primary">载入 X5 剑光(完整8帧,左右翻转)</button>
<button id="loadAirNoFlip">X5 剑光(完整8帧,不翻转)</button>
<button id="loadGlow">载入光影增强版(候选)</button>
<button id="loadSaber">载入剑光图集 PNG</button>
<button id="loadBody">载入身体图集 PNG</button>
<button class="primary" id="saveSaber">导出剑光图集 PNG</button>
<button id="saveBody">导出身体图集 PNG</button>
<button class="primary" id="exportTune">导出参数 JSON（发给我）</button>
<button id="importTune">导入参数 JSON</button>
<button class="primary" id="showTune">显示参数文本（复制发我）</button>
<input type="file" id="tuneFile" accept=".json,application/json" style="display:none">
</div>
<div id="tuneTextView" style="display:none;margin:10px 0;padding:10px;border:1px solid #d5d5da;border-radius:8px;background:#fff">
<div style="font-size:12px;color:#a05a00;font-weight:700;margin-bottom:6px">当前参数 JSON —— 点击下方文本框，Ctrl+A 全选、Ctrl+C 复制，贴给我（不用下载文件）：</div>
<textarea id="tuneText" readonly style="width:100%;height:230px;font-family:Consolas,Monaco,monospace;font-size:12px;line-height:1.4;box-sizing:border-box;border:1px solid #e5e5ea;border-radius:6px;padding:8px;resize:vertical"></textarea>
</div>
<div class="note">「载入你画好的身体」= 你在 <code>view_body_clean-1.png</code> 上补完细节后，按 5x 网格无损还原的 107x107 图集（已部署到游戏）。<br>
「载入 Code Red 原始素材」= 未精绘的 16 色身体色块 + 2 色实心剑光，从这里开始自己画。<br>
「载入 X5 剑光」= 从 X5 原版精灵表第 760 行右半段按原生浅蓝帧容器精确提取的**完整 8 帧**月牙（绿边+白芯都保留）：之前 7 帧版漏了最前面两个极小帧，且倒数第二帧被绿色窗口切断。提供「左右翻转」和「不翻转」两版对比。<b>候选，未部署到游戏。</b><br>
<b>每次改动会自动存到浏览器本地，刷新页面不会丢。</b>调完后<b>首选点「显示参数文本（复制发我）」</b>，在下方文本框 Ctrl+A / Ctrl+C 复制贴给我（嵌入预览会拦截 JSON 文件下载，所以直接贴文本最稳）。「导出参数 JSON」仅在本机浏览器直接打开本页时可用；「导入参数 JSON」用于恢复。<br>
身体帧 0 仍保留在图集里，只是不参与这 8 帧合成（剑光帧 0 对应身体帧 1）。<br>
干净放大图（无格子，描图用）：<code>original/view_body_clean.png</code>、<code>original/view_saber_clean.png</code>（5x 最近邻，透明底，与原图逐像素同源）。<br>
带坐标网格的只有这两张参考图，别拿它们当底图：<code>original/grid_body_original.png</code>、<code>original/grid_saber_original.png</code>。原始尺寸无放大无网格的图集是 <code>original/body_codered_original.png</code>、<code>original/saber_codered_original.png</code>。</div>
<div class="out" id="ioInfo">导出后覆盖到：<br>
剑光 → assets/baked/zero/Attacks/Saber/spr_pla_Zero_Saber_dash_slash.png<br>
身体 → assets/baked/zero/Attacks/spr_pla_Zero_dash_slash.png</div>
</div>

<script>
const D = __DATA__;
const BODY_SRC='body.png', SABER_SRC='saber.png';
const TUNE_KEY='zeroDashTune.v3';   // 参数自动保存（含图层来源，避免张冠李戴）
let bodySrc=BODY_SRC, saberSrc=SABER_SRC;
let bodyIsX6=false, saberIsX6=false;
let activeFoot=D.bodyFoot.slice();   // 当前身体层的逐帧脚底（载入 X6 层时同步切换）
let frameOffsets=Array.from({length:D.saberFrames},()=>[0,0]);  // 逐帧剑光偏移 [dx,dy]，导出时烘焙
let frameRotations=D.frameRotations.slice();     // 逐帧旋转角（度，顺时针为正），导出时烘焙
let frameBehind=D.frameBehind.slice();           // 逐帧遮挡：true=剑光画在身体下层（仅预览）
const FO_INIT=D.frameOffsets.map(o=>o.slice());  // X5 月牙质心对齐初值（载入 X5 剑光时自动套用）
const FA_INIT=D.frameRotations.slice();
const FB_INIT=D.frameBehind.slice();

// 参数序列化 / 自动保存 / 恢复
function currentTune(){
  return {v:3,bodySrc,saberSrc,bodyIsX6,saberIsX6,activeFoot:activeFoot.slice(),
    bodyMap:D.bodyMap.slice(),frameOffsets:frameOffsets.map(o=>o.slice()),
    frameRotations:frameRotations.slice(),frameBehind:frameBehind.slice()};
}
function saveState(){try{localStorage.setItem(TUNE_KEY,JSON.stringify(currentTune()));}catch(e){}}
function restoreState(){
  try{
    const j=JSON.parse(localStorage.getItem(TUNE_KEY)||'null');
    if(!j||j.v!==3)return false;
    if(Array.isArray(j.frameOffsets)&&j.frameOffsets.length===D.saberFrames)frameOffsets=j.frameOffsets.map(o=>o.slice());
    if(Array.isArray(j.frameRotations)&&j.frameRotations.length===D.saberFrames)frameRotations=j.frameRotations.slice();
    if(Array.isArray(j.frameBehind)&&j.frameBehind.length===D.saberFrames)frameBehind=j.frameBehind.slice();
    if(Array.isArray(j.activeFoot)&&j.activeFoot.length===D.bodyFrames)activeFoot=j.activeFoot.slice();
    if(typeof j.bodySrc==='string')bodySrc=j.bodySrc;
    if(typeof j.saberSrc==='string')saberSrc=j.saberSrc;
    bodyIsX6=!!j.bodyIsX6;saberIsX6=!!j.saberIsX6;
    return true;
  }catch(e){return false;}
}

// 图集状态（离屏 canvas）
const bodyAtlas=document.createElement('canvas'), saberAtlas=document.createElement('canvas');
const bctx=bodyAtlas.getContext('2d'), sctx=saberAtlas.getContext('2d');
function loadImg(src){return new Promise(r=>{const i=new Image();i.onload=()=>r(i);i.src=src;});}
function drawAtlas(ctx,img,fw,fh){ctx.clearRect(0,0,ctx.canvas.width,ctx.canvas.height);ctx.drawImage(img,0,0);}

function frameCanvas(atlas,fw,fh,idx,scale){
  const c=document.createElement('canvas');c.width=fw*scale;c.height=fh*scale;
  const x=c.getContext('2d');x.imageSmoothingEnabled=false;
  const col=Math.ceil(atlas.width/fw);const sx=(idx%col)*fw, sy=Math.floor(idx/col)*fh;
  x.drawImage(atlas,sx,sy,fw,fh,0,0,c.width,c.height);return c;
}

// 逐帧展示
function showFrames(elId,atlas,fw,fh,n,px){
  const wrap=document.getElementById(elId);wrap.innerHTML='';
  for(let i=0;i<n;i++){
    const d=document.createElement('div');d.className='frame';d.id=elId+'-'+i;
    const c=frameCanvas(atlas,fw,fh,i,3);d.appendChild(c);
    const bad=px[i]<200;
    const cap=document.createElement('div');cap.className='cap';
    cap.innerHTML=`帧 ${i} · ${px[i]}px ${bad?'<span class="bad">未完成</span>':'<span class="ok">OK</span>'}`;
    d.appendChild(cap);
    if(elId==='saberFrames'){c.style.cursor='pointer';c.onclick=()=>{document.getElementById('editFrame').value=i;openEdit();};}
    wrap.appendChild(d);
  }
}

// 合成预览（比例放大到画布）
const pv=document.getElementById('preview'), pctx=pv.getContext('2d');
const SCALE=4;             // 1 px -> 4 屏幕像素
const GROUND_Y=340;        // 脚底基线（屏幕 y）
const CENTER_X=420;        // 角色中心 x
function updateFrameSelection(idx,bi){
  document.querySelectorAll('.frame.sel').forEach(e=>e.classList.remove('sel'));
  const a=document.getElementById('bodyFrames-'+bi), b=document.getElementById('saberFrames-'+idx);
  if(a)a.classList.add('sel'); if(b)b.classList.add('sel');
}
function drawPreview(idx){
  pctx.clearRect(0,0,pv.width,pv.height);
  // 网格尺
  pctx.strokeStyle='#3a3a40';pctx.lineWidth=1;
  for(let x=0;x<pv.width;x+=40){pctx.beginPath();pctx.moveTo(x,0);pctx.lineTo(x,pv.height);pctx.stroke();}
  pctx.strokeStyle='#5a5a60';pctx.beginPath();pctx.moveTo(0,GROUND_Y);pctx.lineTo(pv.width,GROUND_Y);pctx.stroke();
  const mirror=document.getElementById('mirror').checked;
  const fdx=frameOffsets[idx][0], fdy=frameOffsets[idx][1];
  const rot=frameRotations[idx]||0;
  const bi=D.bodyMap[idx];   // 剑光帧 → 身体帧

  // 身体帧：脚底固定基线。游戏里 sprite pivot 锁定首帧脚底，故直接用每帧真实
  // 脚底行对齐 GROUND_Y —— 不能用 pivot.y（Unity 从纹理底部算的比例），否则画高。
  const bc=frameCanvas(bodyAtlas,D.bodyFW,D.bodyFH,bi,1);
  const bx=CENTER_X - D.bodyPivot[0]*D.bodyFW*SCALE;
  const by=GROUND_Y - activeFoot[bi]*SCALE;

  // 剑光层：centered pivot=(0.5,0.5)，overlay=(19,-7)，offset.y=-2，绕自身中心旋转。
  // 游戏: localPosition=(px.x*0.01, (23-(px.y+offsetY))*0.01) 世界单位，
  // 1 世界单位=100 Godot px → 距脚底 X=px.x px、Y=(23-px.y+2) px 向上。
  const sc=frameCanvas(saberAtlas,D.saberFW,D.saberFH,idx,1);
  const pxX=19+fdx, pxY=-7+fdy;
  const sabScreenY=GROUND_Y - (23-(pxY-2))*SCALE;
  const sabScreenX=CENTER_X + pxX*SCALE;
  const drawBody=()=>pctx.drawImage(bc,bx,by,D.bodyFW*SCALE,D.bodyFH*SCALE);
  const drawSaber=()=>{
    pctx.save();
    pctx.translate(sabScreenX,sabScreenY);
    if(rot)pctx.rotate(rot*Math.PI/180);
    pctx.drawImage(sc,-D.saberFW*SCALE/2,-D.saberFH*SCALE/2,D.saberFW*SCALE,D.saberFH*SCALE);
    pctx.restore();
  };
  pctx.save();
  if(mirror){pctx.translate(CENTER_X,0);pctx.scale(-1,1);pctx.translate(-CENTER_X,0);}
  pctx.imageSmoothingEnabled=false;
  if(frameBehind[idx]){drawSaber();drawBody();}else{drawBody();drawSaber();}
  pctx.restore();

  // 判定盒（取当前帧时间最近的关键帧）
  const t=D.clipLen*idx/(D.saberFrames-1);
  if(document.getElementById('showHit').checked){
    let best=D.hits[0];
    for(const h of D.hits) if(Math.abs(h.t-t)<Math.abs(best.t-t)) best=h;
    const cx=CENTER_X + (mirror?-1:1)*best.pos[0]*SCALE;
    // Godot 角色根节点=碰撞盒中心，脚底在中心下方 23px。
    // 判定中心 Godot y=pos[1]（向下为正）→ 距脚底上方 = 23 - pos[1] px。
    const cy=GROUND_Y - (23 - best.pos[1])*SCALE;
    const w=best.ext[0]*2*SCALE, h=best.ext[1]*2*SCALE;
    pctx.strokeStyle='#ff3b30';pctx.lineWidth=2;
    pctx.strokeRect(cx-w/2,cy-h/2,w,h);
    pctx.fillStyle='#00bcd4';pctx.beginPath();pctx.arc(cx,cy,4,0,Math.PI*2);pctx.fill();
    pctx.fillStyle='#fff';pctx.font='12px Consolas';
    pctx.fillText(`t=${t.toFixed(3)}  pos=(${best.pos[0]},${best.pos[1]})  ext=(${best.ext[0]},${best.ext[1]})`,12,20);
  }
  document.getElementById('frameInfo').textContent=`剑光帧 ${idx}/${D.saberFrames-1} · 身体帧 ${bi}/${D.bodyFrames-1}  t=${t.toFixed(3)}s`;
  updateFrameSelection(idx,bi);
}

// 判定表
(function(){
  const t=document.getElementById('hitTable');
  t.innerHTML='<tr><th>时刻 t</th><th>对应帧</th><th>中心 X</th><th>中心 Y</th><th>半宽 extX</th><th>半高 extY</th><th>最远触及 X</th></tr>'+
   D.hits.map(h=>{const f=Math.round(h.t/D.clipLen*(D.bodyFrames-1));
     return `<tr><td>${h.t.toFixed(4)}</td><td>${f}</td><td>${h.pos[0]}</td><td>${h.pos[1]}</td><td>${h.ext[0]}</td><td>${h.ext[1]}</td><td class="ok">${h.pos[0]+h.ext[0]}</td></tr>`;}).join('');
})();

// 编辑器
const pen=document.getElementById('penCv'), pctxE=pen.getContext('2d');
const EDIT_SCALE=4;
let editing=false, tool='pen', editIdx=0;
(function(){
  const sel=document.getElementById('editFrame');
  for(let i=0;i<D.saberFrames;i++){const o=document.createElement('option');o.value=i;o.textContent='帧 '+i;sel.appendChild(o);}
})();
function openEdit(){document.getElementById('editWrap').style.display='block';loadEditFrame();}
function loadEditFrame(){
  editIdx=+document.getElementById('editFrame').value;
  pctxE.clearRect(0,0,pen.width,pen.height);pctxE.imageSmoothingEnabled=false;
  const c=frameCanvas(saberAtlas,D.saberFW,D.saberFH,editIdx,1);
  pctxE.drawImage(c,0,0,pen.width,pen.height);
  document.getElementById('editInfo').textContent=`正在编辑剑光层帧 ${editIdx}（原 ${D.saberPx[editIdx]}px）`;
}
function penPos(e){const r=pen.getBoundingClientRect();
  return {x:Math.floor((e.clientX-r.left)/r.width*D.saberFW),y:Math.floor((e.clientY-r.top)/r.height*D.saberFH)};}
function paint(e,erase){
  if(!editing)return;const p=penPos(e);const sz=+document.getElementById('brush').value;
  const pxScale=pen.width/D.saberFW;
  sctx.save();
  sctx.globalCompositeOperation=erase?'destination-out':'source-over';
  sctx.fillStyle=erase?'#000':'#6ee7a8';
  const sx=(editIdx%3)*D.saberFW,sy=Math.floor(editIdx/3)*D.saberFH;
  sctx.beginPath();sctx.arc(sx+p.x,sy+p.y,sz/2,0,Math.PI*2);sctx.fill();
  sctx.restore();
  // 同步画笔画布
  pctxE.save();pctxE.globalCompositeOperation=erase?'destination-out':'source-over';
  pctxE.fillStyle=erase?'#000':'#6ee7a8';
  pctxE.beginPath();pctxE.arc(p.x*pxScale,p.y*pxScale,sz/2*pxScale,0,Math.PI*2);pctxE.fill();pctxE.restore();
}
pen.addEventListener('mousedown',e=>{editing=true;paint(e,e.button===2);});
pen.addEventListener('mousemove',e=>{if(editing)paint(e,(e.buttons&2)!==0);});
window.addEventListener('mouseup',()=>editing=false);
pen.addEventListener('contextmenu',e=>e.preventDefault());
document.getElementById('toolPen').onclick=()=>{tool='pen';document.getElementById('toolPen').classList.add('primary');document.getElementById('toolEraser').classList.remove('primary');};
document.getElementById('toolEraser').onclick=()=>{tool='eraser';document.getElementById('toolEraser').classList.add('primary');document.getElementById('toolPen').classList.remove('primary');};
document.getElementById('editFrame').onchange=loadEditFrame;
document.getElementById('toolClear').onclick=()=>{
  const sx=(editIdx%3)*D.saberFW,sy=Math.floor(editIdx/3)*D.saberFH;
  sctx.clearRect(sx,sy,D.saberFW,D.saberFH);loadEditFrame();
};
document.getElementById('copyPrev').onclick=()=>{
  if(editIdx<=0)return;
  const sx=((editIdx-1)%3)*D.saberFW,sy=Math.floor((editIdx-1)/3)*D.saberFH;
  const dx=(editIdx%3)*D.saberFW,dy=Math.floor(editIdx/3)*D.saberFH;
  sctx.clearRect(dx,dy,D.saberFW,D.saberFH);
  sctx.drawImage(saberAtlas,sx,sy,D.saberFW,D.saberFH,dx,dy,D.saberFW,D.saberFH);
  loadEditFrame();
};
document.getElementById('applyEdit').onclick=()=>{showFrames('saberFrames',saberAtlas,D.saberFW,D.saberFH,D.saberFrames,D.saberPx);drawPreview(cur);};

// 逐帧剑光微调控件（X/Y/旋转/遮挡）
function syncFOInputs(){
  const d=frameOffsets[cur], ang=frameRotations[cur], behind=frameBehind[cur];
  document.getElementById('foX').value=d[0];document.getElementById('foXn').value=d[0];
  document.getElementById('foY').value=d[1];document.getElementById('foYn').value=d[1];
  document.getElementById('frAng').value=ang;document.getElementById('frAngn').value=ang;
  document.getElementById('frBehind').checked=!!behind;
  document.getElementById('foStatus').textContent=`帧 ${cur}: 偏移(${d[0]},${d[1]}) 旋转${ang}° ${behind?'在身体后':'在身体前'}`;
  saveState();
}
function setFO(axis,val){
  val=Math.max(-60,Math.min(60,Math.round(+val||0)));
  frameOffsets[cur][axis]=val;
  document.getElementById(axis===0?'foX':'foY').value=val;
  document.getElementById(axis===0?'foXn':'foYn').value=val;
  syncFOInputs();drawPreview(cur);
}
function setFA(val){
  val=Math.max(-180,Math.min(180,Math.round(+val||0)));
  frameRotations[cur]=val;
  document.getElementById('frAng').value=val;document.getElementById('frAngn').value=val;
  syncFOInputs();drawPreview(cur);
}
['foX','foXn'].forEach(id=>document.getElementById(id).addEventListener('input',e=>setFO(0,e.target.value)));
['foY','foYn'].forEach(id=>document.getElementById(id).addEventListener('input',e=>setFO(1,e.target.value)));
['frAng','frAngn'].forEach(id=>document.getElementById(id).addEventListener('input',e=>setFA(e.target.value)));
document.getElementById('frBehind').addEventListener('change',e=>{frameBehind[cur]=e.target.checked;syncFOInputs();drawPreview(cur);});
document.getElementById('foReset').onclick=()=>{frameOffsets[cur]=[0,0];frameRotations[cur]=0;frameBehind[cur]=FB_INIT[cur];syncFOInputs();drawPreview(cur);};
document.getElementById('foResetAll').onclick=()=>{
  frameOffsets=Array.from({length:D.saberFrames},()=>[0,0]);
  frameRotations=D.frameRotations.map(()=>0);frameBehind=FB_INIT.slice();
  syncFOInputs();drawPreview(cur);};
document.getElementById('foInit').onclick=()=>applyFOInit();

// 播放
let cur=0,playing=false,timer=null;
function setFrame(i){cur=(i+D.saberFrames)%D.saberFrames;syncFOInputs();drawPreview(cur);}
document.getElementById('play').onclick=()=>{
  playing=!playing;const b=document.getElementById('play');
  b.textContent=playing?'❚❚ 暂停':'▶ 播放';b.classList.toggle('on',playing);
  if(playing){const sp=+document.getElementById('speed').value;
    timer=setInterval(()=>setFrame(cur+1),D.clipLen*1000/D.saberFrames/sp);}
  else clearInterval(timer);
};
document.getElementById('prev').onclick=()=>setFrame(cur-1);
document.getElementById('next').onclick=()=>setFrame(cur+1);
['mirror','showHit'].forEach(id=>document.getElementById(id).addEventListener('change',()=>drawPreview(cur)));
document.getElementById('speed').oninput=()=>{if(playing){clearInterval(timer);const sp=+document.getElementById('speed').value;timer=setInterval(()=>setFrame(cur+1),D.clipLen*1000/D.saberFrames/sp);}};

// 导入导出
function loadAtlasFile(input,atlas,ctx,fw,fh,cb){
  input.addEventListener('change',()=>{const f=input.files[0];if(!f)return;
    const r=new FileReader();r.onload=()=>{const im=new Image();im.onload=()=>{
      atlas.width=im.width;atlas.height=im.height;drawAtlas(ctx,im,fw,fh);cb(f.name);};im.src=r.result;};r.readAsDataURL(f);});
}
function savePNG(canvas,name){const a=document.createElement('a');a.download=name;a.href=canvas.toDataURL('image/png');a.click();}
function loadLayerInto(src,atlas,ctx,fw,fh){return loadImg(src).then(im=>{
  atlas.width=im.width;atlas.height=im.height;drawAtlas(ctx,im,fw,fh);});}
function refreshFrames(){
  showFrames('bodyFrames',bodyAtlas,D.bodyFW,D.bodyFH,D.bodyFrames,bodyIsX6?D.x6BodyPx:D.bodyPx);
  showFrames('saberFrames',saberAtlas,D.saberFW,D.saberFH,D.saberFrames,saberIsX6?D.x6SaberPx:D.saberPx);
  drawPreview(cur);
}
// X6 原版层：身体脚底与当前占位层不同（pad 后行号），必须同步切换否则人物上下偏。
function loadX6(which){return loadLayerInto(which==='body'?'body_x6.png':'saber_x6.png',
  which==='body'?bodyAtlas:saberAtlas,which==='body'?bctx:sctx,
  which==='body'?D.bodyFW:D.saberFW,which==='body'?D.bodyFH:D.saberFH).then(()=>{
  if(which==='body'){bodyIsX6=true;bodySrc='body_x6.png';activeFoot=D.x6BodyFoot.slice();}
  else {saberIsX6=true;saberSrc='saber_x6.png';}
  refreshFrames();saveState();});}
document.getElementById('loadX6Both').onclick=()=>Promise.all([loadX6('body'),loadX6('saber')]);
document.getElementById('loadX6Body').onclick=()=>loadX6('body');
document.getElementById('loadX6Saber').onclick=()=>loadX6('saber');
// Code Red 原始素材（未精绘）与 X5 Air Slash 候选
function loadRawBody(){return loadLayerInto('original/body_codered_original.png',bodyAtlas,bctx,D.bodyFW,D.bodyFH).then(()=>{
  bodyIsX6=false;bodySrc='original/body_codered_original.png';activeFoot=D.bodyFoot.slice();refreshFrames();saveState();});}
function loadUserBody(){return loadLayerInto('original/body_user_detailed.png',bodyAtlas,bctx,D.bodyFW,D.bodyFH).then(()=>{
  bodyIsX6=false;bodySrc='original/body_user_detailed.png';activeFoot=D.bodyFoot.slice();refreshFrames();saveState();});}
function loadRawSaber(){return loadLayerInto('original/saber_codered_original.png',saberAtlas,sctx,D.saberFW,D.saberFH).then(()=>{
  saberIsX6=false;saberSrc='original/saber_codered_original.png';refreshFrames();saveState();});}
function loadAir(src){return loadLayerInto(src,saberAtlas,sctx,D.saberFW,D.saberFH).then(()=>{
  saberIsX6=false;saberSrc=src;refreshFrames();saveState();});}
document.getElementById('loadOrigBoth').onclick=()=>Promise.all([loadRawBody(),loadRawSaber()]);
document.getElementById('loadOrigBody').onclick=()=>loadRawBody();
document.getElementById('loadOrigSaber').onclick=()=>loadRawSaber();
document.getElementById('loadUserBody').onclick=()=>loadUserBody();
function applyFOInit(){
  frameOffsets=FO_INIT.map(o=>o.slice());frameRotations=FA_INIT.slice();frameBehind=FB_INIT.slice();
  syncFOInputs();drawPreview(cur);
}
function resetTuning(){
  frameOffsets=Array.from({length:D.saberFrames},()=>[0,0]);
  frameRotations=FA_INIT.map(()=>0);frameBehind=FB_INIT.slice();
}
document.getElementById('loadAirFlip').onclick=()=>loadAir('saber_x5_air8_mirror.png').then(applyFOInit);
document.getElementById('loadAirNoFlip').onclick=()=>loadAir('saber_x5_air8_noflip.png').then(()=>{
  resetTuning();syncFOInputs();drawPreview(cur);});
document.getElementById('loadGlow').onclick=()=>{
  loadImg('saber_glow.png').then(im=>{drawAtlas(sctx,im,D.saberFW,D.saberFH);
    saberIsX6=false;saberSrc='saber_glow.png';
    showFrames('saberFrames',saberAtlas,D.saberFW,D.saberFH,D.saberFrames,D.saberPx);drawPreview(cur);saveState();});};
loadAtlasFile(document.getElementById('loadSaber'),saberAtlas,sctx,D.saberFW,D.saberFH,name=>{saberIsX6=false;saberSrc='local:'+name;refreshFrames();saveState();});
loadAtlasFile(document.getElementById('loadBody'),bodyAtlas,bctx,D.bodyFW,D.bodyFH,name=>{bodyIsX6=false;bodySrc='local:'+name;activeFoot=D.bodyFoot.slice();refreshFrames();saveState();});
// 导出时把逐帧偏移 + 旋转烘焙进图集（绕帧中心带偏移旋转，超出格子的像素裁掉）
function bakedSaberAtlas(){
  const cols=3;
  const out=document.createElement('canvas');out.width=saberAtlas.width;out.height=saberAtlas.height;
  const oc=out.getContext('2d');
  oc.imageSmoothingEnabled=false;
  oc.clearRect(0,0,out.width,out.height);
  for(let i=0;i<D.saberFrames;i++){
    const sx=(i%cols)*D.saberFW, sy=Math.floor(i/cols)*D.saberFH;
    const [dx,dy]=frameOffsets[i]||[0,0];
    const rot=frameRotations[i]||0;
    oc.save();
    oc.beginPath();oc.rect(sx,sy,D.saberFW,D.saberFH);oc.clip();
    // 与预览一致：先平移到 (帧中心 + offset)，再绕该点旋转
    oc.translate(sx+D.saberFW/2+dx, sy+D.saberFH/2+dy);
    if(rot)oc.rotate(rot*Math.PI/180);
    oc.drawImage(saberAtlas,sx,sy,D.saberFW,D.saberFH,
      -D.saberFW/2,-D.saberFH/2,D.saberFW,D.saberFH);
    oc.restore();
  }
  return out;
}
document.getElementById('saveSaber').onclick=()=>savePNG(bakedSaberAtlas(),'spr_pla_Zero_Saber_dash_slash.png');
document.getElementById('saveBody').onclick=()=>savePNG(bodyAtlas,'spr_pla_Zero_dash_slash.png');

// 参数导出 / 导入：8 帧偏移 + 旋转 + 遮挡 + 图层来源
function exportTune(){
  const blob=new Blob([JSON.stringify(currentTune(),null,2)],{type:'application/json'});
  const url=URL.createObjectURL(blob);
  const a=document.createElement('a');a.download='dash_slash_tune.json';a.href=url;a.click();
  setTimeout(()=>URL.revokeObjectURL(url),2000);
  document.getElementById('ioInfo').textContent='已导出 dash_slash_tune.json（偏移 / 旋转 / 遮挡 / 图层来源）';
}
function restoreLayerJobs(){
  const jobs=[];
  if(bodySrc!==BODY_SRC&&!bodySrc.startsWith('local:'))jobs.push(loadLayerInto(bodySrc,bodyAtlas,bctx,D.bodyFW,D.bodyFH));
  if(saberSrc!==SABER_SRC&&!saberSrc.startsWith('local:'))jobs.push(loadLayerInto(saberSrc,saberAtlas,sctx,D.saberFW,D.saberFH));
  return jobs;
}
function applyTune(j){
  if(!j||j.v!==3)throw new Error('不是 v3 参数文件');
  if(Array.isArray(j.frameOffsets)&&j.frameOffsets.length===D.saberFrames)frameOffsets=j.frameOffsets.map(o=>o.slice());
  if(Array.isArray(j.frameRotations)&&j.frameRotations.length===D.saberFrames)frameRotations=j.frameRotations.slice();
  if(Array.isArray(j.frameBehind)&&j.frameBehind.length===D.saberFrames)frameBehind=j.frameBehind.slice();
  if(Array.isArray(j.activeFoot)&&j.activeFoot.length===D.bodyFrames)activeFoot=j.activeFoot.slice();
  bodyIsX6=!!j.bodyIsX6;saberIsX6=!!j.saberIsX6;
  if(typeof j.bodySrc==='string')bodySrc=j.bodySrc;
  if(typeof j.saberSrc==='string')saberSrc=j.saberSrc;
  Promise.all(restoreLayerJobs()).then(()=>{
    refreshFrames();syncFOInputs();drawPreview(cur);saveState();
    document.getElementById('ioInfo').textContent='参数已导入';
  });
}
document.getElementById('exportTune').onclick=exportTune;
document.getElementById('showTune').onclick=()=>{
  const txt=JSON.stringify(currentTune(),null,2);
  const box=document.getElementById('tuneTextView');
  document.getElementById('tuneText').value=txt;
  box.style.display='block';
  const ta=document.getElementById('tuneText');
  ta.focus();ta.select();
  try{document.execCommand('copy');document.getElementById('ioInfo').textContent='参数已显示并已尝试自动复制；若未复制，请手动 Ctrl+A / Ctrl+C 复制文本框内容发我';}
  catch(e){document.getElementById('ioInfo').textContent='参数已显示在文本框，请 Ctrl+A / Ctrl+C 复制发我';}
};
document.getElementById('importTune').onclick=()=>document.getElementById('tuneFile').click();
document.getElementById('tuneFile').addEventListener('change',e=>{
  const f=e.target.files[0];if(!f)return;
  const r=new FileReader();r.onload=()=>{try{applyTune(JSON.parse(r.result));}
    catch(err){document.getElementById('ioInfo').textContent='导入失败：'+err.message;}};r.readAsText(f);});

// 初始化（先恢复本地自动保存的参数与图层）
(async()=>{
  const [bi,si]=await Promise.all([loadImg(BODY_SRC),loadImg(SABER_SRC)]);
  bodyAtlas.width=bi.width;bodyAtlas.height=bi.height;drawAtlas(bctx,bi,D.bodyFW,D.bodyFH);
  saberAtlas.width=si.width;saberAtlas.height=si.height;drawAtlas(sctx,si,D.saberFW,D.saberFH);
  document.getElementById('openEdit').onclick=openEdit;
  restoreState();
  await Promise.all(restoreLayerJobs());
  refreshFrames();
  syncFOInputs();
  drawPreview(0);
})();
</script></body></html>
"""

HTML = HTML.replace("__DATA__", json.dumps(DATA, ensure_ascii=False, separators=(",", ":")))
(OUT / "index.html").write_text(HTML, encoding="utf-8")
print("generated", OUT / "index.html", len(HTML), "bytes")
print("body_px", body_px)
print("saber_px", saber_px)
