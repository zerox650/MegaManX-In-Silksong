using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-05 第十九轮·绘制层分离】最终潜跃通用模板。
///
/// 旧方案（第十八轮）把 X 帧直接写进宿主 hornet 的 SpriteRenderer.sprite，
/// 三个副作用：① 写完 sprite 名被覆盖 → TryParse 失败 → 走 _lastIndex+1（每个渲染帧
/// +1，60fps）导致帧推进错乱、观感停顿；② 用宿主 renderer（带深渊 tint/特殊材质）
/// 画 X 帧 → 颜色偏鲜艳；③ End() 把 sprite 写回大黄蜂 → 进 BOSS 房间闪回。
///
/// 新方案：过场期间只把宿主 SpriteRenderer.enabled=false（不改它的 sprite / 动画 /
/// 位置），用自己的独立 SpriteRenderer 逐帧对齐宿主 transform 来画 X/Zero 帧。
///   - 宿主 sprite 名一直是原版 hornet_last_dive0000-0032 → TryParse 恒有效 →
///     帧号严格按原版 15fps 推进，不再 _lastIndex+1；
///   - 自己的 renderer 用默认材质 + Color.white，和正常游戏 X 人偶完全一致 → 不偏色；
///   - End() 只恢复宿主 enabled，绝不写 sprite → 不会闪回大黄蜂；
///   - Animator clip 名仍是唯一进入/退出信号（Surface/Quick），Lace 段完全不动。
///
/// 取帧统一走 HeroVisualController.GetVisualFrames（= GetFramesForCurrent），
/// 自动跟随当前 X/Zero 与已穿盔甲，且不会绕过 remap。
/// </summary>
public sealed class FinalDiveOverride : MonoBehaviour
{
    private enum Phase { None, Jump, Hover, Dive, Descent, Kick }

    private ManualLogSource _log;
    private bool _enabled;
    private SpriteRenderer _target;      // 宿主过场 renderer（只禁用，不写 sprite）
    private bool _hostDisabled;          // 是否由本组件禁用了宿主 renderer
    private GameObject _drawObject;      // 独立绘制人偶（常驻 host 下）
    private SpriteRenderer _drawRenderer;
    private Phase _phase;
    private bool _wasActive;
    private float _nextFind;
    private float _lastClipLog;
    private float _firstAlignLog;
    private float _kickTime;             // Kick 段下落帧播放计时（原版 clip 写 null）
    private int _kickFrame;              // Kick 段当前下落帧（按游戏 Fall 规则：播完停末帧）
    private float _redrawUntil;          // End() 后短窗口持续重绘，堵住切场景时序漏帧
    private bool _hostRestored;          // End() 是否已恢复宿主 renderer（防重复恢复）
    private Sprite _lastOriginal;        // 最近一次有效原版帧（仅日志/对齐用）

    // 【BOSS 房间闪回根治】切场景瞬间 HeroController.instance 暂时为 null：
    // 旧逻辑 End() 立刻 RedrawNow()（PosePlayer 早退 → 人偶 SetActive(false)）
    // 且立刻关自绘层 → 两个绘制层同时消失。新场景的大黄蜂本体 MeshRenderer
    // 默认可见，在 HeroVisualController 下一帧恢复 forceRenderingOff 前裸奔 → 闪回。
    // 守卫：End() 后继续用自绘层顶住画面 + 每帧强制隐藏本体，直到人偶稳定接管。
    private bool _guardActive;
    private float _guardUntil;
    private float _guardLastLog;

    // 【BOSS 房间二次守卫】进入 Abyss_Cocoon 后 Lace 入场/战吼期间重新压制本体。
    private bool _cocoonGuard;
    private float _cocoonGuardUntil;
    private float _cocoonLastLog;
    private string _lastScene;   // 场景切换上升沿检测（只在刚进 Cocoon 的窗口压制）

    // 旋转后的 Sprite 缓存（按源帧 instance id）
    private readonly Dictionary<int, Sprite> _rotatedCache = new Dictionary<int, Sprite>();
    // 应用 CharacterScale 后的 Sprite 缓存（key = 源 id + scale）
    private readonly Dictionary<string, Sprite> _scaledCache = new Dictionary<string, Sprite>();

