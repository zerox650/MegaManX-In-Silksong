using System;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 独立战斗输入层（Code Red 式：输入管理器直接响应按键，不寄生宿主状态机）。
///
/// 关键改动：直接用 Unity Input 读攻击键 / C 特殊键，不碰 InControl、不 patch 宿主 DoAttack、
/// 不依赖 cState.attacking。之前那条路（Harmony 抢时序 + 清输入状态）每一环都可能断。
///
/// 【2026-12-04 用户确认】C = 专用特殊攻击键，X 终极甲 天星击 / 其他角色必杀共用；
/// C 不再作为冲刺键。冲刺唯一来源仍是丝之歌原生 HeroActions.Dash（玩家设置里绑的键）。
/// 攻击键默认 X（另支持鼠标左键），特殊键默认 C（可在 BepInEx 配置里改）。
/// 接管/切换键（默认 U / F6）在 MegaManXPlugin。
/// </summary>
public sealed class CombatInput : MonoBehaviour
{
    private ManualLogSource _log;
    public static CombatInput Instance { get; private set; }

    public KeyCode AttackKey = KeyCode.X;
    // 【2026-12-04】C 固定为特殊攻击键：天星击 / 其他角色必杀都走它。
    public KeyCode SpecialKey = KeyCode.C;
    // 丝之歌默认键位：Z=跳、X=攻击、方向键=移动。
    // 【2026-12-02 冲刺键位统一】冲刺不再由本 Mod 另造按键（旧版 C 键直读），
    // 只认丝之歌原生输入 HeroActions.Dash —— 玩家在设置里绑的任意键/手柄都生效。
    // 【2026-12-04】即使玩家把原生冲刺仍绑在 C，本层也会在 C 按下沿屏蔽冲刺起手，
    // 让 C 只作为特殊攻击键生效。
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

    // ---- 【冲刺键位统一】丝之歌原生 HeroActions.Dash 反射缓存 ----
    // InputHandler.Instance.inputActions.Dash 是 InControl.PlayerAction，其
    // WasPressed / IsPressed / WasReleased 就是玩家在设置里绑的冲刺键（键盘/手柄通用）。
    // 用反射而非强类型，避免对 InControl 程序集的编译期依赖，也兼容热重载。
    private static PropertyInfo _dashIsPressed;
    private static bool _dashReflectionTried;

    public void Initialize(ManualLogSource log, KeyCode attack, KeyCode special,
                           KeyCode jump = KeyCode.Z)
    {
        _log = log;
        Instance = this;
        AttackKey = attack;
        SpecialKey = special;
        JumpKey = jump;
        _log.LogInfo($"CombatInput initialized. Attack={AttackKey}, Special={SpecialKey}, Jump={JumpKey}, " +
                     "Dash=<Silksong native HeroActions.Dash; C reserved for special>");
    }

    /// <summary>
    /// 从丝之歌原生输入读冲刺三态。返回 false 表示宿主输入结构反射不到（应当不会）。
    /// 注意：CombatInput.Update 与宿主 InputHandler.Update 的先后顺序不保证，
    /// 但 InControl 的 WasPressed/WasReleased 在整个帧内稳定，读一次即可。
    /// </summary>
    private bool TryReadNativeDash(out bool pressed, out bool held, out bool released)
    {
        pressed = held = released = false;
        try
        {
            var ihType = AccessToolsType("InputHandler");
            if (ihType == null) return false;
            // Instance 定义在泛型基类 ManagerSingleton<InputHandler> 上；静态成员不继承，
            // 必须从基类取。沿继承链向上找。
            PropertyInfo instProp = null;
            for (var t = ihType; t != null && instProp == null; t = t.BaseType)
                instProp = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var inst = instProp?.GetValue(null, null);
            if (inst == null) return false;
            var iaField = ihType.GetField("inputActions", BindingFlags.Public | BindingFlags.Instance);
            var actions = iaField?.GetValue(inst);
            if (actions == null) return false;
            var dashField = actions.GetType().GetField("Dash", BindingFlags.Public | BindingFlags.Instance);
            var dash = dashField?.GetValue(actions);
            if (dash == null) return false;

            if (!_dashReflectionTried)
            {
                _dashReflectionTried = true;
                var t = dash.GetType();
                _dashIsPressed = t.GetProperty("IsPressed");
                _log?.LogInfo($"[DASHkey] native dash source={t.FullName} IsPressed={_dashIsPressed != null}");
            }
            if (_dashIsPressed == null) return false;

            held = (bool)_dashIsPressed.GetValue(dash, null);
            return true;
        }
        catch (Exception e)
        {
            if (!_dashReflectionTried)
            {
                _dashReflectionTried = true;
                _log?.LogWarning($"[DASHkey] native dash reflection failed: {e.Message}");
            }
            return false;
        }
    }

