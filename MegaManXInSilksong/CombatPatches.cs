using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 屏蔽宿主原生攻击（TerraKnight 式：架空宿主攻击，mod 自己驱动）。
///
/// 宿主攻击链：InputHandler.inputActions.Attack → HeroController.DoAttack()
///   → HeroController.Attack() → NailSlash.StartSlash() → NailSlash.PlaySlash()
///     → tk2dSpriteAnimator.Play(animName) —— 这一步就是"大黄蜂月牙"。
///
/// 接管期间：
///  1. DoAttack 直接短路 —— 宿主不再产生攻击状态/月牙/原生伤害。
///  2. NailSlash.PlaySlash 兜底短路 —— 即使别处触发攻击也不显示月牙。
///  3. DamageEnemies.TryDoDamage 兜底 —— 任何漏网的宿主伤害都不结算。
/// 攻击键的原始状态仍由 CombatInput 从 inputActions 读取，驱动自研战斗系统。
/// 未接管时全部放行，大黄蜂原版行为完全不受影响。
/// </summary>

/// <summary>短路宿主攻击总入口：接管期间按攻击键不再触发大黄蜂攻击。</summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaAttack
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "DoAttack", System.Type.EmptyTypes) : null;
    }

    [HarmonyPrefix]
    static bool Prefix()
    {
        // 未接管：放行，大黄蜂正常攻击
        return !(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover);
    }
}

/// <summary>兜底：即使攻击从别处触发，也不播放月牙动画（Tk2d animator.Play）。</summary>
[HarmonyPatch]
internal static class Patch_SuppressNailSlashVisual
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("NailSlash");
        return t != null ? AccessTools.Method(t, "PlaySlash", System.Type.EmptyTypes) : null;
    }

    [HarmonyPrefix]
    static bool Prefix(object __instance)
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;

        // 【2026-12-05 第十轮修复】原生下劈必须让 PlaySlash 真正执行：
        // NailSlash.StartSlash() → PlaySlash() → anim.Play → OnAnimationEventTriggered，
        // 第 1 个事件才 SetCollidersActive(true) 激活 DamageEnemies，第 2 个事件才 EndDamage，
        // "Bounce" 事件还负责 DoDownspikeBounce。之前一律 return false 把整条链掐断，
        // 于是原生下劈看起来"完全无效"。这里只在原生下劈窗口放行原方法，
        // 由 Postfix 把月牙 mesh 关掉，保留 X/Zero 外观覆盖。
        if (NativeDownSlashBridge.Active)
            return true;

        HideSlashMesh(__instance);
        return false;   // 不调用 anim.Play(animName) —— 月牙不显示
    }

    [HarmonyPostfix]
    static void Postfix(object __instance)
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover)) return;
        // PlaySlash() 内部会 mesh.enabled = true；原生下劈窗口必须再关一次，
        // 但绝不能关掉动画/事件（伤害和弹跳靠它们）。
        if (NativeDownSlashBridge.Active) HideSlashMesh(__instance);
    }

    private static void HideSlashMesh(object instance)
    {
        try
        {
            var meshField = instance.GetType().GetField("mesh",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var mesh = meshField?.GetValue(instance) as MeshRenderer;
            if (mesh != null) mesh.enabled = false;
        }
        catch { }
    }
}

// 宿主输入转接：只负责把 PlayMaker 的「按了冲刺」事件告诉自研状态机，
// 不再在宿主 FixedUpdate / LateUpdate / Move 上抢写 Rigidbody2D 速度。
// 速度只有唯一写入点：MegaDashController.FixedUpdate()
// （[DefaultExecutionOrder(10000)] 保证排在 HeroController 之后）。

/// <summary>
/// 冲刺重叠的根治：丝之歌按 C 后 PlayMaker FSM 会调用 HeroController.HeroDash()
/// 进入宿主自己的 dash 状态，它的速度每帧覆盖我们的 dash 速度 —— 这就是
/// "冲刺没有位移、动作还是大黄蜂"的原因。接管期间直接屏蔽宿主冲刺入口，
/// 位移/动画/无敌帧全部由 MegaDashController 独立完成。
/// 【2026-11-30 切换失效根因】dnfile 解析 Assembly-CSharp 元数据确认真实签名是
/// HeroDash(bool) —— 签名 blob = 20 01 01 02（HASTHIS + 1 参数 + void + bool）。
/// 上一版按无参 Type.EmptyTypes 找，AccessTools 返回 null，Harmony.PatchAll 抛
/// HarmonyException 中断 MegaManXPlugin.Awake()，导致整个插件组件失效、U 键无响应。
/// 这里按真实签名 new[]{ typeof(bool) } 定位。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaDash
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "HeroDash", new[] { typeof(bool) }) : null;
    }

    static bool Prefix()
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;   // 未接管：放行丝之歌原版冲刺

        // 【2026-12-02 冲刺键位统一】不再在这里转接冲刺输入。
        // 唯一输入源 = CombatInput 直读丝之歌原生 HeroActions.Dash（跟随玩家改键/手柄）。
        // 旧版在这里 NotifyVanillaDashPressed() 转接，与 CombatInput 直读形成"同一按键
        // 两条路径"的重复触发（用户反馈"两套冲刺键位不符合逻辑"）。此处只负责屏蔽
        // 宿主冲刺位移，输入交给 CombatInput 统一处理。
        return false;      // 宿主位移仍被屏蔽，位移/无敌帧全部由自研状态机负责
    }
}

/// <summary>
/// 宿主的 Dash()（无参）是另一个冲刺入口（PlayMaker FSM 直接调用），
/// 同样转接给自研状态机并短路，避免"只 patch HeroDash 仍漏网"。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaDashEntry
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "Dash", System.Type.EmptyTypes) : null;
    }

    static bool Prefix()
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;
        // 【冲刺键位统一】只屏蔽宿主冲刺，不转接输入（唯一输入源 = CombatInput 原生 Dash）。
        return false;
    }
}

/// <summary>
/// 【2026-12-04 C 键专用】宿主 HeroController.HeroDashPressed() 是 FSM 消费 Dash
/// 输入的总入口：IL 铁证它处理 ScuttleCharm 下蹲冲刺 / WallScramble，末尾调用
/// HeroDash(false)。C 已固定为特殊攻击键，接管期间必须连这个输入入口一起屏蔽，
/// 否则虽然 HeroDash / Dash 被挡，宿主仍可能播冲刺音、残影或触发护符分支。
/// CombatInput 自己直接读 inputActions.Dash，不经这里；玩家把冲刺改绑别的键仍可用。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaDashPressed
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "HeroDashPressed", System.Type.EmptyTypes) : null;
    }

    static bool Prefix()
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;   // 未接管：大黄蜂照常冲刺
        return false;      // C = 特殊攻击键，宿主冲刺输入入口全部短路
    }
}

/// <summary>
/// 【2026-12-05 C 键触发大黄蜂技能根治】丝之歌默认 C 键 = HeroActions.QuickCast，
/// 宿主 LookForQueueInput 的链路（dnfile IL 铁证）：
///   QuickCast.WasPressed → CanThrowTool() → GetWillThrowTool() → ThrowTool(bool)
/// 上一版只屏蔽了 Dash 三态（HeroDash/HeroDashPressed/Dash），QuickCast 链路完全没挡，
/// 所以按 C 触发天星击的同时宿主还在投掷大黄蜂工具/技能（用户实机"按天星冲触发大黄蜂技能"）。
/// 接管期间必须把这条技能链一起短路：
///  1. ThrowTool(bool) 直接 return —— 不生成任何原生工具弹体/音效；
///  2. CanThrowTool() 恒 false —— 兜底，别处调用也不会进入投掷状态；
///  3. 【v185 移除旧 Patch_SuppressCanCast】12-23 版 CanCast() 已无任何调用者，
///     缚丝走 CanBind() + FSM 监听 inputActions.Cast，本 mod 从未拦截它们，
///     因此洛克人状态下「缚丝」保持丝之歌原生逻辑（剧情场景可用）。
/// 未接管时全部放行，大黄蜂原版技能完全不受影响。
/// 签名经 dnfile 读签名 blob 确认：ThrowTool=20 01 01 02(bool)，CanThrowTool=20 00 02(bool 无参)。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressThrowTool
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "ThrowTool", new[] { typeof(bool) }) : null;
    }

    [HarmonyPrefix]
    static bool Prefix()
    {
        return !(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover);
    }
}

[HarmonyPatch]
internal static class Patch_SuppressCanThrowTool
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "CanThrowTool", System.Type.EmptyTypes) : null;
    }

    [HarmonyPrefix]
    static bool Prefix(ref bool __result)
    {
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover)
        {
            __result = false;
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【v199】幻梦零 buster 接管「缚丝」键：状态期间 CanBind() 恒 false，
/// 避免按压 Cast 同时触发原生缚丝（非幻梦零态完全放行，剧情/大黄蜂不受影响）。
/// 反编译 HeroController.decompiled.cs:58818 public bool CanBind()。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressBindWhileGenmuBuster
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "CanBind", System.Type.EmptyTypes) : null;
    }

    [HarmonyPrefix]
    static bool Prefix(ref bool __result)
    {
        if (MegaManXPlugin.ModEnabled
            && TuningConfig.Values != null
            && TuningConfig.Values.genmuBusterEnabled > 0
            && GenmuStateController.Active
            && HeroVisualController.ActiveTakeover)
        {
            __result = false;
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【蓄力重叠根因】丝之歌原生"长按攻击键 = NailCharge 蓄力斩"仍会触发，
/// 与 X 的 buster 蓄力同时出现（用户实机"蓄力攻击和丝之歌重叠"）。
/// 接管期间 CanNailCharge() 恒返回 false，宿主不会进入原生蓄力状态/特效。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaNailCharge
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "CanNailCharge", System.Type.EmptyTypes) : null;
    }

    static bool Prefix(ref bool __result)
    {
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover)
        {
            __result = false;
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【空中冲刺下坠根因】源码 EntityPlayer.gd:543 的 Gravity 排除列表包含 AIRDASH。
/// 宿主 AffectedByGravity 是通过 Rigidbody2D.gravityScale 施加重力的；只在
/// LateUpdate 写 y=0 挡不住下一次 FixedUpdate 的重力积分。这里在宿主施加重力前
/// 直接把 gravityApplies 改成 false，AIRDASH 结束由 MegaDashController 恢复原值。
/// </summary>
[HarmonyPatch]
internal static class Patch_AirDashNoGravity
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "AffectedByGravity", new[] { typeof(bool) }) : null;
    }

    static void Prefix(ref bool gravityApplies)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        var dash = MegaDashController.Instance;
        if (dash != null && dash.IsAirDash) { gravityApplies = false; return; }
        // 【2026-12-09 v7】影甲攀墙不下滑：在重力施加前直接掐断，配合
        // Patch_WallSlideSpeed.Postfix 的 vy=0 兜底，彻底消除残留下滑。
        if (TuningConfig.Values.xArmorVisual == 2
            && TuningConfig.Values.shadowWallClingNoSlide != 0)
        {
            var hero = HeroController.instance;
            if (hero != null && hero.cState != null && hero.cState.wallSliding)
                gravityApplies = false;
        }
    }

    /// <summary>
    /// 【2026-12-01 空冲仍下坠根治】AffectedByGravity 的 Prefix 只改了布尔参数，
    /// 但宿主在 Move / Update 里还会直接写 Rigidbody.linearVelocity.y（绕开 gravityScale）。
    /// 这里在 AffectedByGravity 返回后兜底把 Y 归零 —— 这是宿主施加重力的最后一个
    /// 可拦截点，AIRDASH 期间 X6 源码 y_vel 恒为 0。
    /// </summary>
    static void Postfix()
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        var dash = MegaDashController.Instance;
        if (dash == null || !dash.IsAirDash) return;
        var hero = HeroController.instance;
        var rb = hero != null ? hero.GetComponent<Rigidbody2D>() : null;
        if (rb != null)
        {
            Vector2 v = rb.linearVelocity;
            if (Mathf.Abs(v.y) > 0.0001f)
                rb.linearVelocity = new Vector2(v.x, 0f);
        }
    }
}

/// <summary>
/// 【攀墙下滑速度】源码 EntityPlayer.gd:23 wall_slide_speed=0.2（px/s，
/// 相对普通速度 speed*(delta*66)=110 只有 0.18%）；:361-363 按当前 y 正负
/// 用 0.075/0.3 向 0.2 逼近。丝之歌宿主 WALLSLIDE_ACCEL 远快于此，
/// 实机"下滑比原洛克人快"。补丁在宿主 Move 写回速度前按源码 lerp 修正 Y。
/// </summary>
[HarmonyPatch]
internal static class Patch_WallSlideSpeed
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "Move", new[] { typeof(float), typeof(bool) }) : null;
    }

    static void Prefix(HeroController __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        if (__instance.cState == null || !__instance.cState.wallSliding) return;
        var rb = __instance.GetComponent<Rigidbody2D>();
        if (rb == null) return;

        // 0.2 px/s ÷ 110 px/s（源码普通移动）→ 宿主 RUN_SPEED 的比例。
        float target = MegaDashController.HostRunSpeed * (0.2f / 110f);
        float k = 0.075f;   // 源码 :361
        // 【2026-12-09 v6 忍者甲攀墙不下滑】影甲(visual==2)且旋钮开时 vy 锁 0，
        // 人物停在墙上不下滑（X6 忍者甲机制）。其他甲仍走原版 lerp 缓慢下滑。
        bool shadowNoSlide = TuningConfig.Values.xArmorVisual == 2
                             && TuningConfig.Values.shadowWallClingNoSlide != 0;
        if (shadowNoSlide)
        {
            target = 0f;
            k = 0.35f;   // 更快收敛到 0，避免残留下滑
        }
        float v = rb.linearVelocity.y;
        if (!shadowNoSlide) k = v < 0f ? 0.075f : 0.3f;   // 源码 :361
        float y = Mathf.Lerp(v, target, k);
        if (shadowNoSlide && Mathf.Abs(y) < 0.01f) y = 0f;
        if (Mathf.Abs(y - v) > 0.0001f)
            rb.linearVelocity = new Vector2(rb.linearVelocity.x, y);
    }

    /// <summary>
    /// 【2026-12-01 空冲下坠最后兜底】宿主 Move() 在 AffectedByGravity 之后才写回
    /// Rigidbody.linearVelocity，初始 Y 可能带上一帧的重力积分。AIRDASH 时直接归零，
    /// 与 MegaDashController.LateUpdate 双保险，确保冲刺全程高度不变。
    /// </summary>
    static void Postfix(HeroController __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        var rb = __instance != null ? __instance.GetComponent<Rigidbody2D>() : null;
        if (rb == null) return;
        Vector2 v = rb.linearVelocity;

        // 【2026-12-09 v7 攀墙缓慢下滑根治】旧实现只在 Move 的 Prefix 里把 vy Lerp 到 0，
        // 但宿主 Move() 之后仍会由 AffectedByGravity / WALLSLIDE_ACCEL 把 Y 写回负值
        // → 实机「影甲攀墙还是缓慢下滑」。这里是 Move 返回后的最后写入点：
        // 影甲(visual==2)+旋钮开+wallSliding 时硬锁 vy=0（k=1，不等 Lerp 慢慢收敛）。
        bool shadowNoSlide = TuningConfig.Values.xArmorVisual == 2
                             && TuningConfig.Values.shadowWallClingNoSlide != 0
                             && __instance.cState != null && __instance.cState.wallSliding;
        var dash = MegaDashController.Instance;
        bool airDash = dash != null && dash.IsAirDash;
        if (!shadowNoSlide && !airDash) return;
        if (Mathf.Abs(v.y) > 0.0001f)
            rb.linearVelocity = new Vector2(v.x, 0f);
    }
}

/// <summary>
/// 【异常加速·受击】宿主 Recoil(bool,bool)/Recoil(int,float) 直接注入
/// RECOIL_HOR_VELOCITY，与自研冲刺速度叠加会瞬间弹射。接管期间先清冲刺状态
/// （恢复重力），再让宿主正常执行击退 —— 符合 X6 的 HITSTUNNED 中断冲刺。
/// </summary>
[HarmonyPatch]
internal static class Patch_RecoilCancelsDash
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "Recoil", new[] { typeof(bool), typeof(bool) }) : null;
    }

    static void Prefix()
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        MegaDashController.Instance?.NotifyHeroRecoil();
    }
}

/// <summary>
/// 【异常加速·边缘跳】丝之歌的 ledge buffer（离开平台后仍可跳）是 Hornet 机制，
/// 洛克人 X6 没有：离地即不可再跳（除非 AIRDASH）。接管期间把 LEDGE_BUFFER_STEPS
/// 常量字段临时归零，使宿主的边缘跳缓冲失效；未接管时还原。
/// </summary>
[HarmonyPatch]
internal static class Patch_DisableLedgeBuffer
{
    static readonly System.Reflection.FieldInfo RuntimeStepsField =
        AccessTools.TypeByName("HeroController")?.GetField("ledgeBufferSteps",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "Update", System.Type.EmptyTypes) : null;
    }

    static void Prefix(HeroController __instance)
    {
        if (RuntimeStepsField == null || __instance == null) return;
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        if (__instance.cState == null || __instance.cState.onGround) return;
        // 只在离地时清；地面时宿主会自行设置，不清也不影响起跳。
        if ((int)RuntimeStepsField.GetValue(__instance) != 0)
            RuntimeStepsField.SetValue(__instance, 0);
    }
}

/// <summary>
/// 【2026-12-02 跳跃原声叠加 / 2026-12-09 v11 墙滑+落地音根治】接管期间宿主自己的
/// 大黄蜂移动音仍在响，跟我们播的 X6 原版音叠在一起。宿主全部角色音走统一入口
/// HeroAudioController.PlaySound(HeroSounds soundEffect, bool playVibration)。
/// 【v11 根因】旧版只屏蔽 JUMP 单个枚举，但大黄蜂跳跃序列还包含 WALLJUMP / FALLING /
/// SOFT_LANDING / HARD_LANDING，攀墙下滑是 WALLSLIDE —— 都没屏蔽，所以实机
/// 「跳跃还有大黄蜂音效」「攀墙虽不下滑但仍有下滑音效」。现按 dnfile 提取的
/// HeroSounds 全部 18 个枚举，屏蔽其中所有「移动/跳跃/墙滑/脚步」音；保留
/// TAKE_HIT（用户明确要丝之歌原生震撼受击音）与 NAIL_ART_*（下劈原生音）。
/// 位移逻辑完全靠宿主，绝不动 Jump()/Move() 本身，只静音指定枚举。
/// HeroSounds 是宿主私有枚举，用字符串名判断，不引入静态依赖。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaJumpSound
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroAudioController");
        return t != null ? AccessTools.Method(t, "PlaySound") : null;
    }

    static bool Prefix(object soundEffect)
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;   // 未接管：宿主原样播放
        try
        {
            string name = soundEffect?.ToString();
            if (name == null) return true;
            switch (name)
            {
                // 大黄蜂跳跃/落地/墙滑音 = 全部由 mod 自有 X6 音效替代，接管期间静音
                case "JUMP":
                case "WALLJUMP":
                case "FALLING":
                case "SOFT_LANDING":
                case "HARD_LANDING":
                case "WALLSLIDE":          // v11：攀墙下滑音（影甲已禁实际下滑，音也必须禁）
                    return false;
                // 脚步/冲刺/受击/下劈音未反馈问题，一律放行，避免走路无声
                default:
                    return true;
            }
        }
        catch { /* 反射异常保守放行 */ }
        return true;
    }
}

/// <summary>
/// 【2026-12-10 v25 大黄蜂跳跃语音根治】用户实测"跳跃时会有大黄蜂的语音"。
/// 根因：大黄蜂的角色喊声（voice）根本不走 HeroAudioController.PlaySound（那个只管
/// jump/land 音效，v11 已屏蔽），而走 PlayMaker 的 AudioPlayRandomVoice 系列 action
/// （反编译 Assembly-CSharp.dll 证实：DoPlayRandomClip → audio.PlayOneShot）。这些 action
/// 挂在角色 FSM 上，跳跃/落地状态里触发，绕过我们之前所有的音效拦截入口。
///
/// 正解：patch 四个 voice action 的 DoPlayRandomClip（此时私有 self 已由 OnEnter 赋值），
/// 接管期且发声对象属于大黄蜂(HeroController)时短路。用 GetComponentInParent<HeroController>
/// 精确限定玩家角色，NPC 对话/其他实体的 voice 放行，不误伤。
/// DoPlayRandomClip 是 private void，被 OnEnter 调用；短路它不影响 FSM 流程（OnEnter
/// 里的 Finish() 仍会执行），只不播那一下语音。
/// </summary>
[HarmonyPatch]
internal static class Patch_SuppressHeroVoice
{
    private static readonly string[] ActionTypeNames =
    {
        "HutongGames.PlayMaker.Actions.AudioPlayRandomVoice",
        "HutongGames.PlayMaker.Actions.AudioPlayRandomVoiceFromTable",
        "HutongGames.PlayMaker.Actions.AudioPlayRandomVoiceFromTableBool",
        "HutongGames.PlayMaker.Actions.AudioPlayRandomVoiceFromTableV2",
    };

