using System;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 独立战斗输入层（Code Red 式：输入管理器直接响应按键，不寄生宿主状态机）。
///
/// 【v182 全面原生联动】攻击 / 跳跃 / 上下左右 / 冲刺 / 特殊攻击全部从
/// InputHandler.UnsafeInstance.inputActions（HeroActions）读取玩家在丝之歌
/// 设置里绑定的键位（键盘 / 鼠标 / 手柄通用）：Attack=攻击、Jump=跳跃、
/// Left/Right/Up/Down=方向与上下指令、Dash=冲刺、QuickCast=特殊攻击
/// （即丝之歌「技能/工具」键；Cast「缚丝」、SuperDash「飞针索」、DreamNail「织忆弦针」不触发特殊攻击）。
/// 宿主施法/投掷/攻击/冲刺在接管态由 CombatPatches 短路。
/// 换人 / 交还大黄蜂键由 NativeControlsIntegration 注册为原生可改键动作；
/// 本类的 AttackKey / SpecialKey / JumpKey 仅作原生输入不可用时的兜底。
/// </summary>
public sealed class CombatInput : MonoBehaviour
{
    private ManualLogSource _log;
    public static CombatInput Instance { get; private set; }

    // 【v182】以下三项仅为原生 inputActions 反射不到时的兜底，正常运行不参与判定。
    public KeyCode AttackKey = KeyCode.X;
    public KeyCode SpecialKey = KeyCode.C;
    public KeyCode JumpKey = KeyCode.Z;

    // ---- 边沿信号（CombatManager / MegaDashController 每帧消费）----
    public bool AttackPressed { get; private set; }
    public bool AttackHeld { get; private set; }
    public bool AttackReleased { get; private set; }
    public bool SpecialPressed { get; private set; }
    public bool JumpPressed { get; private set; }
    public bool DashPressed { get; private set; }
    public bool DashHeld { get; private set; }
    public bool DashReleased { get; private set; }
    public float HorizontalInput { get; private set; }
    /// <summary>源码 dirY = down - up（saber_manager.gd 用 up/down 分派 Uppercut / Crouch_Slash / Down_Thrust）。</summary>
    public float VerticalInput { get; private set; }

    public float ChargeSeconds { get; private set; }
    public float LastChargeSeconds { get; private set; }

    /// <summary>
    /// 【2026-12-09 v7】本次攻击按住是否已被取消蓄力（例如下蹲长按）。
    /// 取消后本次按住直到松开都不会再产生蓄力动作/特效，避免只禁音效却仍能松开释放。
    /// </summary>
    public bool ChargeCanceledThisPress { get; private set; }

    /// <summary>取消本次攻击按住的蓄力计时；保留普通攻击边沿，不影响下蹲斩/普通射击。</summary>
    public void CancelCharge()
    {
        if (!AttackHeld && !_charging) return;
        _charging = false;
        ChargeSeconds = 0f;
        LastChargeSeconds = 0f;
        ChargeCanceledThisPress = true;
    }

    // 诊断
    public static int DebugAttackPressCount;
    public static bool ShowDebugHud = false;

    private bool _prevAttack;
    private bool _prevDash;
    // 【2026-12-05 第十九轮补修】DashPressed 改为"锁存到消费"：
    // 旧实现是单帧脉冲，若 MegaDashController.Update 该帧提前返回
    // (hero==null / 非接管 / 命中回调抢占)，或在 CombatInput.Update 之后才执行，
    // 上升沿就被永久吞掉 —— 日志实证 pogo 刷新全部到达，但连续下劈期间
    // 一次 dashPressed 边沿都没有。改为上升沿锁存，消费方显式清除。
    private bool _dashPressedLatch;
    private float _chargeStart;
    private bool _charging;

    // 【2026-12-06 按键读取日志】记录上一次方向键状态，只在边沿打点，避免每帧刷屏。
    private int _prevHorizSign;
    private int _prevVertSign;
    private bool _prevJumpDown;
    private bool _prevSpecialDown;

