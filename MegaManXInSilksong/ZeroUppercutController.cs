using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-06 X6 原版 1:1】Zero 地面升龙斩 Uppercut 位移状态机。
///
/// 原版铁证 refs/Mega-Man-X-Code-Red/Godot Project/scripts/entity/Player/Zero/
/// Entity_Player_Zero_saber_manager.gd：
///   :273-284 _do_attack("Uppercut")：
///       canAttackMoveInAir=false / current_state=IDLE / stop_movement()
///       hitbox=SABER_3 damage=6 linger=3 combo_value=5，播 "Uppercut"（body f0-3）
///   :428-438 animation_finished("Uppercut")：
///       velocity.y = -455 (Godot Y 向下为正 → 向上 455px/s)
///       x_momentum_velocity = 400 * PlayerDirection
///       current_state = JUMPING / CanVariableJumping=false，播 "Uppercut_intro"（body f4-7）
///   :456-457 Uppercut_intro 结束 → "Uppercut_Loop"（body f4-7 循环）
///   :123-132 Uppercut_Loop 每帧：
///       velocity.y > 0（开始下落）→ velocity.y *= 0.2、x_momentum *= 0.2 → "Uppercut_End"
///       velocity.y > -300 → Can_Combo = true
///   :472-473 Uppercut_End 结束 → current_state = FALLING
///
/// Godot 换算：jump_speed = 2*100/0.25 = 800px/s，故 455/800 = 0.56875 倍宿主 JUMP_SPEED；
///            walk speed=100px/s，故 400/100 = 4 倍走速的水平动量，逐帧 lerp 0.05 衰减。
/// 视觉帧由本状态机驱动 HeroVisualController.UppercutFrameOverride，与四段动画一一对应。
///
/// 【2026-12-06 位移根治】旧版在 Update 里推进计时、又在 Rise/Loop 的 FixedUpdate 里读
/// cState.onGround 判断“提前落地”。Unity 帧序是 FixedUpdate → 物理积分 → Update，
/// 起跳速度在 Update 里写入，下一次 FixedUpdate 时 cState.onGround 仍是上一物理帧的 true，
/// 于是刚起跳就被 BeginEnd()，日志表现为 `rise vy=10.58` 紧跟 `end: vy=10.58`。
/// 现在计时/推进/落地判定全部在 FixedUpdate，且只按 vy 由正转负判定顶点，
/// 不再读 onGround（真正的落地由宿主重力自然处理）。
///
/// 【2026-12-06 高度一致性根治】日志铁证：普通连放 rise=2.70，先跳一次再放 rise=0.50，
/// 起跳速度两次都是 18.60。根因是宿主 HeroController 的 prevGravityScale 被反复冲刺/
/// 跳跃污染（主冲刺控制器 ClampFallSpeed 注释同一个问题；异常那次正好打出
/// `[FALLdiag] vy=-22.68 -> cap=-22.00`）。Windup 把 gravityScale 设 0 后，宿主
/// AffectedByGravity(true) 把污染后的大重力恢复，上升段被提前压到顶点。
/// 现在整个升龙斩期间 gravityScale 恒锁 0，Y 由本控制器按 uppercutRiseGravity 手动
/// 积分，完全不读宿主重力 → 任何前置操作后高度一致。
/// </summary>
[DefaultExecutionOrder(10001)]
public sealed class ZeroUppercutController : MonoBehaviour
{
    public static ZeroUppercutController Instance { get; private set; }

    private enum Phase { None, Windup, Rise, Loop, End }
    private Phase _phase = Phase.None;

    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private int _dir;
    private float _elapsed;
    private float _momentumVx;
    private float _savedGravityScale = -1f;
    private bool _gravitySaved;
    private float _launchY;
    private float _apexY;
    // 【v119】火/电升龙特效独立帧推进：与身体帧解耦，按 phase 播 fx0/1/2→fx3/4/5循环→fx6/7。
    private float _fxLoopT;
    private int _fxLoopFrame = 3;
    // 【v19】震动改为释放瞬间触发；不再保留“砸地待震动”标志。
    private const string _loopClipName = "Uppercut_Loop";

