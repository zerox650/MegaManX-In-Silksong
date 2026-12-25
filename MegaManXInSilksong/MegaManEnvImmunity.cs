using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace MegaManXInSilksong;

/// <summary>
/// 【v160】洛克人接管态环境状态免疫：雪山寒冷 / 冷水扣血 / 脏水(墨水·垢水·盐·酸·虚空) debuff。
///
/// 反编译原版链路（Assembly-CSharp.decompiled.cs）：
///   1) 寒冷：HeroController.TickFrostEffect(52985) 累加 frostAmount → cState.isFrosted /
///      cState.inFrostRegion → FrostUpdateHealth + 闪白 + 粒子；GetTotalFrostSpeed(53337) 决定
///      冷速度与 IsSwimming(55313) 是否挂 frostWaterDamageTag（冷水每 1.75s 扣 1 血，53092）。
///      FrostRegion.FrostSpeed 还直接给移动减速。
///   2) 冷水：HeroController.IsSwimming(55313) → tagDamageTaker.AddDamageTagToStack(frostWaterDamageTag)
///      → ApplyTagDamage(SpecialDamageTypes.Frost)(55815) → TakeFrostDamage(55788)。
///   3) 脏水：MaggotRegion(29530) 挂 InMaggotRegion/Maggoted（扣丝+阻丝回复+屏幕效果）；
///      HeroController.TakeDamage(55934) 的 DamagePropertyFlags.Ink/Salt/SilkAcid/Acid/Void
///      → AddInkHit(55336)/AddSaltHit(61328)/ActivateVoidAcid(56400)/StatusVignette.Inked。
///   4) 盐水：HeroController.TickSaltEffect(53126) → TakeSaltDamage(55799)。
///
/// 口径：只在 HeroVisualController.ActiveTakeover（洛克人接管态）期间让路/清零，
/// 切回大黄蜂后完全恢复原版机制；不修改任何 PlayerData 存档字段，也不改环境区域本体。
/// 所有宿主枚举一律反射按名字/位掩码处理，不直接引用游戏程序集枚举（沿用 CombatPatches 教训）。
/// </summary>
public static class MegaManEnvImmunity
{
    private static ManualLogSource _log;
    private static FieldInfo _frostAmountField;
    private static FieldInfo _saltAmountField;
    private static MethodInfo _setFrostMethod;
    // 【v161 性能根治】接管态每帧 TickFrostEffect/TickSaltEffect 都会走这些反射，
    // 旧版每帧 AccessTools.Field/TypeByName/Enum.Parse 约 20 次反射调用 → 持续掉帧。
    // 全部改为 Install 时一次性解析并静态缓存，每帧热路径零查找、零 Enum.Parse。
    private static FieldInfo _isFrostedField;
    private static FieldInfo _inFrostRegionField;
    private static FieldInfo _inSaltWaterField;
    private static FieldInfo _isSaltedField;
    private static MethodInfo _setManualVignetteMethod;
    private static Type _manualVignettesEnumType;
    private static readonly System.Collections.Generic.Dictionary<string, object[]> ManualVignetteZeroArgs =
        new System.Collections.Generic.Dictionary<string, object[]>(4);
    private static readonly object[] ZeroFloatArgs = new object[] { 0f };