    static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var tn in ActionTypeNames)
        {
            var t = AccessTools.TypeByName(tn);
            if (t == null) continue;
            var m = AccessTools.Method(t, "DoPlayRandomClip", new System.Type[0]);
            if (m != null) yield return m;
        }
    }

    static bool Prefix(object __instance)
    {
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
            return true;   // 未接管：宿主原样播放
        try
        {
            // voice action 的私有字段 self = Fsm.GetOwnerDefaultTarget(gameObject)，
            // OnEnter 里已赋值，这里直接读；拿不到就保守放行。
            var f = __instance.GetType().GetField("self",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var self = f != null ? f.GetValue(__instance) as UnityEngine.GameObject : null;
            if (self == null) return true;
            // 只静音挂在大黄蜂身上的 voice；NPC/其他实体放行。
            if (self.GetComponentInParent<HeroController>() != null)
                return false;
        }
        catch { /* 反射异常保守放行 */ }
        return true;
    }
}

// ================================================================================
// 【2026-12-06 Zero 升龙斩高度一致性】宿主 HeroController.JumpReleased() 会在
// !Jump.IsPressed 的每帧执行：若 vy>0 且 jumped_steps>=JUMP_STEPS_MIN 就直接把
// vy 写 0 + CancelJump()。先普通跳一次会让 jumped_steps 残留，之后再放升龙斩时
// 玩家松开方向键就触发它，把升龙斩上升初速 18.60 清零 → rise 从 3.33 掉到 0.44。
// 日志铁证：两次 launch vy 都 18.60，但异常那次 rise=0.44 且紧跟 VERT NONE。
// 修法：升龙斩状态机活跃期间 Prefix 短路 JumpReleased()，让宿主永远无法清零
// 我们的上升速度；配合 ZeroUppercutController.Trigger 里反射清 jumped_steps。
// ================================================================================
[HarmonyPatch]
internal static class Patch_UppercutNoJumpRelease
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "JumpReleased") : null;
    }

    static bool Prefix()
    {
        var up = ZeroUppercutController.Instance;
        return up == null || !up.IsActive;   // 升龙斩活跃：短路宿主跳跃释放
    }
}

// ================================================================================
// 【2026-12-05 十一轮】天星冲无敌：照搬小骑士 mod 暗影冲刺的 Prefix 短路方案。
// 丝刃镖 parryInvulnTimer 在原生 TakeDamage 第51673行被 hazard 分支放行，
// 盖不住蒸汽/上升热气/下降岩浆（用户实测）。这里在 CanTakeDamage / TakeDamage
// 的 Prefix 直接短路，所有 hazardType 一律无伤；只在天星冲状态机活跃且
// shadowDashing 无敌位已置时生效，平时大黄蜂受伤完全不受影响。
// ================================================================================
// 【2026-12-06 用户定案】猎鹰甲飞行 = 二段跳的替代品，不是空中单点按跳触发。
// 宿主输入链实测（反编译 Assembly-CSharp.dll）：
//   HeroController.LookForQueueInput → CanDoubleJump(bool) → DoDoubleJump()
// 所以：Postfix 打开二段跳机会（即使玩家没解锁该能力），Prefix 在真正用掉那一下
// 时改触发 Free Move 并 return false 短路原生二段跳。
// ================================================================================
[HarmonyPatch(typeof(HeroController), "CanDoubleJump")]
internal static class Patch_FalconFlightCanDoubleJump
{
    static void Postfix(ref bool __result)
    {
        if (__result) return;
        var falcon = FalconFlightController.Instance;
        if (falcon != null && falcon.CanReplaceDoubleJump()) __result = true;
    }
}

[HarmonyPatch(typeof(HeroController), "DoDoubleJump")]
internal static class Patch_FalconFlightDoDoubleJump
{
    static bool Prefix()
    {
        var falcon = FalconFlightController.Instance;
        return falcon == null || !falcon.TryTriggerFromDoubleJump();
    }
}

// ================================================================================
/// <summary>天星冲 / 猎鹰飞行 是否处于暗影冲刺式无敌（供两个 Prefix 共用）。</summary>
internal static class NovaInvulnShared
{
    // 【v147】Boss 抓取投技的伤害源对象名也是 'Damager'（与蒸汽喷口重名），
    // 单靠名字白名单会把投技误判成蒸汽触发黑屏传送。Boss FSM 发起抓取前必查询
    // HeroController.CanTakeDamage，记录该时间戳，在抓取窗口内把 'Damager' 降级为 ENEMY。
    internal static float LastBossGrabQueryAt = -100f;

    internal static bool Active
    {
        get
        {
            var nova = NovaStrikeController.Instance;
            if (nova != null && nova.IsActive && nova.ShadowDashInvulnerabilityOn) return true;
            var falcon = FalconFlightController.Instance;
            if (falcon != null && falcon.IsActive && falcon.ShadowDashInvulnerabilityOn) return true;
            var giga = ZeroGigaController.Instance;
            if (giga != null && giga.IsActive && giga.ShadowDashInvulnerabilityOn) return true;
            var falconGiga = FalconGigaController.Instance;
            if (falconGiga != null && falconGiga.IsActive && falconGiga.ShadowDashInvulnerabilityOn) return true;
            // 【v8】影甲円光輪与猎鹰千兆同款无敌。
            var enkourin = ShadowEnkourinController.Instance;
            if (enkourin != null && enkourin.IsActive && enkourin.ShadowDashInvulnerabilityOn) return true;
            return false;
        }
    }

    // 【2026-12-07 第二轮】蒸汽 buffered hit 延迟到 HeroBox.LateFixedUpdate 才结算，
    // 那一刻飞行可能已 Cancel / 天星击已 Recover → Active=false → 所有 Prefix 放行、
    // 伤害延迟落地 + DieFromHazard 残留 → 扣血+卡死。加一个"最近无敌"宽限窗口：
    // Active 时刷新时间戳，Cancel 后 0.35s 内仍视为无敌，专门覆盖 buffered hit 的延迟。
    // 0.35s 后自然失效，不影响正常大黄蜂受伤。
    private const float RECENT_WINDOW = 0.35f;
    // 【2026-12-07 第七轮】卡死守卫窗口与伤害拦截窗口分离：
    // 伤害拦截仍用 0.35s（防止延长后吞掉正常大黄蜂受伤）；
    // 残留状态守卫在技能结束后再持续 2s，覆盖"飞行 Cancel 之后才落地的 no_input"。
    private const float SKILL_GUARD_WINDOW = 2.0f;
    private static float _lastActiveTime = -999f;
    // 【v14 撞刺黑屏根治】解耦重生传送后必须有一小段无敌，否则记录点若仍贴着尖刺，
    // 淡入当帧就会再次命中 → 二次黑屏 → 状态机卡死。原生 HazardRespawn 会调
    // StartInvulnerable(INVUL_TIME*2+0.3f)，我们短路了整条原生链，必须补上。
    private static float _hazardRespawnGuardUntil = -999f;
    // 【v86】Zero 拼刀成功后的短免伤窗口：拼刀瞬间敌人攻击已被 SendParried 停手，
    // 但同帧可能还有残留伤害盒，这里吞掉窗口内的伤害（独立时间戳，不污染技能
    // _lastActiveTime，避免误触发技能无敌的其它副作用如"强制可抓"失效）。
    private static float _parryGuardUntil = -999f;
    internal static void MarkParry(float seconds)
    {
        _parryGuardUntil = Mathf.Max(_parryGuardUntil, Time.unscaledTime + Mathf.Max(0.05f, seconds));
    }
    internal static bool ParryGuard => Time.unscaledTime < _parryGuardUntil;
    // 【v40】cState.transitioning 残留卡死根治：记录首次观察到过场态的时间，
    // 正常过场 <1.5s 内 FinishedEnteringScene 会自清；超过阈值说明是卡死残留，
    // ClearStuck 必须强制执行状态位清理（只清 no_input/recoil，不动过场恢复链）。
    private static float _transitionFirstSeen = -1f;
    internal static bool RespawnGuard => Time.unscaledTime < _hazardRespawnGuardUntil;
    internal static void BeginHazardRespawnGuard(float seconds)
    {
        _hazardRespawnGuardUntil = Mathf.Max(_hazardRespawnGuardUntil,
            Time.unscaledTime + Mathf.Max(0.1f, seconds));
    }
    internal static bool ActiveOrRecent
    {
        get
        {
            if (Active) { _lastActiveTime = Time.unscaledTime; return true; }
            if (RespawnGuard) return true;
            if (ParryGuard) return true;   // 【v86】拼刀免伤窗口：吞掉同帧残留伤害
            return Time.unscaledTime - _lastActiveTime <= RECENT_WINDOW;
        }
    }
    internal static bool RecentSkillGuard => RespawnGuard
        || Time.unscaledTime - _lastActiveTime <= SKILL_GUARD_WINDOW;

    // 命中诊断（限频，避免刷屏）：记录上游拦截确实生效
    private static float _nextLogTime;
    internal static void LogBlock(string where)
    {
        if (Time.unscaledTime < _nextLogTime) return;
        _nextLogTime = Time.unscaledTime + 0.5f;
        try { MegaManXPlugin.Log?.LogInfo($"[MMX][INVULN] blocked at {where}"); } catch { }
    }

    /// <summary>
    /// 【2026-12-22 收敛】卡死巡检专用的一步到位复位。
    /// 与 ClearStuckHazardRespawn 的区别：那个函数有 falconHazardStuckFix / levelTransition /
    /// cState.transitioning / Active 等层层 early return（日志铁证 ClearStuck->skip
    /// (cState.transitioning) 导致 no_input 从没被清掉 → 平移/无法攻击/无法二段跳）。
    /// 本函数只在巡检已确认「无真实 hazard 链 + 连续 0.9s no_input」后调用，
    /// 不再做任何"是否该清"的判断，直接把状态位/重力/kinematic 钉回可操作态。
    /// 只动 cState 状态位 + 跳跃位 + 控制位 + 重力 + kinematic；
    /// 绝不碰 layer/renderer/heroBox/IsGravityApplied 的过场恢复链那些字段（过场卡死根）。
    /// </summary>
    // 【2026-12-22】蒸汽链结束后的权威闸门兜底预约时间（unscaledTime）。
    // 设在与 BeginHazardRespawnGuard(2.6f) 错开的 2.8s，确保原生黑屏传送/场景重载
    // 跑完后补一次全闸门复位，不留 "acceptingInput=false / waitingToEnter=true" 残留。
    internal static float NextPostHazardRecoverAt = -1f;

    internal static void TickPostHazardRecover()
    {
        // 【v151】钟道站/快速传送面板与骑行过场期间，宿主依赖 no_input/输入阻塞器，
        // 本兜底复位必须让路，否则会把旅行过场状态清掉（表现为选站点无反应）。
        if (BellwayTravelDiag.IsActive) return;
        if (NextPostHazardRecoverAt < 0f || Time.unscaledTime < NextPostHazardRecoverAt) return;
        NextPostHazardRecoverAt = -1f;
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        // 仍在真实链中则顺延，绝不打断黑屏传送
        var dhf = typeof(HeroController).GetField("doingHazardRespawn", BF);
        bool doing = dhf != null && dhf.FieldType == typeof(bool) && (bool)dhf.GetValue(hero);
        var hdf = hero.cState.GetType().GetField("hazardDeath", BF);
        bool hd = hdf != null && hdf.FieldType == typeof(bool) && (bool)hdf.GetValue(hero.cState);
        var hrf = hero.cState.GetType().GetField("hazardRespawning", BF);
        bool hr = hrf != null && hrf.FieldType == typeof(bool) && (bool)hrf.GetValue(hero.cState);
        if (doing || hd || hr)
        {
            NextPostHazardRecoverAt = Time.unscaledTime + 0.6f;
            return;
        }
        ForceRecoverNoInput(hero);
    }