    public bool IsActive => _phase != Phase.None;
    // 【v119】触发瞬间锁定的朝向，供视觉层升龙期间锁朝向、禁止空中换向。
    public bool LockedFacingRight => _dir >= 0;

    /// <summary>
    /// 【v74】X6 原版 Uppercut_Loop 下落段 velocity.y<-300 时 Can_Combo=true，
    /// 即升龙的可取消接招窗口只在 Loop/End（下落收招）段，起手/上升段不可取消。
    /// CombatManager 据此门控：上升段吞掉攻击输入（防连点打断导致下劈+空斩帧错乱），
    /// 下落段放行以保留「升龙后快速接下劈」手感。
    /// </summary>
    public bool CanComboCancel => _phase == Phase.Loop || _phase == Phase.End;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[UPPERCUT] ZeroUppercutController initialized");
    }

    /// <summary>由 CombatManager 分派 clip=="Uppercut" 时调用；调用方已确认地面 + 上方向键。</summary>
    public bool Trigger(int facingRight)
    {
        if (_phase != Phase.None) return false;
        if (TuningConfig.Values.uppercutEnabled == 0) return false;

        _hero = HeroController.instance;
        if (_hero == null || _hero.cState == null) return false;
        if (!_hero.cState.onGround || _hero.cState.dead || _hero.cState.recoiling) return false;
        _rb = _hero.GetComponent<Rigidbody2D>();
        if (_rb == null) return false;

        _dir = facingRight >= 0 ? 1 : -1;
        _elapsed = 0f;
        _momentumVx = 0f;
        _phase = Phase.Windup;
        // 【v119】特效独立帧推进复位：起手从 fx0，上升循环从 fx3。
        _fxLoopT = 0f;
        _fxLoopFrame = 3;

        // 【高度一致性双保险】清掉宿主跳跃残留：普通跳一次后 jumped_steps 会累加到
        // >= JUMP_STEPS_MIN 且落地不清零，之后升龙斩起跳时宿主 JumpReleased() 会
        // 把 vy 清零（rise 3.33→0.44）。Patch_UppercutNoJumpRelease 已在状态机
        // 活跃期短路它，这里再把字段本身清零，退出升龙斩后也不会残留影响下一次。
        ClearHostJumpState();

        // 起手 stop_movement()：水平动量归零、锁重力让角色稳定站在地面。
        float g = _rb.gravityScale;
        if (g > 0.01f) _savedGravityScale = g;
        _gravitySaved = _savedGravityScale > 0.01f;
        _rb.gravityScale = 0f;
        _rb.linearVelocity = new Vector2(0f, 0f);

        // 与下劈/天星击一致：立刻中断冲刺相位与冲刺跳残留动量，避免位移争夺。
        // 注意：绝不能调 CancelAttackPoseForDash() —— 它会清掉 CombatManager 刚通过
        // FireSaber 装好的 Uppercut 覆盖帧（_comboFrames/_overlayTimer），导致无贴图。
        MegaDashController.Instance?.CancelForDownSlash();

        // 覆盖帧生命周期交给本状态机，防止 0.3667s 自然播完后提前切回移动帧。
        var visual = HeroVisualController.Instance;
        if (visual != null) visual.UppercutFrameOverride = 0;
        // 【v19 用户纠正】震动是“释放时”的画面冲击，不是打到东西/砸地时；
        // 与受击同款 SmallShake，强度一致。外部 Cancel 不在这里，不会被误震。
        if (TuningConfig.Values.zeroUppercutLandingShake != 0)
            visual?.TriggerGameplayCameraShake();

        _log?.LogInfo($"[UPPERCUT] trigger dir={_dir} windup={TuningConfig.Values.uppercutWindup:0.000} " +
                      $"riseVyRatio={TuningConfig.Values.uppercutRiseVyRatio:0.000} " +
                      $"riseGravity={TuningConfig.Values.uppercutRiseGravity:0.00} " +
                      $"momentumMul={TuningConfig.Values.uppercutMomentumMul:0.00} " +
                      $"jumpSpeed={_hero.JUMP_SPEED:0.00} hostGravity={g:0.00}");
        return true;
    }

    /// <summary>执行序晚于宿主 FixedUpdate：物理帧推进四段状态，Update 只负责取帧。</summary>
    private void FixedUpdate()
    {
        if (_phase == Phase.None || _rb == null || _hero == null) return;

        // 【升龙斩中接冲刺根治】本控制器执行序 10001，晚于 MegaDashController：
        // 若玩家在升空途中按冲刺，冲刺相位已启动并写入 vx=18.15，但本控制器随后
        // 仍用 _momentumVx 写回 → 两者逐帧打架（日志 vx 在 18.2↔-1.0 震荡=停顿）。
        // X6 原版冲刺中断当前攻击，因此这里一旦检测到冲刺相位活跃就立刻让位 Cancel。
        var dash = MegaDashController.Instance;
        if (dash != null && dash.IsDashing)
        {
            _log?.LogInfo("[UPPERCUT] dash started during rise -> cancel, yield to dash");
            Cancel();
            return;
        }

        var cfg = TuningConfig.Values;
        float dt = Time.fixedDeltaTime;
        _elapsed += dt;

        // 全程锁 0：宿主 FixedUpdate 会在本控制器之前把 gravityScale 恢复成被污染的
        // prevGravityScale，这里每帧压回 0，Y 完全由本控制器显式积分。
        _rb.gravityScale = 0f;

        switch (_phase)
        {
            case Phase.Windup:
                // stop_movement()：站定，速度为 0，重力锁 0。
                _rb.linearVelocity = new Vector2(0f, 0f);
                if (_elapsed >= cfg.uppercutWindup) Launch();
                break;

            case Phase.Rise:
            case Phase.Loop:
                // 上冲/循环：Y 由本控制器按恒定重力积分（不受宿主污染），
                // X 是 x_momentum_velocity，逐帧 lerp(...,0,0.05)。
                StepAir(dt, cfg.uppercutRiseGravity);
                _momentumVx = Mathf.Lerp(_momentumVx, 0f, cfg.uppercutMomentumDecay);
                _rb.linearVelocity = new Vector2(_momentumVx, _rb.linearVelocity.y);
                // 【上升段判定盒】原版四段 clip 各有判定；我们只开了起手 Uppercut，
                // 升空后剑光全程却无判定。这里维持 Uppercut_Loop 判定窗常开（不清命中）。
                MeleeCombat.Instance?.KeepClipWindowAlive(_loopClipName);
                if (_rb.position.y > _apexY) _apexY = _rb.position.y;

                if (_phase == Phase.Rise)
                {
                    // Uppercut_intro 0.1333s 播 f4..f7；之后进 Loop 保持 f7。
                    float intro = Mathf.Max(0.05f, cfg.uppercutIntro);
                    if (_elapsed >= intro) { _elapsed = 0f; _phase = Phase.Loop; }
                }
                else
                {
                    // 原版 velocity.y > 0（Godot Y 向下为正，即开始下落）→ 切收招。
                    // Unity Y 向上为正，因此顶点就是 vy 从正变负的瞬间。
                    if (_rb.linearVelocity.y <= 0f || _elapsed >= cfg.uppercutLoopMax)
                        BeginEnd();
                }
                break;

            case Phase.End:
                // 收招：X 已乘 0.2，逐帧继续 lerp 衰减；Y 同样由本控制器积分。
                StepAir(dt, cfg.uppercutRiseGravity);
                _momentumVx = Mathf.Lerp(_momentumVx, 0f, cfg.uppercutMomentumDecay);
                _rb.linearVelocity = new Vector2(_momentumVx, _rb.linearVelocity.y);
                if (_elapsed >= cfg.uppercutEnd) Finish();
                break;
        }
    }

    /// <summary>反射清宿主的跳跃保持字段，杜绝 JumpReleased() 把升龙斩上升 vy 清零。</summary>
    private void ClearHostJumpState()
    {
        if (_hero == null) return;
        var t = _hero.GetType();
        const System.Reflection.BindingFlags F =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public;
        SetField(t, "jumped_steps", 0);
        SetField(t, "jumpReleaseQueuing", false);
        SetField(t, "jumpReleaseQueueSteps", 0);
        SetField(t, "jump_steps", 0);
        if (_hero.cState != null) _hero.cState.jumping = false;

        void SetField(System.Type type, string name, object value)
        {
            try
            {
                var f = type.GetField(name, F);
                if (f != null) f.SetValue(_hero, value);
            }
            catch { /* 字段缺失/只读保守跳过 */ }
        }
    }

    /// <summary>本控制器自研空气物理：半隐式欧拉，Y 按固定重力衰减，与宿主重力完全解耦。</summary>
    private void StepAir(float dt, float gravity)
    {
        float g = Mathf.Max(0f, gravity);
        float vy = _rb.linearVelocity.y - g * dt;
        _rb.linearVelocity = new Vector2(_rb.linearVelocity.x, vy);
    }

    private void Launch()
    {
        var cfg = TuningConfig.Values;
        // animation_finished("Uppercut")：velocity.y=-455, x_momentum=400*dir。
        // 宿主 JUMP_SPEED 是正值向上（decompiled HeroController:4007 直接赋给 vy）。
        float riseVy = Mathf.Max(0f, _hero.JUMP_SPEED) * Mathf.Max(0f, cfg.uppercutRiseVyRatio);
        _momentumVx = _dir * GetWalkSpeed() * Mathf.Max(0f, cfg.uppercutMomentumMul);

        // 起跳瞬间同样锁 0，避免宿主下一物理帧恢复重力。
        _rb.gravityScale = 0f;
        _rb.linearVelocity = new Vector2(_momentumVx, riseVy);
        _launchY = _rb.position.y;
        _apexY = _launchY;
        _elapsed = 0f;
        _phase = Phase.Rise;

        // 【上升段判定盒】开 Uppercut_Loop（原版上冲循环段的判定：pos(24,-42)/ext(20,24)），
        // 之后每物理帧 KeepClipWindowAlive 维持判定窗常开。跟随 liveCenter 自动升空。
        var melee = MeleeCombat.Instance;
        var visual = HeroVisualController.Instance;
        if (melee != null && visual != null)
        {
            float wpp = visual.CharacterBodyHeight / 46f;
            // 【v34】升龙斩属光剑段，跟三段斩统一34；下劈不受影响。
            melee.BeginClip(_loopClipName, visual.CharacterCenterWorld, _dir, wpp,
                            DamageService.ZeroComboSaberDamage());
            _log?.LogInfo($"[UPPERCUT] rise hitbox opened clip={_loopClipName} wpp={wpp:0.0000}");
        }

        _log?.LogInfo($"[UPPERCUT] launch vy={riseVy:0.00} momentumVx={_momentumVx:0.00} y={_launchY:0.00}");
    }

    /// <summary>只按视觉帧：计时已在 FixedUpdate 累加，这里绝不重复推进。</summary>
    private void Update()
    {
        if (_phase == Phase.None) return;
        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null || _rb == null) { Cancel(); return; }

        var visual = HeroVisualController.Instance;
        var cfg = TuningConfig.Values;
        // 【v121 对齐根治】火/电升龙：身体帧也跟着特效循环，特效严格走 idx=bodyFrame-2（1:1），
        // 与工作台 fx_i→c(i+2) 的调参基准完全一致 → 用户逐帧 tune 直接生效、不再分离。
        // 绿剑光(fxMode=0)保持原版：Loop 固定 c7，行为不变。
        int fxModeNow = visual != null ? visual.ActiveUppercutFxMode : 0;
        bool fxFollowBody = fxModeNow != 0;
        int frame;

        switch (_phase)
        {
            case Phase.Windup:
                // body f0..f3 起手（0.1667s），站定不动。
                frame = Mathf.Clamp(Mathf.FloorToInt(_elapsed / Mathf.Max(0.05f, cfg.uppercutWindup) * 4f), 0, 3);
                break;

            case Phase.Rise:
                // Uppercut_intro 0.1333s 播 f4..f7。
                frame = Mathf.Clamp(4 + Mathf.FloorToInt(_elapsed / Mathf.Max(0.05f, cfg.uppercutIntro) * 4f), 4, 7);
                break;

            case Phase.Loop:
                if (fxFollowBody)
                {
                    // 独立循环计时器推进 3/4/5，身体帧 = fx+2 = c5/c6/c7；
                    // 视觉层 idx=body-2 自然取到 fx3/4/5 → 与工作台 1:1 严格对齐。
                    _fxLoopT += Time.deltaTime;
                    float step = Mathf.Max(0.02f, cfg.uppercutElementFxLoopStep);
                    while (_fxLoopT >= step)
                    {
                        _fxLoopT -= step;
                        _fxLoopFrame = _fxLoopFrame >= 5 ? 3 : _fxLoopFrame + 1;
                    }
                    frame = Mathf.Clamp(_fxLoopFrame + 2, 5, 7);
                }
                else frame = 7;
                break;

            case Phase.End:
                frame = Mathf.Clamp(8 + Mathf.FloorToInt(_elapsed / Mathf.Max(0.05f, cfg.uppercutEnd) * 3f), 8, 10);
                break;

            default:
                return;
        }

        SetVisualFrame(visual, frame);
        // 【v121】不再独立设特效帧：特效严格跟身体帧(idx=body-2)，恢复 1:1。
        // 每帧清 -1 防止 v119 残留覆盖误触发 fxOverride。
        visual?.SetUppercutFxFrame(-1);
    }

    private void BeginEnd()
    {
        // Uppercut_Loop: velocity.y *= 0.2, x_momentum *= 0.2 → play Uppercut_End。
        var v = _rb.linearVelocity;
        if (v.y < 0f) v.y *= Mathf.Max(0f, TuningConfig.Values.uppercutFallCutMul);
        _rb.linearVelocity = new Vector2(v.x, v.y);
        _momentumVx *= Mathf.Max(0f, TuningConfig.Values.uppercutFallCutMul);
        _elapsed = 0f;
        // 【v19】收招不再震动；释放瞬间已在 Trigger 震过。
        _phase = Phase.End;
        _log?.LogInfo($"[UPPERCUT] end: vy={_rb.linearVelocity.y:0.00} momentumVx={_momentumVx:0.00} " +
                      $"rise={_apexY - _launchY:0.00}");
    }

    private static void SetVisualFrame(HeroVisualController visual, int frame)
    {
        if (visual != null) visual.HoldUppercutVisual(frame);
    }

    private float GetWalkSpeed()
    {
        // 与 MegaDashController.HostRunSpeed 同源（宿主 RUN_SPEED 字段反射）。
        return MegaDashController.HostRunSpeed;
    }

    private void Finish()
    {
        var visual = HeroVisualController.Instance;
        if (visual != null) visual.ReleaseUppercutVisual();
        MeleeCombat.Instance?.EndClipIfUppercutLoop();
        _phase = Phase.None;
        _momentumVx = 0f;
        // 交还宿主重力。触发前的 gravityScale 可能已被前序跳跃/冲刺污染（正是变矮的根因），
        // 因此无条件优先恢复宿主标准 DEFAULT_GRAVITY；缺失时才退回备份值，
        // 避免把被污染的大重力留在宿主身上影响后续普通跳。
        float restore = -1f;
        if (_hero != null && _hero.DEFAULT_GRAVITY > 0.01f) restore = _hero.DEFAULT_GRAVITY;
        else if (_gravitySaved && _savedGravityScale > 0.01f) restore = _savedGravityScale;
        if (restore > 0.01f) _rb.gravityScale = restore;
        _gravitySaved = false;
        _log?.LogInfo($"[UPPERCUT] finished -> FALLING rise={_apexY - _launchY:0.00} restoreGravity={restore:0.00}");
    }

    /// <summary>外部强制中断（切人/死亡/过场）：必须还原重力与视觉覆盖。</summary>
    public void Cancel()
    {
        // 【v19】非升龙斩招式也会调这里做互斥；不在升龙状态时必须空操作，
        // 否则 Finish() 会无故恢复重力/清视觉计时器，干扰新招式。
        if (_phase == Phase.None) return;
        // 震动只在 Trigger 释放瞬间发；外部中断不会额外震动。
        Finish();
    }
}