    public static bool Active => HeroVisualController.ActiveTakeover;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        _frostAmountField = AccessTools.Field(typeof(HeroController), "frostAmount");
        _saltAmountField = AccessTools.Field(typeof(HeroController), "saltAmount");
        _setFrostMethod = AccessTools.Method(typeof(HeroController), "SetFrostAmount", new[] { typeof(float) });
        var csType = AccessTools.Field(typeof(HeroController), "cState")?.FieldType;
        if (csType != null)
        {
            _isFrostedField = AccessTools.Field(csType, "isFrosted");
            _inFrostRegionField = AccessTools.Field(csType, "inFrostRegion");
            _inSaltWaterField = AccessTools.Field(csType, "inSaltWater");
            _isSaltedField = AccessTools.Field(csType, "isSalted");
        }
        var vignetteType = AccessTools.TypeByName("StatusVignette");
        _manualVignettesEnumType = AccessTools.TypeByName("StatusVignette+ManualVignettes");
        if (vignetteType != null)
            _setManualVignetteMethod = AccessTools.Method(vignetteType, "SetManualVignetteAmount");
        SafePatch(harmony, typeof(Patch_EnvTickFrostEffect));
        SafePatch(harmony, typeof(Patch_EnvTotalFrostSpeed));
        SafePatch(harmony, typeof(Patch_EnvFrostDamage));
        SafePatch(harmony, typeof(Patch_EnvAddFrost));
        SafePatch(harmony, typeof(Patch_EnvTickSaltEffect));
        SafePatch(harmony, typeof(Patch_EnvMaggotRegion));
        SafePatch(harmony, typeof(Patch_EnvTakeDamageFlags));
        Patch_EnvWaterDebuffMethods.InstallAll(harmony, _log);
        Patch_EnvStatusVignette.InstallAll(harmony, _log);
        _log?.LogInfo($"[ENVimmune] installed frost={_frostAmountField != null} salt={_saltAmountField != null} setFrost={_setFrostMethod != null}");
    }

    private static void SafePatch(Harmony harmony, Type patchType)
    {
        try
        {
            harmony.PatchAll(patchType);
            _log?.LogInfo($"[ENVimmune] patch installed: {patchType.Name}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ENVimmune] patch skipped {patchType.Name}: {e.Message}");
        }
    }

    internal static void ForceManualVignetteZero(string enumName)
    {
        if (_setManualVignetteMethod == null || _manualVignettesEnumType == null) return;
        try
        {
            if (!ManualVignetteZeroArgs.TryGetValue(enumName, out var args))
            {
                args = new object[] { 0f, Enum.Parse(_manualVignettesEnumType, enumName) };
                ManualVignetteZeroArgs[enumName] = args;
            }
            // params 数组已缓存复用，Invoke 不修改数组内容 → 每帧热路径零反射查找、零分配。
            _setManualVignetteMethod.Invoke(null, args);
        }
        catch { }
    }

    private static void SetCStateField(FieldInfo f, HeroController hc, bool value)
    {
        if (f == null) return;
        try
        {
            var cs = hc?.cState;
            if (cs != null) f.SetValue(cs, value);
        }
        catch { }
    }

    internal static void ClearFrost(HeroController hc)
    {
        if (hc == null) return;
        try
        {
            if (_setFrostMethod != null) _setFrostMethod.Invoke(hc, ZeroFloatArgs);
            else if (_frostAmountField != null) _frostAmountField.SetValue(hc, 0f);
        }
        catch { }
        // cState 字段已在 Install 缓存，避免每帧 AccessTools.Field 查找。
        SetCStateField(_isFrostedField, hc, false);
        SetCStateField(_inFrostRegionField, hc, false);
    }

    internal static void ClearSalt(HeroController hc)
    {
        if (hc == null) return;
        try { if (_saltAmountField != null) _saltAmountField.SetValue(hc, 0f); } catch { }
        SetCStateField(_inSaltWaterField, hc, false);
        SetCStateField(_isSaltedField, hc, false);
    }
}

/// <summary>接管态跳过寒冷状态累加并清零残留。</summary>
[HarmonyPatch]
internal static class Patch_EnvTickFrostEffect
{
    static MethodBase TargetMethod() =>
        AccessTools.Method(typeof(HeroController), "TickFrostEffect", new[] { typeof(bool) });

    static bool Prefix(HeroController __instance)
    {
        if (!MegaManEnvImmunity.Active) return true;
        MegaManEnvImmunity.ClearFrost(__instance);
        MegaManEnvImmunity.ForceManualVignetteZero("Frost");
        return false;
    }
}

/// <summary>接管态寒冷速度恒为 0 → 同时阻断 FrostRegion 减速与 IsSwimming 的冷水扣血标签。</summary>
[HarmonyPatch]
internal static class Patch_EnvTotalFrostSpeed
{
    static MethodBase TargetMethod() =>
        AccessTools.Method(typeof(HeroController), "GetTotalFrostSpeed", Type.EmptyTypes);

    static bool Prefix(ref float __result)
    {
        if (!MegaManEnvImmunity.Active) return true;
        __result = 0f;
        return false;
    }
}

[HarmonyPatch]
internal static class Patch_EnvFrostDamage
{
    static MethodBase TargetMethod() =>
        AccessTools.Method(typeof(HeroController), "TakeFrostDamage", new[] { typeof(int) });

    static bool Prefix() => !MegaManEnvImmunity.Active;
}

[HarmonyPatch]
internal static class Patch_EnvAddFrost
{
    static MethodBase TargetMethod() =>
        AccessTools.Method(typeof(HeroController), "AddFrost", new[] { typeof(float) });

    static bool Prefix() => !MegaManEnvImmunity.Active;
}

[HarmonyPatch]
internal static class Patch_EnvTickSaltEffect
{
    static MethodBase TargetMethod() =>
        AccessTools.Method(typeof(HeroController), "TickSaltEffect", new[] { typeof(bool) });

    static bool Prefix(HeroController __instance)
    {
        if (!MegaManEnvImmunity.Active) return true;
        MegaManEnvImmunity.ClearSalt(__instance);
        MegaManEnvImmunity.ForceManualVignetteZero("Salt");
        return false;
    }
}

/// <summary>接管态屏蔽全部环境水/状态入口（冷水、盐水、急流、墨水、虚空酸、垢水）。</summary>
internal static class Patch_EnvWaterDebuffMethods
{
    private static readonly string[] ZeroArgMethods =
    {
        "TakeSaltDamage", "AddSaltHit", "AddInkHit", "ActivateVoidAcid", "TakeRushingWaterDamage"
    };

