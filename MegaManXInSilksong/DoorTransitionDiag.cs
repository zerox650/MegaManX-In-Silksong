using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-03 过门诊断·只读】hook 丝之歌原生过门判定链，把"进不去新场景/透明墙"
/// 涉及的所有门槛状态打到日志。纯诊断，不修改任何行为。
///
/// 过门总闸 TransitionPoint.TryDoTransition 的静默 return 门槛（dncil 反汇编实测）：
///   1) gm == null                       → return
///   2) IsTransitionBlocked == true      → return
///   3) isHeroInPosition == false        → return
///   4) body.linearVelocity.y &gt;= 0      → return（部分门要求下落中）
///   5) cState.recoiling / isInCutsceneMovement / isBinding /
///      superDashing / isBackSprinting / isBackScuttling → 各种拦截
/// 另外 OnTriggerEnter2D 第一步就检查 collider 的 layer/组件，不匹配直接 return，
/// 所以也 hook 它确认 trigger 是否真的被触发。
/// </summary>
internal static class DoorTransitionDiag
{
    private static ManualLogSource Log => MegaManXPlugin.Log;
    private const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    // get_IsTransitionBlocked 是 TransitionPoint 的静态 getter（IL 用 call 而非 callvirt，
    // 且前面没有 ldarg.0）。只用 Instance 标志会反射不到，日志一直显示 <null>。
    private const BindingFlags BFS = BF | BindingFlags.Static;
    private static float _nextLog;
    private static float _nextTryLog;

