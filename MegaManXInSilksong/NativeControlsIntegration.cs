using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using GlobalEnums;
using HarmonyLib;
using InControl;
using UnityEngine;
using UnityEngine.UI;

namespace MegaManXInSilksong;

/// <summary>
/// 【v182/v184】输入全面联动丝之歌原生动作 + 独立菜单中的换人键位设置。
///
/// 1) 战斗输入（CombatInput）不再直读 Unity KeyCode 的 X/C/Z/方向键，
///    改为读取 InputHandler.UnsafeInstance.inputActions 上的原生 PlayerAction：
///      Attack / Jump / Left / Right / Up / Down / Dash / QuickCast
///    其中 QuickCast 对应丝之歌设置页的「技能/工具」(BUTTON_QCAST)，驱动洛克人特殊攻击；
///    Cast「缚丝」、SuperDash「飞针索」、DreamNail「织忆弦针」均不联动。
///
/// 2) 在 HeroActions 中追加两个自定义 PlayerAction：
///      MegaManSwitch  —— 接管 / 切换 X↔Zero（默认取 BepInEx SwitchKey，U）
///      MegaManRevert  —— 交还大黄蜂（默认取 BepInEx RevertToHornetKey，F6）
///    这两个动作与原生动作同属一个 PlayerActionSet，参与 InControl 冲突检测。
///    绑定数据持久化到 Platform.Current.LocalSharedData：
///      KeyMegaManSwitch / KeyMegaManRevert / ButtonMegaManSwitch / ButtonMegaManRevert
///    随原生「重置默认键位」一起复位。
///
/// 3) 【v184】不再往丝之歌原生 Options→Controls 键盘/手柄页注入行，
///    改由 NativeSettingsMenu 的「MegaManX 设置 → 键位设置」独立页改键，
///    通过 GetKeyDisplay / Rebind / ResetKeybindings 读写本类的绑定。
///
/// ★性能铁律（v181）：绝不在每帧热路径调用 AccessTools.TypeByName / 全程序集扫描。
///   所有反射 MethodInfo/FieldInfo 只在静态构造或菜单初始化时解析并缓存。
/// </summary>
public static class NativeControlsIntegration
{
    public const string SwitchActionName = "MegaManSwitch";
    public const string RevertActionName = "MegaManRevert";

    private const string SwitchPrefsKey = "KeyMegaManSwitch";
    private const string RevertPrefsKey = "KeyMegaManRevert";
    private const string SwitchButtonPrefsKey = "ButtonMegaManSwitch";
    private const string RevertButtonPrefsKey = "ButtonMegaManRevert";

    private static ManualLogSource _log;
    private static MethodInfo _createPlayerAction;
    private static bool _initTried;

    private static PlayerAction _switchAction;
    private static PlayerAction _revertAction;
    private static string _savedSwitchKey;
    private static string _savedRevertKey;
    private static string _savedSwitchButton;
    private static string _savedRevertButton;
    private static bool _prevSwitchHeld;
    private static bool _prevRevertHeld;

    private static readonly string[] FallbackKeys = { "U", "F6" };

    public static bool NativeReady => _switchAction != null;

