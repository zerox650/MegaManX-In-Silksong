using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

[ModMenuIgnore]
[BepInAutoPlugin(id: "io.github.zerox.megamanx-insilksong")]
public partial class MegaManXPlugin : BaseUnityPlugin
{
    internal static MegaManXPlugin Instance { get; private set; }
    internal static ManualLogSource Log { get; private set; }
    /// <summary>Mod 总开关（供 Harmony patch 快速判断）。</summary>
    public static bool ModEnabled { get; private set; }

    /// <summary>【v210】诊断日志开关：设置页与 cfg 共用；Release 下切换即时生效、无需重启。</summary>
    private static ConfigEntry<bool> _diagnosticLoggingEntry;
    public static bool DiagnosticLogging
    {
        get => _diagnosticLoggingEntry != null && _diagnosticLoggingEntry.Value;
        set
        {
            if (_diagnosticLoggingEntry == null) return;
            _diagnosticLoggingEntry.Value = value;
#if RELEASE
            _diagnosticLogging = value;
#endif
            try { Instance?.Config.Save(); } catch { }
            if (value) Log?.LogInfo("[NativeSettings] 诊断日志已开启（写入 BepInEx/LogOutput.log，下次启动覆盖）");
        }
    }

#if RELEASE
    /// <summary>
    /// Release 包：默认静默本 Mod 的 BepInEx 日志（不影响其他 Mod / 游戏日志）。
    /// 【v208】DiagnosticLogging=true 时放行，让玩家在正式发布包里也能直接抓 [NativeSettings] 等诊断日志。
    /// </summary>
    private static bool _diagnosticLogging;

