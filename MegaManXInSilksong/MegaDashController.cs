using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

public enum MegaDashPhase
{
    None,
    Start,      // DASH_START：3 帧 @40fps（地面）
    Dashing,    // DASHING：DashTimer 0.5s（地面）
    Skid,       // DASH_SKID：7 帧 @24fps（地面，仅无方向输入时）
    AirDash,    // AIRDASH：0.5s，velocity.y = 0（EntityPlayer.gd:370-378）
}

/// <summary>
/// 洛克人 X/Zero 的冲刺，按 Code Red EntityPlayer.gd 的状态机 1:1 转译（X6 基准）。
///
/// 【第8次纠错·2026-11-30】用户实机"冲刺像浮空、速度不快还会下落 / 地面冲刺后
/// 停顿一下再前进"，核对源码后确认三处结构性错误：
///
/// 1) 速度单位错配。源码 :569 的普通移动是 `x_velocity = speed * (delta*66) * dir`，
///    :427 冲刺是 `(DashSpeed + max(dash_boost,0)) * (delta*66)`，两者用同一套
///    "px/物理帧"单位。旧实现把 100/200 按 `角色身高/46` 换算成 Unity 世界单位，
///    但丝之歌宿主自己的走路速度与这个几何换算不成比例 —— 实测冲刺比宿主普通
///    跑步还慢，于是"像浮空"。现在改为**以宿主自身走路速度为基准自适应校准**：
///    `unit = 观测到的宿主走路速度 / BaseSpeed(100)`，所有源码 px 速度乘 unit。
///    这样 DashSpeed=200 恒等于宿主走路速度的 2 倍，boost 与 delta*66 的比例
///    也原样保留，不依赖任何猜测的常数。
///
/// 2) AIRDASH 的 `velocity.y = 0` 只在 FixedUpdate 写。宿主 HeroController 会在
///    Update 里重新施加重力覆盖 Y，物理步拿到的是被覆盖后的速度 → 实机一路下坠。
///    现在在 LateUpdate（本渲染帧最后一次写入）兜底，仅 AIRDASH 相位生效。
///
/// 3) 状态转移读错。源码 :636-640 DashCancel 与 :997-1005 _on_Dash_timer_timeout：
///      DASHING 超时/松开 dash：`if dir != 0: RUNNING`（继续跑）`else: DASH_SKID`
///      AIRDASH 超时/松开：`FALLING`，但 IsDashJumping 保留 → 高速延续到落地
///    旧实现一律 BeginSkid() 做 0.29s 的 `lerp(x,0,0.3)`，把速度抹到 0 再让宿主
///    重新加速 → 实机"停一下再前进"。现在有方向输入时直接交还宿主继续跑。
///
/// 【源码重力】#:543-548 的 Gravity 排除列表含 AIRDASH，但不含 DASH_START/DASHING
/// /DASH_SKID（地面状态，重力自然被地面吸收）。除 AIRDASH 外一律只写 X。
/// </summary>
[DefaultExecutionOrder(10000)]
public sealed class MegaDashController : MonoBehaviour
{
    public static MegaDashController Instance { get; private set; }

    private ManualLogSource _log;
    private Rigidbody2D _rb;

    // 【X6 1:1】常量来自 X6Data（由 EntityPlayer.gd 机械导出），不再手抄。
    // 【实时调参】乘 tuning.json 的 dashSpeedMul（默认 1.0，行为不变）
    private static float DashSpeedPx => X6Data.DashSpeed * TuningConfig.Values.dashSpeedMul;  // :49 = 200
    private static float DashBoostPx => X6Data.DashBoostInitial;       // :771/:1089 = 110
    private static float MaxDashDuration => X6Data.DashTimerSeconds;   // :795 = 0.5
    private const float StartDuration = 3f / 40f;   // Dash_start 3 帧 @40fps
    private const float SkidDuration = 7f / 24f;    // Dash_skid 7 帧 @24fps
    // 源码 `delta*66` 的 delta 是 Godot 物理步长 1/60，是固定系数，
    // 与 Unity 的 Time.fixedDeltaTime 无关（旧实现用 0.02*66=1.32，偏大 20%）。
    private const float PhysicsFactor = (1f / 60f) * X6Data.DashPhysicsReferenceFps;  // = 1.1

    public MegaDashPhase Phase { get; private set; } = MegaDashPhase.None;
    public bool IsDashing => Phase == MegaDashPhase.Start
                          || Phase == MegaDashPhase.Dashing
                          || Phase == MegaDashPhase.AirDash;
    /// <summary>供 Harmony 重力补丁判断：AIRDASH 期间禁止宿主施加重力。</summary>
    public bool IsAirDash => Phase == MegaDashPhase.AirDash;
    /// <summary>冲刺跳/空冲后的高速飞行状态（Phase 可能已回 None，但仍保持 X6 满速）。</summary>
    public bool IsDashJumping => _isDashJumping;

    /// <summary>【2026-12-06 按键读取日志】供 CombatInput 打点：空中冲刺是否还可用。</summary>
    public bool AirDashAvailable => _airDashAvailable;

    private static FieldInfo _runSpeedField;
    /// <summary>
    /// 【速度叠加根治】宿主 HeroController.RUN_SPEED 是 inspector 序列化的真实走路速度。
    /// 旧实现每帧从 Rigidbody 采样"走路速度"并反馈进 dash 倍率；一旦采样到我们自己
    /// 写的高速（或 FSM 残留速度），下一次冲刺更快，形成正反馈 → 用户实机
    /// "多次叠加到极快"。改为直接读常量字段，永远不会自激。
    /// </summary>
    public static float HostRunSpeed
    {
        get
        {
            var hero = HeroController.instance;
            if (hero == null) return 6f;
            if (_runSpeedField == null)
                _runSpeedField = typeof(HeroController).GetField("RUN_SPEED",
                    BindingFlags.Public | BindingFlags.Instance);
            float v = _runSpeedField != null ? (float)_runSpeedField.GetValue(hero) : 0f;
            return v > 0.01f ? v : 6f;
        }
    }

    public string AnimName
    {
        get
        {
            switch (Phase)
            {
                case MegaDashPhase.Start: return Anim.DashStart;
                case MegaDashPhase.Dashing: return Anim.Dash;
                case MegaDashPhase.Skid: return Anim.DashSkid;
                case MegaDashPhase.AirDash:
                    // Entity_Player_X_animation.gd AIRDASH / Zero_animation.gd AIRDASH：
                    // 先播 Dash_start/Dash_in，再保持 Dash/Dash_Loop。
                    return (MaxDashDuration - _phaseTimer) < StartDuration
                        ? Anim.DashStart : Anim.Dash;
                default: return null;
            }
        }
    }

    private float _phaseTimer;
    private float _boost;
    private int _dir = 1;

    // px → 宿主世界单位/秒 的比例，由 RUN_SPEED/BaseSpeed 直接算（无反馈环）。
    private float _unit = 0.06f;
    private float _lastDashEndTime = -10f;
    // AIRDASH 期间关闭宿主重力，退出时恢复原值（防止 Host AffectedByGravity 缓存 0）。
    private float _savedGravityScale = -1f;
    // 【浮空根因·2026-12-01】宿主 AffectedByGravity 补丁可能已把 gravityScale 缓存成 0，
    // 起冲瞬间若直接保存这个 0，EndDash 恢复后重力永久关闭 → 空中一路匀速浮空。
    // 这里缓存最后一次读到的正数，作为恢复时的可靠基准。
    private float _normalGravity = -1f;

    // 源码 AirDashCount：离地后只有一次空中冲刺，落地恢复。
    private bool _airDashAvailable = true;
    // 【2026-12-06 密集下劈冲刺漏触发根治】pogo 命中的动画事件比按键晚 1~3 帧
    // （日志铁证 f=7704 按冲刺 airOK=0 被拒、f=7706 才 RefreshAirDash）。
    // 旧版被拒时无条件 ConsumeDashPressed() 清掉锁存 → 玩家必须再按一次，
    // 体感就是"下劈两次才重置一次冲刺"。这里到锁存时刻起缓冲一小段时间，
    // 期间 pogo 刷新一到 airOK=true 就自动兑现这次按键。
    private float _dashInputBufferedUntil;
    // 【2026-12-03 攀墙重置空冲】攀墙期间只重置一次，离开墙后允许再次触发。
    private bool _wallAirResetDone;
    // 源码 IsDashJumping（:72/:371/:573/:880）：空中冲刺 / 冲刺跳之后，
    // 落地之前持续以 (DashSpeed+boost)*(delta*66)*dir 高速移动。
    private bool _isDashJumping;

    // 【2026-12-02 问题2根治】冲刺跳的空中动量：方向锁定起跳方向、大小随离地时间
    // 衰减。旧实现每帧用 liveDir(实时输入)×满速硬覆盖，松手保持满速、按反向立刻
    // 满速倒冲 → "惯性奇怪 + 莫名后退"。改为带衰减的一次性动量，衰减后交还宿主。
    private int _carryDir = 1;
    private float _carrySpeed;
    private float _carryAge;
    // 【冲刺跳诊断】每 0.1s 打一次起跳后的实际速度，供实机确认"高速是否维持"。
    private float _carryDiagNext;
    // 【v167】过场期间暂停速度写入、过场结束第一帧清掉冲刺带速（对齐 FalconFlightController）。
    private bool _transitionedWhileActive;
    // 【空冲水平诊断】每 0.1s 打一次空冲的实际 Y 速度与重力，确认无下坠。
    private float _airDashDiagNext;
    // 【2026-12-02 冲刺跳高速丢失根治】起跳当帧宿主 onGround 仍为 true，
    // Update 开头的 `if(onGround) _isDashJumping=false` 会在下一帧把刚设的动量清掉，
    // 表现"地面冲刺起跳进不了高速"。这里记录一个宽限时间戳：起跳后 0.12s 内
    // 即使 onGround 仍 true 也不清 _isDashJumping（宿主跳跃在物理帧才真正离地）。
    private float _dashJumpGraceUntil;
    // 【2026-12-03 二次加速根治】本次离地是否已经注入过冲刺跳动量。
    // 空中二段跳 / 空冲相位按跳时若再次走冲刺跳分支，会用未衰减完的 boost
    // 重算 carriedVx 二次注入满速（日志：carry=18.28 之上又叠一份）→ 二次加速。
    // X6 原版冲刺跳只在地面冲刺起跳时发生一次，空中按跳是普通二段跳（宿主处理）。
    private bool _dashJumpLaunched;
    // 【2026-12-02 冲刺跳高速丢失·真正根因】X6 原版 IsDashJumping 是"持续满速
    // 直到落地"（EntityPlayer.gd :72/:371/:573/:880），根本没有限时衰减。
    // 旧实现人为加了 CarryDecaySeconds=0.22f 二次衰减 carry=speed*(1-k)^2：
    // 实测起跳 carry≈18.2（走路 8.25 的 2.2 倍），但 0.1s 时 k≈0.45 → carry≈5.5
    // 已经低于走路速度，0.22s 直接归零 —— 玩家看到的就是"一起跳就变慢、
    // 根本进不了高速"。这是反复修宽限期/LateUpdate 都没用的真正原因。
    // 现在：非风场恢复 X6 原版——持续满速到落地（落地由 Update 开头清标志）；
    // 丝之歌特有的风场/入水是例外：直接清动量交还宿主物理（见 default 分支与入水处理），
    // 避免满速与 updraft/水面物理叠加导致抛飞/滑行。

    private int _physicsTicks;
    // 当前是否处于风场/上升气流（每帧从 cState 刷新）。
    // 风场中 AIRDASH 不能锁 y=0 / 关重力，否则宿主的 updraft 上升速度被吃掉。
    private bool _inAirflow;
    // 【2026-12-03 风场减速时机修正】仅在"处于风场且点跳跃进入上升状态"后才减速。
    // 只进入风场（未跳）时保持 X6 原版高速——旧实现一进风场就清动量，不符合原版。
    // 上升状态判定：cs.inUpdraft(上升气流) && cs.jumping(宿主跳跃标志)。
    private bool _windRiding;
    private bool _wasWindRiding;
    // 【v193】真正的上升气流才清冲刺动量：cs.inUpdraft 或 brollyControl 的 Updraft FSM。
    // cs.inWindRegion 仅代表场景/触发体积标记（场景 isWindy 会直接 AddWind），
    // 不能作为清动量的依据，否则无可见风场处冲刺跳会被瞬间降速。
    private bool _realUpdraftRide;
    // 记录已重置过 air moves 的风场段，避免上升期间每帧重复重置。
    private bool _windAirResetDone;
    private bool _wasInAirflow;
    // 【2026-12-05 受击速度异常兜底】Patch_RecoilCancelsDash 只 hook 了
    // Recoil(bool,bool)；宿主还有 Recoil(int,float) 与 FSM 直接注入击退的路径。
    // 用 cs.recoiling 上升沿兜底，任意受击路径都清高速状态。
    private bool _wasRecoiling;
    // 【2026-12-03 浮空高速根治·二次修正】用户明确：高速压制唯一判据 = 丝之歌浮空。
    // 反编译发现两处 floating：HeroControllerStates.floating（HK 继承，被
    // cocoonFloatRoutine/ThrowTool/Attack 等清 false，置位由 FSM 反射完成）与
    // HeroController.floating（配 FLOAT_SPEED / umbrellaFSM "FLOAT" 事件 / CanFloat，
    // 才是 brolly 能力的浮空标志）。上一版只读 cState.floating，实测 FLOATdiag=0
    // 条 → 极可能一直在读错字段。本版两个字段都认，任一为 true 即压制。
    private bool _floating;
    private bool _wasFloating;
    private float _floatDiagNext;
    // 【2026-12-03 诊断降噪】只在关键字段真正变化时打印 FLOATdiag，
    // 静止站立时不再每 0.25s 刷一条把过门诊断日志淹没。
    private string _lastFloatDiagKey;
    private static FieldInfo _heroFloatingField;
    /// <summary>反射读 HeroController.floating（编译引用里该字段不可见）。</summary>
    private static bool ReadHeroFloating(HeroController hero)
    {
        if (hero == null) return false;
        if (_heroFloatingField == null)
            _heroFloatingField = typeof(HeroController).GetField("floating", RefFlags);
        if (_heroFloatingField == null) return false;
        try { return (bool)_heroFloatingField.GetValue(hero); }
        catch { return false; }
    }