    public void Initialize(ManualLogSource log, bool enabled)
    {
        _log = log;
        _enabled = enabled;
        // 独立 renderer 挂在常驻 host（本组件所在对象）下，跨场景不销毁。
        _drawObject = new GameObject("MegaManX FinalDive Draw");
        _drawObject.transform.SetParent(transform, false);
        _drawRenderer = _drawObject.AddComponent<SpriteRenderer>();
        _drawObject.SetActive(false);
        _log?.LogInfo($"[FINALDIVEoverride] initialized, enabled={enabled} (separate draw layer)");
    }

    private void LateUpdate()
    {
        if (!_enabled) return;

        // 【BOSS 房间二次守卫】2026-12-05 视频实证：潜跃 end 后守卫 3s 在 10.5s 就释放，
        // 而 Lace 入场/战吼发生在进 Abyss_Cocoon 后（视频 19.2-19.8s），此时旧守卫早已结束 →
        // 宿主过场把大黄蜂本体 MeshRenderer 重新启用 → 又一段大黄蜂。
        // 正解：只在"刚切进 Abyss_Cocoon"的上升沿拉起 3.5s 守卫（覆盖 Lace 入场/战吼），
        // 每帧压制本体 + 重绘人偶，窗口结束就放手，避免整个 BOSS 战每帧扫 134 个 mesh。
        string nowScene = SceneManager.GetActiveScene().name;
        if (nowScene != _lastScene)
        {
            _lastScene = nowScene;
            if (nowScene == "Abyss_Cocoon" && HeroVisualController.ActiveTakeover)
            {
                _cocoonGuard = true;
                _cocoonGuardUntil = Time.unscaledTime + 3.5f;
                _log?.LogInfo("[FINALDIVEoverride] cocoon scene entered -> guard 3.5s");
            }
        }
        if (_cocoonGuard)
        {
            var heroC = HeroController.instance;
            int meshCount = 0;
            if (heroC != null)
            {
                var meshes = heroC.GetComponentsInChildren<MeshRenderer>(true);
                for (int mi = 0; mi < meshes.Length; mi++)
                {
                    var m = meshes[mi];
                    if (m == null) continue;
                    meshCount++;
                    if (!m.forceRenderingOff) m.forceRenderingOff = true;
                }
            }
            var vc = HeroVisualController.Instance;
            if (heroC != null && vc != null && HeroVisualController.ActiveTakeover)
            {
                // 过场把宿主 mesh.enabled=false，PosePlayer 据此隐藏人偶 → 进 BOSS 房间
                // 人物消失。ForceDollVisible 强制忽略该信号，人偶全程显示。
                vc.ExternalDollHidden = false;
                vc.ForceDollVisible = true;
                vc.RedrawNow();
                if (_drawObject != null && _drawObject.activeSelf) _drawObject.SetActive(false);
            }
            if (_cocoonLastLog < Time.unscaledTime - 0.5f)
            {
                _cocoonLastLog = Time.unscaledTime;
                _log?.LogInfo($"[FINALDIVEoverride] cocoon guard hero={(heroC != null)} meshes={meshCount} remain={(_cocoonGuardUntil - Time.unscaledTime):F1}");
            }
            if (Time.unscaledTime >= _cocoonGuardUntil)
            {
                _cocoonGuard = false;
                var vDone = HeroVisualController.Instance;
                if (vDone != null) vDone.ForceDollVisible = false;
                _log?.LogInfo("[FINALDIVEoverride] cocoon guard released");
            }
            return;
        }

        // 【BOSS 房间闪回守卫】End() 后不立刻放手：诊断日志实证切场景瞬间
        // hero/doll 都是 true，但 BOSS 房间 Lace appear_emerge 过场期间会出现
        // 大黄蜂本体 MeshRenderer（tk2d，不在 SpriteRenderer 采样里）重新可见，
        // 持续一段时间（用户实测），不能靠 dollVisible 一帧就释放。
        // 守卫改成固定 3 秒（覆盖 Lace 入场过场）：期间每帧扫描 hero 及其子物体
        // 的所有 MeshRenderer 强制 forceRenderingOff，同时持续 RedrawNow 顶住人偶。
        if (_guardActive)
        {
            var heroG = HeroController.instance;
            int meshCount = 0;
            if (heroG != null)
            {
                var meshes = heroG.GetComponentsInChildren<MeshRenderer>(true);
                for (int mi = 0; mi < meshes.Length; mi++)
                {
                    var m = meshes[mi];
                    if (m == null) continue;
                    meshCount++;
                    if (!m.forceRenderingOff) m.forceRenderingOff = true;
                }
            }
            var vg = HeroVisualController.Instance;
            bool dollVisible = vg != null && vg.IsDollVisible;
            if (heroG != null && vg != null && HeroVisualController.ActiveTakeover)
            {
                vg.ExternalDollHidden = false;
                vg.ForceDollVisible = true;
                vg.RedrawNow();
                dollVisible = vg.IsDollVisible;
                if (_drawObject != null && _drawObject.activeSelf) _drawObject.SetActive(false);
            }
            if (_guardLastLog < Time.unscaledTime - 0.5f)
            {
                _guardLastLog = Time.unscaledTime;
                _log?.LogInfo($"[FINALDIVEoverride] guard hero={(heroG != null)} doll={dollVisible} meshes={meshCount} remain={(_guardUntil - Time.unscaledTime):F1}");
            }
            if (Time.unscaledTime >= _guardUntil)
            {
                _guardActive = false;
                if (_drawObject != null) _drawObject.SetActive(false);
                var vDone = HeroVisualController.Instance;
                if (vDone != null) vDone.ForceDollVisible = false;
                RestoreHost();
                _hostRestored = true;
                _log?.LogInfo($"[FINALDIVEoverride] guard released (fixed window elapsed)");
            }
            return;
        }

        var visual = HeroVisualController.Instance;
        if (visual == null || !HeroVisualController.ActiveTakeover)
        {
            End();
            return;
        }

        string scene = SceneManager.GetActiveScene().name;
        bool relevant = scene.IndexOf("abyss", StringComparison.OrdinalIgnoreCase) >= 0
                        || scene.IndexOf("dive", StringComparison.OrdinalIgnoreCase) >= 0
                        || scene.IndexOf("lace", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!relevant)
        {
            End();
            _target = null;
            return;
        }

        // 阶段判定由 Animator clip 名主控（不能用 AnimatorStateInfo.IsName：state 名≠clip 名）。
        // finaldive_diag.log 实证：Surface 段 renderer="hornet sprite"（clip Hornet_Last_Dive_Surface）；
        // Quick 段 renderer="hornet"（clip Hornet_Last_Dive_Quick，controller=Abyss_Lake_scene_quick）。
        Animator anim;
        string clipName;
        float norm;
        if (!FindDiveClip(out anim, out clipName, out norm))
        {
            if (_lastClipLog < Time.unscaledTime - 1f)
            {
                _lastClipLog = Time.unscaledTime;
                _log?.LogInfo($"[FINALDIVEoverride] no dive clip (scene={scene}, takeover={HeroVisualController.ActiveTakeover})");
            }
            End();
            return;
        }
        bool surface = clipName == "Hornet_Last_Dive_Surface";
        bool quick = clipName == "Hornet_Last_Dive_Quick";
        if (!surface && !quick)
        {
            End();
            return;
        }

        string wantGo = surface ? "hornet sprite" : "hornet";
        if (_target == null || _target.gameObject == null || _target.gameObject.name != wantGo)
        {
            if (Time.unscaledTime < _nextFind) return;
            _nextFind = Time.unscaledTime + 0.05f;
            // 换目标前先恢复上一个宿主 renderer，避免两个过场 renderer 同时被禁用残留。
            RestoreHost();
            _target = FindTarget(wantGo);
        }
        if (_target == null) return;

        // 【绘制层分离核心】宿主 sprite 名不再被我们覆盖，TryParse 恒有效。
        var original = _target.sprite;
        string name = original != null ? original.name : string.Empty;
        Phase phase;
        int index;
        if (surface && TryParse(name, out phase, out index))
        {
            // Surface 段：按原版 0000-0032 精确取帧，帧率完全跟随宿主（约 15fps）。
        }
        else if (surface)
        {
            // 极小概率原版 clip 把 sprite 写成 null：用 normalizedTime 估 index 兜底。
            index = Mathf.Clamp(Mathf.FloorToInt(Mathf.Repeat(norm, 1f) * 33f), 0, 32);
            phase = PhaseForIndex(index);
        }
        else
        {
            // Quick 段：原版 clip 会把 sprite 写 null，用自己的计时推进。
            // 【对齐游戏内下落逻辑】X 的 Fall 是 X6 loop=False：4 帧 @20fps
            // 播完停在末帧，绝不循环（HeroVisualController 1109-1132 实证）。
            // 旧版 `index = FloorToInt(_kickTime*15)` + PickFrame 里 `%frames.Length`
            // 让下落 4 帧每 0.27s 无限重播 → 用户实测"不是循环播放下落帧"。
            phase = Phase.Kick;
            index = _kickFrame;
        }

        if (!_wasActive)
        {
            _wasActive = true;
            _hostRestored = false;
            _kickTime = 0f;
            _kickFrame = 0;
            visual.ExternalDollHidden = true;   // 自绘人偶让位，避免 X 叠两层
            visual.ForceDollVisible = false;    // 潜跃期由自绘层绘制，清掉上一轮守卫残留
            _log?.LogInfo("[FINALDIVEoverride] begin");
        }
        if (phase != _phase)
        {
            _phase = phase;
            _kickTime = 0f;
            _kickFrame = 0;
            _log?.LogInfo($"[FINALDIVEoverride] phase={phase} src={name} idx={index}");
        }
        if (phase == Phase.Kick)
        {
            // Fall 4 帧 @20fps（Anim.Fps(Anim.Fall)=20），播完 clamp 在末帧。
            // Zero 用 ZeroFall 5 帧 @24fps，同样首段停末帧（Loop 由 PickAnimation 管，
            // 过场里不需要第二套 Loop，直接停末帧与裸 X 观感一致）。
            int fallCount = 4;
            var fallFrames = visual.GetVisualFrames(
                visual.CurrentCharacter == CharacterId.Zero ? Anim.ZeroFall : Anim.Fall);
            if (fallFrames != null && fallFrames.Length > 0) fallCount = fallFrames.Length;
            float fps = Anim.Fps(
                visual.CurrentCharacter == CharacterId.Zero ? Anim.ZeroFall : Anim.Fall);
            if (fps <= 0f) fps = 20f;
            _kickTime += Time.deltaTime;
            _kickFrame = Mathf.Min(Mathf.FloorToInt(_kickTime * fps), fallCount - 1);
            index = _kickFrame;
        }

        var source = PickFrame(visual, phase, index);
        if (source == null)
        {
            End();
            return;
        }

        if (original != null && original.name != null &&
            original.name.StartsWith("hornet_last_dive", StringComparison.Ordinal))
            _lastOriginal = original;
        var alignBase = _lastOriginal != null ? _lastOriginal : source;

        // 【2026-12-05 定案】只有 Descent(0017-0032 真正的向下冲刺) 才旋转 Dash。
        // Dive(0010-0016) 现在是"下冲前的停顿"，用 fall#3 竖直帧，禁止旋转。
        bool rotate = phase == Phase.Descent;
        var draw = GetAlignedSprite(source, alignBase, rotate);
        if (draw == null) return;

        bool facingLeft = _target.flipX;
        var hero = HeroController.instance;
        if (hero != null && hero.transform.localScale.x < 0f) facingLeft = true;

        // 禁用宿主过场 renderer（只关绘制，不动 sprite / 动画 / transform）。
        if (!_hostDisabled)
        {
            _target.enabled = false;
            _hostDisabled = true;
        }
        // 【保险】过场期间 ExternalDollHidden=true 让 PosePlayer 提前 return，
        // 不再强制隐藏宿主 MeshRenderer；这里每帧补一次，避免大黄蜂本体从底层透出。
        if (hero != null)
        {
            var hostMesh = hero.GetComponent<MeshRenderer>();
            if (hostMesh != null && !hostMesh.forceRenderingOff) hostMesh.forceRenderingOff = true;
        }

        // 独立 renderer 逐帧对齐宿主 transform：位置/旋转/缩放/层序/flipX。
        var tt = _target.transform;
        _drawObject.transform.position = tt.position;
        _drawObject.transform.rotation = tt.rotation;
        _drawObject.transform.localScale = tt.lossyScale;   // host 常驻对象 scale=1
        _drawRenderer.flipX = facingLeft;
        _drawRenderer.sortingLayerID = _target.sortingLayerID;
        _drawRenderer.sortingOrder = _target.sortingOrder;
        // 用默认材质 + 白，和正常游戏 X 人偶一致（宿主 renderer 的深渊 tint 不再影响颜色）。
        _drawRenderer.color = Color.white;
        _drawRenderer.sprite = draw;
        if (!_drawObject.activeSelf) _drawObject.SetActive(true);
    }