    private static void ApplyReleaseLogFilter(bool diagnosticLogging)
    {
        _diagnosticLogging = diagnosticLogging;
        try
        {
            var target = AccessTools.Method(typeof(ManualLogSource), nameof(ManualLogSource.Log));
            var prefix = AccessTools.Method(typeof(ReleaseLogFilter), nameof(ReleaseLogFilter.Prefix));
            new Harmony(Id + ".release-logfilter").Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch { }
    }

    private static class ReleaseLogFilter
    {
        internal static bool Prefix(ManualLogSource __instance)
        {
            return _diagnosticLogging || __instance.SourceName == null
                   || !__instance.SourceName.Contains("MegaManXInSilksong");
        }
    }
#endif

    // 配置：切换键。Code Red 用 U / 手柄按钮3；小骑士 Mod 用 F5。
    private ConfigEntry<KeyCode> _switchKey;
    private ConfigEntry<KeyCode> _revertKey;
    private ConfigEntry<KeyCode> _dumpKey;
    private ConfigEntry<KeyCode> _reloadTuningKey;
    private ConfigEntry<KeyCode> _attackKey;
    private ConfigEntry<KeyCode> _specialKey;
    private ConfigEntry<bool> _enabled;
    private ConfigEntry<bool> _startAsHornet;
    private ConfigEntry<bool> _finalDiveOverride;
    private ConfigEntry<bool> _finalDiveDiag;

    private Harmony _harmony;
    private HeroVisualController _visual;

    private void Awake()
    {
        Instance = this;
        Log = Logger;
        // 【v208/v210】诊断日志：设置页「功能开关 → 诊断日志」与 cfg 同一入口，
        // 正式包切换即时生效（无需重启）；Debug 构建始终输出本 Mod 日志。
        _diagnosticLoggingEntry = Config.Bind("General", "DiagnosticLogging", false,
            "Write MegaManXInSilksong diagnostic logs to BepInEx/LogOutput.log (for troubleshooting).");
#if RELEASE
        _diagnosticLogging = _diagnosticLoggingEntry.Value;
        ApplyReleaseLogFilter(_diagnosticLogging);
#endif

        _enabled = Config.Bind("General", "Enabled", true,
            "Enable the X/Zero character switch mod.");
        ModEnabled = _enabled.Value;
        var silkBolt = Config.Bind("Damage", "SilkBoltDamage", 6,
            "Base damage of a single silk bolt shot (X buster = 3x this, Zero buster = 1x).");
        DamageService.Initialize(Log, silkBolt.Value);
        NativeDownSlashBridge.Initialize(Log);
        // 注意：丝之歌默认键位占用 Z=跳 X=攻击 C=冲刺 A=法术 D=梦钉 S=超冲
        //   F=快速施法 V=嘲讽 I=地图 M=地图页 J=日志 Q=工具 T=任务 Tab=快速地图
        //   方向键=移动。旧版用 U 切换、J/K 攻击，均会撞键(用户改键后尤甚)。
        // 默认改用 B/N/G/H：宿主默认完全不占用，笔记本也有这些键。
        // 【2026-12-04 用户确认】C 键保留为专用特殊攻击键（终极甲 天星击 / 其他必杀），
        // 不再当冲刺键；冲刺仍走丝之歌原生 HeroActions.Dash（可在游戏设置改绑）。
        // 其余：X=攻击 / U=切换 / F6=交还 Hornet。
        _switchKey = Config.Bind("General", "SwitchKey", KeyCode.U,
            "Take over / switch X<->Zero. Default U (user's original layout).");
        _revertKey = Config.Bind("General", "RevertToHornetKey", KeyCode.F6,
            "Give rendering back to Hornet. Default F6 (user's original layout).");
        _startAsHornet = Config.Bind("General", "StartAsHornet", true,
            "Start the game as the vanilla Hornet; press SwitchKey to take over as X. Useful for testing.");
        _finalDiveOverride = Config.Bind("General", "FinalDiveOverride", true,
            "Replace Hornet with the current X/Zero/armor sprites during the Last Dive cutscene.");
        // 【性能】诊断器 20Hz 扫描场景所有 Animator + File.AppendAllText 逐条写盘，
        // 潜跃房间几百个 Animator 会造成掉帧，且日志膨胀到 70MB。默认关闭，
        // 需要抓潜跃日志时手动在配置文件改成 true。
        _finalDiveDiag = Config.Bind("Dev", "FinalDiveDiag", false,
            "Dev only: 20Hz Last Dive diagnostic logging. Causes frame drops in Abyss scenes; keep OFF unless debugging.");
        _dumpKey = Config.Bind("Dev", "DumpAtlasesKey", KeyCode.F9,
            "Dev only: dump all tk2d sprite collection atlases to BepInEx/atlas_dump/.");
        _reloadTuningKey = Config.Bind("Dev", "ReloadTuningKey", KeyCode.F7,
            "Dev only: force reload tuning.json (also auto-detected every 0.5s).");
        // 【2026-12-05】判定框可视化已拆成独立 mod（HitboxDebugMod，plugins/hitbox-debug），
        // 数字 8 开/关由那个 mod 自己处理；主 mod 不再绑定 HitboxDebug* 配置与组件。
        // 攻击键 = 丝之歌原生攻击键 X（另默认支持鼠标左键，见 CombatInput）。
        // 宿主 DoAttack 已短路，X 键不会再触发大黄蜂攻击，与小骑士mod同理零冲突。
        _attackKey = Config.Bind("Combat", "AttackKey", KeyCode.X,
            "Attack key, matches Silksong's native X. Mouse left button also works by default.");
        _specialKey = Config.Bind("Combat", "SpecialKey", KeyCode.C,
            "Special attack key. C triggers 天星击 with Ultimate Armor (and other characters' special). Default C.");
        // 旧配置里保存的是 K（旧默认），迁移到 C，保证"以后 C 都是特殊攻击键"立即生效。
        if (_specialKey.Value == KeyCode.K)
        {
            _specialKey.Value = KeyCode.C;
            Log.LogInfo("[KEY] Migrated legacy SpecialKey K -> C (C is now the special attack key).");
        }
        // 【v182】把 BepInEx 默认键作为原生自定义动作的初始绑定；
        // 之后玩家在 Options → Controls 里改键会持久化到游戏 LocalSharedData，优先于 BepInEx 配置。
        NativeControlsIntegration.SetConfigDefaults(_switchKey.Value.ToString(), _revertKey.Value.ToString());

        Log.LogInfo($"Plugin {Id} v{Version} loaded.");
        Log.LogInfo($"Game version: {Application.version}, Unity: {Application.unityVersion}");

        BakedSpriteSheet.Initialize(Log);
        JitterDiag.Install(Log);        // 【v180】只读帧级抽动诊断（含大黄蜂态，绝不改游戏状态）
        TuningConfig.Initialize(Log);   // 实时调参表（游戏运行中改 tuning.json 即生效）
        // 【v58 能量系统】必须在 TuningConfig 之后：读默认能量/上限，秘籍解锁标志也来自 tuning.json。
        EnergySystem.Initialize(Log);
        SecretCodeListener.Initialize(Log);
        HeroSwitchService.Instance.Initialize(Log, this);
        // 【2026-12-07 切回满血根治】槽位满血只做一次初始化。
        // 旧逻辑在每次 U 接管时 ResetAllHp → F6 交还再 U 接管满血。
        // 复活/坐椅子仍由各自的 patch 调 ResetAllHp 正常满血。
        HeroSwitchService.Instance.EnsureSlotsInitialized(null);
        // 【v59】进游戏默认普通 X：清掉 tuning.json 里残留的甲选择（换存档 / 重开同理）。
        // 放在所有初始化之后，确保 ArmorRegistry / 外观都统一回裸 X。
        ApplyBareX();
        AtlasDumper.Initialize(Log);

        // TerraKnight 式渲染接管：常驻宿主 + 自绘人偶，跨场景不销毁
        var host = new GameObject("MegaManX Visual Host");
        DontDestroyOnLoad(host);
        // 【2026-12-02】音效：AudioSource 挂在常驻宿主上，载入嵌入 PCM。
        AudioManager.Initialize(Log, host);
        _visual = host.AddComponent<HeroVisualController>();
        _visual.Initialize(Log, HeroSwitchService.Instance.ActiveCharacter);
        // 配置生效：默认大黄蜂（不接管）；设为 false 则一进游戏就是 X
        _visual.Takeover = !_startAsHornet.Value;
        // 【2026-12-05 最终潜跃通用模板】接管宿主过场 SpriteRenderer，跟随当前角色/盔甲。
        var finalDive = host.AddComponent<FinalDiveOverride>();
        finalDive.Initialize(Log, _finalDiveOverride.Value);
        // 【2026-12-07 X8 独立血条 v3】六部件从嵌入 PNG 读取，OnGUI 绘制，参数热重载。
        var x8Hud = host.AddComponent<X8HudController>();
        x8Hud.Initialize(Log);
        // TerraKnight 式自研战斗系统：真投射物 + 独立近战判定，常驻同一宿主。
        // 必须在 HeroVisualController 之后创建：其攻击按下沿会调用这两个单例发射/挥砍。
        var buster = host.AddComponent<BusterProjectiles>();
        buster.Initialize(Log);
        var melee = host.AddComponent<MeleeCombat>();
        melee.Initialize(Log);
        // 【v125】属性升龙元素 DoT（燧石灼烧/伏特丝电击）：升龙命中由 CombatManager 调 Apply。
        var elemDot = host.AddComponent<ElementalDotController>();
        elemDot.Initialize(Log);
        // 【v86】Zero 光剑拼刀/远程反弹-消除：MeleeCombat 攻击窗内会调用它。
        // 必须在 MeleeCombat 之后创建（其 Update 每帧查 Instance）。
        var parry = host.AddComponent<ZeroParryController>();
        parry.Initialize(Log);
        // 【2026-12-05】判定框可视化已独立成 HitboxDebugMod，主 mod 不再挂载。
        // 自研输入层（Unity Input 直读，可配置键位）+ 战斗管理器（Code Red 式信号驱动）
        var input = host.AddComponent<CombatInput>();
        input.Initialize(Log, _attackKey.Value, _specialKey.Value,
                         KeyCode.Z);   // 跳跃 Z；冲刺走丝之歌原生 Dash；C = 特殊攻击
        var dash = host.AddComponent<MegaDashController>();
        dash.Initialize(Log);
        // 【2026-12-03 下劈 Pogo】状态 + pogo 反弹（HK/SS 双模式）。
        // 必须在 CombatManager 之前创建：其攻击分派会调用 DownSlashController.Trigger。
        var downSlash = host.AddComponent<DownSlashController>();
        downSlash.Initialize(Log);
        // 【2026-12-04 天星击】终极甲特殊攻击状态机；CombatManager 特殊键触发。
        var nova = host.AddComponent<NovaStrikeController>();
        nova.Initialize(Log);
        // 【2026-12-06 X6 原版升龙斩】上冲位移状态机；必须在 CombatManager 之前创建。
        var uppercut = host.AddComponent<ZeroUppercutController>();
        uppercut.Initialize(Log);
        // 【2026-12-06 Zero 必杀 Giga】C+方向键三招；必须在 CombatManager 之前创建。
        var giga = host.AddComponent<ZeroGigaController>();
        giga.Initialize(Log);
        // 【2026-12-05 X5 猎鹰甲】Free Move 飞行
        var falconFlight = host.AddComponent<FalconFlightController>();
        falconFlight.Initialize(Log);
        // 【2026-12-06 X5 猎鹰甲】千兆攻击动作/站定/无敌（效果待接）
        var falconGiga = host.AddComponent<FalconGigaController>();
        falconGiga.Initialize(Log);
        // 【2026-12-06 X5 猎鹰甲】飞行环绕能量护盾（程序化 4 帧流动）
        var falconShield = host.AddComponent<FalconShieldFxController>();
        falconShield.Initialize(Log);
        // 【v64】换终极甲入场特效：三层丝之歌原生特效叠加（4爆闪→3涟漪→2尖刺环）
        var ultEntryFx = host.AddComponent<UltimateEntryFxController>();
        ultEntryFx.Initialize(Log);
        // 【2026-12-09 v8 X6 影甲】C 键円光輪：双月牙环绕 + 悬空 + 高频伤害
        var enkourin = host.AddComponent<ShadowEnkourinController>();
        enkourin.Initialize(Log);
        // 【2026-12-10 v32 灵丝升腾】读原生 Superdash FSM，覆盖 X 通用 Victory/Dash/Crouch 帧
        var silkAscent = host.AddComponent<SilkAscentController>();
        silkAscent.Initialize(Log);
        // 【2026-12-21】飞针挂圈（Harpoon Dash 挂住期间）复用 Zipline Attach 挂索帧
        var harpoonPose = host.AddComponent<HarpoonHookPoseController>();
        harpoonPose.Initialize(Log);
        // 【v35 影甲站刺】免疫尖刺期间把角色支撑到刺尖顶面，而不是站进刺里
        var spikeStand = host.AddComponent<ShadowSpikeStandController>();
        spikeStand.Initialize(Log);
        var combat = host.AddComponent<CombatManager>();
        combat.Initialize(Log);
        // 【2026-12-21 幻梦零】按 2 进入状态：回血耗能/伤害规则/招式分派由它驱动。
        var genmu = host.AddComponent<GenmuStateController>();
        genmu.Initialize(Log);
        // 【v199】幻梦零 buster 独立动作模组：状态期间按「缚丝」射击（338.png + 064.png）。
        var genmuBuster = host.AddComponent<GenmuBusterController>();
        genmuBuster.Initialize(Log);

        // Code Red 交接式切换：状态切换后同步更新绘制角色
        HeroSwitchService.Instance.OnCharacterSwitch += OnCharacterSwitch;
        // 双死切回大黄蜂：交还渲染（恢复宿主 MeshRenderer + 隐藏洛克人偶）
        HeroSwitchService.Instance.OnReturnToHornet += OnReturnToHornet;

        _harmony = new Harmony(Id);
        // 逐类独立安装：单个补丁目标签名不匹配时只跳过该补丁并打 warning，
        // 不再让 PatchAll 的 HarmonyException 中断 Awake()（曾导致 U 切换键全失效）。
        CombatPatchInstaller.Install(_harmony, Log);
        // 【v182】原生输入动作联动 + Options/Controls 换人键位注入
        NativeControlsIntegration.Install(_harmony, Log);

        // 【2026-12-05 最终潜跃】只读诊断，默认关闭（见 FinalDiveDiag 配置）。
        // 20Hz 全场景 Animator 扫描 + 逐条 File.AppendAllText 会掉帧，平时不要开。
        if (_finalDiveDiag.Value)
            gameObject.AddComponent<FinalDiveDiag>();

        // 【v140】设置页双路径：装了 ModMenu 只走 Mod Options；没装则由本 mod 自己
        // 往原生 Options 注入入口（NativeSettingsMenu）。两者都只读写 tuning.json。
        ModMenuSettings.Initialize(Log);
        // 【v186】安装原生菜单关闭钩子（DisableScreens / UIClosePauseMenu）
        NativeSettingsMenu.Install(_harmony, Log);
        NativeSettingsMenu.Initialize(Log);
        // 【v151】钟道站/快速传送 UI 只读诊断 + 过场护栏（不改原版行为）
        BellwayTravelDiag.Install(_harmony, Log);
        // 【v154】洛克人接管态自带二段跳/蹬墙跳/攀墙，绕过丝之歌技能解锁
        MegaManAbilityGate.Install(_harmony, Log);
        // 【v160】洛克人接管态免疫雪山寒冷/冷水扣血/脏水 debuff
        MegaManEnvImmunity.Install(_harmony, Log);
        // 【v185】对话时自动换回大黄蜂（带换人特效），对话完换回洛克人
        DialogueTakeoverController.Initialize(Log);
        // 【v171】坐椅子存档链路只读诊断（定位「坐椅子无法存档」断点）
        // 【v181】存档归因已单变量收口（与本 mod 无关）；v171/v172 的 1Hz 心跳 Dump 内含
        // AccessTools.TypeByName 全程序集扫描，坐椅后 30s 内每秒造成 40~50ms 主线程卡顿
        // （用户实测「移动时画面定时抽动」铁证），停用整套存档探针，零常驻开销。
        // SaveGameDiag.Install(_harmony, Log);

        Log.LogInfo($"StartAsHornet={_startAsHornet.Value}. Press {_switchKey.Value} to take over / switch X<->Zero; " +
                    $"{_revertKey.Value} to give rendering back to Hornet.");
    }

    private void OnCharacterSwitch(CharacterId from, CharacterId to)
    {
        if (_visual != null)
        {
            _visual.Character = to;       // Character setter 会 ResetAnimation
            _visual.PlaySwitchIn();       // 【Code Red 1:1】切换后播 Switch_In 入场帧
        }
        DamageService.Character = to;
        // 【2026-12-21 幻梦零】切角色时退出幻梦零状态（避免 X 前台残留状态）。
        GenmuStateController.Instance?.Exit("character-switch");
    }

    /// <summary>
    /// 双角色全灭且"切回大黄蜂"开关关闭时，由死亡 patch 调用：
    /// 锁定当前角色的 Dying 帧，随后放行宿主原生死亡流程回存档点。
    /// </summary>
    public void ShowDeathAnimIfPending()
    {
        var id = HeroSwitchService.Instance.PendingDeathCharacter;
        if (id.HasValue && _visual != null)
            _visual.PlayDeathPose(id.Value);
    }

    /// <summary>复活后清掉双死阵亡帧标记（原生死亡流程回存档点后调用）。</summary>
    public void OnPlayerRespawned()
    {
        HeroSwitchService.Instance.ClearPendingDeath();
        _visual?.ClearDeathPose();
    }

    /// <summary>双角色全灭 → 交还渲染给大黄蜂（恢复她接管前的血量由 HeroSwitchService 完成）。</summary>
    private void OnReturnToHornet()
    {
        if (_visual != null)
        {
            _visual.ClearDeathPose();
            _visual.Takeover = false;     // setter 会恢复宿主 MeshRenderer + 隐藏人偶
        }
        Log.LogInfo("[DEATHdiag] rendering handed back to Hornet after both X/Zero down");
    }

    // ============================================================================
    // 【2026-12-07 主菜单残留根治】统一"游玩态"门控。
    // 退出存档回主菜单后 Takeover 仍为 true（跨场景保持接管状态，语义不动），
    // 若只看 Takeover：X8 血条会留在主菜单、U/F6 仍能切人并播换人音效
    // （用户实测「进存档后退出存档血条还在，换人还有换人音效，好像洛克人还在后台运行」）。
    // 正解与 X8Hud/Falcon 同类：读 GameManager.GameState。
    //   INACTIVE=0 MAIN_MENU=1 LOADING=2 ENTERING_LEVEL=3 PLAYING=4
    //   PAUSED=5 EXITING_LEVEL=6 CUTSCENE=7 PRIMER=8
    // 只在 3/4/5/6（含过场/暂停，避免闪一下）放行；读不到时保守放行，不误伤正常游玩。
    // 反射字段缓存一次，避免每帧 GetType/GetField。
    // ============================================================================
    private static System.Type _gmType;
    // 【2026-12-22 菜单卡顿根治】绝不能读 GameManager.instance 属性！
    // 反编译 GameManager.decompiled.cs:133545：
    //   public static GameManager instance { get { var s = SilentInstance;
    //       if (!s) Debug.LogError("Couldn't find a Game Manager, make sure one exists in the scene."); return s; } }
    // 旧版每帧反射 instance 属性 → 主菜单/初始化页无 GameManager 时每帧刷 7~15 条 Unity LogError
    // （日志实测 4677 条），同步写盘直接把菜单拖到卡死。改读 SilentInstance（无报错）。
    private static System.Reflection.PropertyInfo _gmSilentInstanceProp;
    private static System.Reflection.FieldInfo _gmInstanceField;
    private static System.Reflection.FieldInfo _gmStateField;
    // 【v59 根治】GameState 在游戏里是属性 public GameState GameState { get; private set; }，
    // 不是字段。旧版只 GetField 必然读不到 → 走"保守放行" → 菜单门控全程失效。
    private static System.Reflection.PropertyInfo _gmStateProp;
    private static bool _gmProbed;
    private static int _lastGameState = -1;

    /// <summary>
    /// 读 GameManager.GameState 数值；-1 = 这一帧读不到（实例未就绪 / 反射失败）。
    /// 全程静默，绝不触发 GameManager.instance 的 Debug.LogError。
    /// </summary>
    private static int GetGameState()
    {
        try
        {
            if (!_gmProbed)
            {
                _gmType = typeof(HeroController).Assembly.GetType("GameManager");
                if (_gmType != null)
                {
                    const System.Reflection.BindingFlags SF = System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    const System.Reflection.BindingFlags IF = System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    _gmSilentInstanceProp = _gmType.GetProperty("SilentInstance", SF);
                    _gmInstanceField = _gmType.GetField("_instance", SF);
                    _gmStateField = _gmType.GetField("GameState", IF);
                    _gmStateProp = _gmType.GetProperty("GameState", IF);
                }
                _gmProbed = true;
            }
            if (_gmType == null) return -1;
            object gm = _gmSilentInstanceProp != null ? _gmSilentInstanceProp.GetValue(null, null)
                      : (_gmInstanceField != null ? _gmInstanceField.GetValue(null) : null);
            if (gm == null) return -1;
            object gs = _gmStateField != null ? _gmStateField.GetValue(gm)
                      : (_gmStateProp != null ? _gmStateProp.GetValue(gm, null) : null);
            if (gs == null) return -1;
            return System.Convert.ToInt32(gs);
        }
        catch { return -1; }
    }

    /// <summary>
    /// 原生 GameManager.IsNonGameplayScene / IsCinematicScene 的场景名清单
    /// （Assembly-CSharp.decompiled.cs:137088-137175）。标题、初始化、退出菜单、过场、
    /// 制作人员表一律视为非游玩态，彻底根治"菜单页面和初始化页面可以按 U 换洛克人"。
    /// </summary>
    private static bool IsMenuOrInitScene(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return false;
        switch (scene)
        {
            case "Menu_Title":
            case "Title_Screens":
            case "Pre_Menu_Intro":
            case "Quit_To_Menu":
            case "Menu_Credits":
            case "End_Credits":
            case "Knight Pickup":
            case "Cutscene_Boss_Door":
            case "PermaDeath_Unlock":
            case "GG_Unlock":
            case "GG_End_Sequence":
            case "End_Game_Completion":
            case "BetaEnd":
            case "PermaDeath":
            case "GG_Entrance_Cutscene":
            case "GG_Boss_Door_Entrance":
            case "Demo Start":
            case "Intro_Cutscene_Prologue":
            case "Opening_Sequence":
            case "Opening_Sequence_Act3":
            case "Prologue_Excerpt":
            case "Intro_Cutscene":
            case "Cinematic_Stag_travel":
            case "Cinematic_Submarine_travel":
            case "Cinematic_Ending_A":
            case "Cinematic_Ending_B":
            case "Cinematic_Ending_C":
            case "Cinematic_Ending_D":
            case "Cinematic_Ending_E":
            case "Cinematic_MrMushroom":
                return true;
            default:
                return false;
        }
    }

    public static bool InMenuOrInit()
    {
        return IsMenuOrInitScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
    }

    public static bool InGameplay()
    {
        int st = GetGameState();

        // 【v59】进游戏 / 换存档跃迁（主菜单/未激活 <=2 → 进入关卡/游玩 >=3）时，
        // 把洛克人重置为普通 X + 能量回到默认起点。游戏内过门 6→3 不经过 <=2，不会误触发。
        if (st >= 3 && _lastGameState >= 0 && _lastGameState <= 2)
            ResetForNewPlaythrough();
        if (st >= 0) _lastGameState = st;

        // 【v83 / 2026-12-22】场景名硬门控：按原生 IsNonGameplayScene 清单一次性封死
        // 标题/存档/初始化/退出菜单/过场画面，不再只挡 Menu_Title。
        if (IsMenuOrInitScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name))
            return false;

        // 没有 GameManager = 还没进入任何关卡（初始化页面），一律不放行，
        // 旧版 st<0 保守放行正是初始化页能按 U 换洛克人的根因。
        if (st < 0) return false;
        return st == 3 || st == 4 || st == 5 || st == 6;
    }