    // 【2026-12-03 浮空判据根治·FSM 真源】日志 489 条 FLOATdiag 全部 cs=False
    // hero=False —— cState.floating 与 HeroController.floating 都不是 brolly 浮空的
    // 有效标志。反编译铁证：StartFloat() 只做 umbrellaFSM.SendEvent("FLOAT")；
    // CanFloat() 只查 PlayerData.hasBrolly / cState.onGround / swimming / wallSliding
    // 等，完全不读 floating 字段。真正的浮空开关是 FsmBool isUmbrellaActive 与
    // umbrellaFSM / fsm_brollyControl 的 ActiveStateName。
    private const System.Reflection.BindingFlags RefFlags =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
        | System.Reflection.BindingFlags.Instance;
    private static FieldInfo _umbrellaActiveField;
    private static FieldInfo _umbrellaFsmField;
    private static FieldInfo _brollyControlFsmField;

    private static string ReadFsmState(object fsmComponent)
    {
        if (fsmComponent == null) return "null";
        try
        {
            var fsmProp = fsmComponent.GetType().GetProperty("Fsm", RefFlags);
            object fsm = fsmProp != null ? fsmProp.GetValue(fsmComponent, null) : null;
            if (fsm == null) return "noFsm";
            var stateProp = fsm.GetType().GetProperty("ActiveStateName", RefFlags);
            return stateProp != null ? (stateProp.GetValue(fsm, null) as string ?? "?") : "noState";
        }
        catch { return "err"; }
    }