    /// <param name="resetAirMoves">仅在即死传送落地那一刻传 true；空中巡检/延时兜底一律 false，
    /// 否则会不断清掉 doubleJumped 造成无限二段跳。</param>
    internal static void ForceRecoverNoInput(HeroController hero, bool resetAirMoves = false)
    {
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        // 【v151】钟道站/快速传送面板与骑行过场期间不抢改宿主状态机
        if (BellwayTravelDiag.IsActive) return;
        // 【2026-12-22 换场景硬护栏】EnterHero/Entering/Exiting 过场期间宿主自己会
        // SetState(no_input)→FinishedEnteringScene()→AcceptInput() 权威复位。
        // 任何 Caller 在此强改 isHeroInPosition/transitioning/acceptingInput/gravity
        // 都会打断过场 → 人物不可见、入口门反复遣返、镜头不跟随、穿地板。
        if (FalconFlightController.InLevelTransition()) return;
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var t = typeof(HeroController);
            var cs = hero.cState;
            var ct = cs.GetType();

            // 1) hero_state: no_input -> idle/airborne
            var hsField = t.GetField("hero_state", BF);
            if (hsField != null)
            {
                object v = hsField.GetValue(hero);
                if (v != null && v.ToString() == "no_input")
                    hsField.SetValue(hero, Enum.Parse(v.GetType(),
                        cs.onGround ? "idle" : "airborne"));
            }
            // 2) doingHazardRespawn + cState 残留位
            var doingField = t.GetField("doingHazardRespawn", BF);
            if (doingField != null && doingField.FieldType == typeof(bool))
                doingField.SetValue(hero, false);
            string[] flags = { "hazardDeath", "hazardRespawning", "recoiling", "recoilFrozen" };
            for (int i = 0; i < flags.Length; i++)
            {
                var f = ct.GetField(flags[i], BF);
                if (f != null && f.FieldType == typeof(bool)) f.SetValue(cs, false);
            }
            // 3) 跳跃位：只在传送落地那一刻由权威 HazardRespawnReset 复位一次。
            //    延时兜底/空中巡检若也清这三个位，玩家每次跳起后每隔 0.3s 又拿回二段跳
            //    → 无限二段跳（2026-12-22 实测根因）。
            if (resetAirMoves)
            {
                foreach (string jf in new[] { "doubleJumped", "airDashed" })
                {
                    var jfi = t.GetField(jf, BF);
                    if (jfi != null && jfi.FieldType == typeof(bool)) jfi.SetValue(hero, false);
                }
                var jsteps = t.GetField("jumped_steps", BF);
                if (jsteps != null) jsteps.SetValue(hero, 0);
            }

            // 【2026-12-22 收敛】对齐原生 FinishedEnteringScene()(反编译 55554) 与
            // HazardRespawnReset()(53600) 的全部输入/动画闸门。前 8 轮只清了
            // hero_state/controlReqlinquished/gravity，却漏了下面这些：
            //  · AcceptInput() 有硬守卫 isHeroInPosition && !transitioning && !hazardRespawning，
            //    任一残留就完全无效 → acceptingInput 永远 false → 不能攻击/不能跳；
            //  · animCtrl.waitingToEnter=true → 动画完全不播 → "平移没有任何动作"；
            //  · HeroLockState 的 ControlLocked/GravityLocked/AnimationLocked 会挡 RegainControl。
            // 换场景/再次撞蒸汽能恢复，正是因为权威链跑完把这些全清了。
            var transField = ct.GetField("transitioning", BF);
            if (transField != null && transField.FieldType == typeof(bool) && (bool)transField.GetValue(cs))
                transField.SetValue(cs, false);
            var inPosField = t.GetField("isHeroInPosition", BF);
            if (inPosField != null && inPosField.FieldType == typeof(bool))
                inPosField.SetValue(hero, true);
            var tsField = t.GetField("transitionState", BF);
            if (tsField != null)
            {
                var tsVal = tsField.GetValue(hero);
                if (tsVal != null && tsVal.ToString() != "WAITING_TO_TRANSITION")
                    tsField.SetValue(hero, Enum.Parse(tsField.FieldType, "WAITING_TO_TRANSITION"));
            }
            var animField = t.GetField("animCtrl", BF);
            if (animField != null)
            {
                var anim = animField.GetValue(hero);
                var wte = anim?.GetType().GetField("waitingToEnter", BF);
                if (wte != null && wte.FieldType == typeof(bool)) wte.SetValue(anim, false);
            }
            // 清 HeroLockState 锁（属性，走原生 SetLockStates）
            var setLockM = t.GetMethod("SetLockStates", BF);
            var lockProp = t.GetProperty("HeroLockState", BF);
            if (setLockM != null && lockProp != null)
            {
                object cur = lockProp.GetValue(hero, null);
                if (cur != null && cur.ToString() != "None")
                    setLockM.Invoke(hero, new[] { Enum.ToObject(setLockM.GetParameters()[0].ParameterType, 0) });
            }
            // 4) 控制闸门：controlReqlinquished + 直接钉 acceptingInput（绕过守卫）
            var crField = t.GetField("controlReqlinquished", BF);
            if (crField != null && crField.FieldType == typeof(bool)) crField.SetValue(hero, false);
            var acceptField = t.GetField("acceptingInput", BF);
            if (acceptField != null && acceptField.FieldType == typeof(bool))
                acceptField.SetValue(hero, true);
            var acceptM = t.GetMethod("AcceptInput", BF);
            if (acceptM != null) acceptM.Invoke(hero, null);
            // 恢复运动状态 + FULL_DAMAGE（原生 FinishedEnteringScene 同样做这两步）
            try
            {
                var smsM = t.GetMethod("SetStartingMotionState", BF, null, System.Type.EmptyTypes, null);
                if (smsM != null) smsM.Invoke(hero, null);
            }
            catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][FORCErecover] SetStartingMotionState: {e.Message}"); }
            try
            {
                var dmgM = t.GetMethod("SetDamageMode", BF, null, new[] { typeof(int) }, null);
                if (dmgM != null) dmgM.Invoke(hero, new object[] { 0 });   // DamageMode.FULL_DAMAGE=0
            }
            catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][FORCErecover] SetDamageMode: {e.Message}"); }
            // 5) 重力/kinematic：平移但 y 恒 0 的根因
            var rb = hero.GetComponent<Rigidbody2D>();
            float normalG = hero.DEFAULT_GRAVITY > 0.01f ? hero.DEFAULT_GRAVITY : 1f;
            if (rb != null)
            {
                if (rb.isKinematic) rb.isKinematic = false;
                if (rb.gravityScale <= 0.01f) rb.gravityScale = normalG;
                var pgsF = t.GetField("prevGravityScale", BF);
                if (pgsF != null) pgsF.SetValue(hero, normalG);
            }
            // 【2026-12-22 蒸汽不再造成伤害根治】原生 DieFromHazard 会调用
            // heroBox.HeroBoxOff() + playerData.disablePause=true + layer=2 +
            // cameraCtrl.FreezeInPlace(true)，但原生链若被中途打断（没有走到
            // HazardRespawnReset/FinishedEnteringScene）这些位永不复位，HeroBox
            // 关闭 → 蒸汽/敌人以后连伤害都打不到。这里统一补齐宿主层的全部复位。
            RestoreHostHazardFields(hero);

            // 快照日志：下次可直接确认每个闸门状态，不再靠猜
            MegaManXPlugin.Log?.LogWarning(
                "[MMX][FORCErecover] restored all gates | " +
                $"hero_state={hsField?.GetValue(hero)} " +
                $"acceptingInput={acceptField?.GetValue(hero)} " +
                $"inPos={inPosField?.GetValue(hero)} " +
                $"transitioning={transField?.GetValue(cs)} " +
                $"hazardRespawning={ct.GetField("hazardRespawning", BF)?.GetValue(cs)} " +
                $"HeroLockState={lockProp?.GetValue(hero, null)} " +
                $"controlReqlinquished={crField?.GetValue(hero)} " +
                $"transitionState={tsField?.GetValue(hero)} " +
                $"gravity={rb?.gravityScale:0.000} kinematic={rb?.isKinematic}");
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][FORCErecover] failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【2026-12-22】补齐原生 DieFromHazard / PlayerDeadFromHazard 设置、但
    /// 中断时没人复位的宿主层字段。对齐 HazardRespawnReset()(53600) 与
    /// FinishedEnteringScene()(55554)：HeroBoxNormal / disablePause / layer / renderer /
    /// cameraCtrl.FreezeInPlace(false) / hazardRespawningHero。
    /// </summary>
    internal static void RestoreHostHazardFields(HeroController hero)
    {
        if (hero == null) return;
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            // 1) HeroBox：DieFromHazard 的 HeroBoxOff() 把 BoxCollider2D.enabled=false，
            //    这就是"蒸汽不再对人物造成伤害"的直接原因。HeroBoxNormal() 恢复碰撞盒尺寸+启用。
            var hb = hero.heroBox;
            if (hb != null)
            {
                var normal = hb.GetType().GetMethod("HeroBoxNormal", BF, null, System.Type.EmptyTypes, null);
                if (normal != null) normal.Invoke(hb, null);
                else
                {
                    var boxF = hb.GetType().GetField("box", BF);
                    var box = boxF != null ? boxF.GetValue(hb) as UnityEngine.BoxCollider2D : null;
                    if (box != null) box.enabled = true;
                }
            }
            // 2) disablePause（DieFromHazard 设 true，FinishedEnteringScene 设 false）
            if (hero.playerData != null) hero.playerData.disablePause = false;
            // 3) layer：HazardRespawnReset 权威值是 9（DieFromHazard 改为 2）
            hero.gameObject.layer = 9;
            // 4) 大黄蜂本体 renderer 不在这里放行：接管期它必须保持隐藏，
            //    放行一帧会让大黄蜂原模型叠在洛克人偶上闪一下（OnPreCullSuppressHornet
            //    会持续压 forceRenderingOff）；交还后 Patch_LockHornetRendererEnabled 自动放行。
            // 5) camera 冻结与 GameManager 重生标记
            object gm = GetGameManager();
            if (gm != null)
            {
                var hrh = gm.GetType().GetField("hazardRespawningHero", BF);
                if (hrh != null && hrh.FieldType == typeof(bool)) hrh.SetValue(gm, false);
            }
            RestoreCameraFollow();
            // 6) 停掉可能残留的原生 hazardRespawnRoutine，防止它稍后重新写坏状态
            var routineF = typeof(HeroController).GetField("hazardRespawnRoutine", BF);
            if (routineF != null && routineF.GetValue(hero) is UnityEngine.Coroutine oldRoutine)
            {
                try { hero.StopCoroutine(oldRoutine); } catch { }
                routineF.SetValue(hero, null);
            }
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][HOSTrestore] failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【2026-12-22 换回大黄蜂镜头不跟随根治】原生相机冻结的完整配对解冻。
    /// 反编译铁证：CameraController.FreezeInPlace(true) = SetMode(0) + camTarget.FreezeInPlace()
    /// （后者把 CameraTarget.mode 置 3=冻结跟随目标）；而 FreezeInPlace(false) 只 SetMode(0)，
    /// 从不调 CameraTarget.EndFreeMode() → CameraTarget.mode 恒为 3，角色在动但镜头停在原地。
    /// 原生权威解冻是 CameraController.StopFreeze(true) = SetMode(1) + camTarget.EndFreeMode()
    /// （mode=0 恢复跟随、IsFreeModeManual=false、重挂 CurrentLockArea）。
    /// </summary>
    internal static void RestoreCameraFollow()
    {
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            if (FalconFlightController.InLevelTransition()) return;   // 过场中一律不碰相机
            object gm = GetGameManager();
            if (gm == null) return;
            var cam = gm.GetType().GetProperty("cameraCtrl", BF)?.GetValue(gm, null);
            if (cam == null) return;
            var ct = cam.GetType();
            var target = ct.GetField("camTarget", BF)?.GetValue(cam);
            var modeP = target?.GetType().GetField("mode", BF);
            object modeBefore = modeP != null ? modeP.GetValue(target) : null;

            // 【2026-12-22 收敛】只在实际冻结时解冻：CameraTarget.mode==3 即
            // CameraController.FreezeInPlace(true) 设置的冻结跟随目标。此前巡检每 0.9s
            // 无条件 StopFreeze(true) → SetMode(1)+EndFreeMode 重挂锁区，持续打扰
            // 大黄蜂正常相机/疾跑链路。非冻结态直接返回，交还瞬间仍保证真冻结能解开。
            int targetMode = -1;
            try { targetMode = System.Convert.ToInt32(modeBefore); } catch { }
            if (targetMode != 3)
            {
                MegaManXPlugin.Log?.LogDebug($"[MMX][CAMfollow] skip (not frozen) camMode={ct.GetField("mode", BF)?.GetValue(cam)} camTargetMode={modeBefore}");
                return;
            }

            var stopFreeze = ct.GetMethod("StopFreeze", BF, null, new[] { typeof(bool) }, null);
            if (stopFreeze != null) stopFreeze.Invoke(cam, new object[] { true });
            else ct.GetMethod("FreezeInPlace", BF, null, new[] { typeof(bool) }, null)
                 ?.Invoke(cam, new object[] { false });

            // 兜底：确保 CameraTarget.mode 不为 3（冻结），幂等重挂锁区
            var endFree = target?.GetType().GetMethod("EndFreeMode", BF, null, System.Type.EmptyTypes, null);
            if (endFree != null && modeP != null && System.Convert.ToInt32(modeP.GetValue(target)) == 3)
                endFree.Invoke(target, null);

            object modeAfter = modeP != null ? modeP.GetValue(target) : null;
            MegaManXPlugin.Log?.LogInfo($"[MMX][CAMfollow] restored | camMode={ct.GetField("mode", BF)?.GetValue(cam)} camTargetMode={modeBefore}->{modeAfter}");
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][CAMfollow] failed: {e.Message}");
        }
    }

    // 【2026-12-07 第五轮·恢复即死机制】HazardType 枚举值（反编译 340773）：
    // NON_HAZARD=0, ENEMY=1, SPIKES=2, ACID=3, LAVA=4, PIT=5, COAL=6, ZAP=7,
    // EXPLOSION=8, SINK=9, STEAM=10, RESPAWN_PIT=11, COAL_SPIKES=12。
    // 即死类（会触发 DieFromHazard/黑屏+回记录点）：2,3,4,5,6,7,9,10,11,12。
    // 非即死：0(NON_HAZARD)/1(ENEMY)/8(EXPLOSION) —— 这些走普通扣血，不传送。
    internal static int GetHazardType(object[] args)
    {
        if (args == null || args.Length < 4) return 0;
        object v = args[3];
        if (v == null) return 0;
        // 【v38 根治】args[3] 是装箱的 HazardType 枚举，(int)v 对「装箱枚举」拆箱
        // 必抛 InvalidCastException（C# 铁律：只能拆回原来的枚举类型，不能直接拆成 int），
        // 被 catch 吞掉后恒返回 0 → 蒸汽(hz=10)被误判为 NON_HAZARD → 走普通受击
        // （HURTfeel + FreezeMoment 0.0001 → 人悬空卡死），解耦重生从不触发。
        // 正解：Convert.ToInt32 走 IConvertible，对装箱枚举/int/字符串枚举名都能正确取值；
        // 再补一层枚举名解析兜底（ToString()=="STEAM"）。
        try { return Convert.ToInt32(v); } catch { }
        // 字符串枚举名兜底（不直接引用游戏程序集的 HazardType，避免跨程序集解析失败）
        try
        {
            switch (v.ToString())
            {
                case "SPIKES": return 2;
                case "ACID": return 3;
                case "LAVA": return 4;
                case "PIT": return 5;
                case "COAL": return 6;
                case "ZAP": return 7;
                case "EXPLOSION": return 8;
                case "SINK": return 9;
                case "STEAM": return 10;
                case "RESPAWN_PIT": return 11;
                case "COAL_SPIKES": return 12;
                case "ENEMY": return 1;
                default: return 0;
            }
        }
        catch { }
        return 0;
    }

    internal static bool IsLethalHazard(int hz)
    {
        switch (hz)
        {
            case 2: case 3: case 4: case 5: case 6: case 7:
            case 9: case 10: case 11: case 12:
                return true;
            default:
                return false;
        }
    }

    /// <summary>【v38】即死地形伤害对齐原生 HeroController.TakeDamage switch（反编译 5283-5304）:
    /// LAVA=2 / STEAM=2；SPIKES/ACID/COAL/COAL_SPIKES/ZAP=1；其余即死默认保底 1。</summary>
    internal static int LethalDamageFor(int hz, int raw)
    {
        switch (hz)
        {
            case 4: return 2;   // LAVA
            case 10: return 2;  // STEAM
            case 2: case 3: case 6: case 7: case 12: return 1;
            default: return raw > 0 ? raw : 1;  // PIT/RESPAWN_PIT/SINK 保底 1
        }
    }

    // ---- 【v37】PlayMaker 伤害 action 字段读取（FsmInt/FsmBool 的 Value 属性）----
    private const BindingFlags FsmFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly System.Collections.Generic.Dictionary<string, FieldInfo> _fsmFieldCache
        = new System.Collections.Generic.Dictionary<string, FieldInfo>();

    private static FieldInfo GetFsmField(object inst, string name)
    {
        if (inst == null) return null;
        string key = inst.GetType().FullName + "." + name;
        FieldInfo fi;
        if (_fsmFieldCache.TryGetValue(key, out fi)) return fi;
        var t = inst.GetType();
        while (t != null)
        {
            fi = t.GetField(name, FsmFlags);
            if (fi != null) { _fsmFieldCache[key] = fi; return fi; }
            t = t.BaseType;
        }
        _fsmFieldCache[key] = null;
        return null;
    }

    private static object ReadFsmValue(object inst, string fieldName)
    {
        try
        {
            var fi = GetFsmField(inst, fieldName);
            if (fi == null) return null;
            object fsmVar = fi.GetValue(inst);
            if (fsmVar == null) return null;
            var vp = fsmVar.GetType().GetProperty("Value", FsmFlags);
            return vp != null ? vp.GetValue(fsmVar, null) : null;
        }
        catch { return null; }
    }

    internal static int ReadFsmIntField(object inst, string fieldName, int def)
    {
        object v = ReadFsmValue(inst, fieldName);
        if (v is int) return (int)v;
        if (v != null)
        {
            try { return Convert.ToInt32(v); } catch { }
        }
        return def;
    }

    internal static bool ReadFsmBoolField(object inst, string fieldName, bool def)
    {
        object v = ReadFsmValue(inst, fieldName);
        if (v is bool) return (bool)v;
        return def;
    }

    /// <summary>
    /// 【v41 蒸汽识别根治】非 V2 DamageHeroDirectly 类只有 damager/damageAmount/
    /// spikeHazard/sinkHazard 四个字段（dnfile 实测），没有 hazardType/steam 字段，
    /// 所以字段兜底永远读不到蒸汽。蒸汽喷口的真实身份藏在伤害源 damager 指向的
    /// GameObject 上：它带 VentRegion 组件（dnfile 确认存在，含 HeroHazardDeath），
    /// 或名字含 steam/vent/geyser。这里读伤害源对象来判定，命中即 hz=10(STEAM)。
    /// 读不到返回 -1，让调用方继续走字段兜底。
    /// </summary>
    internal static int DetectDamagerHazard(object action)
    {
        try
        {
            // damager 是 FsmGameObject；owner 模式下 .Value 可能为 null，
            // 正解（参考小骑士 mod）是 Fsm.GetOwnerDefaultTarget(damager)。
            UnityEngine.GameObject go = null;
            UnityEngine.GameObject ownerGo = null;
            var fsmProp = action.GetType().GetProperty("Fsm", FsmFlags);
            object fsm = fsmProp != null ? fsmProp.GetValue(action, null) : null;
            // 【v52】除 damager 外再读 FSM owner（敌人本体通常挂在 action 所属 FSM 上）。
            if (fsm != null)
            {
                var gop = fsm.GetType().GetProperty("gameObject", FsmFlags);
                ownerGo = gop != null ? gop.GetValue(fsm, null) as UnityEngine.GameObject : null;
            }
            var dmgrField = GetFsmField(action, "damager");
            object dmgr = dmgrField != null ? dmgrField.GetValue(action) : null;
            if (fsm != null && dmgr != null)
            {
                var godt = fsm.GetType().GetMethod("GetOwnerDefaultTarget", FsmFlags);
                if (godt != null)
                {
                    var pars = godt.GetParameters();
                    if (pars.Length == 1 && pars[0].ParameterType.IsInstanceOfType(dmgr))
                        go = godt.Invoke(fsm, new object[] { dmgr }) as UnityEngine.GameObject;
                }
            }
            if (go == null && dmgr != null)
            {
                var vp = dmgr.GetType().GetProperty("Value", FsmFlags);
                go = vp != null ? vp.GetValue(dmgr, null) as UnityEngine.GameObject : null;
            }
            string nm = go != null ? (go.name ?? "") : "<NULL>";
            string ownerNm = ownerGo != null ? (ownerGo.name ?? "") : "<NULL>";
            // 【v143 定案】反转默认口径：白名单识别蒸汽，其余一律 ENEMY(1)。
            // v43「未识别=蒸汽」的黑名单口径已连续两次翻车：
            //   · v142 Trobbio Tornado(Clone)（Boss 召唤物，无 HealthManager/owner=<NULL>）
            //   · v143 Bellway_Centipede_Arena 的 Slash Collider（蜈蚣 Boss 挥砍，同样无标签）
            // 二者都落到默认 hz=10(STEAM) → 黑屏传送到记录点。Boss 招式名无穷无尽，
            // 黑名单补不完。历史日志铁证蒸汽伤害源对象名就是 'Damager'（vent=False kw=False），
            // 因此改为只把明确的蒸汽特征升级为 hz=10，其余默认普通伤害，绝不误传送。
            bool enemy = IsEnemyDamageSource(go) || IsEnemyDamageSource(ownerGo)
                      || IsBossSummonDamageSource(go) || IsBossSummonDamageSource(ownerGo);
            bool vent = false;
            try { vent = (go != null && go.GetComponent("VentRegion") != null); } catch { }
            string low = nm.ToLowerInvariant();
            bool kw = low.Contains("steam") || low.Contains("vent")
                   || low.Contains("geyser") || low.Contains("hazard");
            // 【v147】Boss 抓取投技的 damager 也叫 'Damager'，与蒸汽喷口重名。
            // Boss 发起抓取前必查询 CanTakeDamage（LastBossGrabQueryAt），1.5s 窗口内
            // 的同名 'Damager' 一律按 ENEMY 处理，只扣血不黑屏传送；窗口外仍按蒸汽默认传送。
            bool grabWindow = Time.unscaledTime - NovaInvulnShared.LastBossGrabQueryAt < 1.5f;
            bool steam = vent || kw || (low == "damager" && !grabWindow);
            string chain = "", comps = "";
            try
            {
                if (go != null)
                {
                    var tr = go.transform;
                    for (int ci = 0; tr != null && ci < 5; ci++, tr = tr.parent)
                        chain += (ci > 0 ? "/" : "") + tr.gameObject.name;
                    var cs = go.GetComponents<Component>();
                    for (int ci = 0; ci < cs.Length; ci++)
                        if (cs[ci] != null) comps += (comps.Length > 0 ? "," : "") + cs[ci].GetType().Name;
                }
            }
            catch { }
            MegaManXPlugin.Log?.LogInfo($"[MMX][DMGsrc] damager='{nm}' owner='{ownerNm}' enemy={enemy} vent={vent} kw={kw} grabWin={grabWindow} steam={steam} chain='{chain}' comps=[{comps}]");
            if (steam) return 10;  // HazardType.STEAM —— 默认传送链
            return 1;              // HazardType.ENEMY —— 普通受击，只扣血不传送
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][DMGsrc] detect failed: {e.Message}");
            return -1;
        }
    }

    /// <summary>【v53】照 KIS PatchDamageHeroDirectly：短路原生 action 后必须调 Finish()，
    /// 否则敌人 FSM 永远卡在攻击状态，后续投技/攻击不再触发（用户"投技打不中洛克人"）。</summary>
    internal static void FinishDamageAction(object action, string tag)
    {
        if (action == null) return;
        try
        {
            var m = action.GetType().GetMethod("Finish", BindingFlags.Instance | BindingFlags.Public);
            if (m != null) m.Invoke(action, null);
            else MegaManXPlugin.Log?.LogWarning($"[MMX][FINISH] {tag}: Finish() not found");
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][FINISH] {tag} failed: {e.Message}");
        }
    }

    /// <summary>【v142】Boss 投技/召唤物伤害源识别：这类对象自身没有 HealthManager 或
    /// Enemy 标签，也不是玩家挂点的子物体，只能靠名称特征识别。
    /// 日志铁证：Trobbio Tornado(Clone) owner=<NULL> enemy=False → 被 v43 默认 hz=10
    /// 误判为蒸汽，触发 [HAZARDexit] 黑屏传送到记录点。只认明确的 Boss/投技关键词，
    /// 不碰蒸汽伤害源名 "Damager"，保持「蒸汽默认传送」口径不变。</summary>
    private static bool IsBossSummonDamageSource(UnityEngine.GameObject go)
    {
        if (go == null) return false;
        string low = (go.name ?? "").ToLowerInvariant();
        if (low.Length == 0) return false;
        string[] keys = { "trobbio", "tornado", "summon", "minion", "boss", "throw", "grab" };
        for (int i = 0; i < keys.Length; i++)
            if (low.Contains(keys[i])) return true;
        return false;
    }

    /// <summary>【v52】伤害源（或其父链/FSM owner）是否属于敌人：有 HealthManager 或 Enemy 标签。</summary>
    private static bool IsEnemyDamageSource(UnityEngine.GameObject go)
    {
        if (go == null) return false;
        try
        {
            var t = go.transform;
            for (int i = 0; t != null && i < 6; i++, t = t.parent)
            {
                var g = t.gameObject;
                // 本作未定义 "Enemy" tag，CompareTag 会刷 "Tag: Enemy is not defined."
                if (g.tag == "Enemy") return true;
                if (g.GetComponent("HealthManager") != null) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 【v37】接管期统一结算 PlayMaker action 的直接伤害：转发洛克人扣血、
    /// 即死地形触发解耦重生、清 no_input 残留，并吞掉原生 action（不让它设卡死状态）。
    /// 返回值直接作为 Harmony Prefix 的返回值（false=短路原生）。
    /// </summary>
    internal static bool TakeOverDirectDamage(object action, int dmg, int hz, string tag)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        // 影甲尖刺/即死地形免疫：完全吞掉
        if (ShadowSpikeImmune(hz))
        {
            LogBlock($"{tag}->shadow immune hz={hz}");
            return false;
        }
        var hero = HeroController.instance;
        // 【v82】照宿主原生 DamageHeroDirectly.OnEnter / KIS：短接前清 isInvincible。
        // 该位残留 true 会让 Boss 后续用 isInvincible 判定的攻击/抓取拒绝命中。
        try
        {
            var pd = HeroController.instance != null ? HeroController.instance.playerData : null;
            if (pd != null) pd.isInvincible = false;
        }
        catch { }
        bool lethal = IsLethalHazard(hz);
        // 即死地形伤害对齐原生 TakeDamage switch（反编译 5275）：
        // LAVA=2, STEAM=2, SPIKES/ACID/COAL/COAL_SPIKES/ZAP=1。
        // action 传入的 damageAmount 常为 0 或不准确，用 hazard 类型校准，保证蒸汽必扣血。
        if (lethal)
            dmg = LethalDamageFor(hz, dmg);   // 【v38】统一口径（LAVA/STEAM=2，其余=1）
        // 【v40】不限流诊断：即死地形/每次直接伤害都打，便于实测一次抓准入口+hz
        MegaManXPlugin.Log?.LogInfo($"[MMX][DMGentry] {tag} dmg={dmg} hz={hz} lethal={lethal} armor={TuningConfig.Values.xArmorVisual}");
        if (dmg > 0 && hero != null)
            HeroSwitchService.Instance.ApplyXDamage(dmg, hero, false, lethal);
        if (lethal)
        {
            // 【v39】先清掉原生 action 短路前可能写下的 no_input/doingHazardRespawn 残留，
            // 再触发原生 DieFromHazard 链（它会重新设这些状态并在 HazardRespawnReset 正规复位）。
            // 顺序不能反：TriggerHazardRespawn 之后绝不能再 Clear，否则把原生链刚设的状态清掉。
            if (hero != null) ClearStuckHazardRespawn(hero);
            TriggerHazardRespawn(hz);
        }
        else if (hero != null)
        {
            // 普通敌人伤害：清残留（原生 action 被短路前可能已写过 no_input）
            ClearStuckHazardRespawn(hero);
        }
        return false;   // 永远不让原生 DamageHeroDirectly.OnEnter 跑（它是卡死+漏扣血源头）
    }

    /// <summary>
    /// 【v32 用户定案】影甲(忍者甲)免疫尖刺/危险地形伤害，可站在刺上。
    /// 只在洛克人接管 + 影甲外观(xArmorVisual==2) + 开关开启时对「即死 hazard」生效；
    /// 普通敌人伤害照常扣血（不是全无敌）。放在 HeroBox 入队口 + TakeDamage 两处共用。
    /// </summary>
    internal static bool ShadowSpikeImmune(int hz)
    {
        if (hz == 0 || hz == 1 || hz == 8) return false;   // 非即死类：普通伤害，不免疫
        // 【v40】蒸汽(hz=10)例外：用户定案"蒸汽走丝之歌原生黑屏传送"，影甲也要照常
        // 黑屏传送，不再吞掉。旧版 shadowSpikeImmunity 对 hz=10 返回 true → 蒸汽被
        // 完全吞掉（不扣血+不黑屏）= 用户实测"碰到蒸汽但没黑屏"。影甲免疫只保留
        // 尖刺/酸/电/坑等可站立的地形；蒸汽属于强制即死传送类。
        if (hz == 10) return false;
        if (TuningConfig.Values.xArmorVisual != 2
            || TuningConfig.Values.shadowSpikeImmunity <= 0) return false;
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return false;
        return true;
    }

    // 【2026-12-07 第八轮·完全解耦重构】彻底不再调用原生 HeroController.DieFromHazard。
    // 反编译铁证——原生链做三件毒事，全部污染大黄蜂本体、打断接管：
    //   ① DieFromHazard 设 cState.hazardDeath=true + SetState(no_input) + renderer off +
    //      layer=2 + heroBox off + recoiling → 大黄蜂受击姿态卡死、交还后动不了；
    //   ② 播 woundAudioTable.SpawnAndPlayOneShot(Vector3)（2 参重载）→ 大黄蜂受伤语音；
    //   ③ PlayerDeadFromHazard → PlayMakerFSM.BroadcastEvent("HAZARD RELOAD") +
    //      GameManager.HazardRespawn() → EnterHero() → 场景重载 → 接管状态被冲掉变回大黄蜂。
    // 正解：只借用宿主 screenFader 的纯视觉事件（HAZARD FADE 黑屏 / HAZARD RESPAWN 淡入），
    // 自己把角色传送到记录点，全程不设任何 hazard 状态位、不重载场景 —— 洛克人接管保持。
    private static float _nextHazardTrigger;
    private static bool _hazardExitRunning;
    private static System.Reflection.MethodInfo _dieFromHazardMethod;   // 【v39】原生 DieFromHazard 协程
    private static System.Reflection.MethodInfo _tryFindGroundMethod;
    private static System.Reflection.FieldInfo _screenFaderField;
    private static System.Reflection.MethodInfo _fsmSendEventMethod;
    private static System.Reflection.MethodInfo _fsmSendEventSafeMethod;
    private static System.Reflection.FieldInfo _hazardRespawnLocField;

    internal static void TriggerHazardRespawn(int hazardType)
    {
        // 【2026-12-22 大黄蜂防卡死硬门控】本函数只服务"洛克人接管期"的限频/自驱链。
        // 非接管期（大黄蜂本体）一律直接返回：调用方 TakeOverDirectDamage / TakeDamage
        // 的 Prefix 在 !ActiveTakeover 时已放行原生伤害链，由宿主原生 DieFromHazard →
        // HazardRespawnReset 权威复位，绝不会被限频吞掉传送、也不会残留 no_input/HeroBoxOff。
        // 未来即使加入"蒸汽只扣血不传送"开关，也必须保持此门控：开关仅作用于接管期。
        if (!HeroVisualController.ActiveTakeover) return;
        // 【2026-12-22 纠正】上一版在 !ActiveTakeover（双死已交还）时 skip 原生链是错的：
        // 日志铁证——跳过后大黄蜂原地卡死，必须"再次触发蒸汽"才恢复，因为只有原生链里的
        // HazardRespawnReset()（反编译 53600）才会权威复位 hazardDeath/no_input/recoiling/
        // doubleJumped/airDashed/heroBox/gravity 全部残留。交还态同样需要这条链完成传送+复位。
        // 视觉层的打架由 RespawnGuard 统一处理（HeroVisualController 已 lock 人偶可见），
        // 不再靠"跳过整条链"来解决——那是把正常复位也一起砍掉了。
        // 【v39 参考小骑士 mod + 回归解耦前基线】走丝之歌原生即死链：
        //   DieFromHazard(no_input/死亡特效/wound[已静音]) → PlayerDeadFromHazard
        //   (HAZARD FADE 黑屏 → 0.65s → HAZARD RELOAD → HeroController.HazardRespawn
        //    传送回记录点 + HazardRespawnReset 复位 → HAZARD RESPAWN 淡入)。
        // v36-v38 自拼的 TakeoverHazardExitRoutine 因 FreezeMoment/状态位残留导致
        // "空中飘 + 动不了 + 黑屏不亮"，且和原生逻辑相反。这里改回原生链，
        // 四个拦截补丁在接管期放行（见 Patch_NovaStrikeDieFromHazard 等）。
        // ===== 【2026-12-22 可利用特性：蒸汽只扣血不传送】=====
        // 开关开启（可选，默认关闭）：接管期蒸汽全程只由 ApplyXDamage 扣 X 血（2 点），
        // 绝不触发黑屏传送，也不设任何 guard/no_input/HeroBoxOff → 可稳定利用。
        // 因自驱链从不调用 HeroBoxOff，受击盒全程开着，不会卡死。
        // 非接管期已在上面的硬门控返回，大黄蜂仍走原生即死链，永不受本开关影响。
        if (TuningConfig.Values.steamDamageOnlyNoTeleport != 0)
        {
            _nextHazardTrigger = 0f;
            MegaManXPlugin.Log?.LogInfo(
                $"[MMX][HAZARDexit] damage-only hz={hazardType} (takeover steam damage, no teleport; Hornet native chain untouched)");
            return;
        }
        // 开关关闭：每次有效蒸汽命中都走传送（不做 1传送/2不传送/3传送 交替）。
        // 仅 0.4s 防同一帧两条伤害入口重入；X 独立无敌 1.2s 天然防止连闪。
        if (Time.unscaledTime < _nextHazardTrigger)
        {
            MegaManXPlugin.Log?.LogInfo(
                $"[MMX][HAZARDexit] reentry skip hz={hazardType} remain={_nextHazardTrigger - Time.unscaledTime:0.00}s");
            return;
        }
        _nextHazardTrigger = Time.unscaledTime + 0.4f;
        BeginHazardRespawnGuard(2.0f);
        NovaInvulnShared.NextPostHazardRecoverAt = Time.unscaledTime + 2.4f;
        // ===== 【2026-12-22 终版·接管期自驱黑屏传送链】=====
        // 日志铁证：原生 DieFromHazard 起来后（ENUM-started），PlayerDeadFromHazard 的
        // WaitForSeconds(0.65) 经常走不完 / HAZARD RELOAD 分支不触发 → 没有黑屏传送；
        // 而 DieFromHazard 开头已经执行 heroBox.HeroBoxOff() + disablePause=true + layer=2，
        // 没有 HazardRespawnReset 来复位 → 之后蒸汽连伤害都打不到。
        // 现在接管期完全不再调用原生 DieFromHazard（四个原生补丁也同步短路），改走
        // TakeoverHazardExitRoutine：同样的 HAZARD FADE 黑屏 → unscaled 0.65s →
        // 传送到 hazardRespawnLocation → HazardRespawnReset + 全闸门复位 → HAZARD RESPAWN 淡入。
        // 全程不依赖 scaled time / 场景重载 / 原生未完成链，HeroBox 永远会被恢复。
        if (_hazardExitRunning)
        {
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] skip: routine already running hz={hazardType}");
            return;
        }
        var hero = HeroController.instance;
        if (hero == null) return;
        try { hero.StartCoroutine(TakeoverHazardExitRoutine()); }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] start failed: {e.Message}");
            RestoreHostHazardFields(hero);
        }
        MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] started hz={hazardType} takeover={HeroVisualController.ActiveTakeover}");
    }

    /// <summary>解耦版即死表现：黑屏 → 传送到记录点 → 淡入。不碰宿主 hazard 状态机/场景重载。</summary>
    private static System.Collections.IEnumerator TakeoverHazardExitRoutine()
    {
        _hazardExitRunning = true;
        bool fadeInDone = false;   // 【v15】finally 兜底用：正常淡入完成才置 true
        try
        {
            var hero = HeroController.instance;
            if (hero == null) yield break;

            // 1) 黑屏：只发 screenFader 纯视觉事件，绝不广播 HAZARD RELOAD（那会触发场景重载）
            object gm = GetGameManager();
            object fsm = gm != null ? GetScreenFader(gm) : null;
            SendFsmEvent(fsm, "HAZARD FADE");
            MegaManXPlugin.Log?.LogInfo("[MMX][DECOUPLE] HAZARD FADE (visual only)");

            // 【v36】受击顿帧不拖死重生流程】xHurtFreezeTargetSpeed=0.0001 会把 timeScale
            // 压到近 0；WaitForSeconds 是 scaled time，会被拖成数秒→人物黑屏动不了（用户实测蒸汽）。
            // 解耦重生的黑屏/传送/淡入是纯表现流程，必须走 unscaled，跟 v33 换人时停同一铁律。
            yield return new WaitForSecondsRealtime(0.65f);

            hero = HeroController.instance;
            if (hero == null) yield break;

            // 【v144】补齐原版 HeroController.TakeDamage(5849-5881) + HazardRespawn(8111-8124)
            // 的场景恢复链：Boss 特殊场地（如 Shellwood_11b_Memory）掉刺后，原版会先按入口门
            // 更新 playerData.hazardRespawnLocation，再发 HAZARD RESPAWN PRE RESTORE / PRE 并调
            // HazardRespawnRestore.OnPrePosition，场地里"升起的地面平台"正是靠这条链复位/升起。
            // 过去只发 HAZARD FADE + SetPosition，平台不升起 → TryFindGroundPoint 只能落在
            // 刺下方的旧记录点 (18.42, 86.10) → 掉刺→传送→再掉刺循环。
            gm = GetGameManager();
            // 【v149】对齐原版 HeroController.TakeDamage(5849-5881)：只有在"刚重生 0.5s 内
            // 再次即死"时才把 hazardRespawnLocation 刷新成入口门；Boss 场地的临时升起平台
            // 由 HazardRespawnTrigger 提前写入 playerData.hazardRespawnLocation，
            // v144 无条件刷入口门会把落点从临时平台改回场景初始入口（用户实测）。
            LogHazardRespawnMarkers("before");
            if (ShouldRefreshEntryHazardRespawnMarker(hero))
                RefreshEntryHazardRespawnMarker(gm);
            LogHazardRespawnMarkers("after");
            SendEventRegister("HAZARD RESPAWN PRE RESTORE");
            CallHazardRespawnRestorePrePosition();
            SendEventRegister("HAZARD RESPAWN PRE");
            yield return new WaitForSecondsRealtime(0.30f);   // 黑屏期间给平台升起/复位留足时间

            // 2) 传送到记录点（TryFindGroundPoint + hazardRespawnLocation），不重载场景
            //    找不到记录点时留在原地并照常复位+淡入，绝不 yield break 把复位跳过。
            Vector2 pos;
            bool foundRespawn = TryGetRespawnPoint(hero, out pos);
            if (!foundRespawn)
            {
                var pd = PlayerData.instance;
                object loc = pd != null && _hazardRespawnLocField != null
                    ? _hazardRespawnLocField.GetValue(pd) : null;
                foundRespawn = TryObjectToVector2(loc, out pos);
            }
            if (!foundRespawn)
            {
                pos = new Vector2(hero.transform.position.x, hero.transform.position.y);
                MegaManXPlugin.Log?.LogWarning("[MMX][HAZARDexit] no respawn marker, keep current position");
            }
            hero.transform.position = new Vector3(pos.x, pos.y, hero.transform.position.z);
            var rb = hero.GetComponent<Rigidbody2D>();
            if (rb != null) { rb.isKinematic = false; rb.linearVelocity = Vector2.zero; }
            // 【v148】照原版 GameManager.HazardRespawn() 复位相机：Boss 场地传送点可能
            // 远离当前 CameraLockArea，若相机继续锁在旧锁区/不跟随，人物在画面外 → 黑屏。
            RestoreCameraAfterHazardRespawn(gm, pos);
            // 【2026-12-22】调用宿主权威复位 HazardRespawnReset()（HeroBoxNormal /
            // cState.hazardDeath / onGround / ResetAttacks / ResetInput / layer=9），
            // 再用 ForceRecoverNoInput 清掉它顺带设的 hazardRespawning / no_input 等闸门。
            try
            {
                var hrr = typeof(HeroController).GetMethod("HazardRespawnReset",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, System.Type.EmptyTypes, null);
                if (hrr != null) hrr.Invoke(hero, null);
            }
            catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] HazardRespawnReset: {e.Message}"); }
            // 只有传送落地这一刻才复位跳跃位，确保蒸汽后能正常二段跳，且不会无限二段跳。
            ForceRecoverNoInput(hero, resetAirMoves: true);
            // 【v14】原生 HazardRespawn 在传送前后各 SetPosition 一次并 StartInvulnerable；
            // 接管期给 3.8s 无敌（> 3.6s 触发限频），站蒸汽里不再反复黑屏闪烁。
            StartNativeInvulnerable(hero, 3.8f);
            ClearStuckHazardRespawn(hero);
            // 落地即刻恢复 HeroBox/layer=9，让场地里的 HazardRespawnTrigger 能正常更新重生点
            RestoreHostHazardFields(hero);
            SendEventRegister("HAZARD RESPAWNED");   // VentRegion 等环境组件恢复 active
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] teleported to respawn {pos} (found={foundRespawn}) + full reset + native invuln");

            yield return new WaitForEndOfFrame();
            hero.transform.position = new Vector3(pos.x, pos.y, hero.transform.position.z);
            if (rb != null) rb.linearVelocity = Vector2.zero;

            // 3) 淡入：只调一次官方 GameManager.FadeSceneIn()（它内部已发一次
            //    SCENE FADE IN）。旧版额外再发 HAZARD RESPAWN + 4× SCENE FADE IN，
            //    导致 fader 反复重启淡入 → 用户实测"画面会闪很多次"。
            yield return new WaitForSecondsRealtime(0.3f);   // 【v36】unscaled：不受受击顿帧拖长
            gm = GetGameManager();
            FadeInAfterHazardRespawn(gm);
            fadeInDone = true;
            // 【v148】黑屏兜底：再等 0.9s 若 fader 仍全黑（Scene FSM 又发了黑场事件），
            // 用原生 ScreenFaderUtils.SetColour(Color.clear) 直接清黑，绝不留在黑屏。
            yield return new WaitForSecondsRealtime(0.9f);
            if (IsScreenBlack() && !FalconFlightController.InLevelTransition())
            {
                ForceClearScreenFader();
                MegaManXPlugin.Log?.LogWarning("[MMX][HAZARDexit] still black after fade-in -> forced clear");
            }
        }
        finally
        {
            // 【v15 防黑屏铁底】正常淡入因任何异常/提前 yield break 未跑完时，
            // 这里同步补发淡入事件，保证屏幕一定亮回来（幂等，重复发无害）。
            if (!fadeInDone) EmergencyFadeIn();
            // 【2026-12-22】无论协程成功/异常/提前退出，HeroBox 必须恢复，绝不留
            // "蒸汽以后打不到人"的永久残废态。
            var h = HeroController.instance;
            if (h != null) RestoreHostHazardFields(h);
            _hazardExitRunning = false;
        }
    }

    /// <summary>v15：异常路径下的同步淡入兜底，绝不让屏幕停在黑屏。</summary>
    private static void EmergencyFadeIn()
    {
        try
        {
            object gm = GetGameManager();
            FadeInAfterHazardRespawn(gm);
            MegaManXPlugin.Log?.LogWarning("[MMX][DECOUPLE] EmergencyFadeIn (exception path)");
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][DECOUPLE] EmergencyFadeIn failed: {e.Message}");
        }
    }

    /// <summary>【v148】即死黑屏后的权威淡入：原生 HazardRespawn() 末尾发的是
    /// screenFader_fsm "HAZARD RESPAWN"（不是场景切换的 "SCENE FADE IN"）。
    /// 两个事件都发，覆盖 fader 处于任一状态的情况。</summary>
    private static void FadeInAfterHazardRespawn(object gm)
    {
        object fsm = gm != null ? GetScreenFader(gm) : null;
        SendFsmEvent(fsm, "HAZARD RESPAWN");
        CallGameManagerFadeSceneIn(gm);
        MegaManXPlugin.Log?.LogInfo("[MMX][HAZARDexit] FadeSceneIn (HAZARD RESPAWN + SCENE FADE IN)");
    }

    /// <summary>【v148】原生 GameManager.HazardRespawn() 的相机复位：
    /// cameraCtrl.ResetStartTimer() + camTarget.mode=FOLLOW_HERO + SnapTo(落点)。
    /// 否则 Boss 场地的重生点在旧 CameraLockArea 之外时，镜头停在旧锁区（黑场/看不到人）。</summary>
    private static void RestoreCameraAfterHazardRespawn(object gm, Vector2 pos)
    {
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            if (gm == null) return;
            var cam = gm.GetType().GetProperty("cameraCtrl", BF)?.GetValue(gm, null);
            if (cam == null) return;
            var ct = cam.GetType();
            var target = ct.GetField("camTarget", BF)?.GetValue(cam);
            if (target != null)
            {
                var freeP = target.GetType().GetProperty("IsFreeModeManual", BF);
                bool free = freeP != null && freeP.GetValue(target, null) is bool b && b;
                if (!free)
                {
                    var modeF = target.GetType().GetField("mode", BF);
                    if (modeF != null && modeF.FieldType.IsEnum)
                    {
                        foreach (var n in System.Enum.GetNames(modeF.FieldType))
                            if (n == "FOLLOW_HERO") { modeF.SetValue(target, System.Enum.Parse(modeF.FieldType, n)); break; }
                    }
                }
            }
            ct.GetMethod("ResetStartTimer", BF, null, System.Type.EmptyTypes, null)?.Invoke(cam, null);
            ct.GetMethod("SnapTo", BF, null, new[] { typeof(float), typeof(float) }, null)
              ?.Invoke(cam, new object[] { pos.x, pos.y });
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] camera reset+snap to {pos}");
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] RestoreCameraAfterHazardRespawn: {e.Message}"); }
    }

    private static bool IsScreenBlack()
    {
        const BindingFlags BF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var t = typeof(HeroController).Assembly.GetType("ScreenFaderUtils");
            var p = t?.GetProperty("IsInBlack", BF);
            return p != null && p.GetValue(null, null) is bool b && b;
        }
        catch { return false; }
    }

    private static void ForceClearScreenFader()
    {
        const BindingFlags BF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var t = typeof(HeroController).Assembly.GetType("ScreenFaderUtils");
            var m = t?.GetMethod("SetColour", BF, null, new[] { typeof(UnityEngine.Color) }, null);
            m?.Invoke(null, new object[] { UnityEngine.Color.clear });
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] ForceClearScreenFader: {e.Message}"); }
    }

    private static object GetGameManager()
    {
        try
        {
            var t = typeof(HeroController).Assembly.GetType("GameManager");
            if (t == null) return null;
            const BindingFlags BF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var f = t.GetField("instance", BF);
            if (f != null) return f.GetValue(null);
            var p = t.GetProperty("instance", BF);
            return p != null ? p.GetValue(null, null) : null;
        }
        catch { return null; }
    }

    private static object GetScreenFader(object gm)
    {
        try
        {
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            // screenFader_fsm 是自动属性（GameManager 346 行 { get; private set; }），不是字段
            var prop = gm.GetType().GetProperty("screenFader_fsm", BF);
            if (prop != null) return prop.GetValue(gm, null);
            if (_screenFaderField == null)
                _screenFaderField = gm.GetType().GetField("screenFader_fsm", BF);
            return _screenFaderField != null ? _screenFaderField.GetValue(gm) : null;
        }
        catch { return null; }
    }

    private static void SendFsmEvent(object fsm, string evt)
    {
        if (fsm == null) return;
        try
        {
            // 【v14】原生全用 SendEventSafe（HeroController 7383 / GameManager 3410）。
            // 旧代码用 SendEvent，FSM 处于过渡态时事件会被吞，黑屏后收不到淡入 → 永久黑屏。
            if (_fsmSendEventSafeMethod == null)
                _fsmSendEventSafeMethod = fsm.GetType().GetMethod("SendEventSafe",
                    new[] { typeof(string) });
            if (_fsmSendEventSafeMethod != null)
            {
                _fsmSendEventSafeMethod.Invoke(fsm, new object[] { evt });
                return;
            }
            if (_fsmSendEventMethod == null)
                _fsmSendEventMethod = fsm.GetType().GetMethod("SendEvent",
                    new[] { typeof(string) });
            if (_fsmSendEventMethod != null) _fsmSendEventMethod.Invoke(fsm, new object[] { evt });
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][DECOUPLE] SendFsmEvent({evt}) failed: {e.Message}");
        }
    }

    /// <summary>照原生 HeroController.HazardRespawn 7345 行补一段短无敌，防传送点贴刺二次触发。</summary>
    private static void StartNativeInvulnerable(HeroController hero, float? seconds = null)
    {
        if (hero == null) return;
        try
        {
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var t = typeof(HeroController);
            var invField = t.GetField("INVUL_TIME", BF);
            float baseInv = invField != null && invField.FieldType == typeof(float)
                ? (float)invField.GetValue(hero) : 0.6f;
            var m = t.GetMethod("StartInvulnerable", BF, null, new[] { typeof(float) }, null);
            if (m != null) m.Invoke(hero, new object[] { seconds ?? (baseInv * 2f + 0.3f) });
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][DECOUPLE] StartInvulnerable failed: {e.Message}");
        }
    }

    /// <summary>调官方 GameManager.FadeSceneIn()，一次覆盖 cameraCtrl.FadeSceneIn + SCENE FADE IN。</summary>
    private static void CallGameManagerFadeSceneIn(object gm)
    {
        if (gm == null) return;
        try
        {
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var m = gm.GetType().GetMethod("FadeSceneIn", BF, null, System.Type.EmptyTypes, null);
            if (m != null) m.Invoke(gm, null);
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][DECOUPLE] FadeSceneIn failed: {e.Message}");
        }
    }

    /// <summary>【v149】原版 HeroController.TakeDamage 5849 的入口门刷新条件：
    /// Time.timeAsDouble - lastHazardRespawnTime <= 0.5。普通掉刺/蒸汽时该值远大于 0.5，
    /// 因此保留 HazardRespawnTrigger 布置的场地重生点（Boss 场地临时平台），不覆盖为入口门。</summary>
    private static bool ShouldRefreshEntryHazardRespawnMarker(HeroController hero)
    {
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var f = typeof(HeroController).GetField("lastHazardRespawnTime", BF);
            if (f == null || hero == null) return false;
            object v = f.GetValue(hero);
            double last = 0.0;
            if (v is double) last = (double)v;
            else if (v is float) last = (float)v;
            double dt = Time.timeAsDouble - last;
            bool ok = dt <= 0.5;
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] entry refresh gate dt={dt:F3} <=0.5 -> {ok}");
            return ok;
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] entry refresh gate: {e.Message}");
            return false;
        }
    }

    /// <summary>【v149】诊断：打印 playerData.hazardRespawnLocation 与场景中的重生标记，
    /// 便于确认 Boss 场地的临时平台 marker 是否被正确保留。</summary>
    private static void LogHazardRespawnMarkers(string tag)
    {
        const BindingFlags BF = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var pd = PlayerData.instance;
            if (_hazardRespawnLocField == null && pd != null)
                _hazardRespawnLocField = pd.GetType().GetField("hazardRespawnLocation", BF | BindingFlags.Instance);
            object loc = pd != null && _hazardRespawnLocField != null ? _hazardRespawnLocField.GetValue(pd) : null;
            Vector2 v;
            string locStr = TryObjectToVector2(loc, out v) ? $"{v.x:F2},{v.y:F2}" : "<null>";
            var asm = typeof(HeroController).Assembly;
            var sb = new System.Text.StringBuilder();
            var hrmType = asm.GetType("HazardRespawnMarker");
            if (hrmType != null)
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(hrmType);
                if (all != null)
                {
                    foreach (var o in all)
                    {
                        var c = o as UnityEngine.Component;
                        if (c == null) continue;
                        sb.Append($" [HRM:{c.gameObject.name}@{c.transform.position.x:F2},{c.transform.position.y:F2}]");
                    }
                }
            }
            var rmType = asm.GetType("RespawnMarker");
            if (rmType != null)
            {
                var list = rmType.GetProperty("Markers", BF)?.GetValue(null, null) as System.Collections.IEnumerable;
                if (list != null)
                {
                    foreach (var m in list)
                    {
                        var c = m as UnityEngine.Component;
                        if (c == null) continue;
                        sb.Append($" [RM:{c.gameObject.name}@{c.transform.position.x:F2},{c.transform.position.y:F2}]");
                    }
                }
            }
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] markers({tag}) pd.hazardRespawnLocation={locStr}{sb}");
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] markers({tag}): {e.Message}"); }
    }

    /// <summary>【v144】照原版 HeroController.TakeDamage 5849-5881：按 GameManager.entryGateName
    /// 把 playerData.hazardRespawnLocation 更新到当前场景入口的 HazardRespawnMarker / RespawnMarker。
    /// 【v149】仅在 ShouldRefreshEntryHazardRespawnMarker 为 true 时调用。</summary>
    private static void RefreshEntryHazardRespawnMarker(object gm)
    {
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var pd = PlayerData.instance;
            if (gm == null || pd == null) return;
            var gmType = gm.GetType();
            var gate = gmType.GetProperty("entryGateName", BF)?.GetValue(gm, null) as string
                    ?? gmType.GetField("entryGateName", BF)?.GetValue(gm) as string;
            if (string.IsNullOrEmpty(gate)) return;
            var asm = typeof(HeroController).Assembly;
            var tpType = asm.GetType("TransitionPoint");
            var markerType = asm.GetType("HazardRespawnMarker");
            var setMarker = markerType != null
                ? pd.GetType().GetMethod("SetHazardRespawn", BF, null, new[] { markerType }, null)
                : null;
            var tps = tpType?.GetProperty("TransitionPoints", BF)?.GetValue(null, null) as System.Collections.IEnumerable;
            if (tps != null && setMarker != null)
            {
                foreach (var tp in tps)
                {
                    if (tp == null) continue;
                    var n = tpType.GetField("name", BF)?.GetValue(tp) as string
                         ?? tpType.GetProperty("name", BF)?.GetValue(tp, null) as string;
                    if (n != gate) continue;
                    object marker = tpType.GetField("respawnMarker", BF)?.GetValue(tp);
                    if (marker == null) break;
                    setMarker.Invoke(pd, new[] { marker });
                    MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] entry respawn marker set gate={gate}");
                    return;
                }
            }
            var rmType = asm.GetType("RespawnMarker");
            var rms = rmType?.GetProperty("Markers", BF)?.GetValue(null, null) as System.Collections.IEnumerable;
            var setVec = pd.GetType().GetMethod("SetHazardRespawn", BF, null,
                new[] { typeof(Vector3), typeof(bool) }, null);
            if (rms != null && setVec != null)
            {
                foreach (var m in rms)
                {
                    var comp = m as UnityEngine.Component;
                    if (comp == null || comp.gameObject.name != gate) continue;
                    setVec.Invoke(pd, new object[] { comp.gameObject.transform.position, true });
                    MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] entry respawn marker set (RespawnMarker) gate={gate}");
                    return;
                }
            }
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] RefreshEntryHazardRespawnMarker: {e.Message}"); }
    }

    /// <summary>【v144】反射调用 EventRegister.SendEvent(string)，对齐原版 HazardRespawn 事件链。</summary>
    private static void SendEventRegister(string evt)
    {
        const BindingFlags BF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var er = typeof(HeroController).Assembly.GetType("EventRegister");
            var m = er?.GetMethod("SendEvent", BF, null, new[] { typeof(string), typeof(UnityEngine.GameObject) }, null);
            m?.Invoke(null, new object[] { evt, null });
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] EventRegister.{evt}: {e.Message}"); }
    }

    /// <summary>【v144】照原版 HazardRespawn 8123：触发 HazardRespawnRestore.OnPrePosition，
    /// 复位/升起 Boss 场地平台与场景物件（条件：重生点低于该组 checkReferenceOffset）。</summary>
    private static void CallHazardRespawnRestorePrePosition()
    {
        const BindingFlags BF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var t = typeof(HeroController).Assembly.GetType("HazardRespawnRestore");
            var m = t?.GetMethod("OnPrePosition", BF, null, new[] { typeof(Vector2) }, null);
            if (m == null) return;
            var pd = PlayerData.instance;
            // 【v148】本函数早于 TryGetRespawnPoint 执行，原先懒初始化的
            // _hazardRespawnLocField 此时还是 null → 首场即死永远跳过 OnPrePosition，
            // Boss 场地升起平台不复位。这里先确保字段已取到。
            if (_hazardRespawnLocField == null && pd != null)
                _hazardRespawnLocField = pd.GetType().GetField("hazardRespawnLocation",
                    BF | BindingFlags.Instance);
            object loc = pd != null && _hazardRespawnLocField != null ? _hazardRespawnLocField.GetValue(pd) : null;
            if (!TryObjectToVector2(loc, out Vector2 pos)) return;
            m.Invoke(null, new object[] { pos });
            MegaManXPlugin.Log?.LogInfo($"[MMX][HAZARDexit] HazardRespawnRestore.OnPrePosition {pos}");
        }
        catch (System.Exception e) { MegaManXPlugin.Log?.LogWarning($"[MMX][HAZARDexit] HazardRespawnRestore.OnPrePosition: {e.Message}"); }
    }

    private static bool TryGetRespawnPoint(HeroController hero, out Vector2 pos)
    {
        pos = default(Vector2);
        try
        {
            var pd = PlayerData.instance;
            if (pd == null) return false;
            if (_hazardRespawnLocField == null)
                _hazardRespawnLocField = pd.GetType().GetField("hazardRespawnLocation",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_hazardRespawnLocField == null) return false;
            object locVal = _hazardRespawnLocField.GetValue(pd);
            // 【v15】兼容 Vector2/Vector3 装箱；旧 (Vector2)locVal 对 Vector3 抛异常。
            Vector2 start;
            if (!TryObjectToVector2(locVal, out start)) return false;
            if (_tryFindGroundMethod == null)
                _tryFindGroundMethod = typeof(HeroController).GetMethod("TryFindGroundPoint",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new[] { typeof(Vector2).MakeByRefType(), typeof(Vector2), typeof(bool) }, null);
            if (_tryFindGroundMethod == null) return false;
            // 原生签名 TryFindGroundPoint(out groundPos, startPos, useExtended)
            object[] args = new object[] { start, start, true };
            bool ok = (bool)_tryFindGroundMethod.Invoke(hero, args);
            pos = ok ? (Vector2)args[0] : start;
            return ok;
        }
        catch { return false; }
    }

    /// <summary>安全把反射取到的对象转成 Vector2，兼容 Vector2/Vector3 装箱（v15）。</summary>
    private static bool TryObjectToVector2(object v, out Vector2 pos)
    {
        pos = default(Vector2);
        if (v == null) return false;
        if (v is Vector2 v2) { pos = v2; return true; }
        if (v is Vector3 v3) { pos = new Vector2(v3.x, v3.y); return true; }
        // 兜底：反射读 x/y 字段（某些版本是自定义结构）
        try
        {
            var t = v.GetType();
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var fx = t.GetField("x", BF);
            var fy = t.GetField("y", BF);
            if (fx != null && fy != null)
            {
                float x = System.Convert.ToSingle(fx.GetValue(v));
                float y = System.Convert.ToSingle(fy.GetValue(v));
                pos = new Vector2(x, y);
                return true;
            }
        }
        catch { }
        return false;
    }

    // 【2026-12-07 运行期卡死自愈】doingHazardRespawn 残留会让 SetState() 开头
    // CanExitNoInput() 永远 false → 角色永久 no_input（不黑屏但人卡住不能动）。
    // 上游入口已拦伤害，但保险起见：无敌激活期间低频(0.2s)检查一次，若发现残留
    // doingHazardRespawn=true 且非真实重生/死亡，立即清掉，等价于"这次 hazard 从未发生"。
    private static float _nextStuckGuard;
    private static System.Reflection.FieldInfo _doingHazardRespawnField;

    internal static void TickStuckGuard()
    {
        if (Time.unscaledTime < _nextStuckGuard) return;
        _nextStuckGuard = Time.unscaledTime + 0.2f;
        if (!RecentSkillGuard) return;
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        try
        {
            if (_doingHazardRespawnField == null)
                _doingHazardRespawnField = typeof(HeroController).GetField("doingHazardRespawn",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (_doingHazardRespawnField == null) return;
            if (!(_doingHazardRespawnField.GetValue(hero) is bool doing) || !doing) return;
            // 真实 hazard 重生（hazardRespawning）不碰；其余残留清掉。
            var ct = hero.cState.GetType();
            var hrf = ct.GetField("hazardRespawning",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (hrf != null && hrf.FieldType == typeof(bool) && (bool)hrf.GetValue(hero.cState)) return;
            ClearStuckHazardRespawn(hero);
        }
        catch { /* 诊断逻辑绝不中断游戏 */ }
    }

    /// <summary>
    /// 【2026-12-07 撞刺黑屏卡死修复】
    /// 宿主 TakeDamage 在进入 hazard 重生前就已 doingHazardRespawn=true + SetState(no_input)
    /// （HeroController.decompiled.cs 5358-5360）。我们短路 GameManager.HazardRespawn() 后，
    /// 没有协程去跑 HazardRespawnReset()/FinishedEnteringScene() 复位这两个状态，
    /// 于是 CanExitNoInput() 永远 false → 角色永久 no_input（黑屏+无法操作+必须重启）。
    /// 短路的同时把这两个状态复位，等价于"这次 hazard 重生从未发生"。
    /// 只在非死亡、非真实过场时清； falconHazardStuckFix=0 可关闭回退。
    /// </summary>
    internal static void ClearStuckHazardRespawn(HeroController hero)
    {
        if (TuningConfig.Values.falconHazardStuckFix <= 0) return;
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        // 【2026-12-07 第九轮·过场卡死根治】场景切换期间宿主 EnterHero 协程正在
        // SetState(no_input)→FinishedEnteringScene()→AcceptInput() 恢复控制；此时任何
        // 反射改 layer/renderer/heroBox/hero_state/IsGravityApplied 都会打断这条恢复链，
        // 造成"过场后不能动、切回大黄蜂也不能动"。过场期间一律不清理——解耦链本就不设
        // 这些状态，没有残留需要清。
        if (FalconFlightController.InLevelTransition())
        {
            LogBlock("ClearStuck->skip (level transition)");
            return;
        }
        // cState.transitioning 由 EnterHero 置 true、FinishedEnteringScene 置 false；
        // 它比 GameState 更贴近"角色还在过场动画里"的真实窗口。这段期间宿主会自己
        // SetState(no_input)→AcceptInput()，我们绝不能抢改。
        var transField = hero.cState.GetType().GetField("transitioning",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (transField != null && transField.FieldType == typeof(bool)
            && (bool)transField.GetValue(hero.cState))
        {
            // 【v40 卡死根治】正常过场（EnterHero→FinishedEnteringScene，<1.5s）仍跳过，
            // 不打断宿主恢复链。若 transitioning 持续 >1.5s 说明已卡死残留（日志铁证：
            // 5339/5307 skip 后 no_input 不清→按方向 facing 变但 v=(0,0)），此时必须
            // 强制清 no_input/recoil —— 只动 cState 状态位，绝不碰 layer/renderer/
            // heroBox/IsGravityApplied（那些才是过场卡死根源，见第九轮注释）。
            if (_transitionFirstSeen < 0f) _transitionFirstSeen = Time.unscaledTime;
            if (Time.unscaledTime - _transitionFirstSeen < 1.5f)
            {
                LogBlock("ClearStuck->skip (cState.transitioning)");
                return;
            }
            MegaManXPlugin.Log?.LogWarning($"[MMX][STUCK] transitioning stuck {Time.unscaledTime - _transitionFirstSeen:0.0}s -> force clear no_input");
            // 强制轻量清：no_input(hero_state) + doingHazardRespawn + recoil/reset kinematic
            try
            {
                var ht = typeof(HeroController);
                var bfl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var hsF = ht.GetField("hero_state", bfl);
                if (hsF != null)
                {
                    object hv = hsF.GetValue(hero);
                    if (hv != null && hv.ToString() == "no_input")
                        hsF.SetValue(hero, Enum.Parse(hv.GetType(),
                            hero.cState.onGround ? "idle" : "airborne"));
                }
                var doingF = ht.GetField("doingHazardRespawn", bfl);
                if (doingF != null && doingF.FieldType == typeof(bool)) doingF.SetValue(hero, false);
                object csl = hero.cState; var ctl = csl.GetType();
                string[] lf = { "hazardDeath", "hazardRespawning", "recoiling", "recoilFrozen" };
                for (int li = 0; li < lf.Length; li++)
                {
                    var ff = ctl.GetField(lf[li], bfl);
                    if (ff != null && ff.FieldType == typeof(bool)) ff.SetValue(csl, false);
                }
                transField.SetValue(csl, false);   // 清掉卡死的 transitioning
                var rbS = hero.GetComponent<Rigidbody2D>();
                if (rbS != null)
                {
                    rbS.isKinematic = false;
                    // 【v88 过门遁地根治】日志铁证：STUCK 强制清理发生在 ENTERING_LEVEL
                    // 过场态，此时 onGround=True 但 body 仍带 vy=-7.20 的下沉速度。
                    // 把 hero_state 改 idle + AcceptInput 后，这个残留下落速度让角色
                    // 当场穿过地面沉进墙里（"过门后直接遁地"）。清理时必须归零纵向速度；
                    // 若已判定 onGround 则保留水平速度，只砍 vy。
                    float vyResidual = rbS.linearVelocity.y;
                    if (vyResidual < -0.1f)
                    {
                        rbS.linearVelocity = new Vector2(rbS.linearVelocity.x, 0f);
                        MegaManXPlugin.Log?.LogWarning(
                            $"[MMX][STUCK] cleared residual fall vy={vyResidual:0.00} onGround={hero.cState.onGround} (anti sink-into-wall)");
                    }
                }
                // 【v72】单纯清状态位不够：日志铁证过场被 skip 后宿主 EnterHero 的
                // FinishedEnteringScene()→AcceptInput() 恢复链没跑完 → hero_state 已是
                // idle 但输入闸门仍关（facing 随方向变、velocity 恒 0）。补调一次
                // AcceptInput() 把输入闸门重新打开（幂等，正常场景调用无害）。
                var acceptM = ht.GetMethod("AcceptInput", bfl);
                if (acceptM != null) acceptM.Invoke(hero, null);
            }
            catch (System.Exception e)
            {
                MegaManXPlugin.Log?.LogWarning($"[MMX][STUCK] force light clear failed: {e.Message}");
            }
            _transitionFirstSeen = -1f;
            return;
        }
        _transitionFirstSeen = -1f;
        try
        {
            var t = typeof(HeroController);
            var bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // 【2026-12-07 第七轮·无敌期卡死根治】
            // 技能进行中(飞行/天星击/必杀)被调用时只做轻量清理：
            // 下面完整清理里的 IsGravityApplied=true 会把飞行中锁死的重力重新打开
            // → 角色被拉到地面 → FalconFlightController.Update 判 onGround → Cancel
            // (用户实测"无敌碰到蒸汽后退出飞行")；layer=9/renderer/heroBox/hero_state
            // 的强制复位还会和技能自身的状态机打架 → 停飞后无法移动。
            // 技能期只需清 doingHazardRespawn 与 hazard 残留位 + no_input，其余
            // 等技能 Cancel 后(_active 已 false、Active=false)由完整清理兜底。
            if (Active)
            {
                object csl = hero.cState;
                var ctl = csl.GetType();
                var doingLite = t.GetField("doingHazardRespawn", bf);
                if (doingLite != null && doingLite.FieldType == typeof(bool))
                    doingLite.SetValue(hero, false);
                string[] liteFlags = { "hazardDeath", "hazardRespawning", "recoiling", "recoilFrozen" };
                for (int li = 0; li < liteFlags.Length; li++)
                {
                    var lf = ctl.GetField(liteFlags[li], bf);
                    if (lf != null && lf.FieldType == typeof(bool)) lf.SetValue(csl, false);
                }
                var hsLite = t.GetField("hero_state", bf);
                if (hsLite != null)
                {
                    object hsv = hsLite.GetValue(hero);
                    if (hsv != null && hsv.ToString() == "no_input")
                        hsLite.SetValue(hero, System.Enum.Parse(hsv.GetType(),
                            hero.cState.onGround ? "idle" : "airborne"));
                }
                var rbLite = hero.GetComponent<Rigidbody2D>();
                if (rbLite != null) rbLite.isKinematic = false;
                LogBlock("light clear while skill invuln");
                return;   // 绝不改 layer/renderer/heroBox/IsGravityApplied/disablePause
            }

            // 1) doingHazardRespawn=false —— CanExitNoInput() 恢复
            var doingField = t.GetField("doingHazardRespawn", bf);
            if (doingField != null && doingField.FieldType == typeof(bool))
                doingField.SetValue(hero, false);

            // 2) cState 的 hazard/recoil 残留位
            object cstate = hero.cState;
            string[] flags = { "hazardDeath", "hazardRespawning", "recoiling", "recoilFrozen" };
            var ct = cstate.GetType();
            for (int i = 0; i < flags.Length; i++)
            {
                var f = ct.GetField(flags[i], bf);
                if (f != null && f.FieldType == typeof(bool)) f.SetValue(cstate, false);
            }

            // 【2026-12-22 无限二段跳根治】此处绝不清 doubleJumped/airDashed/jumped_steps：
            // 本函数被 LateUpdate 每 0.3s 调用一次（也在空中调用），清跳跃位会让玩家
            // 每次起跳后不断拿回二段跳 → 无限二段跳。跳跃位只允许由即死传送落地那一刻
            // 的权威 HazardRespawnReset()（及 ForceRecoverNoInput(resetAirMoves:true)）复位。

            // 3) hero_state 从 no_input 恢复 idle/airborne（未死且不在真实重生时）
            var hsField = t.GetField("hero_state", bf);
            if (hsField != null)
            {
                object v = hsField.GetValue(hero);
                bool hazardRespawning = false;
                var hf = ct.GetField("hazardRespawning", bf);
                if (hf != null && hf.FieldType == typeof(bool)) hazardRespawning = (bool)hf.GetValue(cstate);
                if (v != null && v.ToString() == "no_input" && !hazardRespawning)
                {
                    string target = hero.cState.onGround ? "idle" : "airborne";
                    hsField.SetValue(hero, System.Enum.Parse(v.GetType(), target));
                }
            }

            // 4) kinematic 复位：HazardRespawn 协程本会 rb2d.isKinematic=false，短路后补上
            var rb = hero.GetComponent<Rigidbody2D>();
            if (rb != null) rb.isKinematic = false;

            // 【2026-12-07 第九轮·过场卡死根治】移除对 layer/renderer/heroBox/
            // IsGravityApplied/disablePause 的强制复位。
            // 原因：第八轮已把原生 DieFromHazard 接管期一律短路，这些状态根本不会被
            // 设置，没有"残留"可清；而每次飞行 Cancel 都无条件把它们改一遍，恰好在
            // 过场结束后 FinishedEnteringScene()/AcceptInput() 的窗口内打架——
            // 用户实测"飞行多次过场景后人物动不了、切回大黄蜂也动不了"。
            // 这里只保留纯粹的状态位清理（doingHazardRespawn/hazard*/no_input/kinematic），
            // 它们都是幂等且不会破坏宿主过场恢复链的。
        }
        catch { /* 清理失败保守放过，绝不因诊断逻辑中断游戏 */ }
    }
}

// ================================================================================
// 【2026-12-07 蒸汽卡死/掉血根治·上游入口】照抄小骑士 mod 的第一道防线。
// 小骑士 Knight.HeroBox.CheckForDamage 里对 shadowDashing 直接不接伤害；
// 丝之歌原版 HeroBox 没有这道检查 —— 蒸汽/尖刺等 DamageHero 伤害先入
// buffered hit，延迟到 LateFixedUpdate 才 ApplyBufferedHit→TakeDamage。
// 若那一刻无敌状态机已结束（飞行时间到/天星击撞墙），下游 Prefix 全部失效，
// 伤害延迟落地 → 用户实测"天星击撞蒸汽掉血""飞行碰蒸汽卡死(doingHazardRespawn 残留)"。
// 正解：在伤害【入队口】就拦掉，根本不让它 buffer。只在 NovaInvulnShared.Active
// 时生效，平时大黄蜂受伤完全不受影响。
// ================================================================================
[HarmonyPatch]
internal static class Patch_NovaStrikeHeroBoxEntry
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroBox");
        return t != null ? AccessTools.Method(t, "TakeDamageFromDamager",
            new[] { typeof(DamageHero), typeof(GameObject) }) : null;
    }

    static bool Prefix()
    {
        return !NovaInvulnShared.ActiveOrRecent;   // 无敌期(含延迟宽限)：false=短路，伤害不入 buffered hit
    }
}