    /// <summary>当前是否正在原生设置页监听改键：期间禁止触发换人，避免误动作。</summary>
    public static bool IsListeningForRebind
    {
        get
        {
            if (NativeSettingsMenu.IsCapturingKey) return true;
            try
            {
                var uibs = GameManager.instance?.ui?.uiButtonSkins;
                return uibs != null && (uibs.listeningKey != null || uibs.listeningButton != null);
            }
            catch { return false; }
        }
    }

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        try
        {
            _createPlayerAction = typeof(PlayerActionSet).GetMethod(
                "CreatePlayerAction",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(string) }, null);
        }
        catch (Exception e) { _log?.LogWarning($"[MMXcontrols] CreatePlayerAction resolve failed: {e.Message}"); }

        Type[] patchTypes =
        {
            typeof(Patch_InputHandler_SetupMappableKeyboardBindingsList),
            typeof(Patch_InputHandler_ResetDefaultKeyBindings),
            typeof(Patch_InputHandler_ResetDefaultControllerButtonBindings),
            typeof(Patch_GameSettings_LoadKeyboardSettings),
            typeof(Patch_GameSettings_SaveKeyboardSettings),
            typeof(Patch_GameSettings_SaveGamepadSettings),
        };
        foreach (var t in patchTypes)
        {
            try
            {
                new PatchClassProcessor(harmony, t).Patch();
                _log?.LogInfo($"[MMXcontrols] patch installed: {t.Name}");
            }
            catch (Exception e)
            {
                _log?.LogWarning($"[MMXcontrols] patch skipped: {t.Name} -> {e.GetType().Name}: {e.Message}");
            }
        }
    }

    /// <summary>由 MegaManXPlugin.Awake 把 BepInEx 配置里的默认键同步进来（默认 U / F6）。</summary>
    public static void SetConfigDefaults(string switchKey, string revertKey)
    {
        if (!string.IsNullOrEmpty(switchKey)) FallbackKeys[0] = switchKey;
        if (!string.IsNullOrEmpty(revertKey)) FallbackKeys[1] = revertKey;
        // 玩家尚未在游戏设置里改过键时，以 BepInEx 配置为初始绑定；
        // 已有游戏内存档绑定则以游戏内设置为准（游戏设置优先级更高）。
        if (!HasPref(SwitchPrefsKey)) _savedSwitchKey = FallbackKeys[0];
        if (!HasPref(RevertPrefsKey)) _savedRevertKey = FallbackKeys[1];
        if (_savedSwitchKey == null) _savedSwitchKey = ReadPref(SwitchPrefsKey, FallbackKeys[0]);
        if (_savedRevertKey == null) _savedRevertKey = ReadPref(RevertPrefsKey, FallbackKeys[1]);
        if (_savedSwitchButton == null) _savedSwitchButton = ReadPref(SwitchButtonPrefsKey, "");
        if (_savedRevertButton == null) _savedRevertButton = ReadPref(RevertButtonPrefsKey, "");
        OnMappableListsBuilt(InputHandler.UnsafeInstance);
        _log?.LogInfo($"[MMXcontrols] defaults: switch={_savedSwitchKey} revert={_savedRevertKey} " +
                      $"gamepad(switch={_savedSwitchButton}, revert={_savedRevertButton})");
    }

    /// <summary>换人键上升沿（消费一次）。</summary>
    public static bool ConsumeSwitchPressed()
    {
        if (IsListeningForRebind) { _prevSwitchHeld = true; return false; }
        if (_switchAction == null) return false;
        bool held = _switchAction.IsPressed;
        bool pressed = held && !_prevSwitchHeld;
        _prevSwitchHeld = held;
        return pressed;
    }

    /// <summary>交还大黄蜂键上升沿（消费一次）。</summary>
    public static bool ConsumeRevertPressed()
    {
        if (IsListeningForRebind) { _prevRevertHeld = true; return false; }
        if (_revertAction == null) return false;
        bool held = _revertAction.IsPressed;
        bool pressed = held && !_prevRevertHeld;
        _prevRevertHeld = held;
        return pressed;
    }

    public static HeroActions Actions => InputHandler.UnsafeInstance?.inputActions;

    private static void EnsureActions(HeroActions actions)
    {
        if (actions == null) actions = Actions;
        if (actions == null) return;
        if (_initTried && _switchAction != null && actions.Actions.Contains(_switchAction)) return;
        _initTried = true;
        try
        {
            _switchAction = FindOrCreateAction(actions, SwitchActionName);
            _revertAction = FindOrCreateAction(actions, RevertActionName);
            if (_savedSwitchKey == null) _savedSwitchKey = ReadPref(SwitchPrefsKey, FallbackKeys[0]);
            if (_savedRevertKey == null) _savedRevertKey = ReadPref(RevertPrefsKey, FallbackKeys[1]);
            if (_savedSwitchButton == null) _savedSwitchButton = ReadPref(SwitchButtonPrefsKey, "");
            if (_savedRevertButton == null) _savedRevertButton = ReadPref(RevertButtonPrefsKey, "");
            _log?.LogInfo($"[MMXcontrols] custom actions ready: switch={_savedSwitchKey}, revert={_savedRevertKey}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[MMXcontrols] EnsureActions failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static PlayerAction FindOrCreateAction(HeroActions actions, string name)
    {
        foreach (var a in actions.Actions)
            if (a != null && a.Name == name) return a;
        if (_createPlayerAction == null) return null;
        return (PlayerAction)_createPlayerAction.Invoke(actions, new object[] { name });
    }

    /// <summary>
    /// 原生 SetupMappableKeyboardBindingsList / LoadSavedInputBindings 之后调用：
    /// 重新挂上自定义动作及其键位/手柄绑定（原生清绑定会连带清掉它们）。
    /// </summary>
    private static void OnMappableListsBuilt(InputHandler ih)
    {
        if (ih == null || ih.inputActions == null) return;
        EnsureActions(ih.inputActions);
        if (_switchAction == null || _revertAction == null) return;

        ApplyKeyBinding(ih, _switchAction, _savedSwitchKey);
        ApplyKeyBinding(ih, _revertAction, _savedRevertKey);
        ApplyButtonBinding(_switchAction, _savedSwitchButton);
        ApplyButtonBinding(_revertAction, _savedRevertButton);

        AddActionToList(ih.MappableKeyboardActions, _switchAction);
        AddActionToList(ih.MappableKeyboardActions, _revertAction);
        AddActionToList(ih.MappableControllerActions, _switchAction);
        AddActionToList(ih.MappableControllerActions, _revertAction);
    }

    private static void AddActionToList(List<PlayerAction> list, PlayerAction action)
    {
        if (list != null && !list.Contains(action)) list.Add(action);
    }

    private static void ApplyKeyBinding(InputHandler ih, PlayerAction action, string saved)
    {
        if (action == null) return;
        // 只替换键盘/鼠标绑定，保留已配置的手柄绑定（v184 独立菜单改键不破坏手柄）
        for (int i = action.Bindings.Count - 1; i >= 0; i--)
            if (!(action.Bindings[i] is DeviceBindingSource))
                action.RemoveBinding(action.Bindings[i]);
        if (string.IsNullOrEmpty(saved)) return;
        if (Enum.TryParse<Key>(saved, out var key) && key != Key.None)
        {
            var binding = new KeyBindingSource(key);
            ih.inputActions.RemoveBinding(binding);   // 同键已被原生占用则让位，避免双绑
            action.AddBinding(binding);
            return;
        }
        if (Enum.TryParse<Mouse>(saved, out var mouse) && mouse != Mouse.None)
        {
            var binding = new MouseBindingSource(mouse);
            ih.inputActions.RemoveBinding(binding);
            action.AddBinding(binding);
        }
    }

    private static void ApplyButtonBinding(PlayerAction action, string saved)
    {
        if (action == null || string.IsNullOrEmpty(saved)) return;
        if (Enum.TryParse<InputControlType>(saved, out var control) && control != InputControlType.None)
        {
            var binding = new DeviceBindingSource(control);
            action.AddBinding(binding);
        }
    }

    private static string ReadPref(string key, string def)
    {
        try
        {
            var sd = Platform.Current?.LocalSharedData;
            if (sd != null) return sd.GetString(key, def);
        }
        catch (Exception e) { _log?.LogDebug($"[MMXcontrols] ReadPref({key}) failed: {e.Message}"); }
        return def;
    }

    private static bool HasPref(string key)
    {
        try
        {
            var sd = Platform.Current?.LocalSharedData;
            if (sd != null) return sd.GetString(key, null) != null;
        }
        catch { }
        return false;
    }

    private static void WritePref(string key, string val)
    {
        try
        {
            var sd = Platform.Current?.LocalSharedData;
            if (sd != null) sd.SetString(key, val);
        }
        catch (Exception e) { _log?.LogDebug($"[MMXcontrols] WritePref({key}) failed: {e.Message}"); }
    }

    private static void LoadSavedKeys()
    {
        _savedSwitchKey = ReadPref(SwitchPrefsKey, FallbackKeys[0]);
        _savedRevertKey = ReadPref(RevertPrefsKey, FallbackKeys[1]);
        _savedSwitchButton = ReadPref(SwitchButtonPrefsKey, "");
        _savedRevertButton = ReadPref(RevertButtonPrefsKey, "");
    }

    /// <summary>玩家离开键位设置页时由 GameSettings.SaveKeyboardSettings Postfix 调用。</summary>
    private static void SaveCurrentKeyBindings()
    {
        var ih = InputHandler.UnsafeInstance;
        if (ih == null || ih.inputActions == null) return;
        EnsureActions(ih.inputActions);
        if (_switchAction != null)
            WritePref(SwitchPrefsKey, ih.GetKeyBindingForAction(_switchAction).ToString());
        if (_revertAction != null)
            WritePref(RevertPrefsKey, ih.GetKeyBindingForAction(_revertAction).ToString());
        try { Platform.Current?.LocalSharedData?.Save(); } catch { }
    }

    /// <summary>玩家离开手柄设置页时由 GameSettings.SaveGamepadSettings Postfix 调用。</summary>
    private static void SaveCurrentButtonBindings()
    {
        if (_switchAction != null)
            WritePref(SwitchButtonPrefsKey, FirstDeviceBinding(_switchAction));
        if (_revertAction != null)
            WritePref(RevertButtonPrefsKey, FirstDeviceBinding(_revertAction));
        try { Platform.Current?.LocalSharedData?.Save(); } catch { }
    }

    private static string FirstDeviceBinding(PlayerAction action)
    {
        if (action == null) return "";
        foreach (var b in action.Bindings)
            if (b is DeviceBindingSource d && d.Control != InputControlType.None)
                return d.Control.ToString();
        return "";
    }

    private static void ResetToDefaults()
    {
        _savedSwitchKey = FallbackKeys[0];
        _savedRevertKey = FallbackKeys[1];
        _savedSwitchButton = "";
        _savedRevertButton = "";
        WritePref(SwitchPrefsKey, _savedSwitchKey);
        WritePref(RevertPrefsKey, _savedRevertKey);
        WritePref(SwitchButtonPrefsKey, "");
        WritePref(RevertButtonPrefsKey, "");
        try { Platform.Current?.LocalSharedData?.Save(); } catch { }
        OnMappableListsBuilt(InputHandler.UnsafeInstance);
    }

    // =========================================================================
    // 独立菜单「MegaManX 设置 → 键位设置」读写接口（v184）
    // =========================================================================

    /// <summary>换人/交还键的当前显示名（优先键盘/鼠标绑定，未绑则回退保存值）。</summary>
    public static string GetKeyDisplay(bool isSwitch)
    {
        var ih = InputHandler.UnsafeInstance;
        EnsureActions(ih?.inputActions);
        var action = isSwitch ? _switchAction : _revertAction;
        string val = action != null && ih != null ? ih.GetKeyBindingForAction(action).ToString() : null;
        if (string.IsNullOrEmpty(val) || val == "None")
            val = isSwitch ? (_savedSwitchKey ?? FallbackKeys[0]) : (_savedRevertKey ?? FallbackKeys[1]);
        return string.IsNullOrEmpty(val) ? "未绑定" : val;
    }

    /// <summary>独立菜单里改绑换人/交还键；isGamepad=true 时 value 为 InControl.InputControlType 名。</summary>
    public static void Rebind(bool isSwitch, string value, bool isGamepad)
    {
        var ih = InputHandler.UnsafeInstance;
        if (ih == null || ih.inputActions == null || string.IsNullOrEmpty(value)) return;
        EnsureActions(ih.inputActions);
        var action = isSwitch ? _switchAction : _revertAction;
        if (action == null) return;

        if (isGamepad)
        {
            for (int i = action.Bindings.Count - 1; i >= 0; i--)
                if (action.Bindings[i] is DeviceBindingSource) action.RemoveBinding(action.Bindings[i]);
            ApplyButtonBinding(action, value);
            WritePref(isSwitch ? SwitchButtonPrefsKey : RevertButtonPrefsKey, value);
        }
        else
        {
            ApplyKeyBinding(ih, action, value);
            if (isSwitch) _savedSwitchKey = value; else _savedRevertKey = value;
            WritePref(isSwitch ? SwitchPrefsKey : RevertPrefsKey, value);
        }
        try { Platform.Current?.LocalSharedData?.Save(); } catch { }
        _log?.LogInfo($"[MMXcontrols] rebind {(isSwitch ? "switch" : "revert")} " +
                      $"{(isGamepad ? "gamepad" : "key")}={value}");
    }

    public static void ResetKeybindings() => ResetToDefaults();

    // =========================================================================
    // Harmony 补丁（目标全部在 Assembly-CSharp，启动时解析一次）
    // =========================================================================

    [HarmonyPatch]
    internal static class Patch_InputHandler_SetupMappableKeyboardBindingsList
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(InputHandler), "SetupMappableKeyboardBindingsList");
        static void Postfix(InputHandler __instance) => OnMappableListsBuilt(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_InputHandler_ResetDefaultKeyBindings
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(InputHandler), "ResetDefaultKeyBindings");
        static void Postfix() => ResetToDefaults();
    }

    [HarmonyPatch]
    internal static class Patch_InputHandler_ResetDefaultControllerButtonBindings
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(InputHandler), "ResetDefaultControllerButtonBindings");
        static void Postfix()
        {
            _savedSwitchButton = "";
            _savedRevertButton = "";
            WritePref(SwitchButtonPrefsKey, "");
            WritePref(RevertButtonPrefsKey, "");
            OnMappableListsBuilt(InputHandler.UnsafeInstance);
        }
    }

    [HarmonyPatch]
    internal static class Patch_GameSettings_LoadKeyboardSettings
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(GameSettings), "LoadKeyboardSettings");
        static void Postfix() => LoadSavedKeys();
    }

    [HarmonyPatch]
    internal static class Patch_GameSettings_SaveKeyboardSettings
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(GameSettings), "SaveKeyboardSettings");
        static void Postfix() => SaveCurrentKeyBindings();
    }

    [HarmonyPatch]
    internal static class Patch_GameSettings_SaveGamepadSettings
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(GameSettings), "SaveGamepadSettings");
        static void Postfix() => SaveCurrentButtonBindings();
    }
}
