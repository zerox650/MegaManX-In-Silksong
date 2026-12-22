using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 幻梦零（Genmu Zero）状态控制器 —— 用户定案 2026-12-21。
///
/// 规则（全部来自用户明确需求，数值走 TuningConfig 热重载）：
/// 1. Zero 按数字键 2 进入/退出幻梦零状态（X 的 1~4 换甲不受影响——换甲只在 X 前台生效）。
/// 2. 状态期间：每秒回 1 血、每秒耗 10 能量；能量耗尽自动退出；切到 X 自动退出。
/// 3. 受击：免疫全部 1 血伤害；2 血伤害变 1 血；环境(即死地形)伤害除外，照常走原生流程。
/// 4. 受击不进硬直、不播受击帧、直接进入受击无敌帧。
/// 5. 招式分派/视觉/剑气由 CombatManager / HeroVisualController / BusterProjectiles 读取 IsActive 分流。
/// </summary>
public sealed class GenmuStateController : MonoBehaviour
{
    private ManualLogSource _log;
    public static GenmuStateController Instance { get; private set; }

    private float _healTimer;
    private float _drainTimer;
    private bool _keyLatch;

    public bool IsActive { get; private set; }

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("[GENMU] GenmuStateController initialized");
    }

    private void Update()
    {
        // 【2026-12-22】主菜单/初始化页不响应幻梦零切换键，也不跑能量/状态逻辑。
        if (!MegaManXPlugin.InGameplay())
        {
            if (IsActive) Exit("not-in-gameplay");
            return;
        }
        var v = TuningConfig.Values;
        if (v == null || v.genmuEnabled <= 0)
        {
            if (IsActive) Exit("config-off");
            return;
        }
        if (!HeroVisualController.ActiveTakeover)
        {
            if (IsActive) Exit("not-takeover");
            return;
        }
        var sw = HeroSwitchService.Instance;
        bool isZero = sw != null && sw.ActiveCharacter == CharacterId.Zero;
        if (!isZero)
        {
            if (IsActive) Exit("switched-to-x");
            return;
        }

        // ---- 【2026-12-21 用户定案】按 2 进入幻梦零、按 1 切回普通 Zero（上升沿，只在 Zero 前台） ----
        // 用户明确：按 2 切换不该播挥砍帧；切回普通 Zero 用 1，不是 2。
        // 数字键 1~4 换甲只在 X 前台生效（CombatInput），Zero 前台的 1/2 不冲突。
        bool key2 = Input.GetKeyDown(KeyCode.Alpha2) || Input.GetKeyDown(KeyCode.Keypad2);
        bool key1 = Input.GetKeyDown(KeyCode.Alpha1) || Input.GetKeyDown(KeyCode.Keypad1);
        if (key2 && !_keyLatch)
        {
            if (!IsActive) Enter();
        }
        else if (key1 && !_keyLatch)
        {
            if (IsActive) Exit("key-1-back-to-normal");
        }
        _keyLatch = key2 || key1;

        if (!IsActive) return;

        // ---- 【2026-12-21 用户定案】能量低于阈值(默认1)立即退出幻梦零 ----
        // 每帧检查（不限 drain tick），保证被打掉能量/其它消耗后也能及时退出。
        if (!EnergySystem.Infinite && EnergySystem.CurrentFloat < Mathf.Max(0f, v.genmuExitMinEnergy))
        {
            Exit("energy-below-exit-threshold");
            return;
        }

        // ---- 每秒回 1 血 ----
        _healTimer += Time.deltaTime;
        while (_healTimer >= 1f)
        {
            _healTimer -= 1f;
            sw.HealCurrent(Mathf.Max(1, v.genmuHealPerSec));
        }

        // ---- 每秒耗 10 能量；耗尽自动退出 ----
        _drainTimer += Time.deltaTime;
        while (_drainTimer >= 1f)
        {
            _drainTimer -= 1f;
            if (EnergySystem.Infinite) continue;
            float cost = Mathf.Max(0f, v.genmuDrainPerSec);
            if (cost <= 0f) continue;
            if (EnergySystem.CurrentFloat <= 0f)
            {
                Exit("energy-empty");
                return;
            }
            EnergySystem.Spend(cost, "genmu-drain");
        }
    }

    public bool Enter()
    {
        if (IsActive) return true;
        var v = TuningConfig.Values;
        if (v == null || v.genmuEnabled <= 0) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.Zero) return false;
        // 进入门槛：能量需 >= 门槛（默认 1，即只要有一点能量即可进入）
        if (!EnergySystem.Infinite && EnergySystem.Current < Mathf.Max(0, v.genmuEnterMinEnergy))
        {
            _log?.LogInfo($"[GENMU] enter DENIED energy={EnergySystem.Current}/{EnergySystem.Max} need={v.genmuEnterMinEnergy}");
            return false;
        }
        IsActive = true;
        _healTimer = 0f;
        _drainTimer = 0f;
        // 【2026-12-21 用户反馈】按 2 切换会播挥砍帧，没必要 → 去掉入场变形演出。
        // 气焰改由常驻叠加层在幻梦零状态期间持续显示（HeroVisualController 侧）。
        _log?.LogInfo($"[GENMU] ENTER energy={EnergySystem.Current}/{EnergySystem.Max}");
        return true;
    }

    public void Exit(string reason)
    {
        if (!IsActive) return;
        IsActive = false;
        _healTimer = 0f;
        _drainTimer = 0f;
        _log?.LogInfo($"[GENMU] EXIT reason={reason} energy={EnergySystem.Current}/{EnergySystem.Max}");
    }

    /// <summary>
    /// 幻梦零受击伤害修正。环境(即死地形)伤害除外——返回 false 走原生流程。
    /// 免疫全部 1 血伤害（fullyImmune=true）；2 血伤害变 1 血（newAmount=1）。
    /// </summary>
    public bool ModifyIncomingDamage(int amount, bool isEnvironment, out int newAmount)
    {
        newAmount = amount;
        if (!IsActive) return false;
        if (isEnvironment) return false;   // 环境伤害除外
        var v = TuningConfig.Values;
        if (v == null || v.genmuDamageRules <= 0) return false;
        if (amount <= 1) return true;      // 免疫全部扣 1 血伤害
        if (amount == 2) newAmount = 1;    // 2 血伤害变 1 血
        return false;
    }

    /// <summary>幻梦零状态下受击是否跳过硬直/受击帧、直接进无敌帧。</summary>
    public bool NoHitReact => IsActive
        && TuningConfig.Values != null
        && TuningConfig.Values.genmuNoHitReact > 0;

    public static bool Active => Instance != null && Instance.IsActive;
}
