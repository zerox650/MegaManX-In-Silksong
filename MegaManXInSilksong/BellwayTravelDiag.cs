using System;
using System.Collections;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v151】钟道站 / 管道 / 潜艇快速传送 UI 链路诊断 + 过场护栏。
///
/// 现象：所有钟道站选了站点后没有反应（菜单能打开、能高亮，确认无效）。
/// 原版链路（反编译铁证）：
///   FastTravelMapBase.Open() -> PaneOpenedCompleteRoutine() -> UISelectionList.SetActive(true)
///   -> UISelectionList.Update() 读 Platform.Current.GetMenuAction(inputActions) == Submit
///   -> UISelectionListItem.Submit() -> FastTravelMapButtonBase.Submit()
///   -> FastTravelMapBase.ConfirmLocation() -> LocationConfirmed / pane.PaneEnd()
///   -> OpenFastTravelUI.OnPaneClosed() -> Fsm.Event(ClosedEvent) -> FastTravelCutscene.Start()
///
/// 本类只做只读日志（不拦截、不改任何原版行为），并在面板/旅行过场期间置位
/// IsActive 护栏，避免 mod 的 no_input 巡检 / ForceRecoverNoInput 抢改宿主状态。
/// </summary>
public static class BellwayTravelDiag
{
    private const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private static ManualLogSource _log;
    private static bool _inFastTravelUI;
    private static float _uiUntil;
    private static float _cutsceneUntil;
    /// <summary>钟道站 UI 或旅行过场正在进行中：mod 状态机巡检必须让路。</summary>
    public static bool IsActive => _inFastTravelUI && Time.unscaledTime < _uiUntil
                                   || Time.unscaledTime < _cutsceneUntil;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        SafePatch(harmony, typeof(Patch_FastTravelMapOpen));
        SafePatch(harmony, typeof(Patch_FastTravelMapConfirm));
        SafePatch(harmony, typeof(Patch_UISelectionListSetActive));
        SafePatch(harmony, typeof(Patch_UISelectionListUpdate));
        SafePatch(harmony, typeof(Patch_FastTravelFSMClosed));
        SafePatch(harmony, typeof(Patch_FastTravelCutsceneStart));
        SafePatch(harmony, typeof(Patch_UIGoBackObserve));
    }

    private static void SafePatch(Harmony harmony, Type patchType)
    {
        try
        {
            harmony.PatchAll(patchType);
            _log?.LogInfo($"[BELLWAYdiag] patch installed: {patchType.Name}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[BELLWAYdiag] patch skipped {patchType.Name}: {e.Message}");
        }
    }

    internal static void EnterUI(string tag, string extra = "")
    {
        _inFastTravelUI = true;
        _uiUntil = Time.unscaledTime + 20f;
        _cutsceneUntil = -1f;
        Dump(tag, extra);
    }

    /// <summary>旅行过场开始：结束 UI 标志，改为过场护栏（30s 自动超时）。</summary>
    public static void MarkCutsceneStarted()
    {
        _inFastTravelUI = false;
        _uiUntil = -1f;
        _cutsceneUntil = Time.unscaledTime + 30f;
    }

    internal static void Dump(string tag, string extra = "")
    {
        try
        {
            string gmState = "?";
            var gm = GameManager.instance;
            if (gm != null)
            {
                var p = typeof(GameManager).GetProperty("GameState", BF);
                gmState = p != null ? Convert.ToString(p.GetValue(gm, null)) : "?";
            }
            string menuState = "?", uiState = "?";
            var ui = UIManager.instance;
            if (ui != null)
            {
                menuState = Convert.ToString(ui.menuState);
                uiState = Convert.ToString(ui.uiState);
            }
            var hero = HeroController.instance;
            string heroState = hero != null ? Convert.ToString(
                typeof(HeroController).GetField("hero_state", BF)?.GetValue(hero)) : "?";
            string nsOpen = NativeSettingsMenu.IsOpen
                ? $"True(active={NativeSettingsMenu.HasActiveSettingsPage()})" : "False";
            _log?.LogInfo($"[BELLWAYdiag] {tag} tScale={Time.timeScale:0.000} gm={gmState} " +
                          $"ui={uiState} menu={menuState} hero={heroState} " +
                          $"takeover={HeroVisualController.ActiveTakeover} nsOpen={nsOpen} {extra}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[BELLWAYdiag] Dump failed: {e.Message}");
        }
    }

    internal static string ReadMenuAction(object uiSelectionList)
    {
        try
        {
            var gm = GameManager.instance;
            var ihf = typeof(GameManager).GetField("inputHandler", BF);
            var ih = ihf != null ? ihf.GetValue(gm) : null;
            var iaf = ih != null ? ih.GetType().GetField("inputActions", BF) : null;
            object ia = iaf != null ? iaf.GetValue(ih) : null;
            if (ia == null) return "inputActions=null";
            var plat = AccessTools.Property(AccessTools.TypeByName("Platform"), "Current")?.GetValue(null);
            if (plat == null) return "Platform=null";
            var m = AccessTools.Method(plat.GetType(), "GetMenuAction",
                new[] { ia.GetType(), typeof(bool), typeof(bool) });
            return m != null ? Convert.ToString(m.Invoke(plat, new object[] { ia, false, false })) : "GetMenuAction=null";
        }
        catch (Exception e) { return "err:" + e.Message; }
    }

    internal static bool HasFastTravelMapAncestor(object uiSelectionList)
    {
        try
        {
            var mb = uiSelectionList as MonoBehaviour;
            if (mb == null) return false;
            var t = mb.transform;
            while (t != null)
            {
                foreach (var c in t.GetComponents<Component>())
                {
                    if (c == null) continue;
                    string n = c.GetType().Name;
                    if (n.StartsWith("FastTravelMap", StringComparison.Ordinal) ||
                        n.StartsWith("TubeTravelMap", StringComparison.Ordinal) ||
                        n.StartsWith("BaySubTravelMap", StringComparison.Ordinal))
                        return true;
                }
                t = t.parent;
            }
        }
        catch { }
        return false;
    }
}