    /// <summary>反射读字段或属性，读到什么算什么，绝不抛异常。</summary>
    private static object Get(object obj, string name)
    {
        if (obj == null) return null;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BF);
            if (f != null)
            {
                try { return f.GetValue(obj); } catch { return "<err>"; }
            }
            var p = t.GetProperty(name, BF);
            if (p != null && p.CanRead)
            {
                try { return p.GetValue(obj, null); } catch { return "<err>"; }
            }
        }
        return "<null>";
    }

    private static string S(object o) => o == null ? "<null>" : o.ToString();

    /// <summary>读取 GameManager.GameState（PLAYING=4）；读不到返回 -1 保守放行。</summary>
    internal static int GameStateOf(object tp)
    {
        try
        {
            object gs = Get(Get(tp, "gm"), "GameState");
            return gs == null ? -1 : System.Convert.ToInt32(gs);
        }
        catch { return -1; }
    }

    /// <summary>反射调用无参方法（IsTransitionBlocked 是属性 getter，不是字段）。</summary>
    private static object Call(object obj, string name)
    {
        if (obj == null) return "<null>";
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var m = t.GetMethod(name, BFS);
            if (m != null && m.GetParameters().Length == 0)
            {
                try { return m.Invoke(m.IsStatic ? null : obj, null); }
                catch (Exception) { return "<err>"; }
            }
        }
        return "<null>";
    }

    /// <summary>
    /// 打印一次完整门槛快照。TryDoTransition 用独立节流（0.5s），
    /// 否则会被每帧 OnTriggerStay2D 的 Dump 吃掉名额 —— 上次就因此看不到真正过门那一帧。
    /// </summary>
    internal static void Dump(object tp, string where, Collider2D other, bool force = false)
    {
        if (!MegaManXPlugin.ModEnabled) return;
        if (force)
        {
            if (Time.unscaledTime < _nextTryLog) return;
            _nextTryLog = Time.unscaledTime + 0.5f;
        }
        else
        {
            if (Time.unscaledTime < _nextLog) return;
            _nextLog = Time.unscaledTime + 0.2f;
        }
        try
        {
            var gm = Get(tp, "gm");
            var hero = HeroController.instance;
            var cs = hero != null ? hero.cState : null;
            Rigidbody2D body = null;
            if (hero != null)
            {
                var b = Get(hero, "Body");
                body = b as Rigidbody2D;
                if (body == null) body = hero.GetComponent<Rigidbody2D>();
            }
            Vector2 vel = body != null ? body.linearVelocity : Vector2.zero;

            // GetGatePosition() 是实例方法；宿主 IL 里拿它跟 3/4 比，必须同时打印数值。
            string gatePos = "?";
            object gateVal = null;
            try
            {
                var tpType = tp.GetType();
                var m = tpType.GetMethod("GetGatePosition", BF);
                if (m != null) gateVal = m.Invoke(tp, null);
            }
            catch { }
            if (gateVal != null)
            {
                string gnum;
                try { gnum = System.Convert.ToInt32(gateVal).ToString(); }
                catch { gnum = "?"; }
                gatePos = $"{gateVal}({gnum})";
            }

            var gsObj = Get(gm, "GameState");
            string gsNum = "?";
            try { gsNum = System.Convert.ToInt32(gsObj).ToString(); } catch { }
            // 宿主过门后半段会拿 tp.collider.bounds 和英雄 collider.bounds 做吸附位移；
            // 只碰到门口边缘时这里会一眼看出来。
            var tpCol = Get(tp, "collider") as Collider2D;
            var heroCol = hero != null ? hero.GetComponent<Collider2D>() : null;
            string boxInfo = "";
            if (tpCol != null && heroCol != null)
            {
                var a = tpCol.bounds;
                var b = heroCol.bounds;
                boxInfo = $"| tpBox x[{a.min.x:0.00},{a.max.x:0.00}] y[{a.min.y:0.00},{a.max.y:0.00}] " +
                          $"heroBox x[{b.min.x:0.00},{b.max.x:0.00}] y[{b.min.y:0.00},{b.max.y:0.00}]";
            }
            // 【2026-12-04】旧标签按 localScale.x 符号打 L/R，和宿主真实朝向正好相反
            // （FaceRight→localScale.x=-1）。改为直接显示 cState.facingRight，并附 localScale.x
            // 符号：fr=R/sx- 或 fr=L/sx+ = 一致；fr=R/sx+ 或 fr=L/sx- = 脱节。
            string face;
            if (hero == null) face = "?";
            else
            {
                bool fr = cs != null && cs.facingRight;
                face = $"{(fr ? "R" : "L")}/sx{(hero.transform.localScale.x < 0f ? "-" : "+")}";
            }

            Log?.LogInfo($"[DOORdiag] {where} tp={S(Get(tp, "name"))} " +
                $"gate={gatePos} target={S(Get(tp, "targetScene"))} entry={S(Get(tp, "entryPoint"))} " +
                $"blocked={S(Call(tp, "get_IsTransitionBlocked"))} " +
                $"active={S(Get(tp, "activated"))} inactive={S(Get(tp, "isInactive"))} " +
                $"waiting={S(Get(tp, "isTransitionWaiting"))} " +
                // 【2026-12-03】isHeroInPosition 属于 HeroController（IL 实锤），不是 gm。
                $"| gmState={S(gsObj)}({gsNum}) heroInPos={S(Get(hero, "isHeroInPosition"))} " +
                $"| vel=({vel.x:0.00},{vel.y:0.00}) face={face} " +
                $"recoiling={S(Get(cs, "recoiling"))} cutscene={S(Get(cs, "isInCutsceneMovement"))} " +
                $"binding={S(Get(cs, "isBinding"))} superDash={S(Get(cs, "superDashing"))} " +
                $"superDashWall={S(Get(cs, "superDashOnWall"))} " +
                $"backSprint={S(Get(cs, "isBackSprinting"))} backScuttle={S(Get(cs, "isBackScuttling"))} " +
                $"onGround={S(Get(cs, "onGround"))} shaman={S(Call(hero, "IsShamanCrestEquipped"))} " +
                boxInfo +
                (other != null ? $"| other={other.name} layer={other.gameObject.layer}" : ""));
        }
        catch (Exception e)
        {
            Log?.LogWarning($"[DOORdiag] dump failed: {e.Message}");
        }
    }
}

/// <summary>门 trigger 进入：确认 collider 是否被宿主认成英雄（第一步就会拦截）。</summary>
[HarmonyPatch]
internal static class Patch_DoorDiag_Enter
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("TransitionPoint");
        return t != null ? AccessTools.Method(t, "OnTriggerEnter2D") : null;
    }
    // HarmonyX 按参数名注入，参数名必须与原方法一致（原签名 movingObj）。
    static void Prefix(object __instance, Collider2D movingObj)
        => DoorTransitionDiag.Dump(__instance, "OnTriggerEnter2D", movingObj);
}

