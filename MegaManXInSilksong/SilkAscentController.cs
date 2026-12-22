using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v32 灵丝升腾（Silk Soar / 超级跳）通用 X 动作模板 · v106 帧序/装甲/闪帧修正】
///
/// 用户定案（三张 PS1 官方截图，普通 X 举例；本次所有 X 共用这套帧）：
///   ① 蓄力帧        = Victory 第1帧 f0（站立握拳蓄力）——蓄力全程保持，不交替
///   ② 蓄力完成过渡  = Victory 第2/3帧 f1/f2（释放瞬间）
///   ③ 骨钉抛出、等待命中屋顶 = Victory 第5帧 f4
///   ④ 开始上飞离地过渡       = Victory 第6帧 f5（能量包裹）
///   ⑤ 上升期间      = Dash 帧【图像内容】旋转 90°，人物根节点不转（跟随当前装甲）
///   ⑥ 到顶贴墙倒立  = Crouch 帧【图像内容】旋转 180°（跟随当前装甲），人物根节点不转
///
/// 【v106 修正】
///   - 准备动作曾是下蹲：旧代码蓄力 0.18s 后 f1/f2 无限交替，而 f1 本身就是蹲姿；
///     且"骨钉抛出等待屋顶"阶段（Throw Needle/Jump Antic）active=false 完全没覆盖。
///     现在蓄力全程 f0；新增 needleWait 阶段覆盖 f4；离地过渡改 f5（旧代码错用 f4）。
///   - 盔甲X上升变回普通X：EnsureFrames 曾硬编码 Get(CharacterId.X, Dash/Crouch)，
///     绕过装甲 remap。现在走 HeroVisualController.GetVisualFrames(Anim.Dash/Crouch)。
///   - 升腾后冲刺闪回上升帧：dashing 的宽松分支在 FSM state='Inactive' 时仍误判飞行中。
///     现在 Inactive 且 cSuper=false 时强制非飞行，只有 cSuper 才是可靠飞行判据。
///
/// 原生状态源：HeroController.superJumpFSM（PlayMaker FSM "Superjump"）。
/// 配合 cState.superDashing / cState.superDashOnWall 双保险。
/// 本控制器只读原生状态、不改动其物理/输入；仅在接管期间覆盖身体 sprite。
/// </summary>
[DefaultExecutionOrder(10005)]
public sealed class SilkAscentController : MonoBehaviour
{
    public static SilkAscentController Instance { get; private set; }

    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private bool _wasActive;
    private bool _prevDashing;
    private bool _prevNeedle;
    // 【2026-12-21】到顶贴天花板：升腾中曾达到 upward 速度后 vy 掉到阈值以下 = 头顶被顶住。
    private bool _roseFast;
    private bool _atCeiling;
    private bool _prevAtCeiling;
    private float _dashElapsed;
    private float _chargeElapsed;
    private string _lastLoggedState;
    private string _lastFramePhase;          // v109：起步帧诊断，phase 变化时记录实际 sprite
    private int _cachedArmorVisual = -999;   // v106：装甲变化时重建旋转帧
    private const System.Reflection.BindingFlags RefFlags =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
        | System.Reflection.BindingFlags.Instance;

    // 原生输入反射缓存：SuperDash / Down（灵丝升腾 = 下 + SuperDash 键）
    private System.Reflection.PropertyInfo _superDashIsPressed;
    private System.Reflection.PropertyInfo _downIsPressed;
    private bool _inputReflectionTried;