/// <summary>FastTravelMap.Open()：旅行选择面板打开。</summary>
[HarmonyPatch]
internal static class Patch_FastTravelMapOpen
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("FastTravelMap");
        return t != null ? AccessTools.Method(t, "Open") : null;
    }

    static void Postfix(object __instance)
    {
        BellwayTravelDiag.EnterUI("Open", $"map={__instance?.GetType().Name}");
    }
}

/// <summary>FastTravelMap.ConfirmLocation()：选站点确认。</summary>
[HarmonyPatch]
internal static class Patch_FastTravelMapConfirm
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("FastTravelMap");
        return t != null ? AccessTools.Method(t, "ConfirmLocation") : null;
    }

    static void Prefix(object __instance, object[] __args)
    {
        string loc = __args != null && __args.Length > 0 ? Convert.ToString(__args[0]) : "?";
        BellwayTravelDiag.Dump("ConfirmLocation", $"loc={loc}");
    }
}

/// <summary>UISelectionList.SetActive(bool)：list 真正可交互的时刻（PaneOpenedCompleteRoutine 结尾）。</summary>
[HarmonyPatch]
internal static class Patch_UISelectionListSetActive
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("UISelectionList");
        return t != null ? AccessTools.Method(t, "SetActive", new[] { typeof(bool) }) : null;
    }

    static void Prefix(object __instance, bool value)
    {
        if (!BellwayTravelDiag.HasFastTravelMapAncestor(__instance)) return;
        int count = -1;
        try
        {
            var f = __instance.GetType().GetField("listItems",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var items = f?.GetValue(__instance) as System.Collections.IList;
            if (items != null) count = items.Count;
        }
        catch { }
        BellwayTravelDiag.Dump($"ListSetActive({value})", $"listItems={count}");
    }
}

/// <summary>UISelectionList.Update()：限频记录 cooldown / IsActionsBlocked / MenuAction。</summary>
[HarmonyPatch]
internal static class Patch_UISelectionListUpdate
{
    private static float _last;

    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("UISelectionList");
        return t != null ? AccessTools.Method(t, "Update") : null;
    }

    static void Prefix(object __instance)
    {
        if (Time.unscaledTime - _last < 1f) return;
        if (!BellwayTravelDiag.HasFastTravelMapAncestor(__instance)) return;
        _last = Time.unscaledTime;
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var t = __instance.GetType();
        float cd = (float)(t.GetField("activeCooldown", BF)?.GetValue(__instance) ?? -1f);
        bool active = (bool)(t.GetField("isActive", BF)?.GetValue(__instance) ?? false);
        int idx = (int)(t.GetField("selectedIndex", BF)?.GetValue(__instance) ?? -1);
        var mgr = t.GetField("manager", BF)?.GetValue(__instance);
        var blockedProp = mgr != null ? mgr.GetType().GetProperty("IsActionsBlocked", BF) : null;
        string blocked = blockedProp != null ? Convert.ToString(blockedProp.GetValue(mgr, null)) : "?";
        string action = BellwayTravelDiag.ReadMenuAction(__instance);
        BellwayTravelDiag.Dump("ListUpdate",
            $"active={active} cd={cd:0.00} idx={idx} actionsBlocked={blocked} menuAction={action}");
    }
}

/// <summary>OpenFastTravelUI.OnPaneClosed()：FSM 收到 ClosedEvent，继续进入旅行过场。</summary>
[HarmonyPatch]
internal static class Patch_FastTravelFSMClosed
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("OpenFastTravelUI");
        return t != null ? t.GetMethod("OnPaneClosed",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
    }

    static void Prefix()
    {
        BellwayTravelDiag.Dump("FSM_OnPaneClosed");
    }
}

/// <summary>FastTravelCutscene.Start()：钟道虫骑行过场真正启动。</summary>
[HarmonyPatch]
internal static class Patch_FastTravelCutsceneStart
{
    static MethodBase TargetMethod()
    {
        var t = AccessTools.TypeByName("FastTravelCutscene");
        return t != null ? t.GetMethod("Start",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
    }

    static void Prefix()
    {
        BellwayTravelDiag.MarkCutsceneStarted();
        BellwayTravelDiag.Dump("CutsceneStart");
    }
}

/// <summary>UIGoBack 只读观察：验证我方设置页栈是否吞掉原生返回键。</summary>
[HarmonyPatch(typeof(UIManager), "UIGoBack")]
internal static class Patch_UIGoBackObserve
{
    static void Postfix(bool __result)
    {
        if (NativeSettingsMenu.IsOpen || !__result)
            BellwayTravelDiag.Dump("UIGoBack", $"result={__result}");
    }
}