// 【2026-12-07 第二轮】蒸汽真正入口：蒸汽挂 damages_hero FSM，HeroBox.CheckForDamage
// 检测到 FSM 后【直接】heroCtrl.TakeDamage(45918)，完全绕过 TakeDamageFromDamager。
// 上一轮只堵了后者 → 蒸汽照样扣血。这里堵最上游的 CheckForDamage(GameObject)，
// 无论 FSM 分支还是 DamageHero 分支都先过这道门。
[HarmonyPatch]
internal static class Patch_HeroBoxCheckForDamage
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroBox");
        return t != null ? AccessTools.Method(t, "CheckForDamage",
            new[] { typeof(GameObject) }) : null;
    }

    static bool Prefix(GameObject __0)
    {
        if (NovaInvulnShared.ActiveOrRecent)
        {
            NovaInvulnShared.LogBlock("HeroBox.CheckForDamage");
            return false;   // 无敌期（含延迟宽限）：伤害根本不入队
        }
        // 【v75】下蹲躲避根治：用户实测"人物已蹲在攻击物下方仍被打中"。
        // 碰撞盒虽已缩小(日志 2.25->1.012)，但飞行物命中走 CheckForDamage 时的
        // 判定点/盒可能仍与缩小盒相交。这里在命中入队前做几何兜底：
        // 真下蹲 + 来袭伤害物底部高于蹲下人物头顶 → 蹲在下方，短路伤害。
        if (TuningConfig.Values.crouchDodgeOverhead > 0 && HeroVisualController.IsCrouchIdleNow())
        {
            var hero = HeroController.instance;
            if (hero != null && __0 != null)
            {
                var hb = typeof(HeroController).GetField("heroBox",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var boxObj = hb != null ? hb.GetValue(hero) : null;
                var boxField = boxObj != null ? boxObj.GetType().GetField("box",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
                var hbox = boxField != null ? boxField.GetValue(boxObj) as Collider2D : null;
                var srcCol = __0.GetComponent<Collider2D>();
                if (hbox != null && srcCol != null)
                {
                    float headTop = hbox.bounds.max.y;
                    float hazardBottom = srcCol.bounds.min.y;
                    // 伤害物底部高于蹲下头顶（留 0.05 容差）→ 从头顶飞过，蹲下应躲过。
                    if (hazardBottom >= headTop - 0.05f)
                    {
                        MegaManXPlugin.Log?.LogDebug(
                            $"[CROUCHdodge] overhead blocked: hazardBottom={hazardBottom:0.00} headTop={headTop:0.00}");
                        return false;
                    }
                }
            }
        }
        return true;
    }
}

// 【2026-12-07 第三轮】蒸汽伤害真正的 PlayMaker action 入口。
// DamageHeroDirectly/V2.OnEnter 在调 TakeDamage 之前会执行
//   PlayerData.isInvincible=false + CancelDownspikeInvulnerability + cState.parrying=false，
// 并触发大黄蜂受伤特效/语音（用户实测"套外衣"现象）。这两个 action 走 FSM，
// 可能绕过 HeroBox/TakeDamage 的 Prefix 链。照小骑士 mod 的做法在 action 入口直接短路。
/// <summary>
/// 【v37 根治】黄蜂受伤的 PlayMaker action 入口。IL 铁证：OnEnter 内部直接
///   CheckDeathCatch + CancelDownspikeInvulnerability + hero.TakeDamage(...)
///   + SetCState(no_input)，完全可能绕过 5 参 TakeDamage Prefix 的日志路径。
/// 实机日志铁证：蒸汽命中时 TakeDamage->/[DMGsep]/DECOUPLE 全 0 次，
///   但 wound 音被静音 11 次（说明走的就是这条 FSM 链）→ 旧补丁只在
///   ActiveOrRecent(技能无敌)短路，普通接管态放行 → 原生 action 设 no_input
///   卡死且不转发洛克人扣血。
/// 正解：接管期一律由这里接管，读 FSM 字段转发扣血/即死重生，且不让原生 action 跑。
/// </summary>
[HarmonyPatch]
internal static class Patch_DamageHeroDirectly_OnEnter
{
    static MethodBase TargetMethod()
    {
        var a = AccessTools.TypeByName("DamageHeroDirectly");
        return a != null ? AccessTools.Method(a, "OnEnter") : null;
    }
    static bool Prefix(object __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        // 技能无敌期：完全吞掉（行为同旧版）
        if (NovaInvulnShared.ActiveOrRecent)
        {
            NovaInvulnShared.LogBlock("DamageHeroDirectly.OnEnter (skill invuln)");
            NovaInvulnShared.FinishDamageAction(__instance, "DHD-skill");
            return false;
        }
        // 【v43 定案】碰蒸汽/即死地形 → 直接走原版黑屏传送链，不再猜蒸汽身份。
        // 反编译铁证（dnfile 读 Assembly-CSharp.dll 字段表）：
        //   · 非V2 DamageHeroDirectly 只有 damager/damageAmount/spikeHazard/sinkHazard 四字段，
        //     根本没有 hazardType/steamHazard；v40 的字段兜底、v41 的 VentRegion 全是死路
        //     （VentRegion 其实是风场组件，damager 对象名就叫 "Damager"）。
        //   · v37-v42 因此恒把蒸汽读成 hz=1 普通伤害 → lethal=false → 从不触发黑屏传送。
        // 【v143 修正】默认 HazardType.ENEMY(1)，与小骑士 mod 最新版 PatchDamageHeroDirectly.cs
        // 一致：只有 spikeHazard/sinkHazard 字段，或 DetectDamagerHazard 命中蒸汽白名单
        //（对象名 'Damager' / VentRegion / steam·vent·geyser·hazard 关键词）才升级为即死地形。
        // v43–v142 的「未识别=蒸汽」黑名单口径已两次把 Boss 投技/挥砍误送记录点，彻底反转。
        int dmg = NovaInvulnShared.ReadFsmIntField(__instance, "damageAmount", 1);
        int srcHz = NovaInvulnShared.DetectDamagerHazard(__instance);
        int hz = 1;    // 默认 ENEMY：只扣血不传送，绝不误送 Boss 攻击到记录点
        if (NovaInvulnShared.ReadFsmBoolField(__instance, "spikeHazard", false)) hz = 2;   // SPIKES
        else if (NovaInvulnShared.ReadFsmBoolField(__instance, "sinkHazard", false)) hz = 9; // SINK
        else if (srcHz == 10) hz = 10; // 【v143】蒸汽白名单命中 → 默认传送链
        string tag = hz == 1 ? "DamageHeroDirectly/ENEMY" : "DamageHeroDirectly/LETHAL";
        var result = NovaInvulnShared.TakeOverDirectDamage(__instance, dmg, hz, tag);
        NovaInvulnShared.FinishDamageAction(__instance, "DHD");
        return result;
    }
}

[HarmonyPatch]
internal static class Patch_DamageHeroDirectlyV2_OnEnter
{
    static MethodBase TargetMethod()
    {
        var b = AccessTools.TypeByName("DamageHeroDirectlyV2");
        return b != null ? AccessTools.Method(b, "OnEnter") : null;
    }
    static bool Prefix(object __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        if (NovaInvulnShared.ActiveOrRecent)
        {
            NovaInvulnShared.LogBlock("DamageHeroDirectlyV2.OnEnter (skill invuln)");
            NovaInvulnShared.FinishDamageAction(__instance, "DHDv2-skill");
            return false;
        }
        // V2 字段：damageAmount + hazardType（FsmInt，直接是 HazardType 枚举值）
        int dmg = NovaInvulnShared.ReadFsmIntField(__instance, "damageAmount", 1);
        int hz = NovaInvulnShared.ReadFsmIntField(__instance, "hazardType", 1);
        var result = NovaInvulnShared.TakeOverDirectDamage(__instance, dmg, hz, "DamageHeroDirectlyV2");
        NovaInvulnShared.FinishDamageAction(__instance, "DHDv2");
        return result;
    }
}

[HarmonyPatch(typeof(HeroController), "CanTakeDamage")]
internal static class Patch_NovaStrikeCanTakeDamage
{
    // 【v84】限频诊断：确认 Boss FSM 的抓取判定确实调用了 CanTakeDamage 并拿到 true。
    private static float _nextGrabGateLog;
    static bool Prefix(ref bool __result)
    {
        // 【v99】接管期受击无敌窗口查询（模拟原版扣完血停抓的刹车）。
        bool hurtIframe = HeroSwitchService.Instance != null
                          && HeroSwitchService.Instance.IsHurtInvulnActive();
        // 【v147】每次 Boss FSM 查询可抓状态都刷新时间戳（不受 2s 日志限频），
        // 供 DetectDamagerHazard 排除同名的抓取投技 'Damager'。
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover
            && !NovaInvulnShared.ActiveOrRecent)
            NovaInvulnShared.LastBossGrabQueryAt = Time.unscaledTime;
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover
            && !NovaInvulnShared.ActiveOrRecent
            && Time.unscaledTime >= _nextGrabGateLog)
        {
            _nextGrabGateLog = Time.unscaledTime + 2f;
            MegaManXPlugin.Log?.LogInfo(hurtIframe
                ? "[MMX][GRABgate] blocked during hurt iframe (boss stop grabbing)"
                : "[MMX][GRABgate] CanTakeDamage forced TRUE during takeover (boss can grab)");
        }
        if (NovaInvulnShared.ActiveOrRecent)
        {
            NovaInvulnShared.LogBlock("CanTakeDamage");
            __result = false;
            return false;   // 短路宿主方法（等价于小骑士 mod CanTakeDamage Prefix）
        }
        // 【v84】丝母抓取投技根治：v82 只 patch 了 CanBeGrabbed，但 Boss FSM 判定
        // "玩家可否被抓"走的是 CanTakeDamage（PlayMaker CallMethodProper→storeResult）。
        // 原生 CanTakeDamage 含 !HeroInvincibilitySource.IsActive，接管期我们注册了
        // 官方无敌源 → 恒 false → Boss 判定玩家不可抓 → 不发起抓取（日志 0 抓取 action，
        // 全是普通 TakeDamage dmg=2）。这里在接管期强制可受伤/可抓，和 CanBeGrabbed 对齐；
        // 真正伤害仍由 TakeDamage/DamageHeroDirectly Prefix 短路转发给洛克人槽位血，
        // 大黄蜂本体因无敌源不受伤。非接管期完全放行，原版行为不变。
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover)
        {
            // 【v99】核心修复：原版扣血后 cState.invulnerable=true 会让 CanTakeDamage
            // 返回 false（反编译 HeroController.cs:12155 含 !cState.Invulnerable），boss
            // 因此停止连抓。接管期原生 TakeDamage 被 short-circuit，这条刹车链断了 →
            // 无限投技。这里用洛克人独立受击无敌窗口代偿：窗口内返回 false 让 boss 停抓，
            // 窗口外才强制可抓（保留 v82/v84"能被抓第一次"的修复）。
            __result = !hurtIframe;
            return false;
        }
        return true;
    }
}

