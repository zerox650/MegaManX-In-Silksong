using System;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-14 v58】能量系统（基础资源）。
/// 【2026-12-17 v96】X/Zero 能量分开计算：双槽按当前角色读写，切换各保留自己的能量。
///   splitEnergyByCharacter=0 时回退旧的单槽行为（两槽同步写同一份）。
///
/// 规则（用户定案）：
///   基础：上限 100，进游戏默认 10；能量 &lt;10 时每秒 +2，&gt;=10 停止自然回复。
///   命中：普通攻击命中敌人 +5；特殊/千兆/盾/等离子球等攻击不参与回能（各自单独配置）。
///   X：换甲/飞行/千兆/终甲消耗（终甲仅 X，归 0 自动变裸 X）
///   Zero：仅释放特殊攻击(必杀)时消耗；后台每3秒回1血（见 HeroSwitchService.TickBackgroundHeal，与能量无关）
///   彩蛋：设置页输入「上上下下左右左右」解锁无限能量开关。
///
/// 内部用 float 累积保证精度；对外 Current 取整。数值全部走 TuningConfig（热重载）。
/// </summary>
public static class EnergySystem
{
    private static ManualLogSource _log;

    // 【v96】双槽能量。非分槽模式只使用 X 槽（两槽同步），保持旧行为。
    private static float _energyX;
    private static float _energyZero;

    private static bool Split => TuningConfig.Values != null && TuningConfig.Values.splitEnergyByCharacter > 0;
    private static bool IsZeroActive => HeroSwitchService.Instance != null
        && HeroSwitchService.Instance.ActiveCharacter == CharacterId.Zero;

    /// <summary>当前角色能量槽读值。</summary>
    private static float GetEnergy() => Split && IsZeroActive ? _energyZero : _energyX;

    /// <summary>当前角色能量槽写值。非分槽模式两槽同步。</summary>
    private static void SetEnergy(float value)
    {
        if (!Split) { _energyX = value; _energyZero = value; return; }
        if (IsZeroActive) _energyZero = value; else _energyX = value;
    }

    /// <summary>当前能量（0~100，整数显示口径）。</summary>
    public static int Current
    {
        get { return Mathf.Clamp(Mathf.FloorToInt(GetEnergy()), 0, Max); }
    }

    /// <summary>当前能量（浮点，供 HUD 平滑填充/内部累积）。</summary>
    public static float CurrentFloat => GetEnergy();

    /// <summary>能量上限（可调，默认 100）。</summary>
    public static int Max
    {
        get
        {
            int m = TuningConfig.Values != null ? TuningConfig.Values.energyMax : 100;
            return m > 0 ? m : 100;
        }
    }