/// <summary>门 trigger 停留：站门口不动时靠这个持续判定。</summary>
[HarmonyPatch]
internal static class Patch_DoorDiag_Stay
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("TransitionPoint");
        return t != null ? AccessTools.Method(t, "OnTriggerStay2D") : null;
    }
    static void Prefix(object __instance, Collider2D movingObj)
        => DoorTransitionDiag.Dump(__instance, "OnTriggerStay2D", movingObj);
}

/// <summary>过门总闸：所有门槛的最终裁定点。</summary>
[HarmonyPatch]
internal static class Patch_DoorDiag_Try
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("TransitionPoint");
        return t != null ? AccessTools.Method(t, "TryDoTransition") : null;
    }
    static void Prefix(object __instance, Collider2D heroCollider)
    {
        // 【2026-12-07 用户指定基线 01:20】飞行过门完全不插手：
        // 不通知飞行控制器、不跳过宿主 TryDoTransition、不改 isHeroInPosition、不碰速度。
        // force=true：TryDoTransition 用独立节流，避免被 OnTriggerStay2D 的 Dump 抢走日志名额。
        DoorTransitionDiag.Dump(__instance, "TryDoTransition", heroCollider, true);
        DoorTransitionUnblock.Run(__instance, heroCollider);
    }
}

/// <summary>
/// 【2026-12-03 透明墙根治】丝之歌过门总闸 TransitionPoint.TryDoTransition 的 IL 铁证：
///   IL_0051 get_linearVelocity → IL_005B ldc.r4 0 → IL_0060 blt.un.s
///   即 hero.Body.linearVelocity.y &lt; 0（必须正在下落）才放行，否则 IL_0062 静默 ret。
/// 复现链：空中下劈 pogo 反弹 vy=+18 → 攀墙上墙 vy≈0（Patch_WallSlideSpeed 把它 Lerp 到近 0）
/// → 走到门口时 vy 仍 &gt;=0 → 被这道门槛静默挡住 = "像透明墙"。
/// 触发一次原生边缘攀爬(mantle)后角色进入下落 vy&lt;0 → 立刻能进，完全吻合。
///
/// 修法：在 TryDoTransition 进入时，若其它门槛都满足、唯独 vy&gt;=0 卡住，
/// 给一个极小的下落速度（-0.05，肉眼不可见、不改变手感），让原生判定通过。
/// 只在"确实在门口、trigger 已触发"的这一帧生效，且可 tuning 关闭。
/// </summary>
internal static class DoorTransitionUnblock
{
    private static readonly System.Reflection.BindingFlags BF =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
    private static readonly System.Reflection.BindingFlags BFS = BF | System.Reflection.BindingFlags.Static;
    private static int _lastSkipState = -1;
    // 【v167】刚进入新场景后的防弹回保护窗口到期时间（unscaledTime）。
    private static float _postEntryGraceUntil;