// 【v82】接管期允许 Boss 抓取投技：宿主 CanBeGrabbed()->CanTakeDamage() 含
//   !HeroInvincibilitySource.IsActive 条件，我们注册的官方无敌源让它恒 false →
//   Boss FSM 判定"玩家不可抓"→ 不发起抓取（"第一次能抓、之后抓不到"根治）。
// 这里只在接管期且非技能无敌时强制可抓；真正伤害仍由 DamageHeroDirectly/TakeDamage
// Prefix 短路转发给洛克人槽位血，大黄蜂本体不受伤。
[HarmonyPatch(typeof(HeroController), "CanBeGrabbed", new System.Type[] { })]
internal static class Patch_AllowGrabWhileTakenOver
{
    static bool Prefix(ref bool __result)
    {
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover
            && !NovaInvulnShared.ActiveOrRecent)
        {
            // 【v99】与 CanTakeDamage 一致：受击无敌窗口内不可被抓，boss 扣一次血即停。
            __result = !(HeroSwitchService.Instance != null
                         && HeroSwitchService.Instance.IsHurtInvulnActive());
            return false;
        }
        return true;
    }
}

// CanBeGrabbed(bool ignoreParryState) 重载：同上处理。
[HarmonyPatch(typeof(HeroController), "CanBeGrabbed", new System.Type[] { typeof(bool) })]
internal static class Patch_AllowGrabWhileTakenOverEx
{
    static bool Prefix(ref bool __result)
    {
        if (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover
            && !NovaInvulnShared.ActiveOrRecent)
        {
            // 【v99】与 CanTakeDamage 一致：受击无敌窗口内不可被抓，boss 扣一次血即停。
            __result = !(HeroSwitchService.Instance != null
                         && HeroSwitchService.Instance.IsHurtInvulnActive());
            return false;
        }
        return true;
    }
}

