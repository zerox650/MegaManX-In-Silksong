using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-05 第十轮】把下劈完整交回丝之歌原生链路。
///
/// 原生链路：HeroController.Attack(AttackDirection.downward)
///   → NailSlash / HeroDownAttack → DamageEnemies.TryDoDamage
///   → HitTaker.Hit → 敌人 / Breakable / IHitResponder / FSM 器物
///   → OnHitResponded → StartDownspikeInvulnerability + QueueBounce
///   → NailSlash.DoDownspikeBounce → HeroController.DownspikeBounce
///      （弹起 + ResetAirMoves，铃铛/机关/茧/尖刺全部按原生规则处理）
///
/// 本类只做三件事：
///   1. 以反射调用宿主私有 Attack(downward) 触发原生下劈；
///   2. 在原生下劈窗口内临时放行被 Patch_SuppressVanillaDamage 屏蔽的玩家伤害；
///   3. 把 PlayerData.nailDamage 临时替换成 X / Zero 的伤害数值（Patch_NativeNailDamage）。
/// 外观仍由 HeroVisualController.FireDownSlash 覆盖，NailSlash.PlaySlash 继续被屏蔽。
/// </summary>
public static class NativeDownSlashBridge
{
    private static ManualLogSource _log;
    private static MethodInfo _attackMethod;
    private static object _downwardValue;

    /// <summary>原生下劈结算窗口内为 true（放行伤害 + 替换伤害数值）。</summary>
    public static bool Active { get; private set; }

    /// <summary>本次下劈要使用的 X/Zero 伤害数值。</summary>
    public static int Damage { get; private set; }

    private static float _until;
    private static NailSlash[] _activeSlashes;
    private static FieldInfo _slashMeshField;

    // 【2026-12-05 原生下劈判定盒竖向缩放】下劈的 PolygonCollider2D 挂在 NailSlash
    // transform 上，NailAttackBase.OnSlashStarting() 每次把它 localScale 设为序列化的
    // scale。我们只在本 mod 原生下劈窗口把 localScale.y 乘 tuning 系数缩短判定盒，
    // 窗口结束还原到宿主原值（不污染普通攻击）。
    private static readonly List<Transform> _heightScaledTransforms = new List<Transform>();
    private static readonly List<Vector3> _heightSavedScales = new List<Vector3>();

    /// <summary>由 OnSlashStarting Postfix 调用：记录原 scale 并应用 Y 缩放。</summary>
    public static void ApplyHeightScale(Transform tr)
    {
        if (tr == null) return;
        float mul = TuningConfig.Values.nativeDownSlashHeightScale;
        if (mul <= 0f || Mathf.Approximately(mul, 1f)) return;
        _heightScaledTransforms.Add(tr);
        _heightSavedScales.Add(tr.localScale);
        var s = tr.localScale;
        tr.localScale = new Vector3(s.x, s.y * mul, s.z);
        _log?.LogDebug($"[NativeDownSlash] heightScale={mul:F2} y={s.y:F2}->{tr.localScale.y:F2}");
    }

    private static void RestoreHeightScales()
    {
        for (int i = 0; i < _heightScaledTransforms.Count; i++)
        {
            if (_heightScaledTransforms[i] != null && i < _heightSavedScales.Count)
                _heightScaledTransforms[i].localScale = _heightSavedScales[i];
        }
        _heightScaledTransforms.Clear();
        _heightSavedScales.Clear();
    }

