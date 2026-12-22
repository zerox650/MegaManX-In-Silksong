using System;
using System.Collections.Generic;

namespace MegaManXInSilksong;

/// <summary>
/// X 的盔甲类型标识。数字键 1-6 直接选择；顺序与 PS1 全套盔甲资源目录对应。
/// Zero 不受盔甲影响（U 键在 X/Zero 间切换）。
/// </summary>
public enum ArmorId
{
    None = 0,       // 裸 X（保留 Code Red 原资源与手感）
    Falcon,         // 猎鹰盔甲：空冲 + 悬浮
    Shadow,         // 影子盔甲：天花板贴附 + 手里剑（无空冲）
    Blade,          // 刀锋盔甲：光刃 + 悬浮靴
    Gaea,           // 盖亚盔甲：重甲，防击退 / 禁武器
    Ultimate,       // 终极盔甲：无限蓄力（用 X5 素材）
}

/// <summary>
/// 盔甲配置：定义某套盔甲的外观资源前缀、伤害倍率与能力开关。
/// 这是为盔甲系统预留的核心扩展点——新增盔甲只需新增一个 profile，
/// 不用改 HeroVisualController / DamageService 的分支逻辑。
/// </summary>
public sealed class ArmorProfile
{
    public ArmorId Id { get; }
    public string DisplayName { get; }

    /// <summary>外观精灵目录前缀（相对 assets/baked/x/），空串表示用默认裸 X。</summary>
    public string SpritePrefix { get; }

    /// <summary>PS1 盔甲帧资源目录名（assets/baked/armors/&lt;name&gt;/）；空串表示无 PS1 覆盖。</summary>
    public string ArmorResource { get; }

    /// <summary>普通攻击伤害倍率（相对丝弹单发基准）。</summary>
    public float BusterMultiplier { get; }

    /// <summary>蓄力等级 1 的伤害倍率（相对普通攻击）。</summary>
    public float Charge1Multiplier { get; }

    /// <summary>蓄力等级 2 的伤害倍率（相对普通攻击）。</summary>
    public float Charge2Multiplier { get; }

    /// <summary>是否拥有特殊武器（特武等盔甲完成后再做，当前全 false）。</summary>
    public bool HasSpecialWeapon { get; }

    public ArmorProfile(ArmorId id, string name, string spritePrefix, string armorResource,
        float buster, float charge1, float charge2, bool hasSpecial)
    {
        Id = id;
        DisplayName = name;
        SpritePrefix = spritePrefix;
        ArmorResource = armorResource;
        BusterMultiplier = buster;
        Charge1Multiplier = charge1;
        Charge2Multiplier = charge2;
        HasSpecialWeapon = hasSpecial;
    }
}

/// <summary>
/// 盔甲配置注册表。裸 X 为默认；其他盔甲只注册不启用，
/// 等后续实现外观资源与特武后再逐个填充。
/// </summary>
public static class ArmorRegistry
{
    private static readonly Dictionary<ArmorId, ArmorProfile> Profiles =
        new Dictionary<ArmorId, ArmorProfile>
        {
            // 裸 X：普通攻击 = 三连射丝弹基准 1x；蓄力 1 = 2x；蓄力 2 = 3x。
            [ArmorId.None] = new ArmorProfile(ArmorId.None, "X (Bare)", "", "",
                buster: 1f, charge1: 2f, charge2: 3f, hasSpecial: false),

            // PS1 全套盔甲：外观来自 assets/baked/armors/，倍率按原作大致数值。
            [ArmorId.Falcon] = new ArmorProfile(ArmorId.Falcon, "Falcon Armor", "falcon/", "falcon",
                buster: 1.5f, charge1: 3f, charge2: 4.5f, hasSpecial: false),
            [ArmorId.Shadow] = new ArmorProfile(ArmorId.Shadow, "Shadow Armor", "shadow/", "shadow",
                buster: 1.5f, charge1: 3f, charge2: 4.5f, hasSpecial: false),
            [ArmorId.Blade] = new ArmorProfile(ArmorId.Blade, "Blade Armor", "blade/", "blade",
                buster: 1.5f, charge1: 3f, charge2: 4.5f, hasSpecial: false),
            [ArmorId.Gaea] = new ArmorProfile(ArmorId.Gaea, "Gaea Armor", "gaea/", "gaea",
                buster: 2f, charge1: 1f, charge2: 1f, hasSpecial: false),   // 盖亚禁蓄力
            [ArmorId.Ultimate] = new ArmorProfile(ArmorId.Ultimate, "Ultimate Armor", "ultimate/", "ultimate",
                buster: 2f, charge1: 4f, charge2: 6f, hasSpecial: false),
        };

    private static ArmorId _current = ArmorId.None;

    /// <summary>当前生效的盔甲。切换后触发 OnArmorChanged（渲染层据此换帧）。</summary>
    public static ArmorId Current
    {
        get { return _current; }
        set
        {
            if (_current == value) return;
            _current = value;
            var h = OnArmorChanged;
            if (h != null) h(value);
        }
    }

    /// <summary>
    /// 【2026-11-30 暂时关闭】PS1 盔甲覆盖层。
    /// 当前烘焙资源存在行号映射错误、抠色残留、且攻击帧仍回退裸 X 的问题，
    /// 会干扰「X/Zero 基础动作与操控」的判断。先把 X6 基准的裸 X/Zero 做对，
    /// 资源按标注重切 + 去边 + 全动作补齐后再打开这个开关。
    /// 关掉后 HasOverride 恒为 false，渲染层完全走 Code Red 原图集。
    /// </summary>
    public static bool ArmorOverrideEnabled = false;

    /// <summary>是否有 PS1 帧覆盖（裸 X 走原 Code Red 资源）。</summary>
    public static bool HasOverride => ArmorOverrideEnabled
        && !string.IsNullOrEmpty(Active.ArmorResource);

    public static event Action<ArmorId> OnArmorChanged;

    public static ArmorProfile Get(ArmorId id)
    {
        ArmorProfile p;
        return Profiles.TryGetValue(id, out p) ? p : Profiles[ArmorId.None];
    }

    public static ArmorProfile Active => Get(Current);
}