[HarmonyPatch]
internal static class Patch_NovaStrikeTakeDamage
{
    // TakeDamage 有多重载，按签名精确定位，避免 PatchClassProcessor 歧义。
    // 【v50 DLC 兼容】1.1.33339 把 TakeDamage 从 5 参改成 6 参（末尾新增 bool），
    // 旧版硬找 5 参 → TargetMethod 返回 null → patch 整个跳过 → 原生伤害不再转发给
    // 洛克人血条（用户"人物不会受伤"）。新参追加在末尾，Prefix 读的 __args[0..4]
    // 位置不变，所以只放宽定位条件即可，逻辑无需改。优先 6 参（新版），5 参兜底（旧版）。
    static MethodBase TargetMethod()
    {
        var methods = typeof(HeroController).GetMethods(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodBase fallback5 = null;
        for (int i = 0; i < methods.Length; i++)
        {
            var m = methods[i];
            if (m.Name != "TakeDamage") continue;
            int n = m.GetParameters().Length;
            if (n == 6) return m;
            if (n == 5) fallback5 = m;
        }
        return fallback5;
    }

    static bool Prefix(object __instance, object[] __args)
    {
        // 【2026-12-07 受伤逻辑分离】接管期间宿主 playerData.health 必须冻结：
        // 原生 TakeDamage 全部短路，伤害转发给洛克人独立槽位血。
        // 参数：TakeDamage(GameObject go, CollisionSide side, int damageAmount,
        //               HazardType hazardType, DamagePropertyFlags flags)
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;

        int amount = __args != null && __args.Length > 2 && __args[2] is int a ? a : 0;
        var hero = __instance as HeroController;

        int hzNow = NovaInvulnShared.GetHazardType(__args);

        // 【v79 下蹲躲避根治】旧兜底挂 HeroBox.CheckForDamage 全程零触发——飞行物/
        // 敌人攻击命中根本不走那条入口，而是直接调 TakeDamage(go, ...)。移植到这个
        // 所有伤害的通用汇聚点，用【青色物理盒】顶(用户视觉参照)判定：
        // 伤害源所有 collider 底部都高于蹲下头顶 → 从头顶飞过 → 短路伤害。
        // 只对非即死地形生效，避免误躲蒸汽/尖刺；伤害源为自身/空时跳过。
        if (TuningConfig.Values.crouchDodgeOverhead > 0 && hero != null
            && !NovaInvulnShared.IsLethalHazard(hzNow) && HeroVisualController.IsCrouchIdleNow())
        {
            var phys = hero.GetComponent<Collider2D>();
            var srcGo = __args != null && __args.Length > 0 ? __args[0] as GameObject : null;
            if (phys != null && srcGo != null && srcGo != hero.gameObject)
            {
                float headTop = phys.bounds.max.y;   // 用户看到的青色蹲下盒顶
                var srcCols = srcGo.GetComponentsInChildren<Collider2D>(true);
                float lowestBottom = float.MaxValue;
                foreach (var sc in srcCols)
                {
                    if (sc == null) continue;
                    float b = sc.bounds.min.y;
                    if (b < lowestBottom) lowestBottom = b;
                }
                // 所有 collider 底部都在头顶之上才躲过（保守：不放行低位/重叠攻击）
                if (lowestBottom < float.MaxValue && lowestBottom >= headTop - 0.05f)
                {
                    MegaManXPlugin.Log?.LogInfo(
                        $"[CROUCHdodge] TakeDamage blocked src={srcGo.name} bottom={lowestBottom:0.00} headTop={headTop:0.00}");
                    return false;   // 完全短路：不扣血、不进受击态
                }
            }
        }
        // 【v32 用户定案】影甲(忍者甲)免疫尖刺/即死地形：完全吞掉伤害，
        // 不转发扣血、不触发 hazard 重生 → 角色可站在刺上不受伤、被顶住也不弹飞。
        if (NovaInvulnShared.ShadowSpikeImmune(hzNow))
        {
            NovaInvulnShared.LogBlock($"TakeDamage->shadow spike immune hz={hzNow}");
            return false;
        }

        // 技能无敌期（飞行/天星击/必杀）：伤害完全吞掉，洛克人也不掉血、不黑屏、不传送。
        if (NovaInvulnShared.ActiveOrRecent)
        {
            NovaInvulnShared.LogBlock("TakeDamage->skill invuln");
            return false;
        }

        // 【v97 拼刀时序根治】伤害先于 MeleeCombat.Update 帧的拼刀判定结算，
        // 导致"拼刀那一下照样掉血"。在扣血转发之前就地做一次原子拼刀判定：
        // Zero 前台 + 挥剑窗开启 + 伤害源可按原生字段拼 → 当场拼刀并短路本次伤害。
        // 非即死地形才介入（尖刺/蒸汽/岩浆照常扣血）；X/大黄蜂/不挥剑/不可拼攻击不介入。
        if (!NovaInvulnShared.IsLethalHazard(hzNow) && hero != null
            && HeroSwitchService.Instance != null
            && HeroSwitchService.Instance.ActiveCharacter == CharacterId.Zero)
        {
            var parrySrc = __args != null && __args.Length > 0 ? __args[0] as GameObject : null;
            if (parrySrc != null && ZeroParryController.Instance != null
                && ZeroParryController.Instance.TryParryIncoming(parrySrc, hero))
            {
                NovaInvulnShared.LogBlock("TakeDamage->v97 incoming parry (no HP loss)");
                return false;
            }
        }

        // 普通受击：宿主不碰原生伤害链，转发给洛克人独立扣血 + 独立受击音。
        NovaInvulnShared.LogBlock($"TakeDamage->X dmg={amount}");
        // __args[1] = CollisionSide：left(1)=伤害从左来→向右击退；right(2)=从右来→向左击退。
        // 宿主 StartRecoil 就是按 impactSide 决定 recoilVector 符号（见反编译 9621-9640）。
        bool fromRight = false;
        if (__args != null && __args.Length > 1)
        {
            string side = __args[1] != null ? __args[1].ToString() : "";
            if (side.IndexOf("Right", System.StringComparison.OrdinalIgnoreCase) >= 0) fromRight = true;
        }
        int hzForDamage = NovaInvulnShared.GetHazardType(__args);
        // 【v36】即死地形：只扣血+重生，不叠加受击顿帧/击退/受击音。
        bool lethal = NovaInvulnShared.IsLethalHazard(hzForDamage);
        // 【v38】即死地形伤害对齐原生 TakeDamage switch（反编译 5283-5304）：
        // STEAM/LAVA=2，其余即死=1。Prefix 读到的 amount 是未经原生 switch 校准的原值，
        // 蒸汽此处常为 1，必须校准到 2，否则与 TakeOverDirectDamage 口径不一致。
        if (lethal)
            amount = NovaInvulnShared.LethalDamageFor(hzForDamage, amount);
        // 【v40】不限流诊断：抓准 5 参 TakeDamage 入口的 hz，判定蒸汽是否被误读成 hz=1
        MegaManXPlugin.Log?.LogInfo($"[MMX][DMGentry] TakeDamage dmg={amount} hz={hzForDamage} lethal={lethal} armor={TuningConfig.Values.xArmorVisual}");
        HeroSwitchService.Instance.ApplyXDamage(amount, hero, fromRight, lethal);

        // 【2026-12-07 第六轮·淡入修复】即死 hazard（蒸汽/尖刺/熔岩/坑...）：
        //   转发扣血后，完整调用原生 DieFromHazard(hazardType)——黑屏/传送/淡入/复位
        //   全部走原生验证过的链，避免手动拼装 PlayerDeadFromHazard 造成的黑屏残留。
        //   大黄蜂 wound 音由 Patch_HazardWoundAudioSilence 静音；大黄蜂血量全程不参与。
        int hz = NovaInvulnShared.GetHazardType(__args);
        if (NovaInvulnShared.IsLethalHazard(hz))
        {
            NovaInvulnShared.LogBlock($"TakeDamage->hazard respawn hz={hz}");
            NovaInvulnShared.TriggerHazardRespawn(hz);
        }
        return false;
    }
}

// 【2026-12-05 第十二轮】天星冲/猎鹰飞行的伤害兜底：
// 蒸汽等 hazard 也可能走 TakeQuickDamage / DoSpecialDamage / PlayerData.TakeHealth
// 或触发 GameManager.HazardRespawn（SetState(no_input) → 角色被固定）。
// 统一在入口短路，确保"连大黄蜂宿主本身也不掉血、不进 hazard 重生状态"。
[HarmonyPatch]
internal static class Patch_NovaStrikeTakeHealth
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("PlayerData");
        return t != null ? AccessTools.Method(t, "TakeHealth",
            new[] { typeof(int), typeof(bool), typeof(bool) }) : null;
    }

    static bool Prefix()
    {
        if (NovaInvulnShared.ActiveOrRecent) { NovaInvulnShared.LogBlock("PlayerData.TakeHealth"); return false; }
        return true;
    }
}

