using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-14 v59c】科拿米秘籍彩蛋：上上下下左右左右（↑↑↓↓←→←→）。
///
/// · 全局监听方向键（键盘方向键 + 手柄十字键），玩家在设置页或游玩时输入均可。
/// · 序列需在各步间隔 TIMEOUT 秒内完成，超时/错序重置。
/// · 【可无限输入 / toggle】每次完整输入都翻转一次状态并落盘：
///     ON  (energyCheatUnlocked=1)：功能开关页显示「无限能量」且打开无限能量；
///     OFF (energyCheatUnlocked=0)：隐藏该开关且关闭无限能量。
///   即第一次开、第二次关（隐藏）、第三次再开……循环往复。
/// · 每次触发都播洛克人音效(X6 PG01_ID10)：读 tuning.energyCheatSound 决定用哪一版，
///   空/X6 → energy_cheat(0.58s)；"x5" → energy_cheat_x5(1.74s)。两版都已烘焙进 DLL。
/// </summary>
public static class SecretCodeListener
{
    // 上 上 下 下 左 右 左 右
    private static readonly KeyCode[] Code =
    {
        KeyCode.UpArrow, KeyCode.UpArrow,
        KeyCode.DownArrow, KeyCode.DownArrow,
        KeyCode.LeftArrow, KeyCode.RightArrow,
        KeyCode.LeftArrow, KeyCode.RightArrow,
    };

    private const float TIMEOUT = 5f;

    private static ManualLogSource _log;
    private static int _progress;
    private static float _lastKeyTime;

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        _progress = 0;
        _lastKeyTime = 0f;
    }

    /// <summary>每帧调用（在主插件 InGameplay 门控之前，确保设置页打开时也能输入）。</summary>
    public static void Tick()
    {
        var v = TuningConfig.Values;
        if (v == null) return;

        // 【v59c】不再因已解锁而早退：秘籍可无限次输入，每次都 toggle。

        // 超时重置。
        if (_progress > 0 && Time.unscaledTime - _lastKeyTime > TIMEOUT)
            _progress = 0;

        KeyCode expected = Code[_progress];
        bool pressed = Input.GetKeyDown(expected) || NativePadPressed(expected);

        if (pressed)
        {
            _lastKeyTime = Time.unscaledTime;
            _progress++;
            if (_progress >= Code.Length)
            {
                _progress = 0;
                Toggle();
            }
        }
        else
        {
            // 按了别的方向键（序列中的任意一个）→ 若它不是当前期望，从头再匹配一次，
            // 这样玩家即使第一步按错也能立刻重新起手（例如多按了一个 Up）。
            for (int k = 0; k < 4; k++)
            {
                KeyCode other = k == 0 ? KeyCode.UpArrow : k == 1 ? KeyCode.DownArrow
                              : k == 2 ? KeyCode.LeftArrow : KeyCode.RightArrow;
                if (other == expected) continue;
                if (Input.GetKeyDown(other) || NativePadPressed(other))
                {
                    // 新起手：该方向若是序列第一步则进度=1，否则清零。
                    _progress = (other == Code[0]) ? 1 : 0;
                    if (_progress > 0) _lastKeyTime = Time.unscaledTime;
                    break;
                }
            }
        }
    }

    /// <summary>手柄十字键映射（Unity Input 的 joystick 轴按下沿）。</summary>
    private static bool NativePadPressed(KeyCode key)
    {
        try
        {
            if (key == KeyCode.UpArrow) return Input.GetKeyDown(KeyCode.JoystickButton4) || Input.GetKeyDown(KeyCode.UpArrow);
            if (key == KeyCode.DownArrow) return Input.GetKeyDown(KeyCode.JoystickButton5) || Input.GetKeyDown(KeyCode.DownArrow);
            if (key == KeyCode.LeftArrow) return Input.GetKeyDown(KeyCode.JoystickButton6) || Input.GetKeyDown(KeyCode.LeftArrow);
            if (key == KeyCode.RightArrow) return Input.GetKeyDown(KeyCode.JoystickButton7) || Input.GetKeyDown(KeyCode.RightArrow);
        }
        catch { }
        return false;
    }

    /// <summary>【v59c】每次完整输入翻转一次：开=显示开关+开无限能量；关=隐藏开关+关无限能量。写盘并播音效。</summary>
    private static void Toggle()
    {
        var v = TuningConfig.Values;
        bool turnOn = v.energyCheatUnlocked == 0;
        v.energyCheatUnlocked = turnOn ? 1 : 0;
        // 开关显示与否、无限能量本身都跟着秘籍状态一起切（隐藏即强制关闭）。
        v.energyInfinite = turnOn ? 1 : 0;
        // 【v185】关闭秘籍时能量旋钮全部回到默认值并隐藏「能量设置」页；
        // 仅关闭「无限能量」开关（秘籍仍开）不会触发。
        if (!turnOn) TuningConfig.ApplyEnergyCheatGate();
        TuningConfig.SaveSettings();

        _log?.LogInfo($"[ENERGY][SECRET] 上上下下左右左右 → {(turnOn ? "开启" : "关闭")}秘籍" +
                      $"（能量设置页{(turnOn ? "显示" : "隐藏并恢复默认")}），已保存。");

        // 触发音效：X6 PG01_ID10。默认 X6 原生版(0.58s)，配置 "x5" 切 X5 版(1.74s)，
        // 也允许直接填常量名。两版均已烘焙进 DLL，无需外部文件。
        string cfg = v.energyCheatSound;
        string clip = AudioManager.EnergyCheat;   // 默认
        if (!string.IsNullOrEmpty(cfg))
        {
            clip = cfg.Equals("x5", System.StringComparison.OrdinalIgnoreCase)
                ? AudioManager.EnergyCheatX5 : cfg;
        }
        AudioManager.Play(clip, 1f);
        _log?.LogInfo($"[ENERGY][SECRET] 触发音效={clip}");
    }
}
