using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace HitboxDebugMod;

/// <summary>
/// 【独立调试 Mod】运行时碰撞箱 / 判定盒可视化（数字 8 开/关）。
///
/// 从 MegaManX-In-Silksong 主 mod 剥离出来的辅助定位工具。主 mod 的攻击判定盒
/// 不是 Unity Collider2D，而是 MeleeCombat 每帧用 OverlapBoxAll 算出的虚拟 AABB，
/// 现成的 DebugMod 画不出来，所以单独做这个小 mod。
///
/// 跨程序集：不引用主 mod 类型，全部通过反射读取 MeleeCombat.Instance 的
/// DebugActive / DebugWindowOpen / DebugCenter / DebugSize / ActiveClipName /
/// ActiveClipTime 属性。主 mod 没装或没加载时，只画宿主原生碰撞盒，不报错。
///
/// 颜色：
///   黄=近战判定盒（判定窗开启）/ 灰=判定窗关闭
///   绿=判定盒与敌人碰撞盒的实际重叠区域
///   红=HealthManager 敌人盒 / 蓝=Breakable 盒 / 青=玩家盒
///   橙=触发器（门）/ 灰蓝=场景碰撞盒
/// </summary>
[BepInAutoPlugin(id: "io.github.zerox.hitbox-debug")]
public partial class HitboxDebugPlugin : BaseUnityPlugin
{
    internal static ManualLogSource Log { get; private set; }

    private ConfigEntry<KeyCode> _toggleKey;
    private ConfigEntry<KeyCode> _toggleAltKey;
    private ConfigEntry<bool> _defaultOn;
    private ConfigEntry<bool> _drawMelee;
    private ConfigEntry<bool> _drawEnemies;
    private ConfigEntry<bool> _drawProps;
    private ConfigEntry<bool> _drawNearby;

    private void Awake()
    {
        Log = Logger;
        _toggleKey = Config.Bind("General", "ToggleKey", KeyCode.Alpha8,
            "Toggle the hitbox overlay (top-row number 8).");
        _toggleAltKey = Config.Bind("General", "ToggleAltKey", KeyCode.Keypad8,
            "Numpad 8 also toggles the overlay.");
        _defaultOn = Config.Bind("General", "DefaultOn", true,
            "Show the overlay on game start.");
        _drawMelee = Config.Bind("Layers", "DrawMeleeHitbox", true,
            "Draw the mod's virtual melee hitbox + actual overlap (reflected from MegaManX mod).");
        _drawEnemies = Config.Bind("Layers", "DrawEnemies", true, "Draw enemy HealthManager colliders.");
        _drawProps = Config.Bind("Layers", "DrawBreakables", true, "Draw Breakable colliders.");
        _drawNearby = Config.Bind("Layers", "DrawNearbyColliders", true,
            "Draw nearby triggers / doors / scene colliders.");

        var host = new GameObject("HitboxDebug Overlay");
        DontDestroyOnLoad(host);
        var overlay = host.AddComponent<HitboxDebugOverlay>();
        overlay.Initialize(Log,
            onToggle: () => overlay.Toggle(),
            drawMelee: () => _drawMelee.Value,
            drawEnemies: () => _drawEnemies.Value,
            drawProps: () => _drawProps.Value,
            drawNearby: () => _drawNearby.Value);
        overlay.SetEnabled(_defaultOn.Value, "config default");
        _overlay = overlay;

        Log.LogInfo($"HitboxDebugMod v{Version} loaded. Toggle with {_toggleKey.Value}/{_toggleAltKey.Value} (or the on-screen button).");
    }

    private HitboxDebugOverlay _overlay;

    private void Update()
    {
        if (Input.GetKeyDown(_toggleKey.Value) || Input.GetKeyDown(_toggleAltKey.Value)
            || Input.GetKeyDown(KeyCode.Alpha8) || Input.GetKeyDown(KeyCode.Keypad8))
        {
            _overlay?.Toggle();
        }
    }
}