/// <summary>
/// 【2026-12-07 第四轮·大黄蜂语音根治】HeroController.TakeHealth(int)（反编译 52620）：
/// 内部 playerData.TakeHealth + HeroDamaged()。HeroDamaged 事件广播 = 大黄蜂受伤语音/
/// 特效的真正源头（AudioManager 监听它播 wound voice）。单参数重载与已拦的
/// PlayerData.TakeHealth(3参) 是不同方法，此前漏掉 → 大黄蜂语音仍响。接管期短路。
/// </summary>
[HarmonyPatch]
internal static class Patch_TakeoverHeroTakeHealth
{
    static MethodBase TargetMethod()
    {
        var ms = typeof(HeroController).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < ms.Length; i++)
            if (ms[i].Name == "TakeHealth" && ms[i].GetParameters().Length == 1
                && ms[i].GetParameters()[0].ParameterType == typeof(int))
                return ms[i];
        return null;
    }

    static bool Prefix()
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        NovaInvulnShared.LogBlock("Hero.TakeHealth->takeover");
        return false;   // 大黄蜂不扣血、不广播 HeroDamaged（语音/特效）
    }
}

[HarmonyPatch]
internal static class Patch_NovaStrikeQuickDamage
{
    static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(HeroController), "TakeQuickDamage",
            new[] { typeof(int), typeof(bool), typeof(bool) });
    }

    static bool Prefix()
    {
        if (NovaInvulnShared.ActiveOrRecent) { NovaInvulnShared.LogBlock("TakeQuickDamage"); return false; }
        return true;
    }
}

[HarmonyPatch]
internal static class Patch_NovaStrikeSpecialDamage
{
    static MethodBase TargetMethod()
    {
        var methods = typeof(HeroController).GetMethods(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < methods.Length; i++)
            if (methods[i].Name == "DoSpecialDamage" && methods[i].GetParameters().Length == 7)
                return methods[i];
        return null;
    }

    static bool Prefix()
    {
        if (NovaInvulnShared.ActiveOrRecent) { NovaInvulnShared.LogBlock("DoSpecialDamage"); return false; }
        return true;
    }
}