    private void End()
    {
        if (!_wasActive) return;
        _wasActive = false;
        _phase = Phase.None;
        // 【闪回根治·终版】不在 End() 里立刻关自绘层/恢复宿主。日志实证：
        // 切场景瞬间 HeroController.instance 为 null，RedrawNow 在 PosePlayer 头部
        // 早退并把人偶 SetActive(false)；此刻若自绘层也关了 → 两层同时消失 →
        // 新场景的大黄蜂本体 MeshRenderer（默认可见）裸奔 → 闪回。
        // 改为进入守卫窗口：自绘层继续画上一帧的 X，本体每帧强制隐藏，
        // 直到 HeroVisualController 的人偶重新可见才释放。
        _guardActive = true;
        _guardUntil = Time.unscaledTime + 3.0f;   // 覆盖 Lace appear_emerge 入场过场（用户实测持续一段时间）
        _guardLastLog = 0f;
        _hostRestored = false;

        var visual = HeroVisualController.Instance;
        if (visual != null)
        {
            visual.ExternalDollHidden = false;   // 守卫会反复 RedrawNow，人偶一恢复就接管
            visual.ForceDollVisible = true;      // 过场 mesh.enabled=false 时保持人偶显示
            visual.RedrawNow();
            _redrawUntil = Time.unscaledTime + 1.2f;
        }
        _log?.LogInfo("[FINALDIVEoverride] end (guard window entered, draw layer held)");
    }