    /// <summary>【v186】UI/暂停/改键态门控：GameState 在 Options/暂停菜单时仍是 PLAYING，
    /// 单靠 InGameplay() 会让菜单里按上下左右触发洛克人动作。统一在此判定。</summary>
    public static bool MenuBlocksGameplay()
    {
        return NativeSettingsMenu.UiInputBlocked()
            || NativeControlsIntegration.IsListeningForRebind;
    }

    /// <summary>【v59】统一"变回普通 X"口径：清 tuning 里的残留甲 + 同步 ArmorRegistry。</summary>
    private static void ApplyBareX()
    {
        if (TuningConfig.Values != null && TuningConfig.Values.xArmorVisual != 0)
            TuningConfig.SetXArmorVisual(0);   // 同时同步 ultimateArmorVisual=0
        ArmorRegistry.Current = ArmorId.None;
    }

    /// <summary>【v59】进游戏 / 换存档：默认普通 X + 能量默认起点。</summary>
    private static void ResetForNewPlaythrough()
    {
        try
        {
            bool armorReset = TuningConfig.Values != null && TuningConfig.Values.xArmorVisual != 0;
            ApplyBareX();
            HeroSwitchService.Instance.ClearBothDownLockout();   // 【2026-12-22】进新游戏解除全灭出局
            EnergySystem.ResetToStart();
            Log?.LogInfo($"[RESET] new playthrough -> bare X, energy={EnergySystem.Current}/{EnergySystem.Max}" +
                         (armorReset ? " (armor reset)" : ""));
        }
        catch (System.Exception e)
        {
            Log?.LogWarning($"[RESET] new playthrough failed: {e.Message}");
        }
    }