    /// <summary>仅在反射调用宿主 Attack(downward) 的同步窗口内为 true。</summary>
    public static bool SuppressNativeAudio { get; private set; }

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        try
        {
            var asm = typeof(HeroController).Assembly;
            var enumType = asm.GetTypes().FirstOrDefault(t => t.Name == "AttackDirection");
            if (enumType != null && enumType.IsEnum)
            {
                _attackMethod = AccessTools.Method(typeof(HeroController), "Attack", new[] { enumType });
                _downwardValue = Enum.Parse(enumType, "downward");
            }
            _log?.LogInfo($"[NativeDownSlash] Attack(downward) resolved={(_attackMethod != null)}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[NativeDownSlash] init failed: {e.Message}");
        }
    }

    /// <summary>是否使用原生下劈（tuning 开关，0 = 回退到自研链路）。</summary>
    public static bool UseNative => TuningConfig.Values.downSlashUseNative != 0;

    /// <summary>触发一次原生下劈。成功返回 true。</summary>
    public static bool Trigger(CharacterId character)
    {
        if (_attackMethod == null || _downwardValue == null) return false;
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null) return false;
        if (hero.cState.onGround || hero.cState.dead) return false;

        Damage = character == CharacterId.Zero
            ? DamageService.ZeroSaberDamage()
            : DamageService.XBusterDamage();
        Active = true;
        _until = Time.unscaledTime + 0.6f;
        // 【2026-12-05 第十七轮】原生 Attack() 自己会 SpawnAndPlayOneShot 大黄蜂攻击音，
        // NailSlash.StartSlash() 还会 audio.Play() 再放一次月牙音；我们随后才播
        // AudioManager.ZeroSlash，结果就是三层声音叠加。两者都在下面这次同步 Invoke
        // 里发生，把窗口标志打开让 AudioSource Patch 短路即可，随后立即恢复。
        // 【2026-12-05 第十九轮】原生路径此前漏调 CancelForDownSlash()（只有自研
        // DownSlashController 调过）：冲刺/冲刺跳相位与 _carrySpeed 残留 → 下劈时
        // 本类 FixedUpdate 仍每帧写回旧方向满速，既压掉 pogo 垂直弹起，也让换向
        // 时"人朝旧方向、身体往新方向飞"。下劈与 X6 一致必须立刻中断冲刺动量。
        MegaDashController.Instance?.CancelForDownSlash();
        CacheSlashMeshes();
        SuppressNativeAudio = true;
        try
        {
            _attackMethod.Invoke(hero, new[] { _downwardValue });
            _log?.LogDebug($"[NativeDownSlash] triggered char={character} dmg={Damage}");
            return true;
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[NativeDownSlash] trigger failed: {e.Message}");
            Active = false;
            Damage = 0;
            return false;
        }
        finally
        {
            SuppressNativeAudio = false;
        }
    }

    private static void CacheSlashMeshes()
    {
        try
        {
            _activeSlashes = UnityEngine.Object.FindObjectsOfType<NailSlash>();
            if (_slashMeshField == null)
                _slashMeshField = AccessTools.Field(typeof(NailSlash), "mesh");
        }
        catch { _activeSlashes = null; }
    }

    /// <summary>
    /// 原生 NailSlash.PlaySlash() 里的 mesh.enabled=true 会被 tk2d 动画每帧重新置位，
    /// 只在 Postfix 关一次不够 —— 大黄蜂月牙会一直叠在 X/Zero 剑影上。
    /// 结算窗口内每帧强制关掉这些 mesh，动画事件/判定完全不动。
    /// </summary>
    public static void HideSlashMeshes()
    {
        if (_activeSlashes == null || _slashMeshField == null) return;
        try
        {
            foreach (var slash in _activeSlashes)
            {
                if (slash == null) continue;
                var mesh = _slashMeshField.GetValue(slash) as MeshRenderer;
                if (mesh != null) mesh.enabled = false;
            }
        }
        catch { }
    }

    /// <summary>每帧收敛结算窗口，避免影响后续普通攻击数值。</summary>
    public static void Tick()
    {
        if (!Active) return;
        HideSlashMeshes();
        if (Time.unscaledTime < _until) return;
        Active = false;
        Damage = 0;
        _activeSlashes = null;
        RestoreHeightScales();
    }

    /// <summary>强制结束（切换角色/未接管时用）。</summary>
    public static void Cancel()
    {
        Active = false;
        Damage = 0;
        _activeSlashes = null;
        RestoreHeightScales();
    }
}

/// <summary>
/// 原生下劈窗口内把 PlayerData.nailDamage 换成 X/Zero 伤害。
/// DamageEnemies 在真正结算时才读该属性，因此 Prefix 直接给结果即可。
/// </summary>
[HarmonyPatch]
internal static class Patch_NativeNailDamage
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("PlayerData");
        return t != null ? AccessTools.PropertyGetter(t, "nailDamage") : null;
    }

    [HarmonyPrefix]
    static bool Prefix(ref int __result)
    {
        if (!NativeDownSlashBridge.Active || NativeDownSlashBridge.Damage <= 0)
            return true;
        __result = NativeDownSlashBridge.Damage;
        return false;
    }
}

/// <summary>原生下劈同步窗口内短路大黄蜂攻击音（HeroController.attackAudioTable / NailSlash.audio）。</summary>
[HarmonyPatch(typeof(AudioSource), "Play", new System.Type[0])]
internal static class Patch_SuppressNativeSlashAudioPlay
{
    [HarmonyPrefix]
    static bool Prefix() => !NativeDownSlashBridge.SuppressNativeAudio;
}