    /// <summary>是否为无限能量（秘籍解锁 + 开关打开）。</summary>
    public static bool Infinite => TuningConfig.Values != null
        && TuningConfig.Values.energyCheatUnlocked != 0
        && TuningConfig.Values.energyInfinite != 0;

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        _log?.LogInfo($"[ENERGY] initialized splitByCharacter={Split}");
    }

    /// <summary>【v59/v96】重置双槽到进游戏默认能量起点（默认 10）。</summary>
    public static void ResetToStart()
    {
        var v = TuningConfig.Values;
        float start = v != null ? v.energyStart : 10f;
        _energyX = Mathf.Clamp(start, 0f, Max);
        _energyZero = _energyX;
        _log?.LogInfo($"[ENERGY] reset to start: X={Mathf.FloorToInt(_energyX)}/{Max} Zero={Mathf.FloorToInt(_energyZero)}/{Max}");
    }

    /// <summary>
    /// 每帧由主插件 Update 调用。处理：自然回复、终甲持续消耗、猎鹰飞行持续消耗。
    /// 终甲/飞行是 X 专属，只作用于 X 槽；自然回复作用于当前角色槽。
    /// </summary>
    public static void Tick(float dt)
    {
        var v = TuningConfig.Values;
        if (v == null || dt <= 0f) return;

        // 无限能量：双槽锁满，不做任何回复/消耗。
        if (Infinite)
        {
            _energyX = Max;
            _energyZero = Max;
            return;
        }

        bool playing = HeroVisualController.ActiveTakeover;
        float cur = GetEnergy();   // 当前角色槽

        // 【v112】猎鹰飞行激活中（X 专属）：飞行期间暂停自然回复。
        // 旧版回复(+2/s)与飞行消耗(-1/s)同时生效 → 净 +1/s，能量<10 时不降反升、
        // 卡在门槛震荡，永远降不到 0（用户实测反馈）。飞行是持续消耗态，消耗期间
        // 不该同时自然回能；终甲(-5/s)虽同样叠加但消耗>回复能降下来，本轮按用户所指只修飞行。
        bool falconFlying = playing && !IsZeroActive
            && v.falconFlightDrainPerSec > 0f
            && FalconFlightController.Instance != null
            && FalconFlightController.Instance.IsActive;

        // 1) 自然回复：能量 < 门槛(默认10) 时每秒 +2，到门槛即停；飞行中暂停。
        float cap = Mathf.Max(0f, v.energyRegenCap);
        if (playing && !falconFlying && cur < cap)
            cur = Mathf.Min(cap, cur + Mathf.Max(0f, v.energyRegenPerSec) * dt);

        // 2) 终极甲持续消耗：仅 X + 终甲外观 + 接管中，每秒 -5；归 0 自动变回裸 X。
        bool reverted = false;
        if (playing && IsUltimateEquipped() && v.ultimateDrainPerSec > 0f)
        {
            cur -= v.ultimateDrainPerSec * dt;
            if (cur <= 0f)
            {
                cur = 0f;
                ForceRevertUltimate();
                reverted = true;
            }
        }

        // 3) 猎鹰飞行持续消耗：仅飞行激活时每秒 -1（猎鹰甲为 X 专属）。
        // 复用 falconFlying，确保「暂停回复」与「执行消耗」同源同判，不再各算各的。
        if (falconFlying)
        {
            cur -= v.falconFlightDrainPerSec * dt;
            if (cur <= 0f)
            {
                cur = 0f;
                FalconFlightController.Instance.Cancel();
            }
        }

        SetEnergy(Mathf.Clamp(cur, 0f, Max));
        if (reverted) SetEnergy(0f);   // 终甲归零后确保当前(X)槽为 0
    }

    /// <summary>当前是否为 X + 终极甲外观（与全代码库同源口径）。</summary>
    public static bool IsUltimateEquipped()
    {
        var v = TuningConfig.Values;
        if (v == null) return false;
        return HeroSwitchService.Instance != null
            && HeroSwitchService.Instance.ActiveCharacter == CharacterId.X
            && (v.xArmorVisual == 3 || v.ultimateArmorVisual != 0);
    }

    /// <summary>终甲能量归零：直接切回裸 X（走 tuning 持久化，不扣换甲能量）。</summary>
    private static void ForceRevertUltimate()
    {
        var sw = HeroSwitchService.Instance;
        if (sw == null || sw.ActiveCharacter != CharacterId.X) return;
        TuningConfig.SetXArmorVisual(0);   // 同时同步 ultimateArmorVisual=0
        ArmorRegistry.Current = ArmorId.None;
        HeroVisualController.Instance?.PlaySwitchIn();
        HeroVisualController.Instance?.TriggerSwitchFreeze();
        _log?.LogInfo("[ENERGY] Ultimate energy depleted -> reverted to bare X");
    }

    // ---------- 通用增减 ----------

    /// <summary>判断能否支付 cost（无限能量恒 true）。</summary>
    public static bool CanSpend(float cost)
    {
        if (Infinite) return true;
        if (cost <= 0f) return true;
        return GetEnergy() + 0.0001f >= cost;
    }

    /// <summary>支付能量，成功返回 true；不足则一分不扣返回 false。</summary>
    public static bool Spend(float cost, string tag = "")
    {
        if (Infinite) { _log?.LogDebug($"[ENERGY] Spend(infinite) {tag} cost={cost}"); return true; }
        if (cost < 0f) cost = 0f;
        float cur = GetEnergy();
        if (cur + 0.0001f < cost)
        {
            _log?.LogDebug($"[ENERGY] Spend DENIED {tag} need={cost} have={Mathf.FloorToInt(cur)}");
            return false;
        }
        SetEnergy(Mathf.Max(0f, cur - cost));
        _log?.LogInfo($"[ENERGY] Spend {tag} cost={cost} -> {Current}/{Max}");
        return true;
    }

    /// <summary>增加能量（命中回能等），封顶 Max。无限能量时保持满。</summary>
    public static void Add(float amount, string tag = "")
    {
        if (Infinite) { SetEnergy(Max); return; }
        if (amount <= 0f) return;
        float before = GetEnergy();
        SetEnergy(Mathf.Min(Max, before + amount));
        if (tag.Length > 0)
            _log?.LogDebug($"[ENERGY] Add {tag} +{amount:0.#} ({before:0.#}->{GetEnergy():0.#})");
    }

    /// <summary>直接把当前角色槽设到满（供未来复活/存档点等入口使用）。</summary>
    public static void Refill()
    {
        SetEnergy(Infinite ? Max : Max);
    }

    // ---------- 命中回能分类 ----------

    /// <summary>
    /// 命中敌人后的回能。gainMode：0=普通攻击、1=不回能、2=终甲专用。
    /// 回进「当前角色」的槽：X 命中回 X 槽，Zero 命中回 Zero 槽。
    /// </summary>
    public static void OnHitEnemy(int gainMode)
    {
        var v = TuningConfig.Values;
        if (v == null) return;
        if (Infinite) { SetEnergy(Max); return; }

        float gain;
        int mode = Mathf.Clamp(gainMode, 0, 2);
        if (mode == 1)
        {
            return;   // 明确不回能
        }
        if (mode == 2)
        {
            gain = Mathf.Max(0f, v.ultimateHitGain);
        }
        else if (IsZeroActive)
        {
            // 【2026-12-22】Zero 普通攻击命中 +2（幻梦零状态同属 Zero，同样 +2）。
            // 特殊攻击命中由调用方传 noEnergy=true，不会进到这里（不回能）。
            gain = Mathf.Max(0f, v.zeroHitEnergyGain);
        }
        else
        {
            // X 普通攻击：终甲下按终甲口径 +1，否则 +5。
            bool ult = IsUltimateEquipped();
            gain = ult ? Mathf.Max(0f, v.ultimateHitGain) : Mathf.Max(0f, v.hitEnergyGain);
        }
        if (gain > 0f) Add(gain, "hit");
    }
}