    // 【v161】接管态帧率探针：每 5s 输出一次实测 FPS，用于验证掉帧优化是否生效。
    private int _perfFrames;
    private float _perfSeconds;

    private void Update()
    {
        JitterDiag.Tick();     // 【v180】只读帧级抽动诊断（不依赖接管态）
        TuningConfig.Tick();   // 热检测 tuning.json（每 0.5s）
        ModMenuSettings.Tick();     // 【v56】ModMenu 晚于本 mod 加载，每帧重试注册设置页
        NativeSettingsMenu.Tick();  // 【v140】热重载 / UIManager 晚就绪时重试注入原生入口
        SecretCodeListener.Tick();  // 【v58】彩蛋：上上下下左右左右（全局监听，含设置页）
        NovaInvulnShared.TickPostHazardRecover();  // 【2026-12-22】蒸汽链后全闸门复位兜底
        // SaveGameDiag.Tick();  // 【v181 停用】见 Install 处说明
        if (!_enabled.Value || !InGameplay()) return;

        // 【v185】对话自动换回大黄蜂（带换人特效）/ 结束换回洛克人
        DialogueTakeoverController.Tick(_visual);

        // 【v58 能量系统】自然回复 / 终甲持续消耗 / 飞行持续消耗（仅游玩态）。
        EnergySystem.Tick(Time.deltaTime);
        // 【v96】Zero 后台回血：Zero 在后台且在关卡内时每隔 interval 回 1 血（阵亡除外）。
        HeroSwitchService.Instance.TickBackgroundHeal(Time.deltaTime);

        // 【双死回大黄蜂】startAsHornet=false 时开局就接管，此处兜底捕获宿主原始血量。
        // CaptureHornetHp 只在未捕获时写入，且 hero 未就绪时安全返回。
        if (HeroVisualController.ActiveTakeover && !HeroSwitchService.Instance.HornetHpCaptured)
            HeroSwitchService.Instance.CaptureHornetHp(HeroController.instance);

        // 【v85】接管期每帧锁定宿主血：丝母抓取脚本会绕过伤害 Prefix 直写
        // playerData.health=1/5，导致交还/再接管时把假血当真值越滚越低。
        // 只在接管期、只读改 HUD 显示用的宿主血，不碰洛克人独立槽位血。
        if (HeroVisualController.ActiveTakeover)
            HeroSwitchService.Instance.GuardHornetHp(HeroController.instance);

        if (Input.GetKeyDown(_reloadTuningKey.Value))
        {
            TuningConfig.Reload(false);
            TuningConfig.Dump();
        }

        // 【2026-12-05】判定框数字 8 开关已移到独立 mod（HitboxDebugMod）。

        // 【v186】菜单/暂停态不响应换人/交还键，并消费掉可能残留的按下沿。
        bool menuBlocks = MenuBlocksGameplay();
        if (menuBlocks)
        {
            NativeControlsIntegration.ConsumeSwitchPressed();
            NativeControlsIntegration.ConsumeRevertPressed();
        }

        // 【v182】换人键走原生自定义 PlayerAction（可在 Options → Controls 改键）；
        // 原生动作尚未就绪时退回 BepInEx SwitchKey 配置。
        bool switchPressed = !menuBlocks && (NativeControlsIntegration.ConsumeSwitchPressed()
                          || (!NativeControlsIntegration.NativeReady && Input.GetKeyDown(_switchKey.Value)));
        if (switchPressed)
        {
            DialogueTakeoverController.CancelPending();
            if (_visual == null) return;
            if (!_visual.Takeover)
            {
                // 【2026-12-22 全灭出局锁定】双角色全灭已交还大黄蜂，本局洛克人不得
                // 再满状态换回（否则无限复活）。解锁只在真正复活/坐椅子/进新游戏。
                if (HeroSwitchService.Instance.BothDownLockout)
                {
                    Log.LogInfo("[DEATHdiag] takeover blocked: both-down lockout (respawn/bench/new game to unlock)");
                    return;
                }
                // 首次接管：接管渲染变成 X（当前 ActiveCharacter），不触发角色切换
                // 【v59】从大黄蜂"换"出洛克人时一律从普通 X 开始（换存档同理）。
                ApplyBareX();
                _visual.Takeover = true;
                DamageService.Character = HeroSwitchService.Instance.ActiveCharacter;
                // 【2026-12-03 阵亡接力】接管瞬间同步宿主当前血量给当前角色 + 初始化队友满血，
                // 否则残血接管会被当成满血接力。
                var hero = HeroController.instance;
                if (hero != null && hero.playerData != null)
                {
                    // 【双死回大黄蜂】先保存她接管前的血量，之后才用洛克人血覆盖血条。
                    HeroSwitchService.Instance.CaptureHornetHp(hero);
                    // 【2026-12-07 切回满血根治】这里绝不能无条件 ResetAllHp：
                    // F6 交还大黄蜂再 U 接管会刷新洛克人双槽位血（用户实测）。
                    // 满血初始化已在 Awake 完成；复活/坐椅子由各自 patch 重置。
                    HeroSwitchService.Instance.EnsureSlotsInitialized(hero);
                }
                // 【Code Red 1:1】首次接管也播入场效果（大黄蜂→洛克人的实体化）
                _visual.PlaySwitchIn();
                Log.LogInfo($"Rendering taken over. Active={HeroSwitchService.Instance.ActiveCharacter}");
            }
            else
            {
                // 已接管：Code Red 交接式切换 X <-> Zero
                HeroSwitchService.Instance.TrySwitch();
            }
        }

        // 【v182】交还大黄蜂同样联动原生自定义 PlayerAction。
        bool revertPressed = !menuBlocks && (NativeControlsIntegration.ConsumeRevertPressed()
                          || (!NativeControlsIntegration.NativeReady && Input.GetKeyDown(_revertKey.Value)));
        if (revertPressed)
        {
            DialogueTakeoverController.CancelPending();
            if (_visual != null) _visual.Takeover = false;
        }

        if (Input.GetKeyDown(_dumpKey.Value))
        {
            AtlasDumper.DumpAll();
        }

        // 【v161】接管态真实 FPS 探针（不采样菜单/大黄蜂态，5s 一条，开销可忽略）
        if (HeroVisualController.ActiveTakeover)
        {
            _perfFrames++;
            _perfSeconds += Time.unscaledDeltaTime;
            if (_perfSeconds >= 5f)
            {
                Log?.LogInfo($"[PERFdiag] takeover fps={_perfFrames / _perfSeconds:0.0} " +
                             $"avgFrameMs={_perfSeconds * 1000f / Mathf.Max(1, _perfFrames):0.0}");
                _perfFrames = 0;
                _perfSeconds = 0f;
            }
        }
        else
        {
            _perfFrames = 0;
            _perfSeconds = 0f;
        }
    }

