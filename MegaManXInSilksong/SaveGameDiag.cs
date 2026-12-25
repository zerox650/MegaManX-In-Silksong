using System;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v171/v172】坐椅子存档链路只读诊断，用于定位「坐椅子无法存档」的真实断点。
///
/// 原版链路（Assembly-CSharp.decompiled.cs 铁证）：
///   RestBenchHelper.SetOnBench(true) -> 椅子 FSM -> QueueSaveGame / QueueSaveGameV2 / SaveGameV2
///   -> GameManager.QueueSaveGame() (isSaveGameQueued=true) 或 GameManager.SaveGame(Action&lt;bool&gt;)
///   -> GameManager.Update() 3 帧后 SaveGame(null)
///   -> FixUpSaveState -> SaveGame(int, Action&lt;bool&gt;, bool, AutoSaveName)
///      -> CheatManager.AllowSaving / gameConfig.disableSaveGame / DemoHelper.IsDemoMode
///      -> ShowSaveIcon -> PreparePlayerDataForSave -> new SaveGameData
///      -> SaveDataUtility.AddTaskToAsyncQueue -> GetBytesForSaveJsonAsync
///      -> Platform.Current.WriteSaveSlot(saveSlot, fileBytes, callback)
///      -> GenericMessageCanvas.Show("SAVE_FAILED", ...) 若失败
///
/// 本类全部为只读 Prefix/观察 + 节流心跳，绝不拦截、不修改任何原版行为或存档数据。
/// </summary>
public static class SaveGameDiag
{
    private const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static ManualLogSource _log;
    private static float _lastTick;
    private static float _lastBenchOn = -100f;
    // 【v181】AccessTools.TypeByName 每次遍历全程序集类型，在主线程触发 40~50ms 卡顿；
    // 类型引用只解析一次并缓存（本诊断已停用，此处为防御性保留）。
    private static Type _platformType;
    private static PropertyInfo _platformCurrentProp;
    private static Type _interactManagerType;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        SafePatch(harmony, typeof(Patch_BenchSetOnBench));
        SafePatch(harmony, typeof(Patch_SaveQueue));
        SafePatch(harmony, typeof(Patch_SaveDoQueue));
        SafePatch(harmony, typeof(Patch_SaveCancelQueue));
        SafePatch(harmony, typeof(Patch_SaveGameCb));
        SafePatch(harmony, typeof(Patch_SaveGameInternal));
        SafePatch(harmony, typeof(Patch_SaveGameData));
        SafePatch(harmony, typeof(Patch_ShowSaveIcon));
        SafePatch(harmony, typeof(Patch_HideSaveIcon));
        SafePatch(harmony, typeof(Patch_FixUpSaveState));
        SafePatch(harmony, typeof(Patch_PreparePlayerDataForSave));
        SafePatch(harmony, typeof(Patch_SaveDataQueue));
        SafePatch(harmony, typeof(Patch_GenericMessage));
        SafePatch(harmony, typeof(Patch_FsmQueueSaveGame));
        SafePatch(harmony, typeof(Patch_FsmDoQueuedSaveGame));
        SafePatch(harmony, typeof(Patch_FsmCancelQueuedSaveGame));
        SafePatch(harmony, typeof(Patch_FsmQueueSaveGameV2));
        SafePatch(harmony, typeof(Patch_FsmSaveGameV2));
        SafePatch(harmony, typeof(Patch_FsmSaveGameWait));
        InstallPlatformWriteProbes(harmony);
        _log?.LogInfo("[SAVEdiag] installed (read-only deep save chain probes v172)");
    }

    private static void SafePatch(Harmony harmony, Type patchType)
    {
        try
        {
            harmony.PatchAll(patchType);
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[SAVEdiag] patch skipped {patchType.Name}: {e.Message}");
        }
    }

    /// <summary>给所有 Platform.WriteSaveSlot 重写加只读 Prefix，确认是否真的走到写盘以及成功与否。</summary>
    private static void InstallPlatformWriteProbes(Harmony harmony)
    {
        try
        {
            var prefix = new HarmonyMethod(typeof(SaveGameDiag).GetMethod(nameof(WriteSlotPrefix), BF));
            int count = 0;
            foreach (var t in typeof(GameManager).Assembly.GetTypes())
            {
                MethodInfo m;
                try { m = t.GetMethod("WriteSaveSlot", BF, null, new[] { typeof(int), typeof(byte[]), typeof(Action<bool>) }, null); }
                catch { continue; }
                if (m == null || m.IsAbstract || m.DeclaringType != t) continue;
                try
                {
                    harmony.Patch(m, prefix);
                    count++;
                }
                catch (Exception e)
                {
                    _log?.LogWarning($"[SAVEdiag] WriteSaveSlot patch skipped {t.Name}: {e.Message}");
                }
            }
            _log?.LogInfo($"[SAVEdiag] WriteSaveSlot probes installed count={count}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[SAVEdiag] WriteSaveSlot probe install failed: {e.Message}");
        }
    }

    private static void WriteSlotPrefix(object __instance, object[] __args)
    {
        int slot = __args != null && __args.Length > 0 && __args[0] is int i ? i : -1;
        byte[] bytes = __args != null && __args.Length > 1 ? __args[1] as byte[] : null;
        _log?.LogInfo($"[SAVEdiag] PLAT.WriteSaveSlot cls={__instance?.GetType().Name} slot={slot} bytes={bytes?.Length ?? -1} " +
                      $"plat={PlatformTypeName()} profile={ProfileId()}");
    }

    private static object SafeGameManager()
    {
        var t = typeof(GameManager);
        foreach (string name in new[] { "SilentInstance", "UnsafeInstance", "instance" })
        {
            var p = t.GetProperty(name, BF);
            if (p != null)
            {
                try { var v = p.GetValue(null, null); if (v != null) return v; } catch { }
            }
        }
        return null;
    }

    private static string Field(object obj, string name)
    {
        if (obj == null) return "?";
        try
        {
            var f = obj.GetType().GetField(name, BF);
            return f != null ? Convert.ToString(f.GetValue(obj)) : "?";
        }
        catch { return "?"; }
    }

    private static string ProfileId()
    {
        var gm = SafeGameManager();
        return gm != null ? Field(gm, "profileID") : "?";
    }

    private static string PlatformTypeName()
    {
        try
        {
            if (_platformType == null)
            {
                _platformType = AccessTools.TypeByName("Platform");
                _platformCurrentProp = _platformType?.GetProperty("Current", BF);
            }
            var cur = _platformCurrentProp?.GetValue(null, null);
            return cur != null ? cur.GetType().Name : "null";
        }
        catch { return "?"; }
    }

    internal static void Dump(string tag, string extra = "")
    {
        try
        {
            var gm = SafeGameManager();
            string gmState = "?", profile = "?", queued = "?", delay = "?", autoQueued = "?";
            string atBench = "?", noPause = "?", health = "?", cfgDis = "?", icons = "?", demo = "?";
            if (gm != null)
            {
                var t = gm.GetType();
                try { gmState = Convert.ToString(t.GetProperty("GameState", BF)?.GetValue(gm, null)); } catch { }
                profile = Field(gm, "profileID");
                queued = Field(gm, "isSaveGameQueued");
                delay = Field(gm, "queuedSaveFrameDelay");
                autoQueued = Field(gm, "isAutoSaveQueued");
                icons = Field(gm, "saveIconShowCounter");
                try
                {
                    var cfg = t.GetField("gameConfig", BF)?.GetValue(gm);
                    cfgDis = cfg != null ? Field(cfg, "disableSaveGame") : "null";
                }
                catch { }
                var pd = t.GetField("playerData", BF)?.GetValue(gm);
                if (pd != null)
                {
                    atBench = Field(pd, "atBench");
                    noPause = Field(pd, "disablePause");
                    health = Field(pd, "health");
                }
            }
            var ui = UIManager.instance;
            string uiState = ui != null ? Convert.ToString(ui.uiState) : "null";
            string menuState = ui != null ? Convert.ToString(ui.menuState) : "null";
            var hero = HeroController.instance;
            string h = hero != null ? $"pos={hero.transform.position}" : "null";

            // InteractManager.BlockingInteractable：原生 DoQueuedSaveGame 的关键前置条件
            string blocking = "?";
            try
            {
                var imType = _interactManagerType ?? (_interactManagerType = AccessTools.TypeByName("InteractManager"));
                var im = imType != null ? imType.GetProperty("instance", BF)?.GetValue(null, null) : null;
                if (im != null)
                {
                    var bi = imType.GetProperty("BlockingInteractable", BF)?.GetValue(im, null);
                    blocking = bi != null
                        ? bi.GetType().Name + ":" + ((bi as UnityEngine.Object) != null ? (bi as UnityEngine.Object).name : "?")
                        : "null";
                }
            }
            catch { }

            _log?.LogInfo($"[SAVEdiag] {tag} tScale={Time.timeScale:0.000} gm={gmState} ui={uiState} menu={menuState} " +
                          $"atBench={atBench} noPause={noPause} hp={health} queued={queued} auto={autoQueued} " +
                          $"delay={delay} profile={profile} block={blocking} plat={PlatformTypeName()} " +
                          $"cfgDis={cfgDis} icons={icons} hero={h} {extra}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[SAVEdiag] dump failed: {e.Message}");
        }
    }

    /// <summary>坐椅子后 1s 一次状态心跳，仅持续 30s；用于确认 FSM 卡在哪一状态。</summary>
    public static void Tick()
    {
        // 【v181】1Hz bench-heartbeat 的 Dump 内含全程序集类型扫描，触发实测每 1s 一次
        // 41.7~48.6ms 主线程卡顿，是本 mod「画面定时抽动」的直接元凶；永久停用心跳。
    }

    [HarmonyPatch]
    internal static class Patch_BenchSetOnBench
    {
        static MethodBase TargetMethod()
        {
            var t = AccessTools.TypeByName("RestBenchHelper");
            return t != null ? AccessTools.Method(t, "SetOnBench", new[] { typeof(bool) }) : null;
        }
        static void Prefix(bool onBench)
        {
            if (onBench) _lastBenchOn = Time.unscaledTime;
            SaveGameDiag.Dump("RestBenchHelper.SetOnBench", $"onBench={onBench}");
        }
    }

    [HarmonyPatch(typeof(GameManager), "QueueSaveGame")]
    internal static class Patch_SaveQueue
    {
        static void Prefix() => SaveGameDiag.Dump("GM.QueueSaveGame");
    }

    [HarmonyPatch(typeof(GameManager), "DoQueuedSaveGame")]
    internal static class Patch_SaveDoQueue
    {
        static void Prefix() => SaveGameDiag.Dump("GM.DoQueuedSaveGame");
    }

    [HarmonyPatch(typeof(GameManager), "CancelDoQueuedSaveGame")]
    internal static class Patch_SaveCancelQueue
    {
        static void Prefix() => SaveGameDiag.Dump("GM.CancelDoQueuedSaveGame");
    }

    [HarmonyPatch(typeof(GameManager), "SaveGame", new[] { typeof(Action<bool>) })]
    internal static class Patch_SaveGameCb
    {
        static void Prefix() => SaveGameDiag.Dump("GM.SaveGame(Action<bool>)");
    }

    /// <summary>私有 SaveGame(int, Action&lt;bool&gt;, bool, AutoSaveName)：写盘前的全部前置条件。</summary>
    [HarmonyPatch]
    internal static class Patch_SaveGameInternal
    {
        static MethodBase TargetMethod()
        {
            foreach (var m in typeof(GameManager).GetMethods(BF))
            {
                if (m.Name != "SaveGame") continue;
                var ps = m.GetParameters();
                if (ps.Length == 4 && ps[0].ParameterType == typeof(int) && ps[1].ParameterType == typeof(Action<bool>))
                    return m;
            }
            return null;
        }
        static void Prefix(int saveSlot, bool withAutoSave)
        {
            SaveGameDiag.Dump("GM.SaveGame(int,cb,auto,name)", $"argSlot={saveSlot} withAutoSave={withAutoSave}");
        }
    }

    [HarmonyPatch]
    internal static class Patch_SaveGameData
    {
        static MethodBase TargetMethod()
        {
            var m = typeof(GameManager).GetMethods(BF);
            for (int i = 0; i < m.Length; i++)
                if (m[i].Name == "SaveGameData" && m[i].GetParameters().Length == 4) return m[i];
            return null;
        }
        static void Prefix() => SaveGameDiag.Dump("GM.SaveGameData");
    }

    [HarmonyPatch(typeof(GameManager), "ShowSaveIcon")]
    internal static class Patch_ShowSaveIcon
    {
        static void Prefix() => SaveGameDiag.Dump("GM.ShowSaveIcon");
    }

    [HarmonyPatch(typeof(GameManager), "HideSaveIcon")]
    internal static class Patch_HideSaveIcon
    {
        static void Prefix() => SaveGameDiag.Dump("GM.HideSaveIcon");
    }

    [HarmonyPatch(typeof(GameManager), "FixUpSaveState")]
    internal static class Patch_FixUpSaveState
    {
        static void Prefix() => SaveGameDiag.Dump("GM.FixUpSaveState");
    }

    [HarmonyPatch(typeof(GameManager), "PreparePlayerDataForSave")]
    internal static class Patch_PreparePlayerDataForSave
    {
        static void Prefix() => SaveGameDiag.Dump("GM.PreparePlayerDataForSave");
    }

    [HarmonyPatch]
    internal static class Patch_SaveDataQueue
    {
        static MethodBase TargetMethod()
        {
            var t = AccessTools.TypeByName("SaveDataUtility");
            return t != null ? AccessTools.Method(t, "AddTaskToAsyncQueue", new[] { typeof(Action<TaskCompletionSource<string>>), typeof(Action<bool, string>) }) : null;
        }
        static void Prefix() => SaveGameDiag.Dump("SaveDataUtility.AddTaskToAsyncQueue");
    }

    [HarmonyPatch]
    internal static class Patch_GenericMessage
    {
        static MethodBase TargetMethod()
        {
            var t = AccessTools.TypeByName("GenericMessageCanvas");
            return t != null ? AccessTools.Method(t, "Show", new[] { typeof(string), typeof(Action) }) : null;
        }
        static void Prefix(string errorKey) => SaveGameDiag.Dump("GenericMessageCanvas.Show", $"key={errorKey}");
    }

    private static MethodBase FsmAction(string name)
    {
        var t = AccessTools.TypeByName(name);
        return t != null ? AccessTools.Method(t, "OnEnter") : null;
    }

    [HarmonyPatch]
    internal static class Patch_FsmQueueSaveGame
    {
        static MethodBase TargetMethod() => FsmAction("QueueSaveGame");
        static void Prefix() => SaveGameDiag.Dump("FSM.QueueSaveGame.OnEnter");
    }

    [HarmonyPatch]
    internal static class Patch_FsmDoQueuedSaveGame
    {
        static MethodBase TargetMethod() => FsmAction("DoQueuedSaveGame");
        static void Prefix() => SaveGameDiag.Dump("FSM.DoQueuedSaveGame.OnEnter");
    }

    [HarmonyPatch]
    internal static class Patch_FsmCancelQueuedSaveGame
    {
        static MethodBase TargetMethod() => FsmAction("CancelDoQueuedSaveGame");
        static void Prefix() => SaveGameDiag.Dump("FSM.CancelDoQueuedSaveGame.OnEnter");
    }

    [HarmonyPatch]
    internal static class Patch_FsmQueueSaveGameV2
    {
        static MethodBase TargetMethod() => FsmAction("QueueSaveGameV2");
        static void Prefix() => SaveGameDiag.Dump("FSM.QueueSaveGameV2.OnEnter");
    }

    [HarmonyPatch]
    internal static class Patch_FsmSaveGameV2
    {
        static MethodBase TargetMethod() => FsmAction("SaveGameV2");
        static void Prefix() => SaveGameDiag.Dump("FSM.SaveGameV2.OnEnter");
    }

    [HarmonyPatch]
    internal static class Patch_FsmSaveGameWait
    {
        static MethodBase TargetMethod() => FsmAction("SaveGameWait");
        static void Prefix() => SaveGameDiag.Dump("FSM.SaveGameWait.OnEnter");
    }
}
