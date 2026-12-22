namespace MegaManXInSilksong;

/// <summary>
/// 可控角色标识。对应 Code Red 的 character_name 枚举 (X=0, Zero=1)。
/// </summary>
public enum CharacterId
{
    X = 0,
    Zero = 1,
}

/// <summary>
/// 切换过渡状态机。Godot 版本用全局暂停 + pause_mode 实现，
/// Unity 的 Time.timeScale=0 会连 Animator 一起冻结，因此改用显式状态锁。
/// </summary>
public enum SwitchPhase
{
    Idle,        // 可正常操作
    Switching,   // 切换过渡中，锁输入
}