    /// <summary>
    /// 【2026-12-05 闪回根治】绝不重新点亮宿主过场 renderer。
    /// 旧版这里 `_target.enabled = true`，守卫一释放（潜跃 end+3s / cocoon+3.5s）
    /// 就把过场的大黄蜂 SpriteRenderer 打开 → 进 BOSS 房间闪回大黄蜂。
    /// 正解：接管开着时保持禁用；过场 renderer 的生命周期由宿主 clip/场景管理，
    /// 我们只负责"关"，不负责"开"（开=露出大黄蜂，永远不该由我们做）。
    /// 玩家切回大黄蜂时 HeroVisualController.Takeover setter 会恢复本体 mesh。
    /// </summary>
    private void RestoreHost()
    {
        if (!_hostDisabled) return;
        _hostDisabled = false;
        // 故意不写 _target.enabled = true —— 保持禁用，杜绝闪回。
        // 若确实需要恢复（例如接管已关且 renderer 仍存活），交给宿主过场自行处理。
    }

    private SpriteRenderer FindTarget(string wantGo)
    {
        // Surface 段 renderer="hornet sprite"；Quick 段 renderer="hornet"。
        // 前面已用 Animator clip 名确认在潜跃期，这里只按对象名精确匹配。
        var all = FindObjectsOfType<SpriteRenderer>(false);
        foreach (var sr in all)
        {
            if (sr == null) continue;
            if (sr.gameObject == null) continue;
            if (sr.gameObject.name == wantGo) return sr;
        }
        return null;
    }