[HarmonyPatch]
internal static class Patch_NovaStrikeHazardRespawn
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("GameManager");
        return t != null ? AccessTools.Method(t, "HazardRespawn", System.Type.EmptyTypes) : null;
    }

    static bool Prefix()
    {
        // 【v39 参考小骑士 mod】接管期放行原生 GameManager.HazardRespawn：
        // 它负责 HAZARD RELOAD 场景重载回记录点 + ReadyForRespawn 复活。
        // 接管状态是静态字段跨场景保持（HeroVisualController.Takeover），
        // 且 Patch_DeathRelay_Respawn 在 ReadyForRespawn 后 ResetAllHp + OnPlayerRespawned。
        // 【2026-12-22】接管期统一走 TakeoverHazardExitRoutine，不再让原生
        // HazardRespawn 重载场景（会冲掉接管并把未完成链留在半路）。
        if (NovaInvulnShared.Active || (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
        {
            NovaInvulnShared.LogBlock("GameManager.HazardRespawn->takeover own respawn");
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【2026-12-07 撞刺黑屏卡死根治】宿主撞刺（SPIKES/LAVA/...）不扣血判定，
/// 而是直接 StartCoroutine(DieFromHazard)：renderer.enabled=false + hazardDeath=true
/// + SetState(no_input) + 黑屏淡入，完全绕过 CheckDeathCatch 死亡接力，
/// 且没有任何代码恢复 renderer→ 永久黑屏无法操作、必须重启。
/// 天星冲/飞行/必杀无敌激活时直接短路这条即死协程；无敌结束时兜底清残留。
/// </summary>
[HarmonyPatch]
internal static class Patch_NovaStrikeDieFromHazard
{
    static MethodBase TargetMethod()
    {
        // 按名字+参数个数找，避开 HazardType 枚举跨程序集解析失败导致整块 patch 被跳过
        var methods = typeof(HeroController).GetMethods(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < methods.Length; i++)
            if (methods[i].Name == "DieFromHazard" && methods[i].GetParameters().Length == 2)
                return methods[i];
        return null;
    }

    static bool Prefix()
    {
        // 【v39 参考小骑士 mod】接管期放行原生 DieFromHazard：
        // 原生链自己负责 no_input/死亡特效/黑屏/传送/复位，正向走完不会残留卡死
        // （卡死根因是 v36-v38 短路原生链后自己拼，状态位没人复位）。
        // wound 音由 Patch_HazardWoundAudioSilence 静音；大黄蜂血量不参与（伤害已转发 X 槽）。
        // 【2026-12-22 根治】接管期不再进入原生 DieFromHazard：它会执行
        // heroBox.HeroBoxOff() + disablePause=true + layer=2 + no_input，而
        // PlayerDeadFromHazard 的 scaled 等待经常走不完 → 没有传送且 HeroBox
        // 永久关闭（蒸汽以后再也不扣血）。接管期黑屏传送完全由
        // TakeoverHazardExitRoutine 自驱 + HazardRespawnReset 权威复位。
        if (NovaInvulnShared.Active || (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
        {
            NovaInvulnShared.LogBlock("DieFromHazard->takeover own respawn");
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【2026-12-07 第四轮】HeroController.HazardRespawn 协程（53629）：
/// doingHazardRespawn=true + SetState(no_input) + damageEffectFSM.SendEvent("DAMAGE")
/// (=大黄蜂受击特效) + 传送回记录点 + 黑屏。这是"受伤后动不了"的直接设置点，
/// 且可由 TakeDamage 之外的地方直接 StartCoroutine（如 LavaCorpseSplash 130381），
/// 只拦 GameManager.HazardRespawn 不够。接管期一律短路并复位残留。
/// </summary>
[HarmonyPatch(typeof(HeroController), "HazardRespawn")]
internal static class Patch_TakeoverHeroHazardRespawn
{
    static bool Prefix()
    {
        // 【v39 参考小骑士 mod】接管期放行原生 HeroController.HazardRespawn：
        // 它内部会 HazardRespawnReset 复位 doingHazardRespawn/no_input/kinematic —— 正是
        // "动不了"状态的正规清理点，短路它反而留下残留。小骑士 mod 也放行原生链。
        // 只在技能无敌期短路。
        // 【2026-12-22】接管期不放行原生 Hero.HazardRespawn（它是 iterator，
        // Prefix 短路会返回 null 给 StartCoroutine 抛异常），改由自驱链复位。
        if (NovaInvulnShared.Active || (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
        {
            NovaInvulnShared.LogBlock("Hero.HazardRespawn->takeover own respawn");
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【2026-12-07 第四轮】GameManager.PlayerDeadFromHazard 协程（134156）：
/// cameraCtrl.FreezeInPlace + screenFader "HAZARD FADE" 黑屏 + "HAZARD RELOAD" 场景重载。
/// 这是"先黑屏再把人物放回记录点"的源头。接管期短路，大黄蜂完全不参与即死表现。
/// </summary>
[HarmonyPatch]
internal static class Patch_TakeoverPlayerDeadFromHazard
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("GameManager");
        var ms = t != null ? t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            : new MethodBase[0];
        for (int i = 0; i < ms.Length; i++)
            if (ms[i].Name == "PlayerDeadFromHazard" && ms[i].GetParameters().Length == 1)
                return ms[i];
        return null;
    }

    static bool Prefix()
    {
        // 【v39 参考小骑士 mod】接管期放行原生 PlayerDeadFromHazard：
        // 它是 HAZARD FADE 黑屏 → 0.65s → HAZARD RELOAD → HazardRespawn 的源头，
        // 短路它就没有原生黑屏传送。wound 音由 Patch_HazardWoundAudioSilence 静音。
        // 【2026-12-22】接管期不放行原生 PlayerDeadFromHazard（HAZARD RELOAD 场景重载），
        // 黑屏/传送/淡入由 TakeoverHazardExitRoutine 用 unscaled 时钟确定性完成。
        if (NovaInvulnShared.Active || (MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover))
        {
            NovaInvulnShared.LogBlock("PlayerDeadFromHazard->takeover own respawn");
            return false;
        }
        return true;
    }
}

/// <summary>
/// 【2026-12-07 第八轮·修正】静音大黄蜂 wound 音（受伤语音/受击音）。
/// 上一版漏网根因：patch 的是 3 参数重载 SpawnAndPlayOneShot(table, Vector3, bool)，
/// 但原生 DieFromHazard(9598)/TakeDamage(5664) 调的是 2 参数 SpawnAndPlayOneShot(table, Vector3)。
/// 现在改为拦 2 参数版本，且接管期无条件静音——解耦链不设 hazardDeath 位，
/// 不能再靠那个位判断。这样大黄蜂任何 wound 音都不会响，洛克人用自己的 hurt 音。
/// </summary>
[HarmonyPatch]
internal static class Patch_HazardWoundAudioSilence
{
    // 【v36 根治】旧 TargetMethod 用 ps[1].ParameterType == typeof(Vector3) 精确匹配，
    // 但 Harmony/PatchAll 里这是跨程序集反射，日志铁证 TargetMethod 抛 HarmonyException
    // → 补丁根本没装上（"Harmony patch skipped: Patch_HazardWoundAudioSilence"），
    // 于是接管期大黄蜂 wound 音一路漏出 = 用户听到的"大黄蜂击中音效"。
    // 正解：TargetMethods 返回所有 SpawnAndPlayOneShot 重载（2 参/3 参全拦），
    // 单方法 try/catch 容错，参数类型按【类型名】判断而非 typeof 跨程序集解析。
    static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
    {
        var t = AccessTools.TypeByName("RandomAudioClipTableExtensions");
        if (t == null)
        {
            MegaManXPlugin.Log?.LogWarning("[WOUNDaudio] RandomAudioClipTableExtensions NOT FOUND");
            yield break;
        }
        var ms = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        for (int i = 0; i < ms.Length; i++)
        {
            var m = ms[i];
            if (m.Name != "SpawnAndPlayOneShot") continue;
            yield return m;   // 所有重载都拦：wound/death table 一律静音（接管期）
        }
    }

    // 无参签名：兼容所有重载（2 参 table+pos、3 参带 volume 等），不声明返回值改写。
    static bool Prefix()
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        NovaInvulnShared.LogBlock("WoundAudio->silenced (takeover)");
        return false;   // 短路：大黄蜂 wound/受伤 table 音全部静音，洛克人用自己的 hurt 音
    }
}

/// <summary>
/// 逐个补丁独立安装：任何一个补丁的目标方法签名不匹配都只跳过该补丁，
/// 绝不让 PatchAll 抛出的 HarmonyException 中断插件 Awake()（否则 U 切换键失效）。
/// </summary>
/// <summary>
/// 【v47 蒸汽重生大黄蜂复现根治·照搬小骑士 mod Patch_Renderer_enabled】
/// 小骑士 mod 撞蒸汽不会"小骑士+大黄蜂同时出现"，正解不在渲染末段追着压
/// （我们 v46 的 forceRenderingOff/OnPreCull 全场景扫描都治标），而在源头：
/// 接管期把大黄蜂本体 Renderer.enabled 的 setter 锁死为 false —— 原生即死重生、
/// HazardRespawn、死亡动画里任何 `mesh.enabled = true` 写入都被这里挡掉。
/// 日志铁证：小骑士 mod 堆栈 Patch_HeroController_OnDestroy→KeepHornet 证明它整套
/// 是靠"禁用大黄蜂本体 + 独立角色对象"架构，而非压 renderer。
///
/// 安全边界（比小骑士 mod 的全局 `return !value` 更保守，绝无误伤）：
///  - 只在 value==true 时拦（允许原生设 false）；
///  - 只拦"大黄蜂本体根 GameObject 上的 Renderer"（__instance.gameObject == HeroController.instance.gameObject），
///    不碰子级/场景装饰/我们自己的特效，杜绝"地板消失/特效消失"历史 bug；
///  - 只在接管激活时生效，交还后完全放行。
/// 极轻量：一次静态 bool 短路 + 一次引用比较，热路径无反射无分配。
/// </summary>
[HarmonyPatch(typeof(Renderer), "enabled", MethodType.Setter)]
internal static class Patch_LockHornetRendererEnabled
{
    static bool Prefix(Renderer __instance, bool value)
    {
        if (!value) return true;                       // 允许原生禁用
        if (!(MegaManXPlugin.ModEnabled && HeroVisualController.ActiveTakeover)) return true;
        var hero = HeroController.instance;
        if (hero == null) return true;
        // 只锁大黄蜂本体根对象上的 renderer；子级/场景/特效一律放行
        if (__instance.gameObject != hero.gameObject)
        {
            // 【v48】原生蒸汽即死会 Instantiate 独立的大黄蜂死亡演出对象
            // （Knight Steam Death(Clone)），名字不含 hornet、也不是 hero 根节点，
            // 绕过 v47 本体锁 → 叠在洛克人上同屏。这里按精确名字补锁。
            string nm = __instance.gameObject.name;
            if (nm.IndexOf("Steam Death", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                nm.IndexOf("Knight Steam", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return true;
        }
        return false;                                  // 接管期禁止大黄蜂本体被设回 enabled=true
    }
}

internal static class CombatPatchInstaller
{
    internal static void Install(Harmony harmony, ManualLogSource log)
    {
        Type[] patchTypes =
        {
            typeof(Patch_LockHornetRendererEnabled),   // 【v47】源头锁死大黄蜂本体 enabled=true（蒸汽重生根治）
            typeof(Patch_SuppressVanillaAttack),
            typeof(Patch_SuppressNailSlashVisual),
            typeof(Patch_SuppressVanillaDash),
            typeof(Patch_SuppressVanillaDashEntry),
            typeof(Patch_SuppressVanillaDashPressed),   // C 专用：连宿主 FSM 的 Dash 输入入口一起屏蔽
            // 【v185】仅屏蔽 QuickCast（技能/工具）的宿主投掷链；Cast（缚丝）走原生逻辑
            typeof(Patch_SuppressThrowTool),
            typeof(Patch_SuppressCanThrowTool),
            typeof(Patch_SuppressBindWhileGenmuBuster),   // 【v199】幻梦零 buster 占用「缚丝」时屏蔽原生 CanBind
            typeof(Patch_SuppressVanillaNailCharge),
            typeof(Patch_AirDashNoGravity),
            typeof(Patch_WallSlideSpeed),
            typeof(Patch_RecoilCancelsDash),
            typeof(Patch_DisableLedgeBuffer),
            typeof(Patch_SuppressVanillaJumpSound),
            typeof(Patch_SuppressHeroVoice),   // 【v25】大黄蜂角色语音（PlayMaker voice action）静音
            typeof(Patch_UppercutNoJumpRelease),   // 升龙斩期间屏蔽宿主跳跃释放清零 vy
            typeof(Patch_SuppressVanillaDamage),
            // 【2026-12-05 十一轮】天星冲刺无敌：暗影冲刺式 Prefix 短路
            typeof(Patch_NovaStrikeHeroBoxEntry),   // 【2026-12-07】上游入口：伤害入队口就拦（蒸汽/尖刺根治）
            typeof(Patch_HeroBoxCheckForDamage),    // 【2026-12-07 第二轮】蒸汽 damages_hero FSM 真正入口
            typeof(Patch_DamageHeroDirectly_OnEnter),   // 【2026-12-07 第三轮】蒸汽 PlayMaker action 入口
            typeof(Patch_DamageHeroDirectlyV2_OnEnter),
            typeof(Patch_NovaStrikeCanTakeDamage),
            typeof(Patch_AllowGrabWhileTakenOver),   // 【v82】接管期强制可抓（无敌源导致 CanBeGrabbed 恒 false）
            typeof(Patch_AllowGrabWhileTakenOverEx),
            // 【v99】临时伤害源上的 NailSlashTravel 生命周期短路（退游戏空引用根治）
            typeof(Patch_NailTravel_OnDisable),
            typeof(Patch_NailTravel_ResetTransform),
            typeof(Patch_NailTravel_Start),
            // 【v100】tink 火花精确落在真实命中点：临时伤害源走专用分支，绕开 collider bounds 边缘算法
            typeof(Patch_TinkEffect_PropExactPosition),
            typeof(Patch_NovaStrikeTakeDamage),
            // 【2026-12-05 十二轮】health/quick/special/hazard-respawn 四道兜底
            typeof(Patch_NovaStrikeTakeHealth),
            typeof(Patch_NovaStrikeQuickDamage),
            typeof(Patch_NovaStrikeSpecialDamage),
            // 【2026-12-07 第八轮·完全解耦】原生即死链四处入口接管期一律短路——
            // 它们会改大黄蜂 hazard 状态 / 重载场景 / 播语音，全部由自实现解耦链替代。
            typeof(Patch_NovaStrikeHazardRespawn),   // GameManager.HazardRespawn（EnterHero 重载场景）
            typeof(Patch_NovaStrikeDieFromHazard),   // Hero.DieFromHazard（hazardDeath+no_input+wound音）
            typeof(Patch_TakeoverPlayerDeadFromHazard), // PlayerDeadFromHazard（HAZARD RELOAD 广播）
            typeof(Patch_TakeoverHeroHazardRespawn),    // Hero.HazardRespawn（doingHazardRespawn+no_input）
            typeof(Patch_TakeoverHeroTakeHealth),    // 大黄蜂受伤语音/特效广播源（HeroDamaged）
            typeof(Patch_HazardWoundAudioSilence),   // 2 参 wound 音静音（接管期无条件）
            // 【2026-12-05 原生下劈】把 nailDamage 临时换成 X/Zero 数值
            typeof(Patch_NativeNailDamage),
            // 【2026-12-05 十七轮】原生下劈音效/月牙重叠 + pogo 后空冲不刷新
            typeof(Patch_SuppressNativeSlashAudioPlay),
            typeof(Patch_SuppressNativeSlashAudioOneShotVolume),
            typeof(Patch_SuppressNativeSlashAudioOneShot),
            typeof(Patch_NativeDownSlashRefreshAirDash),
            // 【2026-12-05 十九轮】连续下劈 pogo 反弹直接刷新空冲（不受 0.6s 窗口限制）
            typeof(Patch_NativeDownSlashPogoBounceRefresh),
            // 【2026-12-05 下劈判定盒太长】原生下劈窗口内缩放 slash transform.localScale.y
            typeof(Patch_NativeDownSlashHitboxHeight),
            // 【2026-12-03 阵亡接力】死亡拦截 / 复活重置
            // 【2026-12-07 伤害穿透根治】Patch_DeathRelay_HealthSync 已从注册表移除：
            // 它在「非接管期」把大黄蜂 PlayerData.TakeHealth 后的血量 SyncCurrentHp 写进
            // 当前洛克人槽位 → 大黄蜂受伤穿透到洛克人（日志：交还后 Hornet 7->3，
            // 再接管槽位被写成 3）。洛克人血量只由 ApplyXDamage/ResetAllHp 管理。
            typeof(Patch_DeathRelay_DeathCatch),
            typeof(Patch_DeathRelay_Respawn),
            typeof(Patch_BenchRestHeal),   // 【2026-12-07】坐椅子回满洛克人双槽位血
            // 【2026-12-03 过门诊断·只读】透明墙/进不去新场景定位
            typeof(Patch_DoorDiag_Enter),
            typeof(Patch_DoorDiag_Stay),
            typeof(Patch_DoorDiag_Try),
            // 【2026-12-06 猎鹰飞行】用二段跳那一下触发飞行；这两个补丁之前写了却没注册，
            // 导致删掉旧 JumpPressed 单点触发后飞行完全失效（按跳只走原生二段跳）。
            typeof(Patch_FalconFlightCanDoubleJump),
            typeof(Patch_FalconFlightDoDoubleJump),
            typeof(Patch_HurtKnockbackMove),  // 【2026-12-07】受击击退：Move Postfix 每帧写回击退速度
            // 【2026-12-22 v140】无前置设置入口：UIManager.Awake 注入 + UIGoBack 返回键接管
            typeof(NativeSettingsAwakePatch),
            typeof(NativeSettingsBackPatch),
        };

        foreach (var type in patchTypes)
        {
            try
            {
                new PatchClassProcessor(harmony, type).Patch();
                log?.LogInfo($"Harmony patch installed: {type.Name}");
            }
            catch (Exception e)
            {
                log?.LogWarning($"Harmony patch skipped: {type.Name} -> {e.GetType().Name}: {e.Message}");
            }
        }
    }
}

// ================================================================================
// 【v99】NailSlashTravel 退游戏空引用根治。
// v98b 为让 X 命中牌子时白色火花落在命中点，给临时伤害源 MMX_PropDamageSource
// 反射挂了原生 NailSlashTravel（TinkEffect 靠 GetComponentInParent<NailSlashTravel>
// 决定火花在伤害源而非玩家）。但该组件在真骨钉对象上有完整依赖，挂到我们的空
// GameObject 后，退游戏 Unity 销毁对象时序里 OnDisable→ResetTransform→Start
// 访问空引用崩溃（日志铁证）。这里只在"我们的临时源"上短路这些生命周期方法：
// 正常骨钉对象的 NailSlashTravel 完全放行，不影响原版；临时源仍保留组件
// （火花位置正确），只是不跑那段会崩的 ResetTransform。
// ================================================================================
internal static class NailTravelGuardShared
{
    internal const string PropSourceName = "MMX_PropDamageSource";
    // 【2026-12-22】TryDoTinkReactionNoDamager 的 obj 参数是 GameObject，不是 Component；
    // 旧实现只认 Component，导致传给 TinkEffect 的临时源 MMX_PropDamageSource 永远
    // 被判为"真骨钉"：既误打 [TINKsrc] 原生骨钉日志，又使 v100 火花精确落点补丁
    // 静默失效。这里同时接受 GameObject 与 Component。
    internal static bool IsPropSource(object inst)
    {
        try
        {
            if (inst == null) return false;
            UnityEngine.GameObject go = inst as UnityEngine.GameObject;
            if (go == null)
            {
                var c = inst as UnityEngine.Component;
                go = c != null ? c.gameObject : null;
            }
            return go != null && go.name == PropSourceName;
        }
        catch { return false; }
    }
}

[HarmonyPatch]
internal static class Patch_NailTravel_OnDisable
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("NailSlashTravel");
        return t != null ? AccessTools.Method(t, "OnDisable", System.Type.EmptyTypes) : null;
    }
    static bool Prefix(object __instance)
    {
        return !NailTravelGuardShared.IsPropSource(__instance);  // 临时源：短路原逻辑
    }
}

[HarmonyPatch]
internal static class Patch_NailTravel_ResetTransform
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("NailSlashTravel");
        return t != null ? AccessTools.Method(t, "ResetTransform", System.Type.EmptyTypes) : null;
    }
    static bool Prefix(object __instance)
    {
        return !NailTravelGuardShared.IsPropSource(__instance);
    }
}

[HarmonyPatch]
internal static class Patch_NailTravel_Start
{
    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("NailSlashTravel");
        return t != null ? AccessTools.Method(t, "Start", System.Type.EmptyTypes) : null;
    }
    static bool Prefix(object __instance)
    {
        return !NailTravelGuardShared.IsPropSource(__instance);
    }
}

// ================================================================================
// 【v100】白色 tink 火花精确落点。
// 反编译 TinkEffect.TryDoTinkReactionNoDamager：
//   Collider2D collider2D = collider;
//   flag9 = collider2D != null (且 useNailPosition 未关掉)
//   flag9 时 case 0/2 把火花 X 强制放到 collider bounds 左/右边缘，
//   case 1/default 把 Y 放到上/下边缘，再用 clampToColliderBounds 收紧。
// 这就是"火花总在牌子右下角"的根因——它不是命中点，而是 bounds 边缘。
// DamageService 已把临时伤害源位置设成真实命中点（含 nail ±2 补偿），
// 这里只在临时源 MMX_PropDamageSource 触发的 tink 调用里临时把 TinkEffect.collider
// 置空、useOwnYPosition 置 false，让原生分支直接使用伤害源位置；Postfix 立即还原，
// 真骨钉和大黄蜂原生行为完全不受影响。
// ================================================================================
[HarmonyPatch]
internal static class Patch_TinkEffect_PropExactPosition
{
    private sealed class TinkState
    {
        internal Collider2D Collider;
        internal bool UseOwnY;
        internal bool ChangedPosition;
        internal bool RecoilHero;
        internal bool ChangedRecoil;
    }

    static System.Reflection.MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("TinkEffect");
        if (t == null) return null;
        return AccessTools.Method(t, "TryDoTinkReactionNoDamager", new System.Type[]
        {
            typeof(GameObject), typeof(bool), typeof(bool), typeof(bool), typeof(Vector2).MakeByRefType()
        });
    }

    static FieldInfo FindField(System.Type t, string name)
    {
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (var cur = t; cur != null; cur = cur.BaseType)
        {
            var f = cur.GetField(name, flags);
            if (f != null) return f;
        }
        return null;
    }

    private static float _lastTinkSrcLog = -10f;

    [HarmonyPrefix]
    static void Prefix(object __instance, GameObject obj, out TinkState __state)
    {
        __state = null;
        if (MegaManXPlugin.ModEnabled == false) return;
        // 【2026-12-22】原生骨钉（大黄蜂）打硬物/地刺时也走这里，限频记录真实对象名，
        // 用于对照洛克人/Zero 与大黄蜂命中同一个丝母地刺的对象层级。
        if (obj != null && !NailTravelGuardShared.IsPropSource(obj)
            && Time.unscaledTime - _lastTinkSrcLog >= 0.5f)
        {
            _lastTinkSrcLog = Time.unscaledTime;
            var cLog = __instance as Component;
            string par = obj.transform.parent != null ? obj.transform.parent.name : "-";
            MegaManXPlugin.Log?.LogInfo(
                $"[TINKsrc] native nail tink inst={cLog?.name} obj={obj.name} parent={par} tag={obj.tag}");
        }
        bool prop = NailTravelGuardShared.IsPropSource(obj);
        bool doExact = TuningConfig.Values.tinkFxExactHitPoint != 0 && prop;
        // 【v145/v146】X 与 Zero 命中带 RecoilHero 的器物（苔骨/公告栏/硬物等）时，
        // 原版 TinkEffect.TryDoTinkReactionNoDamager 会直接调 HeroController.RecoilLeft/
        // Right/Down 把玩家弹开：X 远程连发每发都弹一次 → 远处打中后持续后退；
        // Zero 光剑砍器物也被弹退，手感很怪。这里只在临时伤害源的同步调用栈内临时关掉
        // RecoilHero，火花/音效/FSM TINK/器物破坏/pogo 全部保留，拼刀与受击击退不受影响。
        bool doNoRecoil = prop && DamageService.SuppressPropRecoil;
        if (!doExact && !doNoRecoil) return;
        var c = __instance as Component;
        if (c == null) return;
        var st = new TinkState();
        __state = st;
        if (doExact)
        {
            var colField = FindField(c.GetType(), "collider");
            var yField = FindField(c.GetType(), "useOwnYPosition");
            if (colField != null && colField.FieldType == typeof(Collider2D))
            {
                st.Collider = colField.GetValue(c) as Collider2D;
                st.UseOwnY = yField != null && yField.FieldType == typeof(bool) && (bool)yField.GetValue(c);
                st.ChangedPosition = true;
                colField.SetValue(c, null);
                if (yField != null && yField.FieldType == typeof(bool)) yField.SetValue(c, false);
            }
        }
        if (doNoRecoil)
        {
            var rField = FindField(c.GetType(), "RecoilHero");
            if (rField != null && rField.FieldType == typeof(bool))
            {
                st.RecoilHero = (bool)rField.GetValue(c);
                rField.SetValue(c, false);
                st.ChangedRecoil = true;
            }
        }
    }

    static void Restore(object __instance, TinkState __state)
    {
        if (__state == null) return;
        var c = __instance as Component;
        if (c == null) return;
        if (__state.ChangedPosition)
        {
            var colField = FindField(c.GetType(), "collider");
            var yField = FindField(c.GetType(), "useOwnYPosition");
            if (colField != null && colField.FieldType == typeof(Collider2D))
                colField.SetValue(c, __state.Collider);
            if (yField != null && yField.FieldType == typeof(bool))
                yField.SetValue(c, __state.UseOwnY);
        }
        if (__state.ChangedRecoil)
        {
            var rField = FindField(c.GetType(), "RecoilHero");
            if (rField != null && rField.FieldType == typeof(bool))
                rField.SetValue(c, __state.RecoilHero);
        }
    }

    [HarmonyPostfix]
    static void Postfix(object __instance, TinkState __state)
    {
        Restore(__instance, __state);
    }

    [HarmonyFinalizer]
    static System.Exception Finalizer(object __instance, TinkState __state, System.Exception __exception)
    {
        Restore(__instance, __state);
        return __exception;
    }
}

// ================================================================================
// 【2026-12-03 阵亡接力】X 死→Zero / Zero 死→X / 双死→大黄蜂原生死亡。
// 血量仍是宿主 PlayerData.health 单条；这里在伤害后同步给当前角色槽位，
// 在死亡总闸 CheckDeathCatch 决定是否拦截死亡并接力切人。
// 大黄蜂未接管时全部放行 → 宿主原生死亡，不受影响。
// ================================================================================

/// <summary>
/// 【已停用 2026-12-07】血量扣减后同步给当前角色槽位。
/// 伤害分离后此路径会把大黄蜂受伤血量写进洛克人槽位（穿透），不再注册。
/// 保留类体仅作历史参考，勿重新加入 CombatPatchInstaller。
/// </summary>
[HarmonyPatch]
internal static class Patch_DeathRelay_HealthSync
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("PlayerData");
        return t != null ? AccessTools.Method(t, "TakeHealth",
            new[] { typeof(int), typeof(bool), typeof(bool) }) : null;
    }

    static void Postfix(object __instance, object[] __args)
    {
        // 【2026-12-07 受伤分离】接管期宿主 playerData.health 已冻结（官方无敌源 +
        // TakeDamage Prefix 短路），槽位血由 HeroSwitchService.ApplyXDamage 独立管理，
        // X/Zero 受击音也在那里播。这里若再同步/播音会重复扣血和双份音效 → 直接跳过。
        if (HeroVisualController.ActiveTakeover) return;
        if (!MegaManXPlugin.ModEnabled) return;
        if (TuningConfig.Values.deathRelayEnabled <= 0) return;
        try
        {
            var f = __instance.GetType().GetField("health",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) return;
            int hp = (int)f.GetValue(__instance);
            HeroSwitchService.Instance.SyncCurrentHp(hp);
        }
        catch { /* 同步失败保守放过，不影响原版伤害 */ }
    }
}

/// <summary>
/// 死亡总闸拦截：血量≤0 且未死时宿主会 StartCoroutine(Die(false,false))。
/// 当前是有接力的洛克人角色且队友存活 → return false 拦截死亡，执行接力切人。
/// 否则放行原生死亡（双死 / 大黄蜂未接管 / 开关关闭）。
/// </summary>
[HarmonyPatch]
internal static class Patch_DeathRelay_DeathCatch
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("HeroController");
        return t != null ? AccessTools.Method(t, "CheckDeathCatch", System.Type.EmptyTypes) : null;
    }

    static bool Prefix(HeroController __instance)
    {
        // 未接管 = 大黄蜂本体 → 原生死亡流程，绝不切到洛克人
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return true;
        if (TuningConfig.Values.deathRelayEnabled <= 0) return true;
        if (__instance == null || __instance.cState == null) return true;
        // 必须血量真的≤0 才算致命；CheckDeathCatch 在满血时也会被调用（内部自行 return）。
        // 漏掉这个判断会导致满血时误判阵亡、把当前角色 HP 清零。
        if (__instance.playerData == null || __instance.playerData.health > 0) return true;
        // 已经 dead 的帧不再重复接力
        if (__instance.cState.dead) return true;

        // 【2026-12-07 用户实测】PL_OUT=人物阵亡音。在切人/接力前用当前角色触发，
        // 避免 HandleLethalDamage 换人后拿错角色；大黄蜂本体死亡不走这里。
        AudioManager.Play(AudioManager.PlayerOut, 0.9f);

        bool relay = HeroSwitchService.Instance.HandleLethalDamage(__instance);
        if (!relay)
        {
            // 双死且开关关闭：锁定 X/Zero 的 Dying 帧（人偶保持显示），
            // 再放行宿主原生死亡流程 → 回上次存档点。
            MegaManXPlugin.Instance?.ShowDeathAnimIfPending();
        }
        return !relay;   // relay=true → return false 阻止宿主 Die
    }
}

/// <summary>复活后重置双角色 HP（Code Red: 两人各自满血重生）。</summary>
[HarmonyPatch]
internal static class Patch_DeathRelay_Respawn
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("GameManager");
        return t != null ? AccessTools.Method(t, "ReadyForRespawn",
            new[] { typeof(bool) }) : null;
    }

    static void Postfix()
    {
        if (!MegaManXPlugin.ModEnabled) return;
        try
        {
            var hero = HeroController.instance;
            HeroSwitchService.Instance.ResetAllHp(hero);
            // 清掉双死阵亡帧标记：无论走"切回大黄蜂"还是"原生死亡回存档点"，
            // 复活后都不能残留旧死亡姿势。
            MegaManXPlugin.Instance?.OnPlayerRespawned();
            // 复活后保持接管状态（最后阵亡的角色满血重生），不强制交还大黄蜂；
            // "双死切回大黄蜂"由 HandleLethalDamage 在死亡时直接交还，不走复活。
        }
        catch { }
    }
}

/// <summary>兜底：屏蔽任何漏网的宿主原生玩家伤害，避免与自研伤害双重结算。</summary>
[HarmonyPatch]
internal static class Patch_SuppressVanillaDamage
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("DamageEnemies");
        // 丝之歌 1.0.30000 的真实签名：bool TryDoDamage(Collider2D target, bool isFirstHit)
        return t != null ? AccessTools.Method(t, "TryDoDamage",
            new[] { typeof(Collider2D), typeof(bool) }) : null;
    }

    [HarmonyPrefix]
    static bool Prefix(object __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover)
            return true;

        // 【2026-12-05 原生下劈】宿主 NailSlash/HeroDownAttack 自己结算命中、
        // 器物交互、弹起与二段跳重置，必须放行玩家伤害；伤害数值由
        // Patch_NativeNailDamage 临时替换成 X/Zero 的伤害。
        if (NativeDownSlashBridge.Active)
            return true;

        try
        {
            var t = __instance.GetType();
            var fIsHero = t.GetField("isHeroDamage",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
            if (fIsHero != null && !(bool)fIsHero.GetValue(__instance))
                return true;   // 非玩家伤害，放行

            return false;      // 玩家伤害：屏蔽，由自研系统负责
        }
        catch
        {
            return true;       // 反射失败时保守放行，避免破坏游戏
        }
    }

    /// <summary>
    /// 【v176】原生下劈命中真敌人回能补口：downSlashUseNative=1 时下劈走宿主
    /// DamageEnemies.TryDoDamage → HitTaker.Hit，完全绕开自研 DamageService.Hit
    /// 第 513 行的 EnergySystem.OnHitEnemy(0)，所以下劈打中不回能。
    /// 仅在原生下劈窗口内、确实结算伤害（__result=true）且目标有 HealthManager
    /// 时按与 DamageService.Hit 完全相同的口径补一次回能（X +5 / Zero +2 / 终甲 +1）；
    /// 器物/草/尖刺/非玩家伤害不回能，宿主 damagedColliders 已按 collider 去重。
    /// </summary>
    [HarmonyPostfix]
    static void Postfix(object __instance, Collider2D target, bool __result)
    {
        if (!__result || !MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover
            || !NativeDownSlashBridge.Active || target == null) return;
        try
        {
            var t = __instance.GetType();
            var fIsHero = t.GetField("isHeroDamage",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
            if (fIsHero != null && !(bool)fIsHero.GetValue(__instance)) return;
            if (target.GetComponentInParent<HealthManager>(true) == null) return;
            EnergySystem.OnHitEnemy(0);
        }
        catch { }
    }
}

/// <summary>
/// 【2026-12-07 坐椅子回满血】参考宿主 RestBenchHelper.SetOnBench(bool)。
/// 反编译铁证：坐下时 FSM 调 SetOnBench(true)，起身/OnDisable 调 SetOnBench(false)。
/// 只在【接管期 && onBench=true 上升沿】把洛克人双槽位回满（xMaxHp=30），
/// 并同步宿主 playerData.health（原生 HUD 已隐藏，仅为避免交还时血量错乱）。
/// 只做 Prefix 观察 + 回血，不碰宿主 FSM/状态机，绝不影响椅子本身交互。
/// </summary>
[HarmonyPatch]
internal static class Patch_BenchRestHeal
{
    private static bool _wasOnBench;

    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("RestBenchHelper");
        if (t == null) return null;
        return AccessTools.Method(t, "SetOnBench", new[] { typeof(bool) });
    }

    static void Prefix(bool onBench)
    {
        bool rising = onBench && !_wasOnBench;
        _wasOnBench = onBench;
        if (!rising) return;
        if (!MegaManXPlugin.ModEnabled) return;
        if (!HeroVisualController.ActiveTakeover)
        {
            // 【2026-12-22】全灭交还大黄蜂后坐椅子：解除出局锁定（不刷洛克人血，
            // 因为当前不是接管态）；否则玩家交还后只能靠死亡复活才能解锁。
            HeroSwitchService.Instance.ClearBothDownLockout();
            return;
        }
        try
        {
            var hero = HeroController.instance;
            HeroSwitchService.Instance.ResetAllHp(hero);
            if (hero != null && hero.playerData != null)
                hero.playerData.health = Mathf.Clamp(HeroSwitchService.MaxHp, 1,
                    Mathf.Max(HeroSwitchService.MaxHp, hero.playerData.maxHealth));
            MegaManXPlugin.Log?.LogInfo($"[BENCHheal] seated -> X/Zero HP both refilled to {HeroSwitchService.MaxHp}");
        }
        catch (System.Exception e)
        {
            MegaManXPlugin.Log?.LogWarning($"[BENCHheal] failed: {e.Message}");
        }
    }
}

/// <summary>
/// 【2026-12-07 受击体感第二轮】击退位移根治。
/// 根因：HeroVisualController.ApplyHurtImpulse 只在受击瞬间写一次 rb.linearVelocity，
/// 而宿主 HeroController.Move(float,bool)（反编译 3921 行，由 DoMovement 每物理帧调用）
/// 会重算速度把击退摩擦回 0 → 位移从未发生，只剩 damage 帧"定在原地"。
/// 宿主原生靠 cState.recoiling 每帧写 recoilVector 维持（3037-3040行），但写 cState 会卡死。
/// 这里改在 Move 的 Postfix 里、严格限时窗口内每帧写回击退速度：不碰 cState，物理层可逆，
/// 窗口过期立刻停手，宿主正常移动随即接管。
/// </summary>
[HarmonyPatch]
internal static class Patch_HurtKnockbackMove
{
    static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(HeroController), "Move", new[] { typeof(float), typeof(bool) });
    }

    static void Postfix(HeroController __instance)
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return;
        var vis = HeroVisualController.Instance;
        if (vis == null || TuningConfig.Values.xHurtKnockbackEnabled <= 0) return;

        // 【2026-12-09 v17 → v102】窗口仍走 unscaledTime，防止 BOSS 顿帧把窗口拉长；
        // v102 追加 FreezeMoment 补偿：窗口尾部加 xHurtFreezeWait，但衰减只按
        // KnockbackDuration 计算，顿帧结束后仍有完整可运动时长，避免"看不到击退"。
        // 到了可运动窗口末尾 vy→0，宿主重力自然接管回落。
        float now = Time.unscaledTime;
        if (now >= vis.KnockbackUntil) return;   // 窗口过期：不再写，宿主正常接管

        // 技能期（飞行/天星击/必杀）本就吞伤害不会走到这；再加一道保险避免覆盖技能速度
        if (NovaInvulnShared.Active) return;

        try
        {
            var rb = __instance.GetComponent<Rigidbody2D>();
            if (rb == null) return;
            // 【v102】顿帧补偿：窗口 = 可运动时长 + FreezeMoment 时长；
            // 衰减只按可运动时长算，避免 0.18s 顿帧把 0.26s 击退吃掉。
            float elapsed = Mathf.Max(0f, (now - vis.KnockbackStart) - vis.KnockbackFreezeComp);
            float remain = Mathf.Clamp01(1f - elapsed / Mathf.Max(0.01f, vis.KnockbackDuration));
            if (remain <= 0f) return;
            // 垂直上抛按剩余比例衰减：起始 vy 全额、末尾归零，绝不持续注入固定正值。
            rb.linearVelocity = new Vector2(vis.KnockbackVx, vis.KnockbackVy * remain);
            if (Time.frameCount % 6 == 0)
                MegaManXPlugin.Log?.LogDebug($"[HURTfeel][v102] Move write vx={vis.KnockbackVx:0.0} " +
                                             $"vy={vis.KnockbackVy * remain:0.0} remain={remain:0.00}");
        }
        catch { }
    }
}
