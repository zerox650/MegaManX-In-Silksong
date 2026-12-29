using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v140】把调参表的"伤害 + 开关"挂进 ModMenu 的 Mod Options 菜单。
///
/// 关键改动：不再以编译期强引用 Silksong.ModMenu.dll，全部改成运行时反射。
/// 原因：编译期强引用会让本 DLL 的元数据永远带着 ModMenu 程序集引用；
/// 未安装前置时 JIT 解析 Registry / ScrollingMenuScreen 等类型会直接抛
/// FileNotFoundException，旧版 try/catch 在方法入口之前就失效，导致 Awake 中断。
/// 现在未装前置时本类所有入口纯空转，不影响本体，也不影响原生菜单设置入口。
/// </summary>
public static class ModMenuSettings
{
    private const string MODMENU_ID = "org.silksong-modding.modmenu";
    private static ManualLogSource _log;
    /// <summary>【v207】统一走原生 Options 设置页，关闭 ModMenu 注册页。</summary>
    private static readonly bool _registerModMenuPage = false;
    private static bool _registered;
    private static bool _probed;
    private static Assembly _asm;

    // 反射缓存
    private static bool _apiReady;
    private static Type _tLocalizedText;
    private static Type _tTextButton;
    private static Type _tScrolling;
    private static Type _tMenuElement;
    private static Type _tChoiceInt;
    private static Type _tIntRange;
    private static Type _tChoiceModels;
    private static Type _tNav;
    private static Type _tRegistry;
    private static Type _tSelectableElement;
    private static MethodInfo _mRaw;
    private static MethodInfo _mNavShow;
    private static MethodInfo _mAddModMenu;
    private static MethodInfo _mForNamedValuesInt;
    private static MethodInfo _mAdd;
    private static ConstructorInfo _cTextButton;
    private static ConstructorInfo _cTextLabel;
    private static ConstructorInfo _cScrolling;
    private static ConstructorInfo _cChoiceInt;
    private static ConstructorInfo _cIntRange;
    private static PropertyInfo _pValue;
    private static EventInfo _eValueChanged;
    private static FieldInfo _fOnSubmit;
    private static FieldInfo _fCircular;
    private static object _historyModeAdd;

    /// <summary>ModMenu 程序集是否已被 BepInEx 真正加载（每帧重试，不缓存失败）。</summary>
    public static bool Available
    {
        get
        {
            Probe();
            return _asm != null;
        }
    }

    public static bool Registered => _registered;