    /// <summary>用 AnimatorClipInfo 的 clip 名找潜跃段（与 FinalDiveDiag 同一读法）。</summary>
    private static bool FindDiveClip(out Animator found, out string clipName, out float norm)
    {
        found = null;
        clipName = null;
        norm = 0f;
        var all = FindObjectsOfType<Animator>(false);
        foreach (var a in all)
        {
            if (a == null || !a.isActiveAndEnabled || a.layerCount == 0) continue;
            var clips = a.GetCurrentAnimatorClipInfo(0);
            if (clips == null || clips.Length == 0) continue;
            string n = clips[0].clip != null ? clips[0].clip.name : null;
            if (n != "Hornet_Last_Dive_Surface" && n != "Hornet_Last_Dive_Quick") continue;
            found = a;
            clipName = n;
            norm = a.GetCurrentAnimatorStateInfo(0).normalizedTime;
            return true;
        }
        return false;
    }

    private static Phase PhaseForIndex(int index)
    {
        if (index <= 3) return Phase.Jump;
        if (index <= 9) return Phase.Hover;
        if (index <= 16) return Phase.Dive;
        if (index <= 32) return Phase.Descent;
        return Phase.None;
    }

    private static bool TryParse(string name, out Phase phase, out int index)
    {
        phase = Phase.None;
        index = 0;
        if (string.IsNullOrEmpty(name)) return false;

        const string kick = "hornet_last_dive_kick";
        if (name.StartsWith(kick, StringComparison.Ordinal) && name.Length >= kick.Length + 4)
        {
            if (int.TryParse(name.Substring(kick.Length, 4), out index))
            {
                phase = Phase.Kick;
                return true;
            }
        }

        const string prefix = "hornet_last_dive";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length < prefix.Length + 4)
            return false;
        if (!int.TryParse(name.Substring(prefix.Length, 4), out index)) return false;