    private static object Get(object obj, string name)
    {
        if (obj == null) return null;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BF);
            if (f != null) { try { return f.GetValue(obj); } catch { return null; } }
            var p = t.GetProperty(name, BF);
            if (p != null && p.CanRead) { try { return p.GetValue(obj, null); } catch { return null; } }
        }
        return null;
    }

    private static bool Bool(object obj, string name)
    {
        var v = Get(obj, name);
        return v is bool b && b;
    }

    private static object Call(object obj, string name)
    {
        if (obj == null) return null;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var m = t.GetMethod(name, BFS);
            if (m != null && m.GetParameters().Length == 0)
            {
                try { return m.Invoke(m.IsStatic ? null : obj, null); } catch { return null; }
            }
        }
        return null;
    }

    private static void SetField(object obj, string name, object value)
    {
        if (obj == null) return;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BF);
            if (f != null) { f.SetValue(obj, value); return; }
            var p = t.GetProperty(name, BF);
            if (p != null && p.CanWrite) { p.SetValue(obj, value, null); return; }
        }
    }

    /// <summary>由 Patch_DoorDiag_Try.Prefix 调用。只修门槛，不动其它判定。</summary>
    internal static void Run(object tp, Collider2D heroCollider)
    {
        if (!MegaManXPlugin.ModEnabled) return;
        var tune = TuningConfig.Values;
        if (tune == null) return;
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null) return;

        // 【2026-12-04 过场倒着进门根治】GameState:
        //   PLAYING=4 / ENTERING_LEVEL=3 / EXITING_LEVEL=6。
        //   卡门 bug 只发生在 PLAYING（玩家实际操控、下劈 pogo + 背向冲刺撞门）；
        //   进出场景过场时宿主自己会按门的 entry 方向设置朝向（FaceLeft/FaceRight），
        //   此时我们的 doorFacingFix 强行翻 localScale.x + cState.facingRight，
        //   就会把人偶朝向翻反 → "倒着走进去"。过场期间一律不插手。
        //   gm 读不到时保守放行（沿用旧行为，不影响正常修复）。
        object gsObj = Get(Get(tp, "gm"), "GameState");
        int gsNum = -1;
        try { gsNum = System.Convert.ToInt32(gsObj); } catch { }
        if (gsNum >= 0 && gsNum != 4)
        {
            if (_lastSkipState != gsNum)
            {
                _lastSkipState = gsNum;
                MegaManXPlugin.Log?.LogDebug($"[DOORskip] gmState={gsNum} (transition) skip all door fixes");
            }
            // 【v167】过场期间持续刷新保护期到期时间：进入新场景时宿主把角色放到
            // top/bottom 入口门 trigger 上并以 SPEED_TO_ENTER_SCENE_DOWN 落下；
            // 过场结束那一帧角色常仍站在入口门内且 onGround=True/vy=0，若这时
            // doorVelocityGateFix 把 vy 改成 -0.05，就会立刻触发"返回上一个场景"的门
            // → 用户实测高速下跳 Bonetown bot2→Tut_01 top1 后人物消失又被弹回 Bonetown
            // （日志 5991 [DOORfix] vy=0.00->-0.05 后 5997 scene=Bonetown 铁证）。
            _postEntryGraceUntil = Time.unscaledTime + 0.6f;
            return;
        }
        if (_lastSkipState >= 0 && _lastSkipState != 4)
        {
            // 过场刚结束：0.6s 内不做任何 door fix（不改朝向/isHeroInPosition/vy）。
            // 原生 vy<0 的下落过门判定不受影响，只是不让本补丁替玩家"补一脚"弹回旧场景。
            _lastSkipState = -1;
            MegaManXPlugin.Log?.LogDebug("[DOORskip] post-entry grace 0.6s (no door fixes, avoid instant bounce-back)");
            if (Time.unscaledTime < _postEntryGraceUntil) return;
        }
        else if (Time.unscaledTime < _postEntryGraceUntil) return;

        // 宿主自己的硬门槛（这些为 true 时原生本来就不让过，不能强行放行）：
        var cs = hero.cState;
        if (cs.recoiling || cs.isInCutsceneMovement || cs.isBinding
            || cs.superDashing || cs.isBackSprinting || cs.isBackScuttling) return;
        // 门被显式 block（剧情锁门）→ 尊重原版。注意这是属性 getter，不是字段。
        if (Call(tp, "get_IsTransitionBlocked") is bool blocked && blocked) return;

        // ====================================================================
        // 【2026-12-03 23:30 真·根因】朝向门槛 —— 日志铁证：
        //   成功过门: vel=(-21.28,0) face=R gate=left(2)  ✓（比卡住时还快）
        //   卡死门口: vel=(-26.24,-23.20) face=L gate=left(2) ✗
        //   所有门槛(blocked/heroInPos/vy/cState)都相同且通过，唯一差别就是 face。
        // 宿主 TryDoTransition IL_0072~0136:
        //   IL_0072 ldarg.1(heroCollider) → transform.localScale.x
        //   IL_0087 clt 0 → loc2 = (localScale.x < 0)   ← 注意这是日志里的 "face=L"
        //   gate=2(left门) IL_0115:
        //     loc2=true (localScale.x<0) & !backSprint → IL_0135 loc3=1  ← blocked
        //     loc2=false(localScale.x>0)             → IL_0137 loc3=0  ← 放行
        //   gate=1(right门) IL_00F1 反之（要求 localScale.x<0）。
        //   = left 门要 localScale.x>0；right 门要 localScale.x<0。
        //   IL_0137 loc3=1 → IL_0148 SetVelocity(Vector2.zero) + bounds 吸附位移 + ret
        //   → 这就是"卡住后 vy 被清成 0、人贴门框进不去"的原因，不是 velocity gate。
        // 触发链：下劈 pogo 反弹 vy=+18 → 背向冲刺跳 vx=-26.24、localScale.x<0 → 撞 left 门。
        // 修法：临门一帧把 localScale.x 翻到宿主放行方向，并同步 cState.facingRight
        //   （宿主 FaceRight/FaceLeft 有 early-return，两者必须一致，见 HeroSwitchService）。
        //   综合 IL 两张表（backSprinting 已提前 return）：要求 (localScale.x<0) == (gate==1)。
        // ====================================================================
        if (tune.doorFacingFix > 0 && heroCollider != null)
        {
            object gv = Call(tp, "GetGatePosition");
            int gate = -1;
            try { gate = System.Convert.ToInt32(gv); } catch { }
            if (gate == 1 || gate == 2)
            {
                var tr = heroCollider.transform;
                float sx = tr.localScale.x;
                bool negX = sx < 0f;                 // 日志里显示为 face=L
                bool wantNegX = (gate == 1);          // right 门要 <0；left 门要 >0
                if (negX != wantNegX && Mathf.Abs(sx) > 0.001f)
                {
                    float newX = -sx;
                    tr.localScale = new Vector3(newX, tr.localScale.y, tr.localScale.z);
                    // 宿主符号基准：localScale.x<0 = 面朝右(cState.facingRight=true)。
                    var heroCtrl = HeroController.instance;
                    if (heroCtrl != null && heroCtrl.cState != null)
                        heroCtrl.cState.facingRight = newX < 0f;
                    MegaManXPlugin.Log?.LogDebug($"[DOORfix3] tp={Get(tp, "name")} gate={gate} " +
                        $"localScale.x {(negX ? "L" : "R")}->{(negX ? "R" : "L")}, cState.facingRight synced");
                }
            }
        }

        if (tune.doorVelocityGateFix <= 0) return;

        // 【2026-12-03 真正卡点】宿主 TryDoTransition 的 IL 顺序：
        //   IL_0042 ldfld isHeroInPosition → IL_004A ret（false 直接返回）
        //   IL_004B get_Body → IL_0060 vy<0 → IL_0062 ret
        // 即 isHeroInPosition 这道门槛在 vy 之前！上一版只改 vy，所以 [DOORfix]
        // 一直刷屏却完全没用。这里在门口 trigger 触发的这一帧把标志补上。
        if (tune.doorHeroInPositionFix > 0 && !Bool(hero, "isHeroInPosition"))
        {
            SetField(hero, "isHeroInPosition", true);
            MegaManXPlugin.Log?.LogDebug($"[DOORfix2] tp={Get(tp, "name")} " +
                "isHeroInPosition=false -> true (was blocking before velocity gate)");
        }

        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb == null) return;
        float vy = rb.linearVelocity.y;
        if (vy < 0f) return;   // 已在下落，不需要修

        // 【2026-12-06 复现根治】旧代码只要 vy>=0 就无条件砍成 -0.05，
        // 误伤"玩家主动跳跃/冲刺上升中撞到门口 trigger"：日志铁证
        //   f=8974 JUMP UP vy=17.40 → 撞 top1 门时 vy=12.60 → [DOORfix] -0.05
        //   → 上升动能被抹掉(高度下降) + 立刻 EXITING_LEVEL 场景切换(模糊抖动)。
        // 原修复只针对 pogo 反弹/攀墙后 vy≈0 被门静默挡住的情形，所以这里设上限：
        //   0 <= vy <= doorVelocityGateMaxUp 才放行；vy 明显为正(玩家主动上升)时不插手，
        //   让原生 vy>=0 静默 return，玩家自然上升/下落，绝不砍速度、绝不误触发过门。
        float maxUp = tune.doorVelocityGateMaxUp;
        if (vy > maxUp)
        {
            MegaManXPlugin.Log?.LogDebug($"[DOORskip] tp={Get(tp, "name")} " +
                $"vy={vy:0.00} > maxUp={maxUp:0.00} (player rising, leave velocity alone)");
            return;
        }

        // IL_0062 会因 vy>=0 静默 ret —— 给微小下落速度放行。
        rb.linearVelocity = new Vector2(rb.linearVelocity.x, -0.05f);
        MegaManXPlugin.Log?.LogDebug($"[DOORfix] tp={Get(tp, "name")} " +
            $"vy={vy:0.00} -> -0.05 (pogo/wall-cling velocity gate unblocked)");
    }
}