    private Sprite[] _victory;
    private Sprite[] _dash;
    private Sprite[] _crouch;
    // 旋转后的【图像副本】。绝不改 _doll.transform，避免整人偶连带特效一起被转。
    private Sprite[] _dashRot90;
    private Sprite[] _crouchRot180;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[SILKasc] SilkAscentController initialized (v106)");
    }

    private void EnsureFrames()
    {
        // 【v111】上升/贴墙/准备帧全部跟随当前 X 外观。
        // 旧版 _victory 是裸X b21 全局缓存、不在装甲重建块里 → 准备阶段(charge/needle/liftOff)
        // 所有甲X都显示裸X蓝色 = 用户说的"准备阶段所有甲X变回普通X"。
        // v111 起三套装甲各有从 sheets_clean 保色源重切的官方 Victory f00-f05，全部纳入装甲重建：
        // armor=0 裸X b21 / 1 猎鹰甲 / 2 影甲 / 3 终甲；任一加载失败回退裸X b21。
        int armor = TuningConfig.Values.xArmorVisual;
        if (armor != _cachedArmorVisual)
        {
            _cachedArmorVisual = armor;

            // 准备帧：按装甲取官方 victory 序列（同 b21 索引语义 f00-f05），失败回退裸X b21。
            switch (armor)
            {
                case 1: _victory = BakedSpriteSheet.GetFalconSuperJumpVictoryFrames(); break;
                case 2: _victory = BakedSpriteSheet.GetShadowSuperJumpVictoryFrames(); break;
                case 3: _victory = BakedSpriteSheet.GetUltimateSuperJumpVictoryFrames(); break;
                default: _victory = BakedSpriteSheet.GetSuperJumpVictoryFrames(); break;
            }
            if (_victory == null || _victory.Length == 0)
                _victory = BakedSpriteSheet.GetSuperJumpVictoryFrames();

            // 【v106】上升/贴墙帧跟随当前 X 外观，走 HeroVisualController 的装甲 remap 链路。
            // 旧版直接 Get(CharacterId.X, ...) 硬编码裸 X → 盔甲X升腾上升变回普通X。
            var visual = HeroVisualController.Instance;
            _dash = visual != null ? visual.GetVisualFrames(Anim.Dash) : null;
            _crouch = visual != null ? visual.GetVisualFrames(Anim.Crouch) : null;
            if (_dash == null || _dash.Length == 0) _dash = BakedSpriteSheet.Get(CharacterId.X, Anim.Dash);
            if (_crouch == null || _crouch.Length == 0) _crouch = BakedSpriteSheet.Get(CharacterId.X, Anim.Crouch);

            _dashRot90 = new Sprite[_dash != null ? _dash.Length : 0];
            for (int i = 0; i < _dashRot90.Length; i++)
                _dashRot90[i] = BakedSpriteSheet.RotateSpriteContent(_dash[i], 90f);
            _crouchRot180 = new Sprite[_crouch != null ? _crouch.Length : 0];
            for (int i = 0; i < _crouchRot180.Length; i++)
                _crouchRot180[i] = BakedSpriteSheet.RotateSpriteContent(_crouch[i], 180f);
            string victorySrc = armor == 1 ? "falcon" : armor == 2 ? "shadow" : armor == 3 ? "ultimate" : "bareX";
            _log?.LogInfo($"[SILKasc] v111 frames rebuilt armor={armor} victory={(_victory != null ? _victory.Length : 0)} " +
                          $"dash={_dashRot90.Length} crouch={_crouchRot180.Length} " +
                          $"victorySrc={victorySrc}");
        }
    }

    private void Update()
    {
        var visual = HeroVisualController.Instance;
        if (visual == null) return;
        if (!MegaManXPlugin.ModEnabled || !MegaManXPlugin.InGameplay()
            || !HeroVisualController.ActiveTakeover
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.X)
        {
            if (_wasActive) { visual.SetSilkAscentOverride(null, false); _wasActive = false; _prevDashing = false; _prevNeedle = false; _roseFast = false; _atCeiling = false; _prevAtCeiling = false; _lastFramePhase = null; }
            return;
        }
        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) return;
        if (_rb == null) _rb = _hero.GetComponent<Rigidbody2D>();

        string state = ReadSuperJumpState();
        bool cSuper = false, cOnWall = false, onGround = false;
        try
        {
            var cs = _hero.cState;
            var t = cs.GetType();
            var f1 = t.GetField("superDashing", RefFlags);
            var f2 = t.GetField("superDashOnWall", RefFlags);
            if (f1 != null) cSuper = (bool)f1.GetValue(cs);
            if (f2 != null) cOnWall = (bool)f2.GetValue(cs);
            onGround = cs.onGround;
        }
        catch { }

        bool inputOk = TryReadSuperDashInput(out bool superHeld, out bool downHeld);

        // 【v106】FSM 真实状态：Inactive 时 cState.superDashing 已清，冲刺键不能误判成飞行。
        // 日志铁证：state='Inactive' ... ENTER dashing=True → 闪回 dashRot90 上升帧。
        bool fsmInactive = state == "Inactive" || state == "noFSM" || state == "err";
        // 骨钉抛出→等待命中屋顶→起跳预备：旧版这些状态 active=false，露出原生下蹲。
        bool needleWait = (IsState(state, "Needle") || IsState(state, "Throw Wait")
                           || IsState(state, "Wait Frame") || IsState(state, "Jump Antic")) && !cSuper;

        bool charging;
        if (inputOk)
            charging = superHeld && downHeld && onGround && !cSuper && !fsmInactive;
        else
            charging = IsState(state, "Charge");
        // 只有 cSuper 是可靠飞行判据；宽松输入分支必须排除 Inactive，防止冲刺闪回上升帧。
        bool dashing = cSuper || (!fsmInactive && inputOk && superHeld && !downHeld && !onGround);
        bool onWall = cOnWall || IsState(state, "Hit Wall");

        // 【2026-12-21 用户定案】到顶贴天花板：升腾期间 vy 曾冲到高速(_roseFast)，
        // 头顶顶住后 vy 掉到阈值以下且 cSuper 仍为真(=还在 superdash 状态) → 判定倒贴。
        // 贴侧墙(onWall)由 superDashOnWall 负责；这里是贴【顶】，两者帧都是 crouch 垂直翻转180°。
        float vy = _rb != null ? _rb.linearVelocity.y : 0f;
        if (dashing && vy > 6f) _roseFast = true;
        _atCeiling = dashing && _roseFast && vy <= 1.2f && !cOnWall;
        if (!dashing) { _roseFast = false; _atCeiling = false; }
        if (_atCeiling && !_prevAtCeiling)
            _log?.LogInfo($"[SILKasc] CEILING reached vy={vy:0.00} roseFast={_roseFast} state='{state}'");

        bool active = charging || needleWait || dashing || onWall || _atCeiling;

        if (_lastLoggedState != state)
        {
            _lastLoggedState = state;
            _log?.LogInfo($"[SILKasc] state='{state}' inputOk={inputOk} super={superHeld} down={downHeld} " +
                          $"gnd={onGround} cSuper={cSuper} cWall={cOnWall} vy={vy:0.00} ceil={_atCeiling} " +
                          $"=> charge={charging} needle={needleWait} dash={dashing} wall={onWall} active={active}");
        }

        if (!active)
        {
            if (_wasActive) { visual.SetSilkAscentOverride(null, false); _wasActive = false; _prevDashing = false; _prevNeedle = false; _roseFast = false; _atCeiling = false; _prevAtCeiling = false; _lastFramePhase = null; }
            return;
        }

        EnsureFrames();
        Sprite sprite = null;

        // 蓄力计时只用于 f0→f1/f2 的起步过渡；进入"骨钉抛出"独立计时。
        if (charging) _chargeElapsed += Time.unscaledDeltaTime;
        else _chargeElapsed = 0f;
        if (needleWait && !_prevNeedle) _dashElapsed = 0f;   // needleWait 阶段复用 _dashElapsed 作释放计时

        if (onWall || _atCeiling)
        {
            // ⑥ 到顶倒立贴墙 / 贴天花板：crouch 帧内容已旋转 180°（当前装甲），人偶 transform 保持 identity。
            // 【2026-12-21】贴天花板(atCeiling)时 cOnWall=false，过去漏掉停在上升帧；现在与贴墙同帧。
            sprite = Pick(_crouchRot180, 0);
        }
        else if (needleWait)
        {
            // ② 蓄力完成释放：前 0.10s 用第2/3帧 f1/f2 过渡（用户原案）
            // ③ 【v108 用户复核】之后骨钉抛出、等待命中屋顶 = f03(idx3)，不是 f04。
            //    用户实机看图定案：f03=等待屋顶；f04/f05=离地过渡。旧版错用 f04。
            if (_dashElapsed < 0.10f)
            {
                int k = (Mathf.FloorToInt(Time.unscaledTime * 14f) & 1) == 0 ? 1 : 2;
                sprite = Pick(_victory, k);
            }
            else sprite = Pick(_victory, 3);
        }
        else if (charging)
        {
            // ① 蓄力前 0.18s 保持第1帧 f0（站立握拳），之后短过渡到 f1/f2。
            // 旧版 0.18s 后无限 f1/f2 交替，而 f1 本身是蹲姿 → 用户看到"准备动作是下蹲"。
            // 现在 charging 阶段只在前 0.18s 给 f0、之后也保持 f0，把 f1/f2 移到 needleWait 释放瞬间。
            sprite = Pick(_victory, 0);
        }
        else if (dashing)
        {
            // 每次真正进入飞行都重置计时，避免上一轮残留导致跳过离地过渡帧。
            if (!_prevDashing) _dashElapsed = 0f;
            if (_dashElapsed < 0.10f)
            {
                // ④ 【v108 用户复核】离地过渡 = f04(idx4) + f05(idx5) 两帧序列。
                //    旧版只用 f05 一帧；用户实机看图定案 f04/f05 都是离地过渡。
                //    前 0.05s 用 f04、后 0.05s 用 f05，两帧都走完再进上升。
                sprite = Pick(_victory, _dashElapsed < 0.05f ? 4 : 5);
            }
            else
            {
                // ⑤ 上升：当前装甲 Dash 帧内容已旋转 +90°，头朝正上；人偶根节点不动
                sprite = Pick(_dashRot90, 0);
            }
        }

        if (!_wasActive)
        {
            _dashElapsed = 0f;
            _chargeElapsed = 0f;
            _log?.LogInfo($"[SILKasc] ENTER v106 charge={charging} needle={needleWait} dash={dashing} wall={onWall} state='{state}'");
        }
        if (dashing || needleWait) _dashElapsed += Time.unscaledDeltaTime;
        // 【v109 诊断】记录本次实际喂给渲染层的帧名（phase 变化时限频），
        // 用于定位"装甲 X 起步帧没显示"到底是没选中 b21 帧，还是渲染层被覆盖。
        string phaseTag = charging ? "charge" : needleWait ? "needle"
                        : _atCeiling ? "ceiling"
                        : (dashing && _dashElapsed < 0.10f) ? "liftOff"
                        : dashing ? "rise" : onWall ? "wall" : "?";
        if (phaseTag != _lastFramePhase)
        {
            _lastFramePhase = phaseTag;
            _log?.LogInfo($"[SILKasc][FRAME] armor={TuningConfig.Values.xArmorVisual} phase={phaseTag} " +
                          $"sprite={(sprite != null ? sprite.name : "NULL")}");
        }

        _prevDashing = dashing;
        _prevNeedle = needleWait;
        _prevAtCeiling = _atCeiling;
        _wasActive = true;
        visual.SetSilkAscentOverride(sprite, true, _atCeiling);
    }

    private static Sprite Pick(Sprite[] frames, int index)
    {
        if (frames == null || frames.Length == 0) return null;
        return frames[Mathf.Clamp(index, 0, frames.Length - 1)];
    }

    private static bool IsState(string state, string keyword)
        => !string.IsNullOrEmpty(state)
           && state.IndexOf(keyword, System.StringComparison.OrdinalIgnoreCase) >= 0;

    private string ReadSuperJumpState()
    {
        try
        {
            var ff = typeof(HeroController).GetField("superJumpFSM", RefFlags);
            object fsmComp = ff != null ? ff.GetValue(_hero) : null;
            if (fsmComp == null) return "noFSM";
            var fsmProp = fsmComp.GetType().GetProperty("Fsm", RefFlags);
            object fsm = fsmProp != null ? fsmProp.GetValue(fsmComp, null) : null;
            if (fsm == null) return "noFsm";
            var stateProp = fsm.GetType().GetProperty("ActiveStateName", RefFlags);
            return stateProp != null ? (stateProp.GetValue(fsm, null) as string ?? "?") : "noState";
        }
        catch { return "err"; }
    }

    private static System.Type AccessToolsType(string name)
    {
        foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(name);
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>
    /// 反射读原生 inputActions.SuperDash.IsPressed 与 inputActions.Down.IsPressed。
    /// 与 CombatInput.TryReadNativeDash 同构；返回 false 表示反射不到，走 FSM 字符串兜底。
    /// </summary>
    private bool TryReadSuperDashInput(out bool superHeld, out bool downHeld)
    {
        superHeld = downHeld = false;
        try
        {
            var ihType = AccessToolsType("InputHandler");
            if (ihType == null) return false;
            System.Reflection.PropertyInfo instProp = null;
            for (var t = ihType; t != null && instProp == null; t = t.BaseType)
                instProp = t.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var inst = instProp?.GetValue(null, null);
            if (inst == null) return false;
            var iaField = ihType.GetField("inputActions", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var actions = iaField?.GetValue(inst);
            if (actions == null) return false;
            var sdField = actions.GetType().GetField("SuperDash", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var downField = actions.GetType().GetField("Down", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var sd = sdField?.GetValue(actions);
            var down = downField?.GetValue(actions);
            if (sd == null || down == null) return false;

            if (!_inputReflectionTried)
            {
                _inputReflectionTried = true;
                _superDashIsPressed = sd.GetType().GetProperty("IsPressed");
                _downIsPressed = down.GetType().GetProperty("IsPressed");
                _log?.LogInfo($"[SILKasc] input reflect SuperDash.IsPressed={_superDashIsPressed != null} " +
                              $"Down.IsPressed={_downIsPressed != null}");
            }
            if (_superDashIsPressed == null || _downIsPressed == null) return false;
            superHeld = (bool)_superDashIsPressed.GetValue(sd, null);
            downHeld = (bool)_downIsPressed.GetValue(down, null);
            return true;
        }
        catch { return false; }
    }

    private void OnDisable()
    {
        HeroVisualController.Instance?.SetSilkAscentOverride(null, false);
        _prevDashing = false;
        _prevNeedle = false;
        _roseFast = false;
        _atCeiling = false;
    }
}