        phase = PhaseForIndex(index);
        return phase != Phase.None;
    }

    private static Sprite PickFrame(HeroVisualController visual, Phase phase, int index)
    {
        bool isZero = visual.CurrentCharacter == CharacterId.Zero;
        Sprite[] frames;
        int offset;
        switch (phase)
        {
            case Phase.Jump:
                frames = visual.GetVisualFrames(isZero ? Anim.ZeroJump : Anim.Jump);
                offset = index;
                break;
            case Phase.Hover:
                // 【2026-12-05 用户实测定案】0004-0009 是"起跳过程"，不是停顿：
                // 旧版这里用 fall#3 → 竖直平移，用户实测"跳起来朝向相反地平移过去"。
                // 改成按原版帧号走 Jump 逐帧（offset=index-4），朝向在 LateUpdate 翻转。
                frames = visual.GetVisualFrames(isZero ? Anim.ZeroJump : Anim.Jump);
                offset = index - 4;
                break;
            case Phase.Dive:
                // 【2026-12-05 用户实测定案】0010-0016 是"往下冲前的空中停顿"：
                // 旧版这里用旋转 Dash（用户图2：头朝右下倾斜）是错的。
                // 改成 fall#3 竖直帧，不旋转。真正的向下冲刺在 Descent(0017-0032)，
                // 那段保持旋转 Dash 不动。
                frames = visual.GetVisualFrames(isZero ? Anim.ZeroFall : Anim.Fall);
                offset = 3;
                break;
            case Phase.Descent:
                frames = visual.GetVisualFrames(Anim.Dash);
                offset = index - 17;
                break;
            case Phase.Kick:
                frames = visual.GetVisualFrames(isZero ? Anim.ZeroFall : Anim.Fall);
                offset = index;
                break;
            default:
                return null;
        }
        if (frames == null || frames.Length == 0) return null;
        // Kick 段帧号已在调用处按 Fall 规则 clamp 到末帧，禁止再取模循环。
        int i = phase == Phase.Kick ? Mathf.Clamp(offset, 0, frames.Length - 1)
                                    : offset % frames.Length;
        if (i < 0) i += frames.Length;
        return frames[i];
    }

    /// <summary>
    /// 按 CharacterScale 缩放 sprite 的 ppu，让过场里的 X 与正常游戏一样大。
    /// Sprite.pivot 是像素坐标，Sprite.Create 的 pivot 必须归一化 [0,1]。
    /// </summary>
    private Sprite GetAlignedSprite(Sprite source, Sprite original, bool rotate)
    {
        if (source == null) return null;
        var draw = rotate ? RotateClockwise(source) : source;
        if (draw == null) return null;

        var visual = HeroVisualController.Instance;
        float scale = visual != null ? visual.CharacterScale : 1f;
        if (scale <= 0f) scale = 1f;
        string key = draw.GetInstanceID() + ":" + scale.ToString("F3");
        Sprite scaled;
        bool cached = _scaledCache.TryGetValue(key, out scaled) && scaled != null;
        if (!cached)
        {
            var normPivot = new Vector2(
                draw.rect.width > 0f ? draw.pivot.x / draw.rect.width : 0.5f,
                draw.rect.height > 0f ? draw.pivot.y / draw.rect.height : 0.5f);
            float ppu = draw.pixelsPerUnit > 0f ? draw.pixelsPerUnit / scale : 100f / scale;
            scaled = Sprite.Create(draw.texture, draw.rect, normPivot, ppu, 0, SpriteMeshType.FullRect);
            scaled.name = draw.name + ":dive";
            _scaledCache[key] = scaled;
        }

        if (_firstAlignLog < Time.unscaledTime - 1f)
        {
            _firstAlignLog = Time.unscaledTime;
            _log?.LogInfo($"[FINALDIVEoverride] aligned{(cached ? "(cached)" : "")} src={source.name} " +
                $"scale={scale:F3} orig={(original != null ? original.name : "null")} " +
                $"drawRect={draw.rect} drawPivot={draw.pivot} ppu={scaled.pixelsPerUnit:F3}");
        }
        return scaled;
    }

    /// <summary>只旋转当前帧 rect 内的像素（不是整张图集），pivot 按 90° 旋转换算。</summary>
    private Sprite RotateClockwise(Sprite src)
    {
        int id = src.GetInstanceID();
        Sprite cached;
        if (_rotatedCache.TryGetValue(id, out cached) && cached != null) return cached;

        var tex = src.texture;
        if (tex == null) return src;
        int w = Mathf.RoundToInt(src.rect.width);
        int h = Mathf.RoundToInt(src.rect.height);
        if (w <= 0 || h <= 0) return src;
        Color[] pixels;
        try
        {
            pixels = tex.GetPixels(Mathf.RoundToInt(src.rect.x), Mathf.RoundToInt(src.rect.y), w, h);
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[FINALDIVEoverride] texture not readable ({src.name}): {e.Message}");
            return src;
        }

        // 顺时针 90°：原 (x,y) -> 新 (y, w-1-x)，新纹理尺寸 h×w。
        var rotatedPixels = new Color[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int nx = y;
                int ny = w - 1 - x;
                rotatedPixels[ny * h + nx] = pixels[y * w + x];
            }
        }
        var rt = new Texture2D(h, w, TextureFormat.RGBA32, false);
        rt.SetPixels(rotatedPixels);
        rt.Apply(false, false);
        rt.filterMode = FilterMode.Point;
        rt.wrapMode = TextureWrapMode.Clamp;

        var normPivot = new Vector2(
            src.pivot.y / h,
            1f - src.pivot.x / w);
        var sprite = Sprite.Create(rt, new Rect(0f, 0f, h, w), normPivot,
                                   src.pixelsPerUnit, 0, SpriteMeshType.FullRect);
        sprite.name = src.name + ":dive90";
        _rotatedCache[id] = sprite;
        return sprite;
    }
}