    public void Initialize(ManualLogSource log, KeyCode attack, KeyCode special,
                           KeyCode jump = KeyCode.Z)
    {
        _log = log;
        Instance = this;
        AttackKey = attack;
        SpecialKey = special;
        JumpKey = jump;
        _log.LogInfo($"CombatInput initialized (native-linked). " +
                     "Attack/Jump/Move/Dash/QuickCast(Skill/Tool) <- Silksong inputActions; " +
                     $"fallback Attack={AttackKey}, Special={SpecialKey}, Jump={JumpKey}");
    }

    /// <summary>
    /// 【2026-12-06 按键读取日志】把"按了什么键"和"当时角色处于什么状态"打在同一行，
    /// 让实机操作和日志逐条对应。统一 [KEY] 前缀 + 帧号 + 时间，便于和
    /// [DASHdiag]/START BLOCKED/DASH_START/AIRDASH/POGOdiag 按时间轴对齐。
    /// 开关 tuning.json keyReadLog（默认开），排障后可实时关掉免刷屏。
    /// </summary>
    private void LogKey(string key, string action, string extra = null)
    {
        if (TuningConfig.Values.keyReadLog == 0) return;
        var md = MegaDashController.Instance;
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;
        float vx = 0f, vy = 0f;
        if (hero != null)
        {
            var rb = hero.GetComponent<Rigidbody2D>();
            if (rb != null) { vx = rb.linearVelocity.x; vy = rb.linearVelocity.y; }
        }
        string who = HeroSwitchService.Instance != null
            ? HeroSwitchService.Instance.ActiveCharacter.ToString() : "?";
        bool onGround = cs != null && cs.onGround;
        string phase = md != null ? md.Phase.ToString() : "-";
        int airOk = md != null && md.AirDashAvailable ? 1 : 0;
        string tail = string.IsNullOrEmpty(extra) ? "" : " " + extra;
        _log?.LogInfo($"[KEY] f={Time.frameCount,6} t={Time.time,8:0.000} {key,-6} {action,-5} " +
                      $"| who={who} gnd={(onGround ? 1 : 0)} airOK={airOk} phase={phase} " +
                      $"v=({vx,6:0.00},{vy,6:0.00}) h={HorizontalInput:0} vdir={VerticalInput:0}{tail}");
    }

    /// <summary>
    /// 由 MegaDashController 在读取 DashPressed 后调用。锁存边沿只在被消费后清除，
    /// 避免"上升沿那一帧消费方提前返回 → 冲刺永久丢失"。
    /// </summary>
    public void ConsumeDashPressed()
    {
        if (!_dashPressedLatch) return;
        _dashPressedLatch = false;
        DashPressed = false;
        LogKey("DASH", "CONSUME", "latch cleared by MegaDashController");
    }