[HarmonyPatch(typeof(AudioSource), "PlayOneShot", new[] { typeof(AudioClip), typeof(float) })]
internal static class Patch_SuppressNativeSlashAudioOneShotVolume
{
    [HarmonyPrefix]
    static bool Prefix() => !NativeDownSlashBridge.SuppressNativeAudio;
}

[HarmonyPatch(typeof(AudioSource), "PlayOneShot", new[] { typeof(AudioClip) })]
internal static class Patch_SuppressNativeSlashAudioOneShot
{
    [HarmonyPrefix]
    static bool Prefix() => !NativeDownSlashBridge.SuppressNativeAudio;
}

/// <summary>
/// 原生 pogo 会调 HeroController.ResetAirMoves()，但那只是宿主 airDashed=false。
/// 我们自己的 _airDashAvailable 必须同步刷新，否则下劈后空中按冲刺没有反应
/// （日志实证：DASHdiag pressed=True phase=None 且 vy 持续下落）。
/// </summary>
[HarmonyPatch]
internal static class Patch_NativeDownSlashRefreshAirDash
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "ResetAirMoves", System.Type.EmptyTypes) : null;
    }

    [HarmonyPostfix]
    static void Postfix()
    {
        if (NativeDownSlashBridge.Active)
        {
            MegaDashController.Instance?.RefreshAirDash();
            MegaManXPlugin.Log?.LogDebug("[MMX][POGOdiag] native ResetAirMoves -> RefreshAirDash");
        }
    }
}

/// <summary>
/// 【2026-12-05 第十九轮·多次下劈空冲不刷新根治】
/// 旧版只 hook ResetAirMoves，并要求 NativeDownSlashBridge.Active（触发后 0.6s）。
/// 反编译证据：pogo 命中走 HeroController.DownspikeBounce / SlightlyShort / Short，
/// 三者虽都调 ResetAirMoves，但动画事件延迟超过 0.6s 时 Active 已被 Tick() 清掉，
/// 于是宿主 airDashed=false、我们自己的 _airDashAvailable 仍为 false —— 实机就是
/// "连续下劈怪停在空中后再按冲刺没反应"。这里直接挂所有 pogo / 原生弹跳入口
/// （三种 DownspikeBounce + BounceHigh / Bounce / BounceShort，反编译证实它们
/// 都会清 airDashed），不再依赖结算窗口。
/// </summary>
[HarmonyPatch]
internal static class Patch_NativeDownSlashPogoBounceRefresh
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
    {
        var t = AccessTools.TypeByName("HeroController");
        if (t == null) yield break;
        foreach (string name in new[] { "DownspikeBounce", "DownspikeBounceSlightlyShort",
                                        "DownspikeBounceShort", "BounceHigh", "Bounce", "BounceShort" })
        {
            var m = t.GetMethods(Flags).FirstOrDefault(x => x.Name == name);
            if (m != null) yield return m;
        }
    }

    [HarmonyPostfix]
    static void Postfix()
    {
        MegaDashController.Instance?.RefreshAirDash();
        MegaManXPlugin.Log?.LogDebug($"[MMX][POGOdiag] f={Time.frameCount} t={Time.time:0.000} " +
                                     "pogo bounce -> air dash restored (window-independent)");
    }
}

/// <summary>
/// 【2026-12-05 下劈判定盒太长】NailAttackBase.OnSlashStarting() 每次把 slash 的
/// transform.localScale 重置为序列化 scale；下劈 poly collider 挂在该 transform 上。
/// 仅在本 mod 原生下劈窗口内把 localScale.y 乘 tuning 系数，缩短竖向攻击范围，
/// 窗口结束由 NativeDownSlashBridge.RestoreHeightScales() 还原，不影响普通攻击。
/// </summary>
[HarmonyPatch]
internal static class Patch_NativeDownSlashHitboxHeight
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("NailAttackBase");
        return t != null ? AccessTools.Method(t, "OnSlashStarting", System.Type.EmptyTypes) : null;
    }

    [HarmonyPostfix]
    static void Postfix(object __instance)
    {
        if (!NativeDownSlashBridge.Active) return;
        var mb = __instance as MonoBehaviour;
        if (mb != null) NativeDownSlashBridge.ApplyHeightScale(mb.transform);
    }
}