    private static Type AccessToolsType(string name)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(name);
            if (t != null) return t;
        }
        return null;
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
        if (!MegaManXPlugin.InGameplay() || !HeroVisualController.ActiveTakeover)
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

        // 【与丝之歌键位一致】攻击同时接受键盘原生攻击键(X) 和 鼠标左键——
        // 这正是丝之歌玩家习惯的攻击输入。宿主 DoAttack 已被我们短路，
        // 所以这两个键不会再触发大黄蜂原生攻击，零冲突（与小骑士mod同理）。
        bool attack = Input.GetKey(AttackKey) || Input.GetMouseButton(0);
        bool special = Input.GetKeyDown(SpecialKey);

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

        // 唯一冲刺输入源：丝之歌原生 HeroActions.Dash（反射读，跟随玩家改键/手柄）。
        // 边沿由本类自己对 IsPressed 取上升/下降沿（不依赖 InControl 的 WasPressed，
        // 避免与宿主 InputHandler.Update 的执行先后导致边沿滞后/丢失）。
        // 反射失败时保持 false —— 宁可不冲，也不要退回 C 键搞两套。
        // 【2026-12-04 用户强调：丝之歌 C 键本来就有功能（冲刺），必须彻底屏蔽】
        // 宿主侧由 Patch_SuppressVanillaDashPressed 短路 HeroDashPressed 输入入口；
        // 本层在 C 按住期间把 Dash 三态全部屏蔽，只保留 _prevDash 跟踪原生状态，
        // 避免 C 松开瞬间产生幽灵 DashPressed。玩家把冲刺改绑别的键仍不受影响。
        bool nativeOk = TryReadNativeDash(out _, out bool dashHeld, out _);
        bool dash = nativeOk && dashHeld;
        bool dashBlocked = Input.GetKey(SpecialKey);   // C = 专用特殊键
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
            _log?.LogDebug("[DASHkey] dash edge BLOCKED by SpecialKey(C)");
            LogKey("DASH", "BLOCKED", "byC=1");
        }
        DashPressed = _dashPressedLatch;              // 持续到消费方读取
        DashHeld = dash && !dashBlocked;
        DashReleased = !dash && _prevDash;
        _prevDash = dash;

        bool jumpDown = Input.GetKeyDown(JumpKey) || Input.GetKeyDown(KeyCode.Space);
        JumpPressed = jumpDown;
        HorizontalInput = (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f)
                        - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
        // 源码 dirY = Input.get_action_strength("ui_down") - get_action_strength("ui_up")，
        // 正值=按下、负值=按上。丝之歌方向键：DownArrow / UpArrow。
        VerticalInput = (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f)
                      - (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f);

        // ---- [KEY] 按键边沿打点（只在按下/松开/换向瞬间打，不刷屏）----
        if (dashEdge == false && !dash && _prevDash) LogKey("DASH", "UP", "nativeHeld=false");
        if (jumpDown && !_prevJumpDown) LogKey("JUMP", "DOWN");
        if (!jumpDown && _prevJumpDown) LogKey("JUMP", "UP");
        _prevJumpDown = jumpDown;
        if (special && !_prevSpecialDown) LogKey("C", "DOWN", "special");
        if (!special && _prevSpecialDown) LogKey("C", "UP");
        _prevSpecialDown = special;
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
