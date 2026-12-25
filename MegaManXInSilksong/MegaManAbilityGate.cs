using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace MegaManXInSilksong;

/// <summary>
/// 【v154】洛克人接管态自带二段跳 / 蹬墙跳 / 攀墙，无视丝之歌技能解锁。
///
/// 反编译原版门控（Assembly-CSharp.decompiled.cs）：
///   1) HeroController.CanDoubleJump (61950) / LookForQueueInput.startWithDoubleJump (58510)
///      → PlayerData.hasDoubleJump
///   2) HeroController.IsFacingNearSlideableWall (62266) / CanWallJump (62360) /
///      CanWallScramble (62398) / TryQueueWallJumpInterrupt (62124)
///      → PlayerData.hasWalljump
///   3) HeroController.Update (52510) 决定 cState.wallClinging
///      → Gameplay.WallClingTool.Status.IsEquipped（ToolItemManager.ToolStatus.IsEquipped）
///
/// 关键约束：绝不永久改 PlayerData.hasDoubleJump / hasWalljump —— 这两个字段还被剧情/NPC/
/// 商店/霜冻速度等系统读取（144650、144870、52992 等），永久置位会污染存档与流程。
/// 改为在宿主判定方法调用期间【临时虚拟置位 + 同一调用栈恢复】。
///
/// 【v155 收紧】原版 HeroController.Update (52510) 中 cState.wallClinging（贴墙静止/不下滑）
/// 只由 Gameplay.WallClingTool.Status.IsEquipped 决定。X6 原版只有忍者甲（影甲）能贴墙不下滑，
/// 裸 X / 猎鹰甲 / 终极甲 / Zero 都应是正常 wall slide 下滑 + 蹬墙跳。
/// 故 v154「所有接管态一律 WallClingTool.IsEquipped=true」过宽，v155 改为仅
/// X 形态 + xArmorVisual==2（Shadow Armor）时返回 true，其余接管态返回 false。
/// 与存档是否解锁丝之歌攀墙工具彻底解耦；切回大黄蜂后完全恢复原版技能门控。
/// </summary>
public static class MegaManAbilityGate
{
    private static ManualLogSource _log;
    private static int _depth;
    private static bool _savedDoubleJump;
    private static bool _savedWalljump;

    /// <summary>旋钮 mmxNativeMovementEnabled != 0 且处于洛克人接管态时启用。</summary>
    public static bool Enabled =>
        TuningConfig.Values.mmxNativeMovementEnabled != 0 &&
        HeroVisualController.ActiveTakeover;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        SafePatch(harmony, typeof(Patch_AbilityGateDoubleJump));
        SafePatch(harmony, typeof(Patch_AbilityGateQueueInput));
        SafePatch(harmony, typeof(Patch_AbilityGateWallSlideStart));
        SafePatch(harmony, typeof(Patch_AbilityGateWallJump));
        SafePatch(harmony, typeof(Patch_AbilityGateWallScramble));
        SafePatch(harmony, typeof(Patch_AbilityGateWallJumpInterrupt));
        SafePatch(harmony, typeof(Patch_AbilityGateWallClingTool));
    }

    private static void SafePatch(Harmony harmony, Type patchType)
    {
        try
        {
            harmony.PatchAll(patchType);
            _log?.LogInfo($"[ABILITYgate] patch installed: {patchType.Name}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ABILITYgate] patch skipped {patchType.Name}: {e.Message}");
        }
    }

    public static void Enter()
    {
        if (!Enabled) return;
        if (_depth == 0)
        {
            var pd = PlayerData.instance;
            if (pd != null)
            {
                _savedDoubleJump = pd.hasDoubleJump;
                _savedWalljump = pd.hasWalljump;
                pd.hasDoubleJump = true;
                pd.hasWalljump = true;
            }
        }
        _depth++;
    }

    public static void Leave()
    {
        if (_depth <= 0) return;
        _depth--;
        if (_depth == 0)
        {
            var pd = PlayerData.instance;
            if (pd != null)
            {
                pd.hasDoubleJump = _savedDoubleJump;
                pd.hasWalljump = _savedWalljump;
            }
        }
    }

    /// <summary>
    /// 【v155】仅 X 形态 + 影甲（忍者甲，xArmorVisual==2）才有「贴墙静止不下滑」。
    /// 裸 X / 猎鹰甲 / 终极甲 / Zero 贴墙正常下滑（wall slide），仍可蹬墙跳与攀墙翻越。
    /// </summary>
    public static bool IsShadowArmorTakeover()
    {
        if (!Enabled) return false;
        var sw = HeroSwitchService.Instance;
        return sw != null &&
               sw.ActiveCharacter == CharacterId.X &&
               TuningConfig.Values.xArmorVisual == 2;
    }
}

[HarmonyPatch(typeof(HeroController), "CanDoubleJump")]
internal static class Patch_AbilityGateDoubleJump
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

[HarmonyPatch(typeof(HeroController), "LookForQueueInput")]
internal static class Patch_AbilityGateQueueInput
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

[HarmonyPatch(typeof(HeroController), "IsFacingNearSlideableWall")]
internal static class Patch_AbilityGateWallSlideStart
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

[HarmonyPatch(typeof(HeroController), "CanWallJump")]
internal static class Patch_AbilityGateWallJump
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

[HarmonyPatch(typeof(HeroController), "CanWallScramble")]
internal static class Patch_AbilityGateWallScramble
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

[HarmonyPatch(typeof(HeroController), "TryQueueWallJumpInterrupt")]
internal static class Patch_AbilityGateWallJumpInterrupt
{
    static void Prefix() => MegaManAbilityGate.Enter();
    // Finalizer 无论原方法正常返回还是抛异常都会执行，保证临时置位必定恢复
    static void Finalizer(Exception __exception) => MegaManAbilityGate.Leave();
}

/// <summary>
/// 【v155】贴墙静止(不下滑)仅影甲(忍者甲)生效；其余接管态返回 false 正常下滑，
/// 非接管态原样放行。彻底不依赖存档是否解锁丝之歌 WallClingTool。
/// </summary>
[HarmonyPatch]
internal static class Patch_AbilityGateWallClingTool
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("ToolItemManager+ToolStatus");
        return t != null ? AccessTools.Method(t, "get_IsEquipped", Type.EmptyTypes) : null;
    }

    static bool Prefix(ref bool __result)
    {
        if (!MegaManAbilityGate.Enabled) return true;
        __result = MegaManAbilityGate.IsShadowArmorTakeover();
        return false;
    }
}
