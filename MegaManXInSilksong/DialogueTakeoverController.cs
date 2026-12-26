using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Reflection;

namespace MegaManXInSilksong;

/// <summary>
/// 【v185】对话自动换回大黄蜂（带换人特效），对话结束后自动换回洛克人。
///
/// · 检测源：DialogueBox 的静态 _instance + 实例字段 isDialogueRunning，
///   在启动时一次性解析并静态缓存（绝不在热路径调用 AccessTools.TypeByName）。
/// · 对话开始且当前是洛克人接管态：_visual.Takeover = false —— 完整走交还流程，
///   包含换回大黄蜂入场特效、音效与时停，确保 NPC 对话动画/剧情状态正常。
/// · 对话结束：_visual.Takeover = true + PlaySwitchIn() —— 重新播洛克人实体化入场。
/// · 开关：TuningConfig.Values.dialogueAutoRevertHornet（功能开关页「对话自动换回大黄蜂」）。
/// · 玩家在对话期间手动换人时由 MegaManXPlugin 调用 CancelPending()，尊重手动操作。
/// </summary>
public static class DialogueTakeoverController
{
    private static ManualLogSource _log;
    private static FieldInfo _instanceField;
    private static FieldInfo _runningField;
    private static bool _resolved;
    private static bool _restoring;

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        _restoring = false;
        Resolve();
    }

    private static void Resolve()
    {
        if (_resolved) return;
        _resolved = true;
        try
        {
            var t = AccessTools.TypeByName("DialogueBox");
            if (t == null)
            {
                _log?.LogWarning("[DIALOGUEtakeover] DialogueBox type not found");
                return;
            }
            _instanceField = t.GetField("_instance",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            _runningField = t.GetField("isDialogueRunning",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _log?.LogInfo($"[DIALOGUEtakeover] resolved DialogueBox instance={_instanceField != null} running={_runningField != null}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[DIALOGUEtakeover] resolve failed: {e.Message}");
        }
    }

    private static bool IsDialogueRunning()
    {
        if (_instanceField == null || _runningField == null) return false;
        try
        {
            var inst = _instanceField.GetValue(null);
            return inst != null && _runningField.GetValue(inst) is bool running && running;
        }
        catch { return false; }
    }

    /// <summary>玩家手动换人/交还时清除自动恢复标记，避免与手动操作打架。</summary>
    public static void CancelPending()
    {
        if (_restoring)
        {
            _restoring = false;
            _log?.LogInfo("[DIALOGUEtakeover] manual switch detected, pending auto-revert cleared");
        }
    }

    /// <summary>每帧调用（仅 InGameplay 内），开销为两个缓存 FieldInfo 读取。</summary>
    public static void Tick(HeroVisualController visual)
    {
        if (visual == null) return;
        if (TuningConfig.Values == null || TuningConfig.Values.dialogueAutoRevertHornet == 0)
        {
            CancelPending();
            return;
        }

        bool inDialogue = IsDialogueRunning();
        if (inDialogue)
        {
            // 【v186】菜单/暂停态下（菜单导航误触发 NPC 对话等）不做自动换回，
            // 避免换人特效与菜单过渡协程交错、导致设置页残留。
            if (MegaManXPlugin.MenuBlocksGameplay()) return;
            if (!_restoring && HeroVisualController.ActiveTakeover)
            {
                _restoring = true;
                visual.Takeover = false;   // setter 内含换回大黄蜂入场特效 + 音效 + 时停
                _log?.LogInfo("[DIALOGUEtakeover] dialogue START -> revert to Hornet (with entry fx)");
            }
            return;
        }

        if (!_restoring) return;
        _restoring = false;

        if (HeroSwitchService.Instance.BothDownLockout)
        {
            _log?.LogInfo("[DIALOGUEtakeover] dialogue END -> skip restore (both-down lockout)");
            return;
        }
        var hero = HeroController.instance;
        if (hero != null && !HeroSwitchService.Instance.HornetHpCaptured)
            HeroSwitchService.Instance.CaptureHornetHp(hero);
        visual.Takeover = true;
        DamageService.Character = HeroSwitchService.Instance.ActiveCharacter;
        visual.PlaySwitchIn();
        _log?.LogInfo("[DIALOGUEtakeover] dialogue END -> back to MegaMan (with switch-in fx)");
    }
}