    private void OnDestroy()
    {
        // 【ScriptEngine 热重载】F6 重载时旧插件实例会被销毁再重建，
        // 必须彻底清理，否则重载后出现双重人偶/双重判定/双输入。
        HeroSwitchService.Instance.OnCharacterSwitch -= OnCharacterSwitch;
        HeroSwitchService.Instance.OnReturnToHornet -= OnReturnToHornet;
        _harmony?.UnpatchSelf();

        // 销毁自绘宿主 GameObject（其上的渲染/投射物/近战/输入/冲刺/战斗组件随之销毁）。
        // 注意：各组件单例是 private set，ScriptEngine 重载时整个程序集连同静态字段
        // 一起卸载，新程序集 Awake 会重新赋值，无需也不能在这里手动清空。
        if (_visual != null)
        {
            var host = _visual.gameObject;
            if (host != null) Destroy(host);
            _visual = null;
        }
    }
}

/// <summary>
/// 【v207】ModMenu 按特性类型名（ModMenuIgnoreAttribute）识别忽略标记，无需引用 ModMenu.dll。
/// 标在 MegaManXPlugin 上后，ModMenu 不再为本插件自动生成 BepInEx Config 菜单页，
/// 从而避免 FinalDiveOverride / FinalDiveDiag 等开发/过场开关暴露到 Mod Options。
/// 本 Mod 的设置统一由原生 Options → MegaManX 设置提供。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class ModMenuIgnoreAttribute : Attribute { }