    private static void Probe()
    {
        if (_probed && _asm != null) return;
        _probed = true;
        try
        {
            _asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
            {
                string n = a.GetName().Name;
                return n == "Silksong.ModMenu" || n == "ModMenu";
            });
        }
        catch { _asm = null; }
    }

    private static bool EnsureApi()
    {
        if (_apiReady) return _tRegistry != null;
        _apiReady = true;
        try
        {
            _tLocalizedText = _asm.GetType("Silksong.ModMenu.Elements.LocalizedText");
            _tTextButton = _asm.GetType("Silksong.ModMenu.Elements.TextButton");
            _tScrolling = _asm.GetType("Silksong.ModMenu.Screens.ScrollingMenuScreen");
            _tMenuElement = _asm.GetType("Silksong.ModMenu.Elements.MenuElement");
            _tIntRange = _asm.GetType("Silksong.ModMenu.Models.IntRangeChoiceModel");
            _tChoiceModels = _asm.GetType("Silksong.ModMenu.Models.ChoiceModels");
            _tNav = _asm.GetType("Silksong.ModMenu.Screens.MenuScreenNavigation");
            _tRegistry = _asm.GetType("Silksong.ModMenu.Registry");
            _tSelectableElement = _asm.GetType("Silksong.ModMenu.Elements.SelectableElement");

            var tTextLabel = _asm.GetType("Silksong.ModMenu.Elements.TextLabel");
            var tChoiceOpen = _asm.GetType("Silksong.ModMenu.Elements.ChoiceElement`1");
            var tIChoiceOpen = _asm.GetType("Silksong.ModMenu.Models.IChoiceModel`1");
            if (_tLocalizedText == null || _tTextButton == null || _tScrolling == null ||
                _tMenuElement == null || _tIntRange == null || _tChoiceModels == null ||
                _tNav == null || _tRegistry == null || _tSelectableElement == null ||
                tTextLabel == null || tChoiceOpen == null || tIChoiceOpen == null)
                return false;

            _tChoiceInt = tChoiceOpen.MakeGenericType(typeof(int));
            var tIChoiceInt = tIChoiceOpen.MakeGenericType(typeof(int));

            _mRaw = _tLocalizedText.GetMethod("Raw", BindingFlags.Public | BindingFlags.Static);
            _mNavShow = _tNav.GetMethod("Show", BindingFlags.Public | BindingFlags.Static);
            _mAddModMenu = _tRegistry.GetMethod("AddModMenu", BindingFlags.Public | BindingFlags.Static);
            _mForNamedValuesInt = _tChoiceModels.GetMethod("ForNamedValues", BindingFlags.Public | BindingFlags.Static)
                ?.MakeGenericMethod(typeof(int));
            _mAdd = _tScrolling.GetMethod("Add", new[] { _tMenuElement });

            _cTextButton = _tTextButton.GetConstructor(new[] { _tLocalizedText });
            _cTextLabel = tTextLabel.GetConstructor(new[] { _tLocalizedText });
            _cScrolling = _tScrolling.GetConstructor(new[] { _tLocalizedText });
            _cChoiceInt = _tChoiceInt.GetConstructor(new[] { _tLocalizedText, tIChoiceInt, _tLocalizedText });
            _cIntRange = _tIntRange.GetConstructor(new[] { typeof(int), typeof(int), typeof(int) });

            _pValue = _tChoiceInt.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            _eValueChanged = _tChoiceInt.GetEvent("OnValueChanged", BindingFlags.Public | BindingFlags.Instance);
            _fOnSubmit = _tTextButton.GetField("OnSubmit", BindingFlags.Public | BindingFlags.Instance);
            _fCircular = _tIntRange.GetField("Circular", BindingFlags.Public | BindingFlags.Instance);
            var tHistoryMode = _asm.GetType("Silksong.ModMenu.Screens.HistoryMode");
            if (tHistoryMode != null && tHistoryMode.IsEnum)
                _historyModeAdd = Enum.ToObject(tHistoryMode, 0); // HistoryMode.Add

            return _mRaw != null && _mNavShow != null && _mAddModMenu != null &&
                   _mForNamedValuesInt != null && _mAdd != null && _cTextButton != null &&
                   _cTextLabel != null && _cScrolling != null && _cChoiceInt != null &&
                   _cIntRange != null && _pValue != null && _eValueChanged != null &&
                   _fOnSubmit != null && _fCircular != null;
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ModMenu] 反射接口解析失败（将退化为无前置原生菜单）: {e.Message}");
            return false;
        }
    }

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        TryRegister();
    }

    /// <summary>主插件 Update 每帧调用，直到 ModMenu 加载完成并注册成功。</summary>
    public static void Tick()
    {
        if (_registered) return;
        TryRegister();
    }

    private static void TryRegister()
    {
        // 【v207】统一设置入口：不再向 ModMenu 注册简化版 MegaManX 页。
        // 原因：① ModMenu 会为所有插件自动生成 BepInEx Config 页（含本 mod 的
        // FinalDiveOverride/FinalDiveDiag 等开发/过场开关），与注册页并存导致菜单混乱；
        // ② 注册页是旧版副本，缺少「键位设置」「升龙设置」等页面，维护两套必然漂移。
        // 现在无论是否安装 ModMenu，都只使用 NativeSettingsMenu 注入的原生
        // Options → MegaManX 设置（完整且单一）；本类反射代码保留备查，永不注册。
        if (!_registerModMenuPage) return;
        if (_registered) return;
        // 调试开关：强制原生入口时不注册 ModMenu 项，避免测试时出现两个入口
        try { if (TuningConfig.Values.settingsMenuForceNative == 1) return; } catch { }
        if (!Available) return;
        if (!EnsureApi())
        {
            // 接口对不上时重置，让原生菜单入口接管（NativeSettingsMenu 会检查 Registered）
            return;
        }
        try
        {
            var genType = _tRegistry.GetNestedType("MenuElementGenerator", BindingFlags.Public | BindingFlags.NonPublic);
            var method = typeof(ModMenuSettings).GetMethod(nameof(CreateEntry), BindingFlags.Static | BindingFlags.NonPublic);
            var expr = Expression.Lambda(genType,
                Expression.Convert(Expression.Call(method), _tSelectableElement));
            var del = expr.Compile();
            _mAddModMenu.Invoke(null, new object[] { "MegaManX", del });
            _registered = true;
            _log?.LogInfo("[ModMenu] 已注册原生设置页: Options → Mod Options → MegaManX");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ModMenu] 注册设置页失败（不影响 mod 本体）: {e.Message}");
        }
    }

    // ---------------- 反射薄封装 ----------------

    private static object Loc(string s) => _mRaw.Invoke(null, new object[] { s });

    private static object NewTextButton(string text, Action onSubmit)
    {
        var btn = _cTextButton.Invoke(new object[] { Loc(text) });
        _fOnSubmit.SetValue(btn, onSubmit);
        return btn;
    }

    private static object NewTextLabel(string text) => _cTextLabel.Invoke(new object[] { Loc(text) });

    private static object NewScrolling(string title) => _cScrolling.Invoke(new object[] { Loc(title) });

    private static void AddElem(object screen, object elem) => _mAdd.Invoke(screen, new[] { elem });

    private static void ShowScreen(object screen) =>
        _mNavShow.Invoke(null, new object[] { screen, _historyModeAdd ?? Type.Missing });

    private static object CreateEntry()
    {
        return NewTextButton("MegaManX 设置", () =>
        {
            var root = NewScrolling("MegaManX 设置");
            AddElem(root, NewTextLabel("MegaMan X / Zero — 伤害与开关"));
            AddElem(root, NewTextButton("伤害设置", () => ShowScreen(BuildDamageScreen())));
            AddElem(root, NewTextButton("功能开关", () => ShowScreen(BuildToggleScreen())));
            AddElem(root, NewTextButton("高速移动", () => ShowScreen(BuildHighSpeedScreen())));
            // 【v185】能量设置仅在秘籍开启时显示；关闭秘籍则隐藏并已回默认。
            if (TuningConfig.Values.energyCheatUnlocked == 1)
                AddElem(root, NewTextButton("能量设置", () => ShowScreen(BuildEnergyScreen())));
            AddElem(root, NewTextButton("法术免疫怪处理", () => ShowScreen(BuildAttackTypeScreen())));
            // 【v205/v1.0.4】与 NativeSettingsMenu 同步：人物视觉大小（默认100%，实时生效，不动判定）。
            AddInt(root, "人物视觉大小(%)",
                () => Mathf.RoundToInt(TuningConfig.Values.heroVisualScaleMul * 100f),
                x => TuningConfig.Values.heroVisualScaleMul = x / 100f, 50, 250);
            AddElem(root, NewTextLabel("仅放大外观与特效，碰撞/判定不变；100%=原大小"));
            ShowScreen(root);
        });
    }

    // ---------------- 设置页（与旧版条目完全一致） ----------------

    private static object BuildDamageScreen()
    {
        var s = NewScrolling("伤害设置");
        AddInt(s, "X 普通弹伤害", () => TuningConfig.Values.xBusterNormalDamage, x => TuningConfig.Values.xBusterNormalDamage = x, 0, 999);
        AddInt(s, "X 一蓄伤害", () => TuningConfig.Values.xCharge1Damage, x => TuningConfig.Values.xCharge1Damage = x, 0, 999);
        AddInt(s, "X 二蓄伤害(裸X/猎鹰)", () => TuningConfig.Values.xCharge2Damage, x => TuningConfig.Values.xCharge2Damage = x, 0, 999);
        AddInt(s, "终极甲二蓄伤害", () => TuningConfig.Values.xUltimateCharge2Damage, x => TuningConfig.Values.xUltimateCharge2Damage = x, 0, 999);
        AddInt(s, "影甲月牙伤害", () => TuningConfig.Values.shadowMoonDamage, x => TuningConfig.Values.shadowMoonDamage = x, 0, 999);
        AddInt(s, "Zero 光剑伤害", () => TuningConfig.Values.zeroSaberDamage, x => TuningConfig.Values.zeroSaberDamage = x, 0, 999);
        AddInt(s, "天星击伤害", () => TuningConfig.Values.novaStrikeDamage, x => TuningConfig.Values.novaStrikeDamage = x, 0, 999);
        AddInt(s, "円光輪每颗伤害", () => TuningConfig.Values.shadowEnkourinDamage, x => TuningConfig.Values.shadowEnkourinDamage = x, 0, 999);
        AddInt(s, "猎鹰千兆飞矛伤害", () => TuningConfig.Values.falconGigaSpearDamage, x => TuningConfig.Values.falconGigaSpearDamage = x, 0, 999);
        AddInt(s, "Zero 必杀每发伤害", () => TuningConfig.Values.gigaDamage, x => TuningConfig.Values.gigaDamage = x, 0, 999);
        AddInt(s, "离子球伤害", () => TuningConfig.Values.plasmaBallDamage, x => TuningConfig.Values.plasmaBallDamage = x, 0, 999);
        AddInt(s, "飞行盾接触伤害", () => TuningConfig.Values.falconShieldContactDamage, x => TuningConfig.Values.falconShieldContactDamage = x, 0, 999);
        AddInt(s, "X 最大生命", () => TuningConfig.Values.xMaxHp, x => TuningConfig.Values.xMaxHp = x, 1, 20);
        AddInt(s, "天照霸 出伤频率(Hz)", () => Mathf.RoundToInt(TuningConfig.Values.tenshouhaPillarHitHz), x => TuningConfig.Values.tenshouhaPillarHitHz = x, 1, 20);
        return s;
    }

    private static object BuildToggleScreen()
    {
        var s = NewScrolling("功能开关");
        AddToggle(s, "影甲手里剑", () => TuningConfig.Values.shadowShurikenEnabled, x => TuningConfig.Values.shadowShurikenEnabled = x);
        AddToggle(s, "影甲月牙", () => TuningConfig.Values.shadowMoonEnabled, x => TuningConfig.Values.shadowMoonEnabled = x);
        AddToggle(s, "影甲攀墙不下滑", () => TuningConfig.Values.shadowWallClingNoSlide, x => TuningConfig.Values.shadowWallClingNoSlide = x);
        AddToggle(s, "影甲尖刺免疫", () => TuningConfig.Values.shadowSpikeImmunity, x => TuningConfig.Values.shadowSpikeImmunity = x);
        AddToggle(s, "影甲禁空冲", () => TuningConfig.Values.shadowDisableAirDash, x => TuningConfig.Values.shadowDisableAirDash = x);
        AddToggle(s, "换人时停", () => TuningConfig.Values.switchFreezeEnabled, x => TuningConfig.Values.switchFreezeEnabled = x);
        AddToggle(s, "影甲蓄力挥剑", () => TuningConfig.Values.shadowChargeSaber, x => TuningConfig.Values.shadowChargeSaber = x);
        AddToggle(s, "影甲円光輪", () => TuningConfig.Values.shadowEnkourin, x => TuningConfig.Values.shadowEnkourin = x);
        AddToggle(s, "受击伤害同步原作(关=高科技减伤)", () => TuningConfig.Values.xHurtDamageSyncNative, x => TuningConfig.Values.xHurtDamageSyncNative = x);
        AddToggle(s, "受击视觉反馈", () => TuningConfig.Values.xHurtVisualEnabled, x => TuningConfig.Values.xHurtVisualEnabled = x);
        AddToggle(s, "受击击退", () => TuningConfig.Values.xHurtKnockbackEnabled, x => TuningConfig.Values.xHurtKnockbackEnabled = x);
        AddToggle(s, "受击顿帧", () => TuningConfig.Values.xHurtFreezeEnabled, x => TuningConfig.Values.xHurtFreezeEnabled = x);
        AddToggle(s, "受击粒子/特效", () => TuningConfig.Values.xHurtParticleEnabled, x => TuningConfig.Values.xHurtParticleEnabled = x);
        AddToggle(s, "受击原生TAKE_HIT", () => TuningConfig.Values.xHurtNativeTakeHit, x => TuningConfig.Values.xHurtNativeTakeHit = x);
        AddToggle(s, "受击震屏", () => TuningConfig.Values.xHurtCameraShake, x => TuningConfig.Values.xHurtCameraShake = x);
        AddToggle(s, "无限蓄力(终极甲)", () => TuningConfig.Values.ultimateInfiniteCharge, x => TuningConfig.Values.ultimateInfiniteCharge = x);
        AddToggle(s, "猎鹰飞行", () => TuningConfig.Values.falconFlightEnabled, x => TuningConfig.Values.falconFlightEnabled = x);
        AddToggle(s, "猎鹰无限飞行", () => TuningConfig.Values.falconFlightUnlimited, x => TuningConfig.Values.falconFlightUnlimited = x);
        AddToggle(s, "猎鹰千兆必杀", () => TuningConfig.Values.falconGigaEnabled, x => TuningConfig.Values.falconGigaEnabled = x);
        AddToggle(s, "飞行盾接触伤害", () => TuningConfig.Values.falconShieldContactDamageEnabled, x => TuningConfig.Values.falconShieldContactDamageEnabled = x);
        AddToggle(s, "天星击", () => TuningConfig.Values.novaStrikeEnabled, x => TuningConfig.Values.novaStrikeEnabled = x);
        AddToggle(s, "升龙斩", () => TuningConfig.Values.uppercutEnabled, x => TuningConfig.Values.uppercutEnabled = x);
        AddToggle(s, "洛克人自带二段跳/攀墙", () => TuningConfig.Values.mmxNativeMovementEnabled, x => TuningConfig.Values.mmxNativeMovementEnabled = x);
        AddInt(s, "升龙类型(0绿 1火 2电)", () => TuningConfig.Values.uppercutElementFx,
            x => { TuningConfig.Values.uppercutElementFx = x; TuningConfig.Values.uppercutElementFxCycle = 0; }, 0, 2);
        AddToggle(s, "Zero 必杀", () => TuningConfig.Values.zeroGigaEnabled, x => TuningConfig.Values.zeroGigaEnabled = x);
        AddToggle(s, "下劈Pogo", () => TuningConfig.Values.downSlashEnabled, x => TuningConfig.Values.downSlashEnabled = x);
        AddToggle(s, "X8血条", () => TuningConfig.Values.x8HudEnabled, x => TuningConfig.Values.x8HudEnabled = x);
        AddToggle(s, "隐藏原生HUD", () => TuningConfig.Values.x8HudHideNative, x => TuningConfig.Values.x8HudHideNative = x);
        AddToggle(s, "双死切回大黄蜂", () => TuningConfig.Values.deathReturnHornetOnBothDown, x => TuningConfig.Values.deathReturnHornetOnBothDown = x);
        AddToggle(s, "对话自动换回大黄蜂", () => TuningConfig.Values.dialogueAutoRevertHornet, x => TuningConfig.Values.dialogueAutoRevertHornet = x);
        AddToggle(s, "蒸汽只扣血不传送", () => TuningConfig.Values.steamDamageOnlyNoTeleport, x => TuningConfig.Values.steamDamageOnlyNoTeleport = x);
        AddEnergySecretToggle(s);
        return s;
    }

    // 【v187】高速移动机制集中页：退出条件 + 原有 tuning 旋钮（默认全不改手感）。
    private static object BuildHighSpeedScreen()
    {
        var s = NewScrolling("高速移动");
        AddToggle(s, "二段跳后退出高速移动", () => TuningConfig.Values.dashExitOnDoubleJump,
            x => TuningConfig.Values.dashExitOnDoubleJump = x);
        AddToggle(s, "松开方向键后退出高速移动", () => TuningConfig.Values.dashExitOnDirectionRelease,
            x => TuningConfig.Values.dashExitOnDirectionRelease = x);
        AddInt(s, "空中换向模式(0=X6保持高速 1=丝之歌降速)", () => TuningConfig.Values.dashJumpSteerMode,
            x => TuningConfig.Values.dashJumpSteerMode = x, 0, 1);
        AddToggle(s, "冲刺残影", () => TuningConfig.Values.dashAfterimageEnabled,
            x => TuningConfig.Values.dashAfterimageEnabled = x);
        AddInt(s, "残影模式(0=原地拖尾+收拢 1=子节点跟随)", () => TuningConfig.Values.dashGhostMode,
            x => TuningConfig.Values.dashGhostMode = x, 0, 1);
        AddToggle(s, "空冲保留上升动能", () => TuningConfig.Values.airDashKeepRiseY,
            x => TuningConfig.Values.airDashKeepRiseY = x);
        AddToggle(s, "浮空压制高速", () => TuningConfig.Values.floatSlowEnabled,
            x => TuningConfig.Values.floatSlowEnabled = x);
        AddToggle(s, "风场浮空压制高速", () => TuningConfig.Values.windFloatSlowEnabled,
            x => TuningConfig.Values.windFloatSlowEnabled = x);
        AddToggle(s, "下坠限速", () => TuningConfig.Values.fallSpeedLimitEnabled,
            x => TuningConfig.Values.fallSpeedLimitEnabled = x);
        AddInt(s, "下坠速度上限", () => Mathf.RoundToInt(TuningConfig.Values.maxFallSpeed),
            x => TuningConfig.Values.maxFallSpeed = x, 1, 60);
        AddInt(s, "冲刺速度倍率(%)", () => Mathf.RoundToInt(TuningConfig.Values.dashSpeedMul * 100f),
            x => TuningConfig.Values.dashSpeedMul = x / 100f, 10, 300);
        AddInt(s, "空冲速度倍率(%)", () => Mathf.RoundToInt(TuningConfig.Values.airDashSpeedMul * 100f),
            x => TuningConfig.Values.airDashSpeedMul = x / 100f, 10, 300);
        AddElem(s, NewTextLabel("退出条件默认关：保持 X6 原版高速直到落地"));
        return s;
    }

    private static object BuildEnergyScreen()
    {
        var s = NewScrolling("能量设置");
        AddInt(s, "能量上限", () => TuningConfig.Values.energyMax, x => TuningConfig.Values.energyMax = x, 1, 999);
        AddInt(s, "进游戏默认能量", () => Mathf.RoundToInt(TuningConfig.Values.energyStart), x => TuningConfig.Values.energyStart = x, 0, 999);
        AddInt(s, "自然回复门槛", () => Mathf.RoundToInt(TuningConfig.Values.energyRegenCap), x => TuningConfig.Values.energyRegenCap = x, 0, 999);
        AddInt(s, "每秒回复", () => Mathf.RoundToInt(TuningConfig.Values.energyRegenPerSec), x => TuningConfig.Values.energyRegenPerSec = x, 0, 99);
        AddInt(s, "命中回能(普通)", () => Mathf.RoundToInt(TuningConfig.Values.hitEnergyGain), x => TuningConfig.Values.hitEnergyGain = x, 0, 99);
        AddInt(s, "命中回能(终甲)", () => Mathf.RoundToInt(TuningConfig.Values.ultimateHitGain), x => TuningConfig.Values.ultimateHitGain = x, 0, 99);
        AddInt(s, "换甲消耗", () => Mathf.RoundToInt(TuningConfig.Values.armorSwitchCost), x => TuningConfig.Values.armorSwitchCost = x, 0, 99);
        AddInt(s, "换终甲消耗", () => Mathf.RoundToInt(TuningConfig.Values.ultimateSwitchCost), x => TuningConfig.Values.ultimateSwitchCost = x, 0, 99);
        AddInt(s, "换终甲门槛(需>)", () => Mathf.RoundToInt(TuningConfig.Values.ultimateUnlockEnergy), x => TuningConfig.Values.ultimateUnlockEnergy = x, 0, 999);
        AddInt(s, "终甲每秒消耗", () => Mathf.RoundToInt(TuningConfig.Values.ultimateDrainPerSec), x => TuningConfig.Values.ultimateDrainPerSec = x, 0, 99);
        AddInt(s, "飞行每秒消耗", () => Mathf.RoundToInt(TuningConfig.Values.falconFlightDrainPerSec), x => TuningConfig.Values.falconFlightDrainPerSec = x, 0, 99);
        AddInt(s, "飞行盾命中消耗", () => Mathf.RoundToInt(TuningConfig.Values.falconShieldHitCost), x => TuningConfig.Values.falconShieldHitCost = x, 0, 99);
        AddInt(s, "猎鹰千兆消耗", () => TuningConfig.Values.falconGigaCost, x => TuningConfig.Values.falconGigaCost = x, 0, 99);
        AddInt(s, "忍者千兆消耗", () => TuningConfig.Values.shadowGigaCost, x => TuningConfig.Values.shadowGigaCost = x, 0, 99);
        AddInt(s, "Zero特武消耗", () => TuningConfig.Values.zeroSpecialCost, x => TuningConfig.Values.zeroSpecialCost = x, 0, 99);
        AddElem(s, NewTextLabel("秘籍: 按 ↑↑↓↓←→←→ 开/关能量设置页显示（关闭即回默认）"));
        return s;
    }

    private static void AddEnergySecretToggle(object s)
    {
        if (TuningConfig.Values.energyCheatUnlocked == 0) return;
        AddElem(s, NewTextLabel("★ 秘籍已开启"));
        AddToggle(s, "无限能量", () => TuningConfig.Values.energyInfinite,
            x => TuningConfig.Values.energyInfinite = x);
    }

    private static object BuildAttackTypeScreen()
    {
        var s = NewScrolling("法术免疫怪处理");
        AddInt(s, "模式(0智能 1强制法术 2旧行为)",
            () => TuningConfig.Values.attackTypeVsNailImmune,
            x => TuningConfig.Values.attackTypeVsNailImmune = x, 0, 2);
        AddElem(s, NewTextLabel("0智能=只对免疫怪用法术(推荐); 1=全用法术; 2=始终骨钉"));
        return s;
    }

    private static void AddInt(object screen, string label,
        Func<int> get, Action<int> set, int min, int max)
    {
        try
        {
            int cur = Mathf.Clamp(get(), Mathf.Max(min, 0), max);
            var model = _cIntRange.Invoke(new object[] { Mathf.Max(min, 0), max, cur });
            _fCircular.SetValue(model, false);
            var el = _cChoiceInt.Invoke(new object[] { Loc(label), model, Loc("左右键调整数值") });
            _pValue.SetValue(el, cur);
            Action<int> handler = value => { set(value); TuningConfig.SaveSettings(); };
            _eValueChanged.AddEventHandler(el, handler);
            AddElem(screen, el);
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ModMenu] 添加数值项失败 {label}: {e.Message}");
        }
    }

    private static void AddToggle(object screen, string label, Func<int> get, Action<int> set)
    {
        try
        {
            int cur = get() == 1 ? 1 : 0;
            var values = new ValueTuple<int, string>[] { (0, "关"), (1, "开") };
            var model = _mForNamedValuesInt.Invoke(null, new object[] { values });
            var el = _cChoiceInt.Invoke(new object[]
            {
                Loc(label), model, Loc(cur == 1 ? "当前: 开" : "当前: 关")
            });
            _pValue.SetValue(el, cur);
            Action<int> handler = value => { set(value); TuningConfig.SaveSettings(); };
            _eValueChanged.AddEventHandler(el, handler);
            AddElem(screen, el);
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[ModMenu] 添加开关项失败 {label}: {e.Message}");
        }
    }
}