    internal static void InstallAll(Harmony harmony, ManualLogSource log)
    {
        int count = 0;
        var prefix = new HarmonyMethod(typeof(Patch_EnvWaterDebuffMethods), nameof(Prefix));
        for (int i = 0; i < ZeroArgMethods.Length; i++)
        {
            var m = AccessTools.Method(typeof(HeroController), ZeroArgMethods[i], Type.EmptyTypes);
            if (m == null) continue;
            try { harmony.Patch(m, prefix: prefix); count++; } catch (Exception e) { log?.LogWarning($"[ENVimmune] skip {ZeroArgMethods[i]}: {e.Message}"); }
        }
        var addTimer = AccessTools.Method(typeof(HeroController), "AddToMaggotCharmTimer", new[] { typeof(float) });
        if (addTimer != null)
            try { harmony.Patch(addTimer, prefix: prefix); count++; } catch { }
        var setMaggoted = AccessTools.Method(typeof(HeroController), "SetIsMaggoted", new[] { typeof(bool) });
        if (setMaggoted != null)
            try { harmony.Patch(setMaggoted, prefix: new HarmonyMethod(typeof(Patch_EnvWaterDebuffMethods), nameof(SetIsMaggotedPrefix))); count++; } catch { }
        log?.LogInfo($"[ENVimmune] water debuff methods patched={count}");
    }

    static bool Prefix() => !MegaManEnvImmunity.Active;

    static bool SetIsMaggotedPrefix(bool value) => !(MegaManEnvImmunity.Active && value);
}

/// <summary>接管态不进入 MaggotRegion（垢水）状态机。</summary>
[HarmonyPatch]
internal static class Patch_EnvMaggotRegion
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("MaggotRegion");
        return t != null ? AccessTools.Method(t, "OnHeroEnteredWater", new[] { typeof(HeroController) }) : null;
    }

    static bool Prefix() => !MegaManEnvImmunity.Active;
}

/// <summary>接管态去掉环境水 debuff 标志（保留扣血/传送等宿主原流程不被破坏）。</summary>
[HarmonyPatch(typeof(HeroController), "TakeDamage")]
internal static class Patch_EnvTakeDamageFlags
{
    // DamagePropertyFlags: SilkAcid=1, Void=8, Acid=0x10, Ink=0x80, Salt=0x100
    private const int EnvDebuffBits = 1 | 8 | 0x10 | 0x80 | 0x100;

    static void Prefix(object[] __args)
    {
        if (!MegaManEnvImmunity.Active || __args == null || __args.Length < 5) return;
        var raw = __args[4];
        if (raw == null) return;
        try
        {
            int bits = raw is int i ? i : Convert.ToInt32(raw);
            int cleared = bits & ~EnvDebuffBits;
            if (cleared != bits) __args[4] = Enum.ToObject(raw.GetType(), cleared);
        }
        catch { }
    }
}

/// <summary>接管态屏蔽环境状态暗角；Frost/Salt 手动暗角强制压 0。</summary>
internal static class Patch_EnvStatusVignette
{
    private static readonly string[] BlockedStatuses =
    {
        "InMaggotRegion", "Maggoted", "InFrostWater", "Voided", "InCoalRegion"
    };

    internal static void InstallAll(Harmony harmony, ManualLogSource log)
    {
        var t = AccessTools.TypeByName("StatusVignette");
        if (t == null) { log?.LogWarning("[ENVimmune] StatusVignette type not found"); return; }
        int count = 0;
        var addStatus = AccessTools.Method(t, "AddStatus");
        var setManual = AccessTools.Method(t, "SetManualVignetteAmount");
        var addTemp = AccessTools.Method(t, "AddTempStatus");
        var addTempOffset = AccessTools.Method(t, "AddTempStatusTimeOffset");
        if (addStatus != null)
            try { harmony.Patch(addStatus, prefix: new HarmonyMethod(typeof(Patch_EnvStatusVignette), nameof(AddStatusPrefix))); count++; } catch { }
        if (setManual != null)
            try { harmony.Patch(setManual, prefix: new HarmonyMethod(typeof(Patch_EnvStatusVignette), nameof(SetManualPrefix))); count++; } catch { }
        if (addTemp != null)
            try { harmony.Patch(addTemp, prefix: new HarmonyMethod(typeof(Patch_EnvStatusVignette), nameof(AddTempPrefix))); count++; } catch { }
        if (addTempOffset != null)
            try { harmony.Patch(addTempOffset, prefix: new HarmonyMethod(typeof(Patch_EnvStatusVignette), nameof(AddTempPrefix))); count++; } catch { }
        log?.LogInfo($"[ENVimmune] StatusVignette patched={count}");
    }

    static bool AddStatusPrefix(object status)
    {
        if (!MegaManEnvImmunity.Active) return true;
        string name = status?.ToString() ?? "";
        for (int i = 0; i < BlockedStatuses.Length; i++)
            if (name == BlockedStatuses[i]) return false;
        return true;
    }

    static void SetManualPrefix(ref float percentage, object manualVignetteType)
    {
        if (!MegaManEnvImmunity.Active) return;
        string name = manualVignetteType?.ToString() ?? "";
        if (name == "Frost" || name == "Salt") percentage = 0f;
    }

    static bool AddTempPrefix(object status)
    {
        if (!MegaManEnvImmunity.Active) return true;
        return (status?.ToString() ?? "") != "Inked";
    }
}