    // brolly 浮空状态（按住跳缓降）：Float / Inflate / Cooldown / Antic。
    // 【注意】不含 Updraft —— 风场浮空是另一套判据，二者互不冲突。
    private static bool IsFloatStateName(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        return s.IndexOf("float", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("brolly", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("umbrella", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("inflate", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("cooldown", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("antic", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("glide", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("hover", System.StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>风场浮空状态：FSM Updraft（EnterUpdraft 发 UPDRAFT ENTER）。</summary>
    private static bool IsUpdraftStateName(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        return s.IndexOf("updraft", System.StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 浮空真源：FsmBool.isUmbrellaActive.Value / brolly FSM 状态名。
    /// 返回是否 brolly 浮空；风场 Updraft 通过 bFSM 状态单独回传，二者互不冲突。
    /// </summary>
    private static bool ReadUmbrellaFloating(HeroController hero, out string diag, out string brollyState)
    {
        diag = "";
        brollyState = "null";
        if (hero == null) return false;

        bool active = false;
        try
        {
            if (_umbrellaActiveField == null)
                _umbrellaActiveField = typeof(HeroController).GetField("isUmbrellaActive", RefFlags);
            object fsmBool = _umbrellaActiveField != null ? _umbrellaActiveField.GetValue(hero) : null;
            if (fsmBool != null)
            {
                var vp = fsmBool.GetType().GetProperty("Value", RefFlags);
                object v = vp != null ? vp.GetValue(fsmBool, null) : null;
                if (v is bool) active = (bool)v;
            }
            diag = "umbrella=" + active;
        }
        catch (System.Exception e) { diag = "umbrellaErr=" + e.Message; }

        if (_umbrellaFsmField == null)
            _umbrellaFsmField = typeof(HeroController).GetField("umbrellaFSM", RefFlags);
        string st1 = ReadFsmState(_umbrellaFsmField != null ? _umbrellaFsmField.GetValue(hero) : null);

        if (_brollyControlFsmField == null)
            _brollyControlFsmField = typeof(HeroController).GetField("fsm_brollyControl", RefFlags);
        string st2 = ReadFsmState(_brollyControlFsmField != null ? _brollyControlFsmField.GetValue(hero) : null);
        brollyState = st2;

        diag += " uFSM=" + st1 + " bFSM=" + st2;
        return active || IsFloatStateName(st1) || IsFloatStateName(st2);
    }

    // 【2026-12-03 浮空开关拆分】两套浮空判据独立、互不冲突：
    //   brolly 浮空：FSM Float/Inflate/Cooldown（按住跳缓降）
    //   风场浮空  ：FSM Updraft（EnterUpdraft 发 UPDRAFT ENTER，走 brollyControl）
    // 各自受 tuning.json 的 floatSlowEnabled / windFloatSlowEnabled 控制。
    private bool _windFloating;
    private bool _wasWindFloating;
    private bool FloatSlowOn => TuningConfig.Values.floatSlowEnabled != 0;
    private bool WindFloatSlowOn => TuningConfig.Values.windFloatSlowEnabled != 0;
    /// <summary>是否需要压制冲刺高速（两套浮空各自受开关控制）。</summary>
    private bool HighSpeedSuppressed =>
        (FloatSlowOn && _floating) || (WindFloatSlowOn && _windFloating);

    // 【2026-12-02 冲刺键位统一】旧的 PlayMaker 转接字段已全部移除：
    // 冲刺输入现在唯一来源是 CombatInput 直读丝之歌原生 HeroActions.Dash。
    private float _dashRetriggerLockUntil;
    public int DebugVanillaDashCount => 0;   // 保留属性供 HUD 显示（恒 0：不再有转接路径）

    private Vector2 _desiredVel;

    private sealed class Ghost
    {
        public SpriteRenderer Renderer;
        public float Life;
        public Color[] Palette;
        public Sprite SourceSprite;   // 生成时的人物身体帧，用于 tracking 同步判断
        public CharacterId Character; // 原版 switch_character() 会清空旧角色的残影
        public bool FollowParent;     // v190：挂在角色视觉父节点下自动跟随平移
        public int Mode;              // v191：0=原地拖尾+收拢(v189)，1=子节点跟随(v190)
    }
    private readonly List<Ghost> _ghosts = new List<Ghost>();
    // 【v190】按时间节流生成（原版每 4 物理帧 ≈ 0.06s @60fps），
    // 取代 v188 的「每 4 渲染帧」：144fps 下旧节流 0.028s 一个会堆 5~6 个糊成一团。
    private float _ghostSpawnClock;
    // 【v191】仅模式 0（原地拖尾）在冲刺/高速停止时收拢到人物身上
    private bool _ghostConverging;
    // 原版 Par_Ghost_Type_2.tscn shader：COLOR.rgb = hit_color.rgb (2.5 过曝白)，
    // COLOR.a = texture(TEXTURE,UV).a；modulate 再乘三色数组与 alpha。
    // Unity SpriteRenderer.color 只能乘算，故 CPU 侧按源帧 alpha 生成纯白剪影缓存。
    private static readonly Dictionary<Sprite, Sprite> _silhouetteCache = new Dictionary<Sprite, Sprite>();
    private const float GhostHitBrightness = 2.5f;
    // 【实时调参】残影生存秒数（默认 0.15 = 源码 Timer 0.05s × 3 色）
    private static float GhostLifetime => TuningConfig.Values.ghostLifetime;
    // 源码 spawn_ghost() :1187-1197 的三色循环；X 深蓝，Zero 暗红。
    private static readonly Color[] XGhostColors =
    {
        new Color(24f/255f, 64f/255f, 160f/255f),
        new Color(0f, 40f/255f, 120f/255f),
        new Color(0f, 16f/255f, 96f/255f),
    };
    private static readonly Color[] ZeroGhostColors =
    {
        new Color(144f/255f, 8f/255f, 0f),
        new Color(112f/255f, 0f, 0f),
        new Color(72f/255f, 0f, 0f),
    };

    // 【Dash_jet_effect】EntityPlayer_X/Zero.tscn 的常驻 AnimatedSprite：
    // 7 帧 @26fps，第 7 帧 null（隐藏）。起冲时 frame=0，播完自然消失。
    private GameObject _jetObject;
    private SpriteRenderer _jetRenderer;
    private Sprite[] _jetFrames;
    private float _jetAge;
    // 尾焰图集按角色分别加载（X=dash_jet.png / Zero=dash_jet_z.png），
    // 旧代码只加载一次会在切角色后串用素材。记录加载角色，切换后强制重载。
    // 【纠错】用户截图里的黄色大椭圆经核对是 Zero spin 的黄色月牙剑光帧，
    // 不是尾焰；此处按角色重载仍是正确的健壮性修复，但与那个椭圆无关。
    private CharacterId _jetLoadedFor = CharacterId.X;
    private bool _jetLoaded;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("MegaDashController initialized (X6 DASH_START/DASHING/AIRDASH/DASH_SKID, host-speed calibrated).");
    }

    /// <summary>
    /// 【异常加速根因·2026-12-01】宿主受击 Recoil 直接把 RECOIL_HOR_VELOCITY 注入
    /// Rigidbody.linearVelocity，我们的 dash 状态机同帧仍写 _desiredVel（3.1 倍走路速度），
    /// 两个速度叠加 → 实机"冲刺时受击瞬间弹射到极快"。
    /// 正确行为（X6 HITSTUNNED）：受击立刻中断冲刺/冲刺跳，速度归宿主击退。
    /// </summary>
    public void NotifyHeroRecoil()
    {
        if (Phase == MegaDashPhase.AirDash && _rb != null && _savedGravityScale >= 0f)
        {
            _rb.gravityScale = _savedGravityScale;
            _savedGravityScale = -1f;
        }
        Phase = MegaDashPhase.None;
        _phaseTimer = 0f;
        _isDashJumping = false;
        _desiredVel.x = 0f;
        _lastDashEndTime = Time.unscaledTime;
        // 【2026-12-05 受击速度异常根治】旧版只清 Phase/_isDashJumping/_desiredVel.x，
        // 漏了这四个动量字段：受击后 Phase=None 但 _dashJumpGraceUntil 仍在未来，
        // 落地分支不清 _isDashJumping（虽然已 false）、_carrySpeed 仍留满速；
        // 更糟的是下一帧 dashPressed 命中宽限期判断 → 立刻重新注入高速。
        // X6 HITSTUNNED 必须把全部高速动量一次清空。
        _carrySpeed = 0f;
        _boost = 0f;
        _dashJumpGraceUntil = 0f;
        _dashJumpLaunched = false;
        StopJet();
    }

    private void Update()
    {
        if (!HeroVisualController.ActiveTakeover || !MegaManXPlugin.InGameplay())
        {
            ResetState();
            return;
        }

        var hero = HeroController.instance;
        if (hero == null) return;
        var cs = hero.cState;
        _rb = hero.GetComponent<Rigidbody2D>();

        // 【2026-12-05 受击速度异常兜底】任意受击路径（含未 hook 的 Recoil 重载 /
        // FSM 注入）只要 cs.recoiling 上升沿就清全部高速状态，避免冲刺/高速移动
        // 受击后仍残留 _carrySpeed/_boost 造成速度异常。
        bool recoiling = cs != null && cs.recoiling;
        if (recoiling && !_wasRecoiling && (Phase != MegaDashPhase.None || _isDashJumping))
        {
            _log?.LogDebug("[MMX][HURTdiag] recoiling edge -> clear dash/carry momentum");
            NotifyHeroRecoil();
        }
        _wasRecoiling = recoiling;

        // 直接读宿主常量，不再从 Rigidbody 反馈采样（那是速度无限叠加的根因）。
        _unit = Mathf.Clamp(HostRunSpeed / X6Data.BaseSpeed, 0.002f, 1f);
        // 刷新风场标志：上升气流/风中时冻结 y=0 会破坏大黄蜂的风场飞行。
        _inAirflow = cs != null && (cs.inUpdraft || cs.inWindRegion);
        // 【2026-12-03 风场减速时机】"上升状态"= 风场 + 宿主跳跃标志。
        // 只进风场不跳 → _windRiding=false → 保持 X6 高速（不再一进风场就减速）。
        // 点跳跃进入上升 → _windRiding=true → 减速 + 重置二段跳/空中冲刺（丝之歌逻辑）。
        _windRiding = _inAirflow && cs != null && cs.jumping;
        bool windRideStarted = _windRiding && !_wasWindRiding;
        _wasWindRiding = _windRiding;
        if (!_windRiding) _windAirResetDone = false;   // 离开上升状态，允许下次重新重置

        // 【2026-12-03 浮空高速根治·双字段】两个字段都认（见字段声明处反编译说明）。
        // 高速期间开浮空会变成"高速浮空"，必须清动量。
        // 上升沿清一次（覆盖任意相位），并靠下方 default/StartDash 判据持续压制。
        bool heroFloating = ReadHeroFloating(hero);
        string umbrellaDiag, brollyState;
        bool umbrellaFloating = ReadUmbrellaFloating(hero, out umbrellaDiag, out brollyState);
        // 【两套浮空独立判据】brolly 浮空走 Float/Inflate；风场浮空走 Updraft，互不冲突。
        _floating = (cs != null && cs.floating) || heroFloating || umbrellaFloating;
        _windFloating = IsUpdraftStateName(brollyState);
        // 【v193】仅在宿主明确进入上升气流（EnterUpdraft → cs.inUpdraft）或
        // brollyControl 处于 Updraft FSM 时，才把「按跳」视为需要清动量的乘风上升。
        // 仅 cs.inWindRegion（场景 isWindy / 不可见 WindRegion 静态计数）不清动量。
        _realUpdraftRide = cs != null && cs.jumping && (cs.inUpdraft || _windFloating);
        // 诊断降噪：把易变字段量化成 key，只有变化（或距上次 3s 心跳）才打印。
        // 之前每 0.25s 无条件打一条，静止时把过门诊断全淹没了。
        {
            float diagVx = _rb != null ? _rb.linearVelocity.x : 0f;
            string key = $"cs={(cs != null && cs.floating)} hero={heroFloating} {umbrellaDiag} " +
                         $"brolly={_floating}(on={FloatSlowOn}) " +
                         $"windUpdraft={_windFloating}(on={WindFloatSlowOn}) " +
                         $"updraft={(cs != null && cs.inUpdraft)} " +
                         $"windReg={(cs != null && cs.inWindRegion)} " +
                         $"suppressed={HighSpeedSuppressed} " +
                         $"phase={Phase} dashJump={_isDashJumping} vx={diagVx:0.0}";
            if (key != _lastFloatDiagKey || Time.unscaledTime >= _floatDiagNext)
            {
                _lastFloatDiagKey = key;
                _floatDiagNext = Time.unscaledTime + 3f;
                _log?.LogDebug($"[MMX][FLOATdiag] {key}");
            }
        }
        bool floatStarted = HighSpeedSuppressed && !(_wasFloating || _wasWindFloating);
        _wasFloating = _floating;
        _wasWindFloating = _windFloating;
        if (floatStarted && (_isDashJumping || IsDashing))
        {
            if (IsDashing) EndDash();
            _isDashJumping = false;
            _carrySpeed = 0f;
            _dashJumpGraceUntil = 0f;
            _desiredVel.x = _rb != null ? _rb.linearVelocity.x : 0f;
            _log?.LogDebug($"[MMX][FLOATdiag] float started (brolly={_floating} wind={_windFloating}) -> dash carry cleared");
        }
        // 【2026-12-03 BUG A 修复】风场中悬浮无法刷新二段跳/冲刺。
        // 根因：原生丝之歌"进入上升气流"会 ResetAirMoves(刷新二段跳/空冲)，
        // 我们只在 _windRiding(=inAirflow && cs.jumping) 上升沿重置；悬浮时
        // cs.jumping=false → _windRiding 恒 false → 重置分支死锁。
        // 修复：风场浮空(_windFloating=Updraft FSM)或 brolly 浮空(_floating)的
        // 上升沿也触发一次重置，与"按跳进入上升"两条路径并存。
        // 注意：只重置空中动作次数，不清空浮空状态/不注入高速（减速逻辑独立）。
        bool airRefreshEdge = (floatStarted && WindFloatSlowOn && _windFloating)
                           || (floatStarted && FloatSlowOn && _floating);
        if (airRefreshEdge && !_windAirResetDone)
        {
            ResetHeroAirMoves();
            _airDashAvailable = true;
            _windAirResetDone = true;
            _log?.LogDebug("[MMX][FLOATdiag] float entered airflow -> ResetAirMoves + air dash restored (pogo/refresh)");
        }
        // 【2026-12-03 修正】风场按跳不再锁存减速（用户明确：只有浮空才减速）。
        // windRideStarted 仅用于"重置二段跳/空冲"这一丝之歌原生机制，与减速解耦。
        // 离开风场重置 air reset 标志，允许下次重新触发。
        if (_wasInAirflow && !_inAirflow)
        {
            _windAirResetDone = false;
            _log?.LogDebug("[MMX][WINDdiag] left airflow");
        }
        _wasInAirflow = _inAirflow;
        // 【2026-12-02 入水滑行根治】cState.swimming = 入水游泳状态（dnfile 实锤字段名）。
        // 高速移动(_isDashJumping)入水后若继续每帧写回满速，会覆盖宿主的水面物理，
        // 表现"沿水面高速滑行、无法脱离水面"。入水立即结束冲刺跳动量。
        bool inWater = cs != null && cs.swimming;

        Vector2 curVel = _rb != null ? _rb.linearVelocity : Vector2.zero;
        var input = CombatInput.Instance;

        // :251-277 / :1342 landed：落地恢复 AirDashCount 并清除 IsDashJumping。
        if (cs != null && cs.onGround)
        {
            _airDashAvailable = true;
            // 【2026-12-02 冲刺跳高速丢失根治】起跳当帧宿主 onGround 仍 true，
            // 旧代码无条件 _isDashJumping=false 会把刚设的冲刺跳动量在下一帧清掉。
            // 起跳后 0.12s 宽限期内即使仍读到 onGround 也不清，等宿主物理帧真正离地。
            if (Time.unscaledTime >= _dashJumpGraceUntil) _isDashJumping = false;
            // 【二次加速根治】落地后允许下一次离地重新注入冲刺跳动量（每次离地仅一次）。
            if (Time.unscaledTime >= _dashJumpGraceUntil) _dashJumpLaunched = false;
            // :378 AIRDASH 期间 is_on_floor() → IDLE（:251 IDLE 清 IsDashJumping）。
            // 注意不是 RUNNING，不能给水平全速，否则落地会滑一下。
            if (Phase == MegaDashPhase.AirDash) CancelToIdle();
        }

        // 【2026-12-02 入水滑行根治】入水瞬间结束冲刺/冲刺跳，把 X 速度交还宿主
        // 水面物理（不强制写 0：让宿主的 swimming 状态自然减速/控制）。
        // 这样角色能正常在水里转向、上浮，而不是被我们的满速写回锁在水面滑行。
        if (inWater && (IsDashing || _isDashJumping))
        {
            bool wasAir = Phase == MegaDashPhase.AirDash;
            EndDash();                       // 清相位/尾焰/残影，恢复重力（若空冲）
            _isDashJumping = false;
            _dashJumpGraceUntil = 0f;
            _carrySpeed = 0f;
            _desiredVel.x = 0f;              // default 分支交还宿主，不再接管 X
            _log?.LogDebug("[MMX][DASHdiag] entered water -> dash/dashjump cancelled, restore host swim physics");
        }

        // 速度上限硬保护：即便别的系统往 Rigidbody 注入了额外速度，
        // 我们的冲刺也绝不会超过源码 DASHING 的 3.1 倍走路速度。
        float maxDashSpeed = HostRunSpeed * (DashSpeedPx + DashBoostPx)
                             * PhysicsFactor / X6Data.BaseSpeed;

        // 【X6 check_dash_end(0x80039FFC) / end_dash(0x8003B114)】
        // 源码每帧检查前方撞墙：`latched_collision_flags & mask` → 立即结束冲刺；
        // end_dash 若不在地面则 x_vel=0 / y_vel=0 / gravity=base_gravity / action=7。
        // 【第12次纠错】旧实现撞墙后仍保留 _isDashJumping 高速写回，墙挡住的这一帧
        // Rigidbody 速度被清，但下一帧落到没墙处我们又把高速写回 → 异常弹射。
        // 现在撞墙当帧就彻底结束冲刺（清高速、恢复重力、清 DashJumping）。
        if (cs != null && cs.touchingWall && (IsDashing || _isDashJumping))
        {
            bool wallAhead = cs.facingRight ? input != null && input.HorizontalInput >= 0f
                                            : input != null && input.HorizontalInput <= 0f;
            if (wallAhead || IsDashing)
            {
                _log?.LogDebug("[MMX] dash hit wall -> end_dash (clear velocity + gravity)");
                EndDash();                       // 恢复重力、停尾焰
                _isDashJumping = false;          // X6 end_dash: x_vel=0, no carry
                _desiredVel.x = 0f;
                _airDashAvailable = false;       // 空中撞墙不返还空冲次数
                if (_rb != null)
                {
                    Vector2 v = _rb.linearVelocity;
                    _rb.linearVelocity = new Vector2(0f, v.y);
                }
            }
        }

        // 【2026-12-03 攀墙重置空中冲刺】丝之歌原生：攀墙（wall cling/slide）会
        // 重置二段跳与空中冲刺。旧实现只有"冲刺撞墙"分支（375 行）且明确设
        // _airDashAvailable=false，普通攀墙根本不进该分支 → 贴墙后空冲仍不可用。
        // 这里只处理"非冲刺中的攀墙"：冲刺撞墙当帧仍按 X6 不返还；撞墙后进入
        // 攀墙状态则恢复，符合宿主原生行为。
        bool clinging = cs != null && !cs.onGround
                        && (cs.wallClinging || cs.wallSliding || cs.touchingWall);
        if (clinging && !IsDashing && !_isDashJumping && !_wallAirResetDone)
        {
            ResetHeroAirMoves();
            _airDashAvailable = true;
            _wallAirResetDone = true;
            _log?.LogDebug("[MMX][WALLdiag] wall cling -> ResetAirMoves + air dash restored");
        }
        else if (!clinging)
        {
            _wallAirResetDone = false;   // 离墙后允许下次重新重置
        }

        if (input != null)
        {
            // 【2026-12-02 冲刺键位统一】唯一输入源 = CombatInput 的丝之歌原生 Dash。
            // 旧版这里还 OR 了 PlayMaker 转接的 _vanillaDashQueued / _vanillaHoldActive，
            // 现在那些 Notify 入口已全部移除，直接读 input 三态即可（按下/按住/松开
            // 都来自同一个 HeroActions.Dash，天然做到"按多久冲多远"）。
            bool dashPressed = input.DashPressed;
            bool dashHeld = input.DashHeld;
            // 【2026-12-06 用户定案】飞行中不能冲刺（千兆攻击除外，它走独立状态机）。
            // 消费掉锁存，避免停飞后立刻补冲一次。
            if (FalconFlightController.Instance != null && FalconFlightController.Instance.BlocksCombat)
            {
                dashPressed = false;
                dashHeld = false;
                input.ConsumeDashPressed();
            }
            bool hasDir = input.HorizontalInput != 0f;

            // 【2026-12-02 冲刺诊断】一次性日志：起手/按住/松键/相位，供定位
            // "点多久冲多久失效 / 空冲斜下"。只在前若干帧打，避免刷屏。
            if (dashPressed || input.DashReleased || (Phase != MegaDashPhase.None && _physicsTicks % 12 == 0))
                _log?.LogDebug($"[MMX][DASHdiag] pressed={dashPressed} held={dashHeld} " +
                               $"released={input.DashReleased} hasDir={hasDir} " +
                               $"phase={Phase} t={_phaseTimer:0.000} " +
                               $"vy={curVel.y:0.00} onGround={cs != null && cs.onGround}");

            // ---- 起手：地面无限次，空中每次离地一次 ----
            // 【2026-12-05 第十九轮补修】锁存边沿已到但被门拒绝时打原因，
            // 避免"pogo 刷新全部到位却查不到冲刺为何没起手"。
            bool blockedNoAir = dashPressed && cs != null && Phase == MegaDashPhase.None &&
                                !cs.recoiling && !cs.dead && !cs.onGround && !_airDashAvailable;
            if (dashPressed && cs != null &&
                (Phase != MegaDashPhase.None || cs.recoiling || cs.dead ||
                 (!cs.onGround && !_airDashAvailable)))
            {
                _log?.LogDebug($"[MMX][DASHdiag] f={Time.frameCount} t={Time.time:0.000} " +
                               $"START BLOCKED phase={Phase} recoil={cs.recoiling} " +
                               $"dead={cs.dead} onGround={cs.onGround} airAvailable={_airDashAvailable}");
                // 【2026-12-06】只缓冲"空中机会未刷新"这一种：pogo 动画事件晚到 1~3 帧
                // 是已知现象（日志 f=7704 拒 / f=7706 刷新）。锁存保留 dashInputBufferSec，
                // 期间 pogo 一到就会走下面的自动兑现。recoiling/dead/相位占用不缓冲。
                if (blockedNoAir)
                {
                    float buf = TuningConfig.Values.dashInputBufferSec;
                    if (_dashInputBufferedUntil < Time.unscaledTime)
                        _log?.LogDebug($"[MMX][DASHdiag] f={Time.frameCount} latch BUFFERED {buf:0.00}s (await pogo refresh)");
                    _dashInputBufferedUntil = Time.unscaledTime + Mathf.Max(0f, buf);
                }
            }
            if (dashPressed && Phase == MegaDashPhase.None && cs != null &&
                !cs.recoiling && !cs.dead &&
                (cs.onGround || _airDashAvailable))
            {
                StartDash(input);
                _dashInputBufferedUntil = 0f;   // 已兑现，清缓冲
            }
            // 缓冲期内 pogo 刷新把 airOK 置回 true → 自动兑现这次按键（无需再按一次）。
            else if (_dashInputBufferedUntil > 0f && input.DashPressed &&
                     Time.unscaledTime <= _dashInputBufferedUntil &&
                     Phase == MegaDashPhase.None && cs != null &&
                     !cs.recoiling && !cs.dead && _airDashAvailable)
            {
                _log?.LogDebug($"[MMX][DASHdiag] f={Time.frameCount} latch AUTO-CONSUMED by late pogo refresh");
                StartDash(input);
                _dashInputBufferedUntil = 0f;
            }

            // ---- 冲刺跳 jump_function(true)：IsDashJumping=true、AirDashCount-=1 ----
            // 源码 start_dash(0x8003A9C4) 同时按跳 → action=6 + set_air_x_velocity：
            // 冲刺动量保留到跳跃（这是 X6 的正当机制，与"冲刺结束清速度"不冲突）。
            // EndDash() 现在会清 _isDashJumping，故跳跃路径必须在 EndDash 之后重设。
            // 【问题1】宽限期：短按冲刺松键后 CancelToRun 会清 _isDashJumping，
            // 这时立刻起跳本会退化成普通跳。0.12s 内仍认作冲刺跳，保住"短冲刺+跳"。
            bool dashJumpGrace = Time.unscaledTime - _lastDashEndTime < 0.12f
                                 && cs != null && !cs.recoiling && !cs.dead;
            // 【v193】只有真正进入上升气流（cs.inUpdraft / Updraft FSM）并按跳才清冲刺动量；
            // 仅 cs.inWindRegion 为真的场景级/不可见风区标记不再吞掉冲刺跳高速。
            // windRideStarted（下方）仍按原判据重置二段跳/空冲，丝之歌原生机制不变。
            if (input.JumpPressed && _realUpdraftRide && (IsDashing || _isDashJumping))
            {
                if (IsDashing) EndDash();
                _isDashJumping = false;
                _dashJumpGraceUntil = 0f;
                _carrySpeed = 0f;
                _desiredVel.x = curVel.x;      // 交还宿主乘风输入，不再注入高速
                _lastDashEndTime = Time.unscaledTime;
                _log?.LogDebug($"[MMX][WINDdiag] jump->real updraft: dash carry cleared " +
                               $"(updraft={cs.inUpdraft} brollyUpdraft={_windFloating} windReg={cs.inWindRegion})");
            }
            // 【2026-12-03 二次加速根治】冲刺跳每次离地只注入一次。空冲相位(AirDash)
            // 里的按跳是宿主二段跳，不再重算 carry；已注入过(_dashJumpLaunched)的
            // 空中按跳同样跳过，避免 boost 未衰减完时二次注入满速叠加。
            // 【v105 船上边跳边攻击飞出船外根治】日志铁证：普通起跳 JUMP DOWN
            // h=0（无方向输入）、phase=None（无冲刺），却触发 `dash jump: carry=18.15`。
            // 根因：dashJumpGrace 只看"距上次冲刺结束 <0.12s"，玩家刚攻击/移动完
            // 松手再跳就落进宽限期，无方向也注入满速，窄船/小平台直接飞出场景。
            // X6 冲刺跳必然带方向输入；无方向的纯跳一律走普通跳，绝不注入 carry。
            else if (input.JumpPressed && (IsDashing || _isDashJumping || dashJumpGrace)
                     && hasDir
                     && !_dashJumpLaunched && Phase != MegaDashPhase.AirDash)
            {
                // 【2026-12-02 问题1根治】起跳可能发生在 Start 相位（仅 0.075s，
                // 日志铁证：很多次 phase=Start t=0.025~0.058 就跳）。旧代码
                // carriedVx=_desiredVel.x，Start 相位这只是 DashSpeed*unit（无 boost、
                // 无 PhysicsFactor），比 Dashing 满速小约 30% → "冲刺时间太短起跳
                // 不进入高速"。改为不论当前相位，一律用 Dashing 满速公式算 carriedVx。
                // 【2026-12-05 二段跳突然加速根治】旧公式把 _boost 一起注入跳跃动量：
                // 日志铁证 dash jump carry=-20.21/-22.45/-21.28，正常应恒为 -18.15。
                // _boost 从 DashBoostPx=110 逐帧衰减，冲刺时间长短不同 → 残留 boost 不同
                // → 同样操作跳出去速度时快时慢（"二段跳突然加速"）。X6 源码冲刺跳的
                // set_air_x_velocity 用的是固定 DashSpeed，不含 dash_boost，故这里固定
                // 用 DashSpeedPx，和空冲/地面冲刺起手速度统一。
                float carriedVx = _dir * DashSpeedPx * PhysicsFactor * _unit;
                // boost 已不参与跳跃动量，立即清零，避免下一段冲刺/空中残留继续叠加。
                _boost = 0f;
                bool wasDashing = Phase != MegaDashPhase.None;
                if (wasDashing) EndDash();
                _isDashJumping = true;
                _dashJumpLaunched = true;   // 本次离地已注入，空中再按跳不再注入
                // 【高速丢失根治】设置起跳宽限：起跳当帧 onGround 仍 true，
                // 0.12s 内 Update 开头的落地清标志不能把刚设的动量抹掉。
                _dashJumpGraceUntil = Time.unscaledTime + 0.12f;
                // 冲刺跳动量：方向锁定为起跳方向，初速=carriedVx，随离地时间衰减。
                // 不再让 liveDir 每帧反向（那是"莫名后退"的根源）。
                _carryDir = _dir;
                _carrySpeed = Mathf.Abs(carriedVx);
                _carryAge = 0f;
                // 【2026-12-02 回归根治】起跳当帧 cs.onGround 仍为 true（宿主跳跃在
                // 物理帧才把 onGround 清掉），default 分支会走 else 用 Update 开头读的
                // 旧 curVel（Start 相位小速度）覆盖 _desiredVel → 满速被抹掉，表现
                // "地面冲刺起跳进不了高速"。这里直接把满速也写进 _desiredVel，
                // 并让 default 的 else 在 _isDashJumping 时保留它。
                _desiredVel.x = carriedVx;
                // 【2026-12-01】冲刺跳保留 1 次空中冲刺机会：跳跃不消耗 AirDashCount，
                // 落地前的空中冲刺才消耗（见 StartDash 空中分支）。
                if (_rb != null && Mathf.Abs(carriedVx) > 0.01f)
                {
                    Vector2 v = _rb.linearVelocity;
                    _rb.linearVelocity = new Vector2(carriedVx, v.y);
                }
                // 【2026-12-06 诊断】带帧号/相位/动量；澄清：冲刺跳不消耗 air dash（X6 保留 1 次空冲）。
                float djVy = _rb != null ? _rb.linearVelocity.y : 0f;
                _log?.LogDebug($"[MMX] f={Time.frameCount} t={Time.time:0.000} dash jump: " +
                               $"carry={carriedVx:0.00} dir={_dir} vy={djVy:0.00} " +
                               $"airOK={(_airDashAvailable ? 1 : 0)} (dashjump keeps air dash)");
            }

            // ---- :823-830 反向取消 / :636-640 DashCancel / :997-1005 timeout ----
            bool reverse = hasDir && Mathf.Sign(input.HorizontalInput) != _dir;
            if (Phase == MegaDashPhase.AirDash)
            {
                // 松开 dash 键或反向输入 → _on_Dash_timer_timeout() → FALLING。
                // 只结束 AIRDASH 相位，IsDashJumping 保留 → 高速延续不中断。
                if (!dashHeld || reverse) EndDash();
            }
            else if (IsDashing && (reverse || !dashHeld))
            {
                // 源码 DASHING 结束：dir != 0 → RUNNING（继续跑），dir == 0 → DASH_SKID。
                // 绝不无条件进 Skid 把速度抹到 0 —— 那正是"停一下再前进"。
                if (hasDir) CancelToRun();
                else BeginSkid();
            }
            else if (Phase == MegaDashPhase.Skid &&
                     (hasDir || input.JumpPressed || (cs != null && !cs.onGround)))
            {
                // 收尾途中玩家重新给方向 → 立刻交还宿主，不再拖完 0.29s。
                // 【v191】刹车中按跳/已离地也必须立刻结束 Skid：HeroVisualController
                // 只要 Phase==Skid 就强制 Anim.DashSkid，且 FixedUpdate 持续写刹车减速，
                // 于是"保持刹车的帧直接到空中"。此时不该注入冲刺跳动量，直接 EndDash。
                if (hasDir) CancelToRun();
                else EndDash();
            }

            // 【锁存消费】上升沿已经读过这一帧，清掉锁存；下一次按下会重新置位。
            // 【2026-12-06】"空中机会未刷新"被拒时改走输入缓冲：保留锁存等 pogo 晚到的
            // 刷新兑现（f=7704 拒 → f=7706 刷新），否则玩家必须再按一次。
            // 其余拒绝（recoiling/dead/相位占用）/ 缓冲超时一律消费，避免自动重冲。
            bool keepLatched = blockedNoAir && Time.unscaledTime <= _dashInputBufferedUntil;
            if (!keepLatched) input.ConsumeDashPressed();
        }

        // ---- 相位计时 ----
        if (_phaseTimer > 0f)
        {
            _phaseTimer -= Time.deltaTime;
            if (_phaseTimer <= 0f)
            {
                if (Phase == MegaDashPhase.Start)
                {
                    Phase = MegaDashPhase.Dashing;
                    _phaseTimer = MaxDashDuration;   // _dash_start(): DashTimer.start(0.5)
                }
                else if (Phase == MegaDashPhase.AirDash)
                {
                    EndDash();                       // 保留 IsDashJumping
                }
                else if (Phase == MegaDashPhase.Dashing)
                {
                    // :997-1000 _on_Dash_timer_timeout(): dir != 0 → RUNNING
                    if (input != null && input.HorizontalInput != 0f) CancelToRun();
                    else BeginSkid();
                }
                else if (Phase == MegaDashPhase.Skid)
                {
                    // :1102-1104 _on_Sprite_animation_finished(): DASH_SKID → IDLE
                    EndDash();
                }
            }
        }

        // 【2026-12-03 风场上升沿】进入风场并起跳（进入上升状态）的那一刻，
        // 重置二段跳/空中冲刺，与丝之歌原生 EnterUpdraft 一致（可再次二段跳/空冲）。
        if (windRideStarted && !_windAirResetDone)
        {
            ResetHeroAirMoves();
            _windAirResetDone = true;
            _airDashAvailable = true;
            _log?.LogDebug("[MMX][WINDdiag] wind ride started -> ResetAirMoves + air dash restored");
        }

        // :220/:222 每个物理帧无条件衰减 dash_boost（地面 0.9 / 空中 0.93）。
        _boost *= (cs != null && cs.onGround)
            ? X6Data.DashBoostGroundDecay : X6Data.DashBoostAirDecay;

        // ---- 每帧只算一次速度，FixedUpdate / LateUpdate 统一写入 ----
        switch (Phase)
        {
            case MegaDashPhase.Start:
                // :395 DASH_START: x_velocity = DashSpeed * PlayerDirection（无 delta*66）
                _desiredVel.x = _dir * DashSpeedPx * _unit;
                break;
            case MegaDashPhase.Dashing:
                // :427 (DashSpeed + max(dash_boost,0)) * (delta*66)
                _desiredVel.x = _dir * (DashSpeedPx + Mathf.Max(0f, _boost))
                                * PhysicsFactor * _unit;
                ++_physicsTicks;
                break;
            case MegaDashPhase.AirDash:
                // :375 AIRDASH STANDARD：x = DashSpeed * (delta*66)，不叠加 boost
                // 【2026-12-03 浮空高速根治】日志铁证 carrySpeed=0 却 desiredX=18.15：
                // 浮空中仍进 AirDash 相位，该分支每帧写满速且不读 carrySpeed，
                // 绕过了 default 的浮空压制 → "浮空高速"。这里统一：浮空中
                // AirDash 不注入水平满速，交还宿主（X 由浮空输入控制）。
                // brolly 浮空 / 风场 Updraft 都走压制（各自受 tuning 开关控制）。
                if (HighSpeedSuppressed)
                {
                    _isDashJumping = false;
                    _carrySpeed = 0f;
                    _desiredVel.x = curVel.x;
                }
                else
                {
                    _desiredVel.x = _dir * DashSpeedPx * PhysicsFactor * _unit
                                    * TuningConfig.Values.airDashSpeedMul;
                    ++_physicsTicks;
                }
                break;
            case MegaDashPhase.Skid:
                // :411 x_velocity = lerp(x_velocity, 0, 0.3)
                _desiredVel.x = Mathf.Lerp(_desiredVel.x, 0f, X6Data.DashSkidLerp);
                ++_physicsTicks;
                break;
            default:
                if (_isDashJumping)
                {
                    // 【v187】可选高速退出条件（默认全关 = X6 原版保持高速直到落地）：
                    //   二段跳后退出高速 / 松开方向键后退出高速，满足任一即清高速动量、
                    //   交还宿主水平控制（与浮空压制、丝之歌换向同一收口口径）。
                    var cfg187 = TuningConfig.Values;
                    var hero187 = HeroController.instance;
                    bool exitByDoubleJump = cfg187.dashExitOnDoubleJump != 0
                                            && hero187 != null && hero187.doubleJumped;
                    bool exitByDirRelease = cfg187.dashExitOnDirectionRelease != 0
                                            && input != null && Mathf.Abs(input.HorizontalInput) < 0.01f;
                    if (exitByDoubleJump || exitByDirRelease)
                    {
                        _isDashJumping = false;
                        _carrySpeed = 0f;
                        _desiredVel.x = curVel.x;
                        _log?.LogDebug($"[MMX][CARRYdiag] exit dash jump " +
                                       $"(doubleJump={exitByDoubleJump} dirRelease={exitByDirRelease}) -> yield host");
                    }
                    // 【2026-12-02 冲刺跳高速·真正根因修复】X6 原版 IsDashJumping
                    // = 持续满速直到落地（:72/:371/:573/:880），没有限时衰减。
                    // 方向锁定起跳方向（防"莫名后退"），速度用固定 _carrySpeed
                    // （不读 curVel，杜绝 carry 反馈累加=异常加速）。落地清标志由
                    // Update 开头的 onGround 分支负责（含起跳当帧 0.12s 宽限）。
                    else if (HighSpeedSuppressed)
                    {
                        // 【2026-12-03 风场/浮空减速】只在"风场起跳上升 或 浮空"才
                        // 清动量交还宿主（避免满速与 updraft 叠加抛飞）。仅进入风场
                        // 不跳时走 else 保持 X6 原版高速。
                        // 用 _windJumpLatch 锁存：起跳后即便 cs.jumping 短暂变 false
                        // 也持续压制，直到完全离开风场才解锁（根治"仍飞出"）。
                        _isDashJumping = false;
                        _carrySpeed = 0f;
                        _desiredVel.x = curVel.x;   // 交还宿主：只保留玩家输入的水平速度
                    }
                    else
                    {
                        // 【2026-12-03 空中换向双逻辑】dashJumpSteerMode:
                        //   0 = X6 原版：空中换向时把 _carryDir 翻到输入方向，速度大小
                        //       保持 _carrySpeed 不变 —— "换向后仍高速直冲直到落地"。
                        //   1 = 丝之歌：换向后清动量交还宿主，速度自然降下来。
                        // 默认 0（X6），两套都保留，tuning.json 可实时切换。
                        int steerMode = TuningConfig.Values.dashJumpSteerMode;
                        if (steerMode == 0 && input != null && input.HorizontalInput != 0f)
                        {
                            int liveDir = input.HorizontalInput > 0f ? 1 : -1;
                            if (liveDir != _carryDir)
                            {
                                _carryDir = liveDir;   // 换向但保持高速
                                _log?.LogDebug($"[MMX][CARRYdiag] X6 air steer -> dir={_carryDir} speed kept={_carrySpeed:0.00}");
                            }
                        }
                        else if (steerMode == 1 && input != null && input.HorizontalInput != 0f)
                        {
                            int liveDir = input.HorizontalInput > 0f ? 1 : -1;
                            if (liveDir != _carryDir)
                            {
                                // 丝之歌式：换向即结束高速，交还宿主（速度降下来）。
                                _isDashJumping = false;
                                _carrySpeed = 0f;
                                _desiredVel.x = curVel.x;
                                _log?.LogDebug("[MMX][CARRYdiag] Silksong air steer -> dash jump ended, speed yielded");
                            }
                        }
                        // 只进风场未起跳也走这里保持 X6 高速；
                        // AIRDASH 相位下不锁 Y（下方 Phase==AirDash 判断已处理）。
                        if (_isDashJumping)
                            _desiredVel.x = _carryDir * _carrySpeed;
                    }
                }
                else
                {
                    _desiredVel.x = curVel.x;       // 完全交还宿主
                }
                break;
        }

        // 任何路径都不能突破源码上限（防叠加/外源注入）。
        _desiredVel.x = Mathf.Clamp(_desiredVel.x, -maxDashSpeed, maxDashSpeed);
        // 【2026-12-01 空冲下坠兜底】宿主 Update 里可能重新施加重力覆盖 Y，
        // 在本帧 Update 末尾立刻写回 0（LateUpdate 再兜一次）。X6 AIRDASH 源码 y_vel=0。
        // 【问题3】风场中不锁 Y：让宿主的 updraft 上升速度生效。
        if (Phase == MegaDashPhase.AirDash && _rb != null && !_inAirflow)
        {
            Vector2 v = _rb.linearVelocity;
            if (Mathf.Abs(v.y) > 0.0001f)
                _rb.linearVelocity = new Vector2(v.x, 0f);
        }
        // 【v191】残影模式开关：0=原地拖尾+停后收拢(v189)，1=角色子节点跟随平移(v190/原版)。
        // 模式 1 在刹车(Skid)时不再生成新残影，避免静止时贴身色块反复叠加造成"一直在闪"。
        bool trailMode = TuningConfig.Values.dashGhostMode <= 0;
        bool ghostActive = Phase == MegaDashPhase.Dashing
                        || (trailMode && Phase == MegaDashPhase.Skid)
                        || (Phase == MegaDashPhase.AirDash && !HighSpeedSuppressed)
                        || _isDashJumping;
        bool wasConverging = _ghostConverging;
        _ghostConverging = trailMode && !ghostActive;
        if (!wasConverging && _ghostConverging && _ghosts.Count > 0)
            _log?.LogDebug($"[GHOSTdiag] converge start count={_ghosts.Count}");
        // 【v190】对齐原版 4 物理帧（60fps ≈ 0.06s）节流、最多 3 个同屏
        // （对应 Timer 0.05s × 3 档色），避免高帧率下堆成一团糊影。
        if (ghostActive)
        {
            _ghostSpawnClock += Time.deltaTime;
            if (_ghostSpawnClock >= 0.06f)
            {
                _ghostSpawnClock = 0f;
                if (_ghosts.Count < 3) SpawnGhost();
            }
        }
        else _ghostSpawnClock = 0.06f;   // 下次起冲首帧立刻生成一个
        UpdateJet();
        UpdateGhosts();
    }

    private void StartDash(CombatInput input)
    {
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;
        if (cs == null) return;

        // 【v35 硬拦】影甲禁用空中冲刺：最后一道闸门，任何入口（含缓冲兑现、
        // 反射直读遗漏）走到这里都必须再判一次。地面冲刺无条件放行。
        // 只拦 air dash，不影响地面冲刺/冲刺跳/墙冲。
        if (!cs.onGround
            && TuningConfig.Values.shadowDisableAirDash > 0
            && TuningConfig.Values.xArmorVisual == 2
            && HeroSwitchService.Instance != null
            && HeroSwitchService.Instance.ActiveCharacter == CharacterId.X)
        {
            _log?.LogDebug("[MMX][DASHdiag] shadow air dash BLOCKED at StartDash (xArmorVisual=2)");
            input?.ConsumeDashPressed();
            return;
        }

        // 【2026-12-02 攻击接冲刺】X6 源码冲刺会中断当前攻击姿势。
        // 先点攻击再点冲刺时，站定斩的 _comboFrames 覆盖帧会让角色保持斩击姿势平移。
        // 这里清掉普通攻击覆盖帧，让视觉层按 dash 状态机播 Dash_start/Dash。
        // Dash_slash 是"冲刺中按攻击"，发生在 StartDash 之后，不受影响。
        HeroVisualController.Instance?.CancelAttackPoseForDash();

        // 【2026-12-06 升龙斩中接冲刺根治】Zero 升龙斩是独立物理状态机（执行序晚于本类），
        // 上升途中若不在起点取消它，它的 StepAir 每帧会用 _momentumVx 覆盖本类写入的
        // 冲刺速度 → vx 在 18.2↔-1.0 逐帧震荡=停顿冲不出去。X6 原版冲刺中断攻击，
        // 这里在起冲第一帧就结束升龙斩，把速度控制权完全交给冲刺。
        // Cancel 只还原重力/视觉覆盖、不写速度，不影响下面 AIRDASH 的 y=0。
        ZeroUppercutController.Instance?.Cancel();

        // 【2026-12-05 换向/方向异常根治】无方向输入时旧代码取宿主 facingRight，
        // 但下劈 pogo 会按 dirX 锁 facingRight（CombatManager:194-207），
        // 实测日志：玩家一直往左 vx=-8.3，随后 AIRDASH dir=1（取了被锁反的朝向）
        // → 人往右冲、实际在向左飞。改为：有方向键听方向键；无方向键优先取
        // 刚体真实水平速度方向；速度接近 0 才回退宿主朝向。
        if (input.HorizontalInput != 0f)
            _dir = input.HorizontalInput > 0f ? 1 : -1;
        else
        {
            float vx = _rb != null ? _rb.linearVelocity.x : 0f;
            _dir = Mathf.Abs(vx) > 0.5f ? (vx > 0f ? 1 : -1) : (cs.facingRight ? 1 : -1);
        }
        // 起冲当帧就把宿主朝向对齐实际冲刺方向，避免视觉朝向到 FixedUpdate
        // 才同步、这一帧出现"人朝旧方向、身体往新方向飞"。
        if (cs != null && cs.facingRight != (_dir > 0))
            cs.facingRight = _dir > 0;
        _boost = DashBoostPx;
        // 【2026-12-02】冲刺音统一换 pl01 PG00_ID05（原 ID06 太刺耳），音量调小。
        AudioManager.Play(AudioManager.Dash, 0.6f);   // 地面/空中冲刺共用

        if (!cs.onGround)
        {
            // 【2026-12-03 风场上升禁止高速飞出】乘风上升时若允许空冲注入水平满速，
            // 会把角色斜向推出风场触发区（用户"高进入风场点跳仍飞出"的直接原因，
            // 日志铁证：WINDdiag 重置后玩家又按冲刺 → AIRDASH vx=满速 → 又飞）。
            // 风场上升状态下：不启动空冲的 X6 高速，水平交还宿主（只保留玩家输入速度）。
            if (HighSpeedSuppressed)
            {
                // 【2026-12-05 下劈冲刺不重置根治】浮空/风场被拦截时旧代码把
                // _airDashAvailable 清成 false，浮空结束后没有返还 → 玩家按冲刺
                // 一直 START BLOCKED airAvailable=False（日志实证）。改为不消耗：
                // 本次拦截只是不注入高速，机会数保留，浮空一结束即可正常空冲。
                _isDashJumping = false;
                _carrySpeed = 0f;
                _boost = 0f;
                Phase = MegaDashPhase.None;
                _desiredVel.x = _rb != null ? _rb.linearVelocity.x : 0f;
                _log?.LogDebug("[MMX][WINDdiag] air dash blocked while floating (chance kept, no high-speed ejection)");
                return;
            }

            // :792-818 空中冲刺 → AIRDASH（不是 DASHING→FALLING 那个分支）
            // 【2026-12-03 二次加速根治】日志铁证：冲刺跳后 carry=18.28/dir=1，
            // 此时按空冲 → AIRDASH 只设 Phase、没清冲刺跳 carry；两套满速叠加
            // （desiredX 由 AirDash 分支算 -18.15，carry 仍 18.28 潜伏，空冲结束
            // 回 default 又恢复）→ "地面加速+二段跳+空冲同时按出现二次加速"。
            // 正解：进入空冲时彻底清掉冲刺跳动量，空冲独占 X 速度。
            _carrySpeed = 0f;
            _carryDir = _dir;
            _carryAge = 0f;
            _dashJumpGraceUntil = 0f;
            _airDashAvailable = false;
            _isDashJumping = true;
            Phase = MegaDashPhase.AirDash;
            _phaseTimer = MaxDashDuration;         // DashTimer.start(0.5)
            _dashRetriggerLockUntil = Time.unscaledTime + 0.12f;
            float keepY = 0f;
            if (_rb != null)
            {
                float airVx = _dir * DashSpeedPx * PhysicsFactor * _unit;
                // 【2026-12-06 入口上方空冲"高度下降"根治】
                // 日志铁证：入口上方空冲全程 airflow=True(wind: keep Y+gravity)，
                // 旧代码在风场里故意"不关重力"→ 冲刺 0.5s 内 vy 被重力拉到 -2.01
                // 并持续下坠，实机就是"冲刺时高度下降"。
                // 正解：空冲是水平技，全程关重力（源码 :543 Gravity 排除列表含 AIRDASH）；
                // 起始上升动能按 airDashKeepRiseY 保留（上升中冲刺不会瞬间停住），
                // 下落动能一律钳到 0（冲刺期间绝不掉高度）。风场 updraft 的上升速度
                // 本身是正向 vy，会被保留，不影响风场飞行。
                float vy = _rb.linearVelocity.y;
                keepY = TuningConfig.Values.airDashKeepRiseY != 0 && vy > 0f ? vy : 0f;
                float g = _rb.gravityScale;
                if (g > 0.01f) _normalGravity = g;
                _savedGravityScale = _normalGravity > 0.01f ? _normalGravity : g;
                _rb.gravityScale = 0f;
                _rb.linearVelocity = new Vector2(airVx, keepY);
            }
            StartJet();
            SpawnGhost();
            string airMode = (_inAirflow ? "wind: " : "") + $"gravity off + vy clamp>={keepY:0.00}";
            _log?.LogDebug($"[MMX] f={Time.frameCount} t={Time.time:0.000} AIRDASH dir={_dir} " +
                           $"vx={_desiredVel.x:0.00} unit={_unit:0.0000} " +
                           $"airflow={_inAirflow} ({airMode})");
            return;
        }

        Phase = MegaDashPhase.Start;
        _phaseTimer = StartDuration;
        // 只防 FSM 同帧重复排队；源码的 DashTimer/AirDashCount 已阻止重入，
        // 不需要 0.8s 长锁（旧值会挡住连续冲刺）。
        _dashRetriggerLockUntil = Time.unscaledTime + 0.12f;
        if (_rb != null)
        {
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(_dir * DashSpeedPx * _unit, v.y);
        }
        StartJet();
        SpawnGhost();
        _log?.LogDebug($"[MMX] f={Time.frameCount} t={Time.time:0.000} DASH_START dir={_dir} " +
                       $"hostRun={HostRunSpeed:0.00} unit={_unit:0.0000}");
    }

    private void BeginSkid()
    {
        if (Phase == MegaDashPhase.Skid || Phase == MegaDashPhase.None) return;
        Phase = MegaDashPhase.Skid;
        _phaseTimer = SkidDuration;
        // 【2026-12-09 v9】急停音 = pl01 PG00 ID07。旧代码只在 Zero 或无渲染器时播，
        // 三甲（终甲/猎鹰/影甲）新做的 dash_skid 动作因此完全无声（用户实测反馈）。
        // 现在三甲/Zero 统一播放，音量略降避免盖过冲刺尾焰。
        AudioManager.Play(AudioManager.DashStop, 0.6f);
    }

    /// <summary>
    /// 源码 DASHING → RUNNING：交还宿主、清除高速延续标志，速度不再由我们写。
    /// 源码 :569 RUNNING 是 `x_velocity = speed*(delta*66)*dir` 立刻全速，
    /// 所以这里主动把水平速度落到宿主走路速度，避免从 0 重新加速产生顿挫。
    /// </summary>
    private void CancelToRun()
    {
        EndDash();
        _isDashJumping = false;   // :270 RUNNING: IsDashJumping = false
        if (_rb != null)
        {
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(_dir * HostRunSpeed, v.y);
        }
        _desiredVel.x = 0f;
        _lastDashEndTime = Time.unscaledTime;
    }

    /// <summary>源码 AIRDASH → IDLE（落地）：交还宿主但不注入水平速度。</summary>
    /// <summary>
    /// 【2026-12-03 丝之歌风场对齐】进入风场上升状态时重置二段跳/空中冲刺。
    /// 丝之歌原生 HeroController.ResetAirMoves() 的 IL：
    ///   cState.doubleJumping = false; doubleJumped = false; airDashed = false;
    /// 优先调用宿主原生方法（保持与丝之歌完全一致，含未来版本新增字段），
    /// 反射失败时手动设这三个字段兜底。
    /// </summary>
    /// <summary>
    /// 【2026-12-03 下劈 pogo】供 DownSlashController 命中反弹后恢复一次空中冲刺机会。
    /// 只置位自研 _airDashAvailable（宿主 ResetAirMoves 由 pogo 自己反射调用）。
    /// </summary>
    public void RefreshAirDash()
    {
        // 【2026-12-06 密集下劈诊断】把刷新前后状态打全，定位"下劈两次才重置一次"：
        // wasOK=刷新前空冲是否可用、phase=当前相位、carry=潜伏动量、rbVx=刚体实际速度。
        bool wasOK = _airDashAvailable;
        float rbVx = _rb != null ? _rb.linearVelocity.x : 0f;
        _airDashAvailable = true;
        // 【2026-12-05 第十九轮】只置 true 不够：连续下劈期间上一次空冲的
        // "_isDashJumping + _carrySpeed" 仍潜伏，FixedUpdate 每帧按旧 _carryDir
        // 写回满速；下一次 dashPressed 虽然放行，却立刻被旧动量/锁覆盖。
        // pogo = ResetAirMoves：只清本类自研高速动量，不碰 Phase/重力/Y（弹起
        // 的垂直物理必须完整交给宿主）。
        // 【2026-12-05 补修】连续下劈的 pogo 动画事件有延迟，可能在玩家已经
        // 起冲之后才到达；此时只刷新机会数，不能清掉正在跑的 Phase/动量，
        // 否则表现就是"按了冲刺一下就没了"= 冲刺不刷新。
        if (Phase == MegaDashPhase.None)
        {
            _isDashJumping = false;
            _carrySpeed = 0f;
            _boost = 0f;
            _dashJumpLaunched = false;
            _dashRetriggerLockUntil = 0f;
            _desiredVel.x = 0f;
        }
        else
        {
            _log?.LogDebug($"[MMX][POGOdiag] RefreshAirDash during active dash ({Phase}) -> keep momentum");
        }
        _log?.LogDebug($"[MMX][POGOdiag] f={Time.frameCount} t={Time.time:0.000} RefreshAirDash " +
                       $"wasOK={(wasOK ? 1 : 0)} phase={Phase} carry={_carrySpeed:0.00} " +
                       $"dashJump={_isDashJumping} rbVx={rbVx:0.00} -> airOK=1");
    }

    /// <summary>
    /// 【2026-12-03 下劈 pogo】下劈触发时结束残留的冲刺/冲刺跳相位，
    /// 避免本类 LateUpdate/FixedUpdate 接管速度覆盖 pogo 反弹 Y。
    /// 只清高速动量与相位，不动宿主垂直物理（下劈自己下坠）。
    /// </summary>
    public void CancelForDownSlash()
    {
        if (Phase != MegaDashPhase.None) EndDash();
        _isDashJumping = false;
        _dashJumpGraceUntil = 0f;
        _carrySpeed = 0f;
        // 【2026-12-05 第十九轮】补齐与受击清理相同的字段：漏清 _boost 会让
        // 下劈结束后残留 boost 参与下一次冲刺计算；_dashJumpLaunched 残留会让
        // pogo 后的下一次冲刺跳不再注入动量（实机"冲刺不刷新"的另一半）。
        _boost = 0f;
        _dashJumpLaunched = false;
        _dashRetriggerLockUntil = 0f;
        _desiredVel.x = _rb != null ? _rb.linearVelocity.x : 0f;
        _log?.LogDebug("[MMX][POGOdiag] CancelForDownSlash: dash phase/momentum cleared");
    }

    private void ResetHeroAirMoves()
    {
        var hero = HeroController.instance;
        if (hero == null) return;
        try
        {
            var mi = typeof(HeroController).GetMethod("ResetAirMoves",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            if (mi != null)
            {
                mi.Invoke(hero, null);
                _log?.LogDebug("[MMX][WINDdiag] ResetAirMoves() via reflection OK");
                return;
            }
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][WINDdiag] ResetAirMoves reflect failed ({e.Message}), fallback manual");
        }
        // 兜底：手动清三个字段（publicizer 编译期已把私有字段公开）。
        try
        {
            if (hero.cState != null) hero.cState.doubleJumping = false;
            hero.doubleJumped = false;
            hero.airDashed = false;
            _log?.LogDebug("[MMX][WINDdiag] ResetAirMoves manual fallback OK");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][WINDdiag] manual reset failed: {e.Message}");
        }
    }

    private void CancelToIdle()
    {
        EndDash();
        _isDashJumping = false;
        _desiredVel.x = 0f;
    }

    /// <summary>
    /// 【X6 end_dash(0x8003B114)】空中结束（撞墙 / air dash 超时 / 松开）：
    /// `x_vel=0, y_vel=0, gravity=base_gravity, air_state=-1, action=7`。
    /// 【第12次纠错·冲刺下落根因】旧实现 EndDash 后 _isDashJumping 仍为真，
    /// 于是下一帧 default 分支又把 3.1x 高速写回 X，同时宿主重力开始拉 Y —— 
    /// 实机"冲刺后一路下坠且越掉越快"。按源码：空冲/撞墙结束当帧清 X 高速、
    /// Y=0 并恢复重力，之后才是普通下落（不再保留冲刺动量）。
    /// </summary>
    private void EndDash()
    {
        bool wasAir = Phase == MegaDashPhase.AirDash || _savedGravityScale >= 0f;
        Phase = MegaDashPhase.None;
        _phaseTimer = 0f;
        _lastDashEndTime = Time.unscaledTime;
        _isDashJumping = false;   // X6 end_dash: x_vel=0, no dash momentum carry
        _desiredVel.x = 0f;
        if (wasAir && _rb != null && _savedGravityScale >= 0f)
        {
            // 必须直接恢复：宿主 AffectedByGravity 可能把 0 缓存成 prevGravityScale，
            // 只调它的 restore 会让重力永久关闭（"空中冲刺后一直飘"）。
            float restore = _savedGravityScale > 0.01f ? _savedGravityScale
                          : (_normalGravity > 0.01f ? _normalGravity : 1f);
            _rb.gravityScale = restore;
            _savedGravityScale = -1f;
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(0f, v.y);
        }
        StopJet();
        // 【v188 → v190】对齐原版：end_dash() 不销毁 $Player_ghost 子节点，残影作为
        // 角色子节点跟随平移，按 0.15s 寿命三档色淡出后销毁。
        // 只有 ResetState（过场/切场景）、换人、dashAfterimageEnabled 热关才清残影。
    }

    /// <summary>唯一的速度写入点（自己 FixedUpdate，执行顺序 10000 晚于宿主）。</summary>
    // 【v167】过场期速度总闸（同帧只反射一次，避免每帧热路径开销）：
    // 与 FalconFlightController.InLevelTransition 完全同款口径——过场期间一律不写
    // X/Y 速度、不钳下坠、不改朝向，让宿主 EnterScene 的 ResetMotion/SetPosition2D/
    // SPEED_TO_ENTER_SCENE_DOWN 全权完成入口吸附；过场结束第一帧 ResetState 清掉
    // 冲刺相位、dashJumping 动量与残影、恢复重力，绝不把旧场景高速带进新场景。
    private int _transitionGuardFrame = -1;
    private bool _transitionGuardSkip;
    private bool LevelTransitionGuard()
    {
        if (_transitionGuardFrame == Time.frameCount) return _transitionGuardSkip;
        _transitionGuardFrame = Time.frameCount;
        if (FalconFlightController.InLevelTransition())
        {
            _transitionedWhileActive = true;
            _transitionGuardSkip = true;
            return true;
        }
        if (_transitionedWhileActive)
        {
            _transitionedWhileActive = false;
            ResetState();
            _log?.LogInfo("[MMX][DASHdiag] level transition ended -> ResetState (clear dash carry)");
        }
        _transitionGuardSkip = false;
        return false;
    }

    private void FixedUpdate()
    {
        if (LevelTransitionGuard()) return;
        ApplyDashVelocity();
        ClampFallSpeed();
    }

    private float _fallClampDiagNext;

    /// <summary>
    /// 【2026-12-03 高速下坠叠加重力根治】日志铁证：反复空冲/冲刺跳后 vy 冲到
    /// -39.2（丝之歌原生终端约 -20）。根因是宿主 currentGravity/prevGravityScale
    /// 在 AIRDASH 关重力→恢复的反复切换中被污染叠加，重力加速度翻倍。
    /// 与其继续追宿主内部状态，这里在每帧物理写入末端加一道终端速度上限兜底：
    /// 任何相位下坠超过 maxFallSpeed 都压回，不影响上升(pogo反弹)/缓降/AirDash锁0。
    /// </summary>
    private void ClampFallSpeed()
    {
        var t = TuningConfig.Values;
        if (t == null || t.fallSpeedLimitEnabled == 0 || t.maxFallSpeed <= 0f) return;
        if (_rb == null) return;
        float cap = -Mathf.Abs(t.maxFallSpeed);
        float vy = _rb.linearVelocity.y;
        if (vy >= cap) return;   // 未超限：上升/缓降/AirDash 都不碰
        _rb.linearVelocity = new Vector2(_rb.linearVelocity.x, cap);
        if (Time.unscaledTime >= _fallClampDiagNext)
        {
            _fallClampDiagNext = Time.unscaledTime + 0.5f;
            _log?.LogWarning($"[MMX][FALLdiag] vy={vy:0.00} -> cap={cap:0.00} " +
                             $"phase={Phase} dashJump={_isDashJumping} supp={HighSpeedSuppressed}");
        }
    }

    /// <summary>
    /// 【第8次纠错】宿主 HeroController 在 Update 里重新施加重力会覆盖 FixedUpdate
    /// 写的 velocity.y。LateUpdate 是本渲染帧最后一次写入，只在 AIRDASH 期间兜底
    /// y=0（源码 :375 每物理帧清零、:543 Gravity 排除 AIRDASH）。
    /// 其余相位一律不碰 Y，垂直物理完全交还宿主，不会变成"浮空"。
    /// </summary>
    private void LateUpdate()
    {
        if (!HeroVisualController.ActiveTakeover || _rb == null) return;
        if (LevelTransitionGuard()) return;
        // 【v101】受击击退窗口内不要让冲刺接管夺回速度。
        // Patch_HurtKnockbackMove 在 HeroController.Move Postfix 写回击退，而这里
        // （以及 FixedUpdate 的 ApplyDashVelocity）原本随后又写 _desiredVel，
        // 位移被覆盖 → 用户看到"击退效果没了"。窗口内完全让位给击退。
        var hurtVis = HeroVisualController.Instance;
        if (hurtVis != null && Time.unscaledTime < hurtVis.KnockbackUntil) return;
        // 【2026-12-03 下坠限速】跨过下面的 return 也生效：任何相位/浮空态下坠超限都压回。
        ClampFallSpeed();
        // 【2026-12-03 浮空高速二次修正】LateUpdate 是本帧最后一次速度写入，
        // 之前不看浮空状态：总闸在 FixedUpdate 清了动量，这里又把 _desiredVel.x
        // 写回去 → "浮空仍高速"。浮空期间一律不碰速度，完全交还宿主。
        // 含风场 Updraft 浮空（各自受 tuning 开关控制）。
        if (HighSpeedSuppressed) return;
        // 【风场异常位移根治·2026-12-01】旧版只对 AirDash 兜底，地面冲刺（Start/
        // Dashing/Skid）被宿主 WindRegion 在 Update 注入的速度盖过 → 冲进风场被推偏。
        // 现在所有冲刺相位都在 LateUpdate（本帧最后一次写入）夺回 X；
        // Y 只在 AirDash 锁 0（X6 源码 y_vel=0），其余相位垂直物理完全交还宿主。
        // 【2026-12-02 冲刺跳高速丢失根治】冲刺跳时 EndDash 已把 Phase 清成 None，
        // 旧代码 `if(Phase==None) return` 直接跳过 → 宿主 Move() 每帧把起跳满速
        // 压回"输入×跑速"，表现"冲刺后接跳跃进不了高速"。这里让 _isDashJumping
        // 期间继续在 LateUpdate 写回 X（动量由 FixedUpdate 的 default 分支衰减）。
        if (Phase == MegaDashPhase.None && !_isDashJumping) return;
        Vector2 v = _rb.linearVelocity;
        // 【问题3】风场中不锁 Y：保留 updraft 上升速度。冲刺跳垂直物理交还宿主。
        float y = (Phase == MegaDashPhase.AirDash && !_inAirflow) ? 0f : v.y;
        if (Mathf.Abs(v.x - _desiredVel.x) > 0.0001f || Mathf.Abs(v.y - y) > 0.0001f)
            _rb.linearVelocity = new Vector2(_desiredVel.x, y);
    }

    public void ApplyDashVelocity()
    {
        if (!HeroVisualController.ActiveTakeover || _rb == null) return;
        // 【v101】同上：FixedUpdate 的冲刺速度写入必须给受击击退让位。
        var hurtVis = HeroVisualController.Instance;
        if (hurtVis != null && Time.unscaledTime < hurtVis.KnockbackUntil) return;
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;

        // 【2026-12-02 回归根治】起跳当帧 cs.onGround 仍为 true，旧条件
        // `_isDashJumping && !cs.onGround` 会 return → FixedUpdate 不写速度 →
        // 宿主的 Move() 把刚设的起跳满速压回"输入×跑速" → 进不了高速。
        // 冲刺跳一旦置位就必须持续接管 X，直到动量耗尽（_isDashJumping 自身清零）。
        bool driving = Phase != MegaDashPhase.None || _isDashJumping;
        // 【2026-12-03 浮空高速总闸】浮空时禁止任何相位接管 X 写入，
        // 彻底杜绝"高速浮空"（含 AirDash 相位残留、carry 潜伏等所有路径）。
        // Y 完全交还宿主（浮空缓降），X 交还宿主浮空输入。
        // brolly 浮空与风场 Updraft 浮空都纳入（各自受 tuning 开关控制）。
        // 【2026-12-06 pogo 后朝向反向根治】旧版朝向同步块在下面 `if(!driving) return`
        // 之后，而 pogo 弹起后 Phase=None、_isDashJumping=false → driving=false → 整个
        // 跳过；同时下劈触发瞬间玩家没按方向键(h=0)时 CombatManager 也不锁朝向，
        // 宿主 facingRight 就停在旧方向，人却按新输入飞 → "人往左移动面朝右"。
        // 这里在 return 之前、无自研动量时，按当前方向键把宿主朝向补锁一次。
        {
            var inp = CombatInput.Instance;
            int inputDir = inp != null && Mathf.Abs(inp.HorizontalInput) > 0.05f
                ? (inp.HorizontalInput > 0f ? 1 : -1) : 0;
            int facingDir = Phase != MegaDashPhase.None
                ? _dir
                : (_isDashJumping && _carrySpeed > 0.01f ? _carryDir : inputDir);
            if (facingDir != 0 && cs != null && cs.facingRight != (facingDir > 0))
            {
                cs.facingRight = facingDir > 0;
                _log?.LogDebug($"[MMX][DASHdiag] f={Time.frameCount} sync facing -> {(facingDir > 0 ? "R" : "L")} " +
                               $"(phase={Phase} carry={_isDashJumping} input={inputDir})");
            }
        }

        if (driving && HighSpeedSuppressed)
        {
            // 【2026-12-03 二次修正】旧版只对 AirDash 调 EndDash，地面冲刺
            // Dashing/Start/Skid 相位残留 → LateUpdate 仍写回 _desiredVel.x 满速，
            // 表现"浮空了还是高速"。这里无条件结束全部相位。
            EndDash();
            _isDashJumping = false;
            _carrySpeed = 0f;
            _desiredVel.x = 0f;
            _log?.LogDebug($"[MMX][FLOATdiag] suppressed(brolly={_floating} wind={_windFloating}): end dash + clear momentum");
            return;   // 不写回任何速度，宿主浮空物理全权接管
        }
        if (!driving) return;

        // 【2026-12-03 BUG B 修复 / 2026-12-05 第十九轮扩展】冲刺方向与视觉朝向统一。
        // 根因：物理位移按 _dir/_carryDir 走，视觉/攻击判定却读宿主 cState.facingRight；
        // 旧版只在 Phase!=None 时同步，冲刺跳/空冲结束后的 _isDashJumping 阶段
        // （X6 steer mode 0 会在空中换向时翻 _carryDir）不同步 → 实机"换向时人朝
        // 旧方向、身体往新方向飞几帧"。这里把 _isDashJumping 的有效动量方向也纳入，
        // 每物理帧对齐，让视觉/判定盒/位移三者同向；无动量时仍交还宿主。
        int visualDir = Phase != MegaDashPhase.None
            ? _dir
            : (_isDashJumping && _carrySpeed > 0.01f ? _carryDir : 0);
        if (visualDir != 0 && cs != null && cs.facingRight != (visualDir > 0))
        {
            cs.facingRight = visualDir > 0;
            _log?.LogDebug($"[MMX][DASHdiag] sync host facingRight -> {(visualDir > 0 ? "R" : "L")} (phase={Phase} carry={_isDashJumping})");
        }

        Vector2 cur = _rb.linearVelocity;
        // 【2026-12-03 空冲斜下坠落根治·对齐小骑士mod】
        // 反编译铁证：宿主 HeroController.FixedUpdate IL_0BA3 每物理帧无条件
        // `gravityScale = DEFAULT_GRAVITY`（只要没按跳/没攀墙/hero_state!=7），
        // 我们在 StartDash 设的一次 gravityScale=0 被宿主下一帧覆盖 → 物理阶段
        // 重力累积、y 变负 → 空冲成"斜下线"。小骑士 mod 的正解（HeroController.Dash
        // 每帧 AffectedByGravity(false) + velocity=(±speed,0)）就是逐帧重锁。
        // 本类 FixedUpdate 执行顺序 10000（晚于宿主），在这里重锁才有效。
        bool inAirDash = Phase == MegaDashPhase.AirDash;
        // 【2026-12-06】空冲全程关重力：宿主 FixedUpdate 每帧会把 gravityScale
        // 写回默认值，这里必须逐帧压回去（风场也一样，否则冲刺中持续掉高度）。
        if (inAirDash && _rb.gravityScale > 0.0001f)
            _rb.gravityScale = 0f;
        // 上升动能保留（风场 updraft 同样受益），负值钳 0 → 冲刺期间不掉高度。
        float y = inAirDash
            ? (TuningConfig.Values.airDashKeepRiseY != 0 ? Mathf.Max(0f, cur.y) : 0f)
            : cur.y;
        _rb.linearVelocity = new Vector2(_desiredVel.x, y);

        // 【空冲水平验证】每 0.1s 输出实际 Y / 重力，确认冲刺无下坠。
        if (inAirDash && Time.unscaledTime >= _airDashDiagNext)
        {
            _airDashDiagNext = Time.unscaledTime + 0.1f;
            _log?.LogDebug($"[MMX][AIRDASHdiag] vy={cur.y:0.000} -> {y:0.000} " +
                           $"gravity={_rb.gravityScale:0.000} vx={_desiredVel.x:0.00}");
        }

        // 【冲刺跳诊断】_isDashJumping 期间每 0.1s 打一次实际写入的速度，
        // 直观确认"起跳后是否维持高速"（对比走路 speed=HostRunSpeed）。
        if (_isDashJumping && Time.unscaledTime >= _carryDiagNext)
        {
            _carryDiagNext = Time.unscaledTime + 0.1f;
            _log?.LogDebug($"[MMX][CARRYdiag] dashJumping=1 " +
                           $"desiredX={_desiredVel.x:0.00} rbX={cur.x:0.00} " +
                           $"carryDir={_carryDir} carrySpeed={_carrySpeed:0.00} " +
                           $"walk={HostRunSpeed:0.00} onGround={cs != null && cs.onGround} " +
                           $"airflow={_inAirflow}");
        }
    }

    /// <summary>【2026-12-04 天星击】Nova 起手时调用：立刻停掉冲刺相位与尾焰，
    /// 防止冲刺状态机的 LateUpdate/FixedUpdate 在 Nova 飞行段抢占水平速度。
    /// 与 CancelForDownSlash 同款思路，但不写 _isDashJumping（Nova 自己管收尾动量）。
    /// 【v188 → v190】ClearTransientFx 只停尾焰，残影保留并按原版跟随平移淡出。</summary>
    public void CancelForNovaStrike()
    {
        Phase = MegaDashPhase.None;
        _isDashJumping = false;
        _desiredVel.x = 0f;
        ClearTransientFx();
    }

    /// <summary>【2026-12-04 起已停用】旧天星击收尾：把末速交给冲刺动量链路。
    /// 现在天星击与冲刺分流，收尾只调 CancelForNovaStrike()；保留此方法只为兼容旧调用。</summary>
    public void NotifyNovaStrikeEnd(float momentumVx)
    {
        _isDashJumping = true;
        _carryDir = momentumVx >= 0f ? 1 : -1;
        _carrySpeed = Mathf.Abs(momentumVx);
        _desiredVel.x = momentumVx;
        if (_rb != null)
        {
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(momentumVx, v.y);
        }
    }

    /// <summary>【v188 → v190】非冲刺招式触发时只停尾焰；残影按原版继续跟随平移淡出，不再瞬间清空。</summary>
    public void ClearTransientFx()
    {
        StopJet();
    }

    private void StartJet()
    {
        var visual = HeroVisualController.Instance;
        if (visual == null || visual.BodyRenderer == null) return;
        // 【2026-12-01 贴图错误根治】尾焰素材必须按当前角色重新取：
        // 旧代码只判断 `_jetFrames == null`，切角色后仍用上次缓存的 X 黄白尾焰，
        // 于是 Zero 攀墙/行走/跳跃攻击截图里都挂着同一个黄色椭圆。
        if (!_jetLoaded || _jetLoadedFor != visual.Character)
        {
            // 【2026-12-01 纠错】源码 X/Zero 尾焰图集不同：
            //   EntityPlayer_X.tscn    ExtResource(43) spr_par_play_dash.png   (offset.x=-38)
            //   EntityPlayer_Zero.tscn ExtResource(48) spr_par_play_dash_z.png (offset.x=-50)
            string jetFile = visual.Character == CharacterId.Zero
                ? "dash_jet_z.png" : "dash_jet.png";
            _jetFrames = BakedSpriteSheet.GetEffectFrames(jetFile);
            _jetLoaded = true;
            _jetLoadedFor = visual.Character;
        }
        if (_jetFrames == null || _jetFrames.Length == 0) return;

        if (_jetObject == null)
        {
            _jetObject = new GameObject("MegaMan Dash Jet FX");
            _jetRenderer = _jetObject.AddComponent<SpriteRenderer>();
        }
        _jetObject.SetActive(true);
        _jetRenderer.sprite = _jetFrames[0];
        _jetRenderer.sortingLayerID = visual.BodyRenderer.sortingLayerID;
        _jetRenderer.sortingOrder = visual.BodyRenderer.sortingOrder + 2;
        _jetAge = 0f;
        UpdateJet();
    }

    private void StopJet()
    {
        _jetAge = 0f;
        if (_jetObject != null) _jetObject.SetActive(false);
    }

    private void UpdateJet()
    {
        if (_jetObject == null || _jetRenderer == null || !_jetObject.activeSelf) return;
        var visual = HeroVisualController.Instance;
        if (visual == null || _jetFrames == null || _jetFrames.Length == 0) { StopJet(); return; }

        int idx = Mathf.FloorToInt(_jetAge * 26f);   // 源码 SpriteFrames speed=26
        _jetAge += Time.deltaTime;
        if (idx >= _jetFrames.Length) { StopJet(); return; }  // 第 7 帧 null
        if (_jetRenderer.sprite != _jetFrames[idx]) _jetRenderer.sprite = _jetFrames[idx];

        float dir = _dir > 0 ? 1f : -1f;
        float worldPerPx = visual.CharacterBodyHeight / 46f;
        // 源码 node position=(0,14)（Godot Y 向下）+ offset.x=(-38 X / -50 Zero)。
        float behindPx = visual.Character == CharacterId.Zero ? -50f : -38f;
        // 【防抖动】CharacterCenterWorld 用 col.bounds.center，宿主碰撞盒在跑动动画里
        // 会周期性微小伸缩 → 尾焰每帧抖。改用角色根节点 + 缓存脚底偏移的稳定中心
        // （与人偶同一基准），只跟随位移不跟随 bounds 抖动。
        var hero = HeroController.instance;
        Vector2 center = hero != null
            ? visual.StableCenterWorld
            : visual.CharacterCenterWorld;
        _jetObject.transform.position = new Vector3(
            center.x + behindPx * dir * worldPerPx,
            center.y - 14f * worldPerPx,
            visual.BodyRenderer.transform.position.z - 0.001f);
        // 【v53】尾焰纯视觉，跟随放大后的人偶；不参与判定。
        float scale = visual.VisualScale;
        _jetObject.transform.localScale = new Vector3(dir * scale, scale, 1f);
        _jetRenderer.color = Color.white;
    }

    /// <summary>
    /// 【v188】按源帧 alpha 生成纯白剪影并缓存，对应原版 shader
    /// COLOR.rgb = hit_color.rgb(2.5) / COLOR.a = texture(TEXTURE,UV).a。
    /// 残影因此只有角色轮廓 + 半透明单色，没有任何人物贴图细节；
    /// 最终颜色由 SpriteRenderer.color 决定。
    /// </summary>
    private static Sprite GetSilhouette(Sprite src)
    {
        if (src == null) return null;
        Sprite cached;
        if (_silhouetteCache.TryGetValue(src, out cached) && cached != null) return cached;
        var tex = src.texture;
        var r = src.rect;
        if (tex == null || !tex.isReadable || r.width < 1f || r.height < 1f) return src;
        int x = Mathf.RoundToInt(r.x), y = Mathf.RoundToInt(r.y);
        int w = Mathf.RoundToInt(r.width), h = Mathf.RoundToInt(r.height);
        Color[] px;
        try { px = tex.GetPixels(x, y, w, h); }
        catch { return src; }
        for (int i = 0; i < px.Length; i++)
        {
            px[i].r = 1f; px[i].g = 1f; px[i].b = 1f;   // 抹掉 RGB 细节，只留 alpha 轮廓
        }
        var silTex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            wrapMode = tex.wrapMode,
            // 【v190】Point 过滤保留纯色轮廓锐利边缘，避免 Bilinear 造成「糊成一团」
            filterMode = FilterMode.Point
        };
        silTex.SetPixels(px);
        silTex.Apply(true, false);
        // 【v189 根因修复】Sprite.pivot getter 返回【像素坐标】，Sprite.Create 的 pivot
        // 参数要【归一化 0~1】（与 BakedSpriteSheet.cs:2179-2185 同款历史坑）。
        // v188 直接把 src.pivot 传给 Sprite.Create → pivot 被放大 w/h 倍（数千像素），
        // 残影在日志里正常 spawn=silhouette，实际全被甩出画面外，屏幕上一个都看不到。
        Vector2 normPivot = new Vector2(src.pivot.x / Mathf.Max(1f, r.width),
                                        src.pivot.y / Mathf.Max(1f, r.height));
        var sil = Sprite.Create(silTex, new Rect(0f, 0f, w, h), normPivot,
                                src.pixelsPerUnit, 0, SpriteMeshType.FullRect);
        _silhouetteCache[src] = sil;
        return sil;
    }

    private static Color GhostTint(Color c, float alpha)
    {
        return new Color(Mathf.Clamp01(c.r * GhostHitBrightness),
                         Mathf.Clamp01(c.g * GhostHitBrightness),
                         Mathf.Clamp01(c.b * GhostHitBrightness),
                         alpha);
    }

    private void SpawnGhost()
    {
        // 【v101】残影总开关：0=完全不生成，已存在的下一帧清掉。
        if (TuningConfig.Values.dashAfterimageEnabled <= 0) return;
        var visual = HeroVisualController.Instance;
        if (visual == null || visual.BodyRenderer == null) return;
        // 【v188】对齐原版 Particle_ghost_type_2.gd:_process 的 tracking：
        // animation/frame/rotation 直接跟随 ent_sprite，即残影动作帧 = 人物当前动作帧。
        // 纯色剪影已抹掉贴图细节，攻击帧不会再把残影变成"横躺人偶碎片"。
        var srcSprite = visual.BodyRenderer.sprite;
        var ghostSprite = GetSilhouette(srcSprite);
        if (ghostSprite == null) return;
        var go = new GameObject("MegaMan Dash Ghost");
        var r = go.AddComponent<SpriteRenderer>();
        r.sprite = ghostSprite;
        var body = visual.BodyRenderer;
        int mode = TuningConfig.Values.dashGhostMode;
        if (mode != 0 && mode != 1) mode = 0;
        // 【v192】排序回「与人物同级 + Z 深度分前后」：
        // 原版 Godot 是 $Player_ghost 子节点 z_index=-1（在 ent_sprite 后面）；
        // 项目铁律 HeroVisualController.cs:5627-5631 已实测 sortingOrder -1 会掉到建筑后，
        // 而 v190 的 +1 又把色块顶到人物本体前面，v191 恢复 0.5 alpha 后冲刺/高速全程闪。
        // 同 sortingOrder 保留（不被建筑/NPC 单独吞），用更远的 Z 让人物本体遮住贴身叠色。
        r.sortingLayerID = body.sortingLayerID;
        r.sortingOrder = body.sortingOrder;
        // 源码 spawn_ghost(): 每 0.05s 换一色，alpha = 1 - (0.1*i + 0.5) = 0.5/0.4/0.3。
        // 【v191】恢复原版浓度，不再用 v190 的 0.32/0.22/0.12 淡化版。
        Color[] palette = visual.Character == CharacterId.Zero ? ZeroGhostColors : XGhostColors;
        r.color = GhostTint(palette[0], 0.5f);
        var parent = body.transform.parent;
        bool followParent = mode == 1 && parent != null;
        if (followParent)
        {
            // 模式 1（v190/原版）：作为角色子节点，生成后跟随平移；Z+0.001 在人偶身后
            go.transform.SetParent(parent, false);
            go.transform.localPosition = body.transform.localPosition + new Vector3(0f, 0f, 0.001f);
        }
        else
        {
            // 模式 0（v189 对比项）：根级原地粒子，停冲/停高速后再快速收拢到人物身后
            go.transform.position = body.transform.position + new Vector3(0f, 0f, 0.002f);
        }
        // 人偶靠 _doll.transform.localScale.x 翻转（flipX 恒 false），残影同步其局部缩放/朝向。
        go.transform.localScale = body.transform.localScale;
        _ghosts.Add(new Ghost { Renderer = r, Life = GhostLifetime, Palette = palette,
                                SourceSprite = srcSprite, Character = visual.Character,
                                FollowParent = followParent, Mode = mode });
        _log?.LogDebug($"[GHOSTdiag] spawn on={TuningConfig.Values.dashAfterimageEnabled} " +
                       $"mode={mode} " +
                       $"src={(srcSprite != null ? srcSprite.name : "null")} " +
                       $"sil={(ReferenceEquals(ghostSprite, srcSprite) ? "fallback" : "silhouette")} " +
                       $"p=({ghostSprite.pivot.x:0.00},{ghostSprite.pivot.y:0.00}) " +
                       $"child={followParent} " +
                       $"color=({r.color.r:0.00},{r.color.g:0.00},{r.color.b:0.00},{r.color.a:0.00}) " +
                       $"count={_ghosts.Count}");
    }

    private void UpdateGhosts()
    {
        // 【v101】F7 热重载把开关关掉时，立刻清掉场上残留残影。
        if (TuningConfig.Values.dashAfterimageEnabled <= 0)
        {
            for (int k = 0; k < _ghosts.Count; k++)
                if (_ghosts[k].Renderer != null) Destroy(_ghosts[k].Renderer.gameObject);
            _ghosts.Clear();
            return;
        }
        float dt = Time.deltaTime;
        var visual = HeroVisualController.Instance;
        var body = visual != null ? visual.BodyRenderer : null;
        var bodyParent = body != null ? body.transform.parent : null;
        Vector3 trailTargetPos = body != null
            ? body.transform.position + new Vector3(0f, 0f, 0.002f)
            : Vector3.zero;
        // 模式 0 停冲/停高速后快速收拢到人物身上（v189 效果，供对比）
        float convergeK = 1f - Mathf.Exp(-22f * dt);
        for (int i = _ghosts.Count - 1; i >= 0; i--)
        {
            var g = _ghosts[i];
            // 对齐原版 switch_character()：换人后旧角色残影立刻清掉
            if (g.Renderer == null || (visual != null && g.Character != visual.Character))
            {
                if (g.Renderer != null) Destroy(g.Renderer.gameObject);
                _ghosts.RemoveAt(i);
                continue;
            }
            g.Life -= dt;
            if (g.Life <= 0f)
            {
                Destroy(g.Renderer.gameObject);
                _ghosts.RemoveAt(i);
            }
            else
            {
                Sprite live = body != null ? body.sprite : null;
                if (live != null && !ReferenceEquals(g.SourceSprite, live))
                {
                    g.SourceSprite = live;
                    g.Renderer.sprite = GetSilhouette(live);
                }
                // 【v191】按生成时的模式分支：0=原地拖尾+停后快速收拢；1=子节点跟随平移。
                if (g.Mode == 0)
                {
                    if (_ghostConverging && body != null)
                    {
                        var p = g.Renderer.transform.position;
                        g.Renderer.transform.position = Vector3.Lerp(p, trailTargetPos, convergeK);
                    }
                }
                else if (body != null)
                {
                    if (g.FollowParent)
                    {
                        if (bodyParent != null && g.Renderer.transform.parent != bodyParent)
                        {
                            g.Renderer.transform.SetParent(bodyParent, false);
                            g.Renderer.transform.localPosition =
                                body.transform.localPosition + new Vector3(0f, 0f, 0.001f);
                        }
                        g.Renderer.transform.localScale = body.transform.localScale;
                    }
                    else g.Renderer.transform.position =
                        body.transform.position + new Vector3(0f, 0f, 0.001f);
                }
                int ci = Mathf.Clamp(Mathf.FloorToInt((GhostLifetime - g.Life) / 0.05f), 0, 2);
                Color c = g.Palette[ci];
                float a = Mathf.Clamp01(1f - 0.1f * ci - 0.5f);   // 0.5 / 0.4 / 0.3 原版浓度
                g.Renderer.color = GhostTint(c, a);
            }
        }
    }

    private void ResetState()
    {
        if (_rb != null && _savedGravityScale >= 0f)
        {
            _rb.gravityScale = _savedGravityScale;
            _savedGravityScale = -1f;
        }
        StopJet();
        Phase = MegaDashPhase.None;
        _phaseTimer = 0f;
        _isDashJumping = false;
        _airDashAvailable = true;
        _dashRetriggerLockUntil = 0f;
        _lastDashEndTime = Time.unscaledTime;
        foreach (var g in _ghosts)
            if (g.Renderer != null) Destroy(g.Renderer.gameObject);
        _ghosts.Clear();
    }

    private void OnDestroy()
    {
        ResetState();
        if (_jetObject != null) Destroy(_jetObject);
        if (Instance == this) Instance = null;
    }
}