    private void Update()
    {
        // 【2026-12-07 主菜单残留根治】非游玩态（主菜单/存档选择/加载）与未接管同样清零：
        // 否则退回主菜单后 U/1~4/攻击等键仍被读取，PlaySwitchIn 等音效照常播，
        // 表现为「洛克人还在后台运行」。清零也避免菜单里残留 latch 回游戏误触发。
        // 【v186】菜单/暂停态门控：Options、暂停菜单、本 mod 设置页、改键捕获期间
        // 原生 inputActions 仍会随上下左右导航更新，必须在此统一清零，
        // 否则在菜单页面按方向/技能键时洛克人仍会做动作（下蹲/蓄力/必杀方向）。
        if (!MegaManXPlugin.InGameplay() || !HeroVisualController.ActiveTakeover
            || MegaManXPlugin.MenuBlocksGameplay())
        {
            AttackPressed = AttackHeld = AttackReleased = SpecialPressed = false;
            JumpPressed = DashPressed = DashHeld = DashReleased = false;
            HorizontalInput = 0f;
            VerticalInput = 0f;
            _prevAttack = false;
            _prevDash = false;
            _dashPressedLatch = false;
            _charging = false;
            ChargeSeconds = 0f;
            LastChargeSeconds = 0f;
            ChargeCanceledThisPress = false;
            _prevHorizSign = 0;
            _prevVertSign = 0;
            _prevJumpDown = false;
            _prevSpecialDown = false;
            return;
        }

        // 【v182】攻击/特殊攻击联动丝之歌原生 inputActions：
        //   Attack             → 攻击（含玩家在设置里绑的鼠标左键/手柄键）
        //   QuickCast          → 特殊攻击（丝之歌「技能/工具」BUTTON_QCAST；
        //                        不联动 Cast「缚丝」/ SuperDash「飞针索」/ DreamNail「织忆弦针」）
        // 宿主 DoAttack / CanCast / CanThrowTool 在接管态已短路，零冲突。
        var actions = NativeControlsIntegration.Actions;
        bool attack = actions != null ? actions.Attack.IsPressed
                                     : (Input.GetKey(AttackKey) || Input.GetMouseButton(0));
        bool specialHeld = actions != null ? actions.QuickCast.IsPressed
                                           : Input.GetKey(SpecialKey);
        bool special = actions != null ? (specialHeld && !_prevSpecialDown)
                                       : Input.GetKeyDown(SpecialKey);

        // 【2026-12-09 v12 天星击全程屏蔽外部输入】用户要求：终极甲天星击从触发到结束
        // 不接受任何外部输入。根因：乱点攻击会在天星击期间装射击帧/炮口特效/蓄力光球/
        // 连招保护窗口，而天星击只锁身体帧(PickAnimation→NovaStrike)不锁这些独立层，
        // Cancel 又没清 → 结束后做其他动作时残留特效/帧重新冒出。在最上游统一清零。
        // 注意：执行序 CombatInput(默认0) 早于 NovaStrikeController(10001)，
        // 触发帧 IsActive 仍为 false → C 键正常触发，从下一帧起才屏蔽，无边缘问题。
        bool novaBusy = NovaStrikeController.Instance != null
                        && NovaStrikeController.Instance.IsActive;

        // 【2026-12-09 v13】猎鹰千兆 / 影甲円光輪期间也全程屏蔽外部输入：
        // 旧版只锁物理速度前 N 帧、之后放开移动，玩家仍能按方向走动、乱点装帧/特效；
        // 用户要求与天星击同样的「触发到完成不接受外部输入」。执行序同 novaBusy：
        // CombatInput 默认序早于两控制器(10003/10004)，触发帧 IsActive=false，C 键正常起手。
        bool gigaBusy = (FalconGigaController.Instance != null && FalconGigaController.Instance.IsActive)
                     || (ShadowEnkourinController.Instance != null && ShadowEnkourinController.Instance.IsActive);
        bool inputLocked = novaBusy || gigaBusy;

        // 【2026-12-02 冲刺键位统一】冲刺只读丝之歌原生 HeroActions.Dash。
        // 不再有 C 键直读，也不把 cs.dashing 混进来（宿主 HeroDash 被我们短路，
        // cState 会在 FSM 里脏读写 → dashPressed 每帧抖动的旧 bug）。
        // 玩家在设置里把冲刺绑到哪个键/手柄，这里就认哪个键，全程零 Mod 专属键位。
        // 【2026-12-03 用户确认】X 外观盔甲改回数字键 1~4：
        //   1=裸X  2=猎鹰  3=影子  4=终极
        // 不再依赖 ArmorOverrideEnabled（PS1 能力层仍关闭），也不再用 Alt+6。
        // 切换即调用 PlaySwitchIn() 播 Code Red 入场过渡，并写回 tuning.json 持久化。
        if (HeroSwitchService.Instance.ActiveCharacter == CharacterId.X && !inputLocked)
        {
            int chosen = -1;
            if (Input.GetKeyDown(KeyCode.Alpha1)) chosen = 0;
            else if (Input.GetKeyDown(KeyCode.Alpha2)) chosen = 1;
            else if (Input.GetKeyDown(KeyCode.Alpha3)) chosen = 2;
            else if (Input.GetKeyDown(KeyCode.Alpha4)) chosen = 3;

            if (chosen >= 0 && chosen != TuningConfig.Values.xArmorVisual)
            {
                // 【v59 换甲消耗定案】
                //   · 换入终极甲：能量严格 > 门槛(默认 80) 且扣 50
                //   · 终极甲 → 其他甲：免费（脱下终甲不耗能）
                //   · 任意甲 → 普通 X：免费（卸甲不耗能）
                //   · 其余（普通X↔猎鹰/影、猎鹰↔影）：扣 10
                var ecfg = TuningConfig.Values;
                int fromArmor = ecfg.xArmorVisual;
                bool toUlt = chosen == 3;
                bool toPlain = chosen == 0;
                bool fromUlt = fromArmor == 3;

                float cost = 0f;
                bool canSwitch = true;
                string costTag;
                if (toUlt)
                {
                    cost = ecfg.ultimateSwitchCost;
                    canSwitch = EnergySystem.Current > ecfg.ultimateUnlockEnergy && EnergySystem.CanSpend(cost);
                    costTag = "switch->ultimate";
                }
                else if (fromUlt || toPlain)
                {
                    costTag = "switch-free";
                }
                else
                {
                    cost = ecfg.armorSwitchCost;
                    canSwitch = EnergySystem.CanSpend(cost);
                    costTag = "switch-armor";
                }

                if (!canSwitch)
                {
                    MegaManXPlugin.Log?.LogInfo(
                        $"[ENERGY] armor switch DENIED key={chosen + 1} from={fromArmor} to={chosen} " +
                        $"energy={EnergySystem.Current}/{EnergySystem.Max} cost={cost:0.#}");
                }
                else
                {
                    if (cost > 0f) EnergySystem.Spend(cost, costTag);
                    TuningConfig.SetXArmorVisual(chosen);
                    ArmorRegistry.Current = VisualToArmorId(chosen);
                    // 【v59】换上终极甲回血（封顶 MaxHp）；无限能量时不生效。
                    if (toUlt && !EnergySystem.Infinite && ecfg.ultimateSwitchHeal > 0)
                        HeroSwitchService.Instance?.HealCurrent(ecfg.ultimateSwitchHeal);
                    // 【v64→v66】换终极甲入场特效：先触发（首层发光立刻出现），叠加在原动画之上。
                    // v66: 换终极甲改用完整14帧入场 + 加长时停 + 镜头震动；其它换甲保持简略版。
                    var hv = HeroVisualController.Instance;
                    if (toUlt)
                    {
                        // 【v70d】外放三层光效不再换甲瞬间触发，改由 HeroVisualController
                        // 在入场序列播到白闪帧(f09)时触发，对齐视觉节奏。
                        hv?.PlayUltimateSwitchIn();              // v66 完整入场（替代简略 PlaySwitchIn）
                        hv?.TriggerUltimateSwitchFreeze();        // v66 加长时停
                        if (ecfg.ultimateEntryShake > 0)
                            hv?.TriggerGameplayCameraShake(); // 【v69】震动与受击完全一致（原生 SmallShake，仅触发那一下）
                    }
                    else
                    {
                        hv?.PlaySwitchIn();
                        // 【v32】换甲瞬间短时停（原生 FreezeMoment，开关默认开）
                        hv?.TriggerSwitchFreeze();
                    }
                    MegaManXPlugin.Log?.LogInfo(
                        $"[ARMORdiag] key {chosen + 1} from={fromArmor} -> xArmorVisual={TuningConfig.Values.xArmorVisual} " +
                        $"({ArmorRegistry.Active.DisplayName}) + PlaySwitchIn | energy={EnergySystem.Current} cost={cost:0.#}");
                }
            }
        }

        // 唯一冲刺输入源：丝之歌原生 HeroActions.Dash（强类型直读 IsPressed，
        // 无每帧反射/TypeByName 扫描，跟随玩家改键/手柄）。
        // 边沿由本类自己对 IsPressed 取上升/下降沿（不依赖 InControl 的 WasPressed，
        // 避免与宿主 InputHandler.Update 的执行先后导致边沿滞后/丢失）。
        // 宿主侧由 Patch_SuppressVanillaDashPressed 短路 HeroDashPressed 输入入口；
        // 按着特殊攻击（技能/工具键）期间屏蔽冲刺起手，避免同时触发两套动作。
        bool nativeOk = actions != null;
        bool dash = nativeOk && actions.Dash.IsPressed;
        bool dashBlocked = specialHeld;
        bool dashEdge = dash && !_prevDash;
        // 【v32 用户定案】影甲禁用空中冲刺：开关开启且影甲外观且人在空中时，
        // 空中 dash 上升沿直接不锁存（地面冲刺照常）。开关默认关闭(0)=允许空冲。
        bool shadowAirDashBlocked = false;
        if (TuningConfig.Values.shadowDisableAirDash > 0
            && TuningConfig.Values.xArmorVisual == 2
            && HeroSwitchService.Instance.ActiveCharacter == CharacterId.X)
        {
            var heroForDash = HeroController.instance;
            if (heroForDash != null && heroForDash.cState != null && !heroForDash.cState.onGround)
                shadowAirDashBlocked = true;
        }
        if (shadowAirDashBlocked) dashEdge = false;
        if (dashEdge && !dashBlocked && !_dashPressedLatch)
        {
            _dashPressedLatch = true;
            _log?.LogDebug("[DASHkey] dash edge latched (awaiting consume)");
            LogKey("DASH", "DOWN", $"nativeOk={nativeOk} src=dashHeld");
        }
        else if (dashEdge && dashBlocked)
        {
            _log?.LogDebug("[DASHkey] dash edge BLOCKED by special (QuickCast/Skill+Tool)");
            LogKey("DASH", "BLOCKED", "bySpecial=1");
        }
        DashPressed = _dashPressedLatch;              // 持续到消费方读取
        DashHeld = dash && !dashBlocked;
        DashReleased = !dash && _prevDash;
        _prevDash = dash;

        bool jumpHeld = actions != null ? actions.Jump.IsPressed
                                        : (Input.GetKey(JumpKey) || Input.GetKey(KeyCode.Space));
        bool jumpDown = jumpHeld && !_prevJumpDown;
        JumpPressed = jumpDown;
        HorizontalInput = actions != null
            ? (actions.Right.IsPressed ? 1f : 0f) - (actions.Left.IsPressed ? 1f : 0f)
            : (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
        // 源码 dirY = down - up，正值=按下、负值=按上；统一走原生 Up/Down（含手柄十字键与摇杆）。
        VerticalInput = actions != null
            ? (actions.Down.IsPressed ? 1f : 0f) - (actions.Up.IsPressed ? 1f : 0f)
            : (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f);

        // ---- [KEY] 按键边沿打点（只在按下/松开/换向瞬间打，不刷屏）----
        if (dashEdge == false && !dash && _prevDash) LogKey("DASH", "UP", "nativeHeld=false");
        if (jumpDown) LogKey("JUMP", "DOWN");
        if (!jumpHeld && _prevJumpDown) LogKey("JUMP", "UP");
        _prevJumpDown = jumpHeld;
        if (special) LogKey("SPEC", "DOWN", "QuickCast(Skill/Tool)");
        if (!specialHeld && _prevSpecialDown) LogKey("SPEC", "UP");
        _prevSpecialDown = specialHeld;
        int hSign = HorizontalInput > 0.5f ? 1 : HorizontalInput < -0.5f ? -1 : 0;
        if (hSign != _prevHorizSign)
        {
            LogKey("HORIZ", hSign == 0 ? "NONE" : hSign > 0 ? "RIGHT" : "LEFT");
            _prevHorizSign = hSign;
        }
        int vSign = VerticalInput > 0.5f ? 1 : VerticalInput < -0.5f ? -1 : 0;
        if (vSign != _prevVertSign)
        {
            LogKey("VERT", vSign == 0 ? "NONE" : vSign > 0 ? "DOWN" : "UP");
            _prevVertSign = vSign;
        }

        bool down = attack && !_prevAttack;
        bool up = !attack && _prevAttack;

        AttackPressed = down;
        AttackReleased = up;
        AttackHeld = attack;
        SpecialPressed = special;

        if (down)
        {
            DebugAttackPressCount++;
            // 新一次按住先清掉上一次的取消标记与残留时长；下蹲取消由 CombatManager 当帧补标。
            ChargeCanceledThisPress = false;
            LastChargeSeconds = 0f;
            _charging = true;
            _chargeStart = Time.unscaledTime;
            ChargeSeconds = 0f;
            _log?.LogDebug($"[MMX] Attack DOWN count={DebugAttackPressCount}");
            LogKey("ATK", "DOWN", $"vdir={VerticalInput:0}");
        }
        if (up) LogKey("ATK", "UP");
        if (_charging && attack)
            ChargeSeconds = Time.unscaledTime - _chargeStart;
        if (up && _charging)
        {
            LastChargeSeconds = Time.unscaledTime - _chargeStart;
            _charging = false;
        }

        _prevAttack = attack;

        // 【2026-12-09 v12/v13】天星击 / 猎鹰千兆 / 影甲円光輪期间对外发布的信号一律清零
        // （内部 _prev* 已照常跟踪物理按键，所以结束瞬间按着的键不会变成幽灵上升沿）。
        // 这样 CombatManager / MegaDash / HeroVisualController 都读不到任何输入，
        // 乱点不会装载任何帧锁/特效/炮口火花，位移也被彻底锁死。
        if (inputLocked)
        {
            AttackPressed = AttackHeld = AttackReleased = false;
            SpecialPressed = false;
            JumpPressed = false;
            DashPressed = DashHeld = DashReleased = false;
            _dashPressedLatch = false;
            HorizontalInput = 0f;
            VerticalInput = 0f;
            // 蓄力状态一并作废：乱点按住/松开不得在天星击后触发蓄力炮或残留光球。
            _charging = false;
            ChargeSeconds = 0f;
            LastChargeSeconds = 0f;
            ChargeCanceledThisPress = false;
        }
    }

    private void OnGUI()
    {
        if (!ShowDebugHud || !HeroVisualController.ActiveTakeover) return;
        var style = new GUIStyle(GUI.skin.box)
        {
            fontSize = 14,
            normal = { textColor = new Color(0.3f, 1f, 0.4f) }
        };
        int dashQ = MegaDashController.Instance != null ? MegaDashController.Instance.DebugVanillaDashCount : 0;
        bool isX = HeroSwitchService.Instance.ActiveCharacter == CharacterId.X;
        string armor = !isX ? "Zero"
            : ArmorVisualName(TuningConfig.Values.xArmorVisual);
        string txt = $"[MMX:{armor}] atkDown={DebugAttackPressCount} " +
                     $"dashQ={dashQ} charge={ChargeSeconds:0.00}";
        GUI.Box(new Rect(10, 10, 520, 30), txt, style);
    }

    private static ArmorId VisualToArmorId(int visual)
    {
        switch (visual)
        {
            case 1: return ArmorId.Falcon;
            case 2: return ArmorId.Shadow;
            case 3: return ArmorId.Ultimate;
            default: return ArmorId.None;
        }
    }

    private static string ArmorVisualName(int visual)
    {
        switch (visual)
        {
            case 1: return "Falcon";
            case 2: return "Shadow";
            case 3: return "Ultimate";
            default: return "X6 base";
        }
    }

    /// <summary>
    /// 蓄力阈值。原版 Code Red = Lv1 0.5s / Lv2 1.7s（间隔 1.2s，实测太久）。
    /// 【2026-12-03】用户反馈二段→三段太久，改读 tuning.json 实时可调：
    ///   chargeThreshold1 / chargeThreshold2（默认 0.5 / 1.0，间隔缩到 0.5s）。
    /// 文件未写时走 TuningConfig 默认值，不影响其他行为。
    /// </summary>
    public static int LevelFromSeconds(float seconds)
    {
        // 【终极甲·无限蓄力】开关默认关闭。开启后按住即达最高级(Lv2)，无需等阈值。
        // 该能力只对 X 有意义（Zero 不蓄力），且只在已开始蓄力(seconds>0)时生效。
        if (TuningConfig.Values.ultimateInfiniteCharge != 0 && seconds > 0f) return 2;
        return seconds >= TuningConfig.Values.chargeThreshold2 ? 2
             : seconds >= TuningConfig.Values.chargeThreshold1 ? 1 : 0;
    }
}
