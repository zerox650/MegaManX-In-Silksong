using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using GlobalEnums;
using HarmonyLib;
using InControl;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MegaManXInSilksong;

/// <summary>
/// 【v140】不依赖 ModMenu 前置的设置入口：hook UIManager.Awake，把 "MegaManX" 按钮
/// 插进原生 Options 菜单，点开后是与 ModMenu 版完全一致的四页设置（伤害/功能/能量/法术免疫）。
/// 控件全部克隆游戏原生 MenuButton / MenuOptionHorizontal，导航、返回、手柄/键盘均走原生机制。
///
/// 【v207】无论是否安装 ModMenu，本类始终注入唯一的原生 Options → MegaManX 设置入口：
/// ModMenu 自带的插件 Config 自动页已通过 [ModMenuIgnore] 屏蔽，本 mod 不再注册
/// 简化版 ModMenu 页，避免两套入口混乱与「键位设置/升龙设置」等页面缺失。
/// </summary>
public static class NativeSettingsMenu
{
    private const string MODMENU_ID = "org.silksong-modding.modmenu";
    private static ManualLogSource _log;
    private static bool _injected;
    private static bool _entryInstalled;

    private static GameObject _screenTemplate;
    private static GameObject _buttonTemplate;
    private static GameObject _rowTemplate;
    private static Transform _canvas;

    private enum Page { Root, Damage, Toggle, Energy, AttackType, Uppercut, HighSpeed, Keybindings }

    private static readonly Stack<Page> _stack = new Stack<Page>();
    private static readonly Dictionary<Page, MenuScreen> _screens = new Dictionary<Page, MenuScreen>();
    private static MenuScreen _baseScreen;
    private static MainMenuState _baseState;
    private static GameObject _optionsEntryButton;
    private static MenuButtonList _optionsList;

    // 行高与滚动参数：所有行一次排布，超出屏幕时用 ScrollRect 滚动。
    // 选中项变化时由 MenuScrollWatcher 自动把该项滚进可视区（键盘/手柄导航也能选到底）。
    private const float RowHeight = 105f;
    private const float RowTopY = -50f;

    /// <summary>【v170】切页/返回协程进行中：禁止栈清理与返回键重入。</summary>
    private static int _transitionBusy;

    // 【v184】独立「键位设置」页的按键捕获状态：-1=未捕获，0=换人键，1=交还大黄蜂键
    private static int _capturingKey = -1;
    private static MenuButton _switchKeyButton;
    private static MenuButton _revertKeyButton;

    public static bool IsCapturingKey => _capturingKey >= 0;

    /// <summary>外部（UIGoBack patch）用来判断是否由本类接管返回键。</summary>
    public static bool IsOpen => _stack.Count > 0;

    /// <summary>【v170】切页/返回协程进行中，UIGoBack 暂不重入。</summary>
    public static bool IsTransitioning => _transitionBusy > 0;

    /// <summary>【v151/v170】设置页栈残留护栏：只判 Unity 对象是否销毁，不判 activeInHierarchy。
    /// 返回过渡期父页处于 HideMenu 后的 inactive 状态、正等待 ShowMenu 重新显示，
    /// v169 用 activeInHierarchy 判定把这个父页误当残留销毁 → ShowMenu NRE → 菜单卡死。</summary>
    public static bool HasActiveSettingsPage()
    {
        try
        {
            foreach (var kv in _screens)
                if (kv.Value != null) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Unity 对象已销毁判定（含 MissingReferenceException 兜底）。</summary>
    private static bool IsDestroyed(UnityEngine.Object o)
    {
        // 【v152】绝不能用 activeInHierarchy 判销毁：Options 主菜单关闭时整个屏幕
        // inactive，入口按钮 activeInHierarchy=false 会被误判为已销毁，导致每 0.5s
        // 克隆一个新按钮（v151 堆积了 300+ 个「MegaManX 设置」）。
        // UnityEngine.Object 重载的 == 对已 Destroy 的对象返回 true，这才是唯一正确判据。
        return o == null;
    }

    /// <summary>
    /// 调试用：tuning.json 的 settingsMenuForceNative=1 或环境变量
    /// MEGAMANX_FORCE_NATIVE_MENU=1，可在装有 ModMenu 时强制走原生入口（会出现两个入口，仅用于测试）。
    /// </summary>
    private static bool ForceNative
    {
        get
        {
            try { if (TuningConfig.Values.settingsMenuForceNative == 1) return true; } catch { }
            try { return Environment.GetEnvironmentVariable("MEGAMANX_FORCE_NATIVE_MENU") == "1"; }
            catch { return false; }
        }
    }

    public static void Initialize(ManualLogSource log)
    {
        if (log != null) _log = log;
        TryInject(UIManager.instance);
    }

    /// <summary>【v186】原生菜单关闭钩子：ESC 退出 Options 走 UIClosePauseMenu / DisableScreens，
    /// 不经过 UIGoBack，必须事件驱动强制清理本 mod 自建页面与返回栈。</summary>
    public static void Install(Harmony harmony, ManualLogSource log)
    {
        if (log != null) _log = log;
        try { harmony.PatchAll(typeof(NativeSettingsDisableScreensPatch)); }
        catch (Exception e) { _log?.LogWarning($"[NativeSettings] DisableScreens patch failed: {e.Message}"); }
        try { harmony.PatchAll(typeof(NativeSettingsUIClosePatch)); }
        catch (Exception e) { _log?.LogWarning($"[NativeSettings] UIClosePauseMenu patch failed: {e.Message}"); }
    }

    /// <summary>启动时一次性缓存 UIManager 上全部原生 MenuScreen 字段，热路径只读缓存 FieldInfo。</summary>
    private static FieldInfo[] _nativeMenuFields;
    private static float _transitionSince;
    private static int _blockedFrame = -1;
    private static bool _blockedCache;

    /// <summary>【v186】菜单/暂停态门控：Options、暂停菜单、本 mod 设置页、改键捕获期间
    /// 一律屏蔽洛克人战斗/换人输入，避免菜单里按上下左右时人物还有动作。
    /// 每帧只计算一次并缓存，热路径无重复反射遍历。</summary>
    public static bool UiInputBlocked()
    {
        if (_stack.Count > 0 || _capturingKey >= 0) return true;
        if (_blockedFrame == Time.frameCount) return _blockedCache;
        _blockedFrame = Time.frameCount;
        bool blocked = false;
        try
        {
            var ui = UIManager.instance;
            if (ui != null)
            {
                if (ui.isFadingMenu) blocked = true;
                else if (ui.uiState != UIState.PLAYING) blocked = true;
                // 【v196】物品栏 / 地图 / 日志 / 工具 / 任务五个面板走 GameManager.SetIsInventoryOpen：
                // 直接置 PlayerData.isInventoryOpen=true 并 SetPausedState(true)（timeScale=0），
                // 但**不改 UIManager.uiState、不激活任何 MenuScreen** → 上面的判据全部漏掉，
                // 导致 X8 OnGUI 血条直接叠在物品栏/地图上、且面板内方向键仍触发洛克人动作。
                // 用原生布尔标志精确判定，绝不依赖 timeScale（对话/换人时停不受影响）。
                if (!blocked && ui.uiState == UIState.PLAYING)
                {
                    var gm = GameManager.SilentInstance;
                    if (gm != null && (gm.isPaused || PlayerData.instance.isInventoryOpen))
                        blocked = true;
                }
            }
        }
        catch { }
        // 注意：对话/换人时停时 timeScale 也会是 0，不能用 timeScale 判菜单，
        // 否则会误屏蔽对话自动换回与正常游玩输入。
        if (!blocked) blocked = AnyNativeMenuVisible();
        _blockedCache = blocked;
        return blocked;
    }

    private static bool AnyNativeMenuVisible()
    {
        try
        {
            var ui = UIManager.instance;
            if (ui == null) return false;
            if (_nativeMenuFields == null)
            {
                _nativeMenuFields = typeof(UIManager)
                    .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(f => f.FieldType == typeof(MenuScreen)).ToArray();
            }
            foreach (var f in _nativeMenuFields)
            {
                var screen = f.GetValue(ui) as MenuScreen;
                if (screen != null && screen.gameObject != null && screen.gameObject.activeInHierarchy)
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>【v186】强制收口：隐藏并销毁全部自建设置页，清空栈与输入锁。
    /// 用于原生菜单已关闭但 ESC 未走 UIGoBack 的路径，防止页面残留与返回键被永久劫持。</summary>
    public static void ForceCloseAll(string reason, bool releaseInputLock = true)
    {
        CancelCapture();
        int depth = _stack.Count + _screens.Count;
        if (depth == 0)
        {
            _transitionBusy = 0;
            if (releaseInputLock) ReleaseFadeLock(UIManager.instance);
            return;
        }
        try
        {
            foreach (var kv in _screens)
            {
                if (kv.Value != null && kv.Value.gameObject != null)
                {
                    kv.Value.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(kv.Value.gameObject);
                }
            }
        }
        catch { }
        _screens.Clear();
        _stack.Clear();
        _transitionBusy = 0;
        _baseScreen = null;
        if (releaseInputLock) ReleaseFadeLock(UIManager.instance);
        _log?.LogInfo($"[NativeSettings] 强制清理设置页 reason={reason} depth={depth}");
    }

    private static float _firstTickRealtime = -1f;

    private static float _lastEntryCheck;

    /// <summary>主插件 Update 每帧调用：兼容热重载时 UIManager.Awake 已经发生过的情况。</summary>
    public static void Tick()
    {
        // 【v184】改键捕获期间优先扫描输入，不走菜单入口自检
        if (_capturingKey >= 0) { PollKeyCapture(); return; }
        if (!_injected)
        {
            if (_firstTickRealtime < 0f) _firstTickRealtime = Time.realtimeSinceStartup;
            // 装了 ModMenu 但反射注册失败（版本不匹配等）→ 8 秒后回退到原生入口，
            // 避免"两个都没有"的情况。正常注册成功时不会走到这里。
            if (ModMenuInstalled() && !ModMenuSettings.Registered &&
                Time.realtimeSinceStartup - _firstTickRealtime > 8f)
                _modMenuInstalledCache = false;
            TryInject(UIManager.instance);
            return;
        }
        // 【v186】过渡协程超时兜底：对话/换人/场景切换打断 StartCoroutine 时，
        // isFadingMenu 与 _transitionBusy 可能永不释放，导致 ESC 被吞、菜单卡死。
        if (_transitionBusy > 0 && Time.unscaledTime - _transitionSince > 5f)
        {
            _log?.LogWarning("[NativeSettings] 过渡超时，强制释放淡入锁与返回栈锁");
            _transitionBusy = 0;
            ReleaseFadeLock(UIManager.instance);
        }
        // 【v186】ESC 退出 Options 时若当前设置页已被原生 DisableScreens 隐藏，
        // 说明玩家已经离开菜单，立即清栈销毁，杜绝画面残留与 UIGoBack 劫持。
        if (_transitionBusy == 0 && _stack.Count > 0)
        {
            var cur = _screens.TryGetValue(_stack.Peek(), out var cs) ? cs : null;
            if (cur == null || cur.gameObject == null || !cur.gameObject.activeInHierarchy)
                ForceCloseAll("当前设置页已隐藏");
            else
            {
                // 【v209】标题主菜单态下 ShowMenu/HideMenu 淡入协程被打断时，新页 active=true
                // 但停在 BuildScreen 设的 alpha=0，表现为「点进去整页空白只剩光标」。
                // 不依赖过渡协程是否跑完，下一帧直接补满 alpha/interactable 完成自愈。
                var cg = cur.GetComponent<CanvasGroup>();
                if (cg != null && (cg.alpha < 0.99f || !cg.interactable))
                {
                    _log?.LogWarning($"[NativeSettings] 空白页自愈 page={cur.name} alpha={cg.alpha} interactable={cg.interactable}");
                    EnsureVisible(cur);
                    // HideMenu 若被同一异常打断，补隐藏来源 Options，防止两页叠加。
                    var ui = UIManager.instance;
                    var stale = _baseScreen != null && _baseScreen != cur ? _baseScreen : null;
                    if (stale == null && ui != null && ui.optionsMenuScreen != null && ui.optionsMenuScreen != cur)
                        stale = ui.optionsMenuScreen;
                    if (stale != null && stale.gameObject != null && stale.gameObject.activeInHierarchy)
                        stale.gameObject.SetActive(false);
                }
            }
        }
        // 【v151/v170】设置页栈残留清理：用户从设置页直接退回主菜单/读档/切场景时
        // TransitionBack 协程可能没跑完，_stack 永久非空 → UIGoBack 被永久劫持，
        // 连带所有原生菜单返回/取消失效。已无任何未销毁设置页时直接清栈并放行原生返回；
        // 切页/返回协程进行中绝不清栈，防止误杀等待 ShowMenu 显示的父页。
        if (_transitionBusy == 0 && _stack.Count > 0 && !HasActiveSettingsPage())
        {
            _log?.LogWarning($"[NativeSettings] 设置页栈残留已清理 depth={_stack.Count}");
            try
            {
                foreach (var kv in _screens)
                    if (kv.Value != null && kv.Value.gameObject != null)
                        UnityEngine.Object.Destroy(kv.Value.gameObject);
            }
            catch { }
            _screens.Clear();
            _stack.Clear();
        }
        // 【v150/v152】入口自检：其他 mod 或游戏重建 MenuButtonList.entries / Content 时
        // 可能把「MegaManX 设置」覆盖或移出列表，定期校验并恢复到 Back 之前。
        if (Time.realtimeSinceStartup - _lastEntryCheck < 1.0f) return;
        _lastEntryCheck = Time.realtimeSinceStartup;
        EnsureOptionsEntry(UIManager.instance);
    }

    // =========================================================================
    // 【v184】独立菜单「键位设置」：换人 / 交还键的按键捕获
    // =========================================================================
    private static readonly InputControlType[] GamepadCapturable =
    {
        InputControlType.Button0, InputControlType.Button1, InputControlType.Button2, InputControlType.Button3,
        InputControlType.LeftBumper, InputControlType.RightBumper,
        InputControlType.LeftTrigger, InputControlType.RightTrigger,
        InputControlType.DPadUp, InputControlType.DPadDown, InputControlType.DPadLeft, InputControlType.DPadRight,
    };

    private static void BeginCapture(int which)
    {
        _capturingKey = which;
        SetMenuButtonLabel(which == 0 ? _switchKeyButton : _revertKeyButton, "请按新按键... (Esc 取消)");
        _log?.LogInfo($"[NativeSettings] key capture start which={(which == 0 ? "switch" : "revert")}");
    }

    private static void CancelCapture()
    {
        if (_capturingKey < 0) return;
        _capturingKey = -1;
        RefreshKeyLabels();
    }

    private static void RefreshKeyLabels()
    {
        SetMenuButtonLabel(_switchKeyButton,
            "换人 / 切换 X↔Zero : " + NativeControlsIntegration.GetKeyDisplay(true));
        SetMenuButtonLabel(_revertKeyButton,
            "交还大黄蜂 : " + NativeControlsIntegration.GetKeyDisplay(false));
    }

    private static void SetMenuButtonLabel(MenuButton mb, string label)
    {
        if (mb == null || mb.transform == null) return;
        var t = mb.transform.Find("Menu Button Text");
        if (t == null) return;
        foreach (var txt in t.GetComponents<Text>()) txt.text = label;
    }

    private static void PollKeyCapture()
    {
        if (Input.GetKeyDown(KeyCode.Escape)) { CancelCapture(); return; }

        bool mouseDown = Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2);
        if (!Input.anyKeyDown && !mouseDown)
        {
            var dev = InControl.InputManager.ActiveDevice;
            if (dev != null)
            {
                for (int i = 0; i < GamepadCapturable.Length; i++)
                {
                    var ctrl = dev.GetControl(GamepadCapturable[i]);
                    if (ctrl != null && ctrl.WasPressed)
                    {
                        NativeControlsIntegration.Rebind(_capturingKey == 0, GamepadCapturable[i].ToString(), true);
                        _capturingKey = -1;
                        RefreshKeyLabels();
                        return;
                    }
                }
            }
            return;
        }

        string val = null;
        if (Input.GetMouseButtonDown(0)) val = "Mouse0";
        else if (Input.GetMouseButtonDown(1)) val = "Mouse1";
        else if (Input.GetMouseButtonDown(2)) val = "Mouse2";
        else
        {
            foreach (KeyCode k in Enum.GetValues(typeof(KeyCode)))
            {
                if (k == KeyCode.None || k == KeyCode.Escape) continue;
                if (Input.GetKeyDown(k)) { val = k.ToString(); break; }
            }
        }
        if (val == null) return;
        NativeControlsIntegration.Rebind(_capturingKey == 0, val, false);
        _capturingKey = -1;
        RefreshKeyLabels();
    }

    private const string EntryButtonName = "MegaManX 设置";

    /// <summary>幂等自检：Content 下只保留一个入口容器，entries 里只保留一条对应项。</summary>
    private static void EnsureOptionsEntry(UIManager ui)
    {
        if (ui == null) return;
        var optionsScreen = ui.optionsMenuScreen;
        // 菜单没打开时不自检：整个屏幕 inactive 属于正常状态，不是入口被销毁
        if (optionsScreen == null || !optionsScreen.gameObject.activeInHierarchy) return;
        var content = optionsScreen.transform.Find("Content");
        var list = optionsScreen.GetComponent<MenuButtonList>();
        if (content == null || list == null) return;
        _optionsList = list;
        try
        {
            // _optionsEntryButton 指向入口【容器】（Content 的直接子节点），不是内部的 GameOptionsButton
            var keep = !IsDestroyed(_optionsEntryButton) && _optionsEntryButton.transform.parent == content
                ? _optionsEntryButton : null;
            var dup = new List<GameObject>();
            for (int i = 0; i < content.childCount; i++)
            {
                var c = content.GetChild(i);
                if (c.name != EntryButtonName) continue;
                if (keep == null) keep = c.gameObject;
                else if (c.gameObject != keep) dup.Add(c.gameObject);
            }
            bool changed = false;
            foreach (var d in dup)
            {
                // Destroy 延迟到帧末，立刻脱离 Content 才能在本帧正确重排位置
                d.transform.SetParent(null, false);
                UnityEngine.Object.Destroy(d);
                changed = true;
            }
            if (keep == null)
            {
                _log?.LogWarning("[NativeSettings] 设置入口已被销毁，重建");
                _entryInstalled = false;
                _optionsEntryButton = null;
                BuildTemplates(optionsScreen);
                InstallOptionsEntry(optionsScreen);
                return;
            }
            _optionsEntryButton = keep;
            var mb = keep.transform.Find("GameOptionsButton")?.GetComponent<MenuButton>();
            if (mb == null) { _log?.LogWarning("[NativeSettings] 入口容器缺少 GameOptionsButton"); return; }

            var entries = new List<MenuButtonList.Entry>();
            if (list.entries != null) entries.AddRange(list.entries);
            int before = entries.Count;
            entries.RemoveAll(e =>
            {
                if (e.selectable == null) return true;
                if (e.selectable.gameObject == null) return true;
                var p = e.selectable.transform.parent;
                return p != null && p.name == EntryButtonName;
            });
            int idx = Mathf.Min(5, entries.Count);
            entries.Insert(idx, new MenuButtonList.Entry { selectable = mb });
            bool inList = list.entries != null && list.entries.Any(e =>
                e.selectable != null && e.selectable.gameObject == mb);
            if (changed || !inList || before != entries.Count)
            {
                list.entries = entries.ToArray();
                list.SetupActive();
                var entryRect = keep.transform as RectTransform;
                if (entryRect != null)
                {
                    float y = -50f;
                    foreach (Transform c in content)
                    {
                        if (c == entryRect) continue;
                        var cr = c as RectTransform;
                        if (cr != null && cr.anchoredPosition.y < 0f)
                            y = Mathf.Min(y, cr.anchoredPosition.y - 105f);
                    }
                    entryRect.anchoredPosition = new Vector2(entryRect.anchoredPosition.x, y);
                }
                _log?.LogInfo($"[NativeSettings] 入口自检去重 removedContainers={dup.Count} idx={idx} entries={entries.Count}");
            }
        }
        catch (Exception e) { _log?.LogWarning($"[NativeSettings] EnsureOptionsEntry: {e.Message}"); }
    }

    /// <summary>
    /// 【v207】无论是否安装 ModMenu 都统一走原生 Options 完整设置页
    /// （ModMenu 自动 Config 页已由 [ModMenuIgnore] 屏蔽，本 mod 不再注册 ModMenu 页）。
    /// 保留本方法以兼容既有调用点，恒返回 false。
    /// </summary>
    private static bool? _modMenuInstalledCache;
    /// <summary>【v207】恒屏蔽 ModMenu 分流，统一原生 Options 入口（非 const 以避免不可达代码警告）。</summary>
    private static readonly bool _alwaysUseNativeEntry = true;

    private static bool ModMenuInstalled()
    {
        if (_alwaysUseNativeEntry) return false;
        if (ForceNative) return false;
        if (_modMenuInstalledCache.HasValue) return _modMenuInstalledCache.Value;
        bool found = false;
        try
        {
            foreach (string f in Directory.GetFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories))
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                if (n == "silksong.modmenu.dll" || n.StartsWith("silksong.modmenu.") ||
                    n == "modmenu.dll")
                {
                    found = true;
                    break;
                }
            }
        }
        catch { }
        if (!found)
        {
            try
            {
                found = AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                    a.GetName().Name == "Silksong.ModMenu" || a.GetName().Name == "ModMenu");
            }
            catch { }
        }
        _modMenuInstalledCache = found;
        return found;
    }

    private static void TryInject(UIManager ui)
    {
        if (_injected || ui == null) return;
        // 装了 ModMenu → 只走 ModMenu，原生入口不注入，避免菜单重叠
        if (ModMenuInstalled())
        {
            _injected = true;
            _log?.LogInfo("[NativeSettings] 检测到 ModMenu，设置入口交由 Mod Options 提供（原生入口已跳过）");
            return;
        }
        try
        {
            _canvas = ui.gameObject.transform.Find("UICanvas");
            if (_canvas == null) return;
            var optionsScreen = ui.optionsMenuScreen;
            if (optionsScreen == null) return;

            BuildTemplates(optionsScreen);
            InstallOptionsEntry(optionsScreen);
            _injected = true;
            _log?.LogInfo("[NativeSettings] 已注入原生 Options → MegaManX 设置入口（无前置）");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[NativeSettings] 注入失败（不影响 mod 本体）: {e.Message}");
        }
    }

    private static void BuildTemplates(MenuScreen optionsScreen)
    {
        if (_screenTemplate == null)
        {
            // 用主 Options 屏幕做模板（和 ModMenu 一样），不要用 GameOptionsMenuScreen——
            // 后者自带左右两列游戏选项，清不干净就会和设置页叠在一起。
            _screenTemplate = UnityEngine.Object.Instantiate(optionsScreen.gameObject);
            _screenTemplate.SetActive(false);
            _screenTemplate.name = "MegaManXSettingsScreenTemplate";
            UnityEngine.Object.DontDestroyOnLoad(_screenTemplate);
        }
        if (_buttonTemplate == null)
        {
            // 关键：必须克隆 GameOptions【容器】而不是单独按钮。
            // 原生 Content 用布局组管理这些容器；单独按钮直接挂 Content 会落在屏幕外，
            // 表现为“日志显示注入成功但选项里看不到入口”。与 ModMenu 的做法保持一致。
            var container = optionsScreen.transform.Find("Content/GameOptions");
            if (container == null) throw new Exception("找不到 Options 的 GameOptions 容器");
            _buttonTemplate = UnityEngine.Object.Instantiate(container.gameObject);
            _buttonTemplate.SetActive(false);
            _buttonTemplate.name = "MegaManXButtonContainerTemplate";
            var rt = _buttonTemplate.GetComponent<RectTransform>();
            if (rt != null) rt.sizeDelta = Vector2.zero;
            UnityEngine.Object.DontDestroyOnLoad(_buttonTemplate);
        }
        if (_rowTemplate == null)
        {
            var row = _canvas.Find("GameOptionsMenuScreen/Content/CamShakeSetting");
            if (row == null) throw new Exception("找不到 CamShakeSetting 行模板");
            _rowTemplate = UnityEngine.Object.Instantiate(row.gameObject);
            _rowTemplate.SetActive(false);
            _rowTemplate.name = "MegaManXRowTemplate";
            // 与 ModMenu 一致：原生子节点叫 CamShakePopupOption，必须改名成 ValueChoice，
            // 否则 AddIntRow/AddToggleRow 找不到 MenuOptionHorizontal，整行会残留原生标签和数值。
            var choiceChild = _rowTemplate.transform.Find("CamShakePopupOption");
            if (choiceChild != null) choiceChild.name = "ValueChoice";
            UnityEngine.Object.DontDestroyOnLoad(_rowTemplate);
        }
    }

    /// <summary>从原生 GameOptions 容器模板创建一个按钮行，返回其 MenuButton。</summary>
    private static MenuButton CreateButton(Transform parent, string label, Action onClick,
        List<Selectable> selectables)
    {
        var container = UnityEngine.Object.Instantiate(_buttonTemplate);
        container.name = label;
        container.transform.SetParent(parent, false);
        container.SetActive(true);

        var btn = container.transform.Find("GameOptionsButton");
        if (btn == null) throw new Exception("按钮容器缺少 GameOptionsButton");
        var auto = btn.GetComponent<AutoLocalizeTextUI>();
        if (auto != null) { auto.enabled = false; UnityEngine.Object.Destroy(auto); }
        var textObj = btn.Find("Menu Button Text");
        if (textObj != null)
        {
            var scale = textObj.GetComponent<ChangeTextFontScaleOnHandHeld>();
            if (scale != null) { scale.enabled = false; UnityEngine.Object.Destroy(scale); }
            foreach (var t in textObj.GetComponents<Text>()) t.text = label;
        }
        var mb = btn.GetComponent<MenuButton>();
        if (mb == null) throw new Exception("入口按钮缺少 MenuButton 组件");
        // 关键：克隆按钮自带原生 EventTrigger（原本指向「游戏」等子菜单）。
        // 不清掉的话，点 MegaManX 入口会同时触发原生跳转，导致底下叠着游戏选项页。
        var et = btn.GetComponent<EventTrigger>();
        if (et != null)
        {
            et.triggers.Clear();
            foreach (var type in new[] { EventTriggerType.Submit, EventTriggerType.PointerClick })
            {
                var entry = new EventTrigger.Entry { eventID = type };
                entry.callback.AddListener(_ => onClick());
                et.triggers.Add(entry);
            }
        }
        mb.OnSubmitPressed = new UnityEvent();
        if (selectables != null) selectables.Add(mb);
        return mb;
    }

    private static void InstallOptionsEntry(MenuScreen optionsScreen)
    {
        if (_entryInstalled) return;
        var content = optionsScreen.transform.Find("Content");
        if (content == null) throw new Exception("Options 缺少 Content");
        // 【v152】重建前先清理 Content 下所有旧的同名入口容器（防 v151 堆积残留）
        int cleaned = 0;
        for (int i = content.childCount - 1; i >= 0; i--)
        {
            var c = content.GetChild(i);
            if (c.name == EntryButtonName)
            {
                c.SetParent(null, false);
                UnityEngine.Object.Destroy(c.gameObject);
                cleaned++;
            }
        }
        var mb = CreateButton(content, EntryButtonName, () => Open(Page.Root), null);

        _entryInstalled = true;
        // 注意：_optionsEntryButton 统一存【容器】（Content 的直接子节点），不是内部 GameOptionsButton
        _optionsEntryButton = mb.transform.parent.gameObject;

        _optionsList = optionsScreen.GetComponent<MenuButtonList>();
        if (_optionsList != null)
        {
            var entries = new List<MenuButtonList.Entry>();
            if (_optionsList.entries != null) entries.AddRange(_optionsList.entries);
            // 【v151/v152】清掉已销毁的条目和旧的 MegaManX 入口容器项
            entries.RemoveAll(e =>
            {
                if (e.selectable == null) return true;
                var p = e.selectable.transform != null ? e.selectable.transform.parent : null;
                return p != null && p.name == EntryButtonName;
            });
            // 与 ModMenu 一致：插在 Back 之前的第 5 项
            int idx = Mathf.Min(5, entries.Count);
            entries.Insert(idx, new MenuButtonList.Entry { selectable = mb });
            _optionsList.entries = entries.ToArray();
            _optionsList.SetupActive();
            // Content 不是布局组，每个容器的 anchoredPosition 是烘焙死的；
            // 克隆模板默认都落在 -50，必须自己挪到最后一个选项下面，否则和「游戏」重叠。
            var entryRect = mb.transform.parent as RectTransform;
            if (entryRect != null)
            {
                float y = -50f;
                foreach (Transform c in content)
                {
                    if (c == entryRect) continue;
                    var cr = c as RectTransform;
                    if (cr != null && cr.anchoredPosition.y < 0f)
                        y = Mathf.Min(y, cr.anchoredPosition.y - 105f);
                }
                entryRect.anchoredPosition = new Vector2(entryRect.anchoredPosition.x, y);
            }
            _log?.LogInfo($"[NativeSettings] 入口已插入 idx={idx} entries={entries.Count} cleanedOld={cleaned} parent={mb.transform.parent.name} anchored={entryRect?.anchoredPosition}");
        }
    }

    // ---------------- 页面构建 ----------------

    private static MenuScreen BuildScreen(Page page, string title, List<Selectable> selectables)
    {
        var go = UnityEngine.Object.Instantiate(_screenTemplate);
        go.name = "MegaManXSettings_" + page;
        go.transform.SetParent(_canvas, false);
        go.SetActive(true);

        // 只保留 Title / Controls / Content，其他任何原生列（如 GameOptions 的左右列）一律删除。
        for (int i = go.transform.childCount - 1; i >= 0; i--)
        {
            var child = go.transform.GetChild(i);
            if (child.name != "Title" && child.name != "Controls" && child.name != "Content")
                UnityEngine.Object.DestroyImmediate(child.gameObject);
        }

        var cg = go.GetComponent<CanvasGroup>();
        if (cg != null) { cg.alpha = 0f; cg.interactable = false; }

        var titleText = go.transform.Find("Title")?.GetComponent<Text>();
        if (titleText != null)
        {
            var auto = titleText.GetComponent<AutoLocalizeTextUI>();
            if (auto != null) { auto.enabled = false; UnityEngine.Object.Destroy(auto); }
            // 原生 Title 上可能挂了多个 Text（本地化叠层），全部改写，避免「游戏选项」残留。
            foreach (var t in titleText.GetComponents<Text>()) t.text = title;
        }

        var content = go.transform.Find("Content");
        if (content == null) throw new Exception("设置页缺少 Content");
        // 必须立即销毁，Destroy 是延迟到帧末；ShowMenu 的淡入期间旧行仍会渲染，造成重叠。
        for (int i = content.childCount - 1; i >= 0; i--)
            UnityEngine.Object.DestroyImmediate(content.GetChild(i).gameObject);

        // 照搬 ModMenu 的 ScrollPane 结构：Content(scrollPane) → Viewport(Image+RectMask2D) → ScrollContent。
        // ScrollRect 挂在 Content 上，viewport=Viewport，content=ScrollContent(pivot 0.5,1, 顶部锚点)。
        // 行相对 ScrollContent 顶部往下排，ScrollRect 移动 ScrollContent.anchoredPosition 实现滚动。
        var contentRT = content as RectTransform;
        for (int i = content.childCount - 1; i >= 0; i--)
            UnityEngine.Object.DestroyImmediate(content.GetChild(i).gameObject);

        // 原生 Options 的 Content 本身高度是 0（子项全靠绝对坐标摆位），
        // 所以不能 anchorMin=0/anchorMax=1 拉伸——那会得到 viewport.height=0，
        // RectMask2D 会把所有行全部裁掉，表现为"设置页标题在、内容全空"。
        // 这里改成中心顶部锚点 + 显式高度，和游戏实际分辨率对齐。
        var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(Image), typeof(RectMask2D));
        viewport.transform.SetParent(content, false);
        // 原生 Content 带布局组，会把直接子项的 sizeDelta.y 重置成 0。
        // 必须让 Viewport 完全脱离布局控制，否则 RectMask2D 高度恒为 0、内容全被裁掉。
        var vpLayout = viewport.AddComponent<LayoutElement>();
        vpLayout.ignoreLayout = true;
        vpLayout.minHeight = 760f;
        vpLayout.preferredHeight = 760f;
        viewport.GetComponent<Image>().color = Color.clear;
        var vpRT = viewport.GetComponent<RectTransform>();
        vpRT.anchorMin = new Vector2(0.5f, 1f);
        vpRT.anchorMax = new Vector2(0.5f, 1f);
        vpRT.pivot = new Vector2(0.5f, 1f);
        // 第一行从原生选项的 -50 起始，避免压到标题。
        vpRT.anchoredPosition = new Vector2(0f, -50f);
        float viewW = contentRT != null && contentRT.rect.width > 100f ? contentRT.rect.width : 1920f;
        vpRT.sizeDelta = new Vector2(viewW, 760f);
        _log?.LogInfo($"[NativeSettings] SET viewport size={vpRT.sizeDelta}");

        var scrollContent = new GameObject("ScrollContent", typeof(RectTransform), typeof(Image));
        scrollContent.transform.SetParent(viewport.transform, false);
        scrollContent.GetComponent<Image>().color = Color.clear;
        var scr = scrollContent.GetComponent<RectTransform>();
        scr.anchorMin = new Vector2(0.5f, 1f);
        scr.anchorMax = new Vector2(0.5f, 1f);
        scr.pivot = new Vector2(0.5f, 1f);
        scr.anchoredPosition = Vector2.zero;
        scr.sizeDelta = new Vector2(viewW, RowHeight);

        var scroll = content.GetComponent<ScrollRect>();
        if (scroll == null) scroll = content.gameObject.AddComponent<ScrollRect>();
        scroll.viewport = vpRT;
        scroll.content = scr;
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.inertia = false;
        scroll.scrollSensitivity = 80f;
        scroll.verticalNormalizedPosition = 1f;

        var scrollWatcher = go.AddComponent<MenuScrollWatcher>();
        scrollWatcher.Init(scroll, vpRT, scr);

        vpRT.ForceUpdateRectTransforms();
        scr.ForceUpdateRectTransforms();
        _log?.LogInfo($"[NativeSettings] viewport rect={vpRT.rect} pivot={vpRT.pivot} contentPivot={scr.pivot} size={vpRT.sizeDelta}");

        var back = go.transform.Find("Controls/ApplyButton")?.GetComponent<MenuButton>();
        var screen = go.GetComponent<MenuScreen>();
        if (back != null)
        {
            var auto = back.GetComponent<AutoLocalizeTextUI>();
            if (auto != null) { auto.enabled = false; UnityEngine.Object.Destroy(auto); }
            var btObj = back.transform.Find("Menu Button Text");
            if (btObj != null)
                foreach (var t in btObj.GetComponents<Text>()) t.text = "返回";
            var backEt = back.GetComponent<EventTrigger>();
            if (backEt != null)
            {
                backEt.triggers.Clear();
                foreach (var type in new[] { EventTriggerType.Submit, EventTriggerType.PointerClick })
                {
                    var entry = new EventTrigger.Entry { eventID = type };
                    entry.callback.AddListener(_ => Back());
                    backEt.triggers.Add(entry);
                }
            }
            back.OnSubmitPressed = new UnityEvent();
            if (screen != null) screen.backButton = back;
            selectables.Add(back);
        }

        var list = go.GetComponent<MenuButtonList>();
        if (list == null) list = go.AddComponent<MenuButtonList>();
        list.entries = selectables.Select(s => new MenuButtonList.Entry { selectable = s }).ToArray();

        return screen;
    }

    private static MenuButton AddButtonRow(Transform content, string label, Action onClick,
        List<Selectable> selectables)
    {
        return CreateButton(content, label, onClick, selectables);
    }

    /// <summary>对齐 ModMenu 的行样式：去掉手柄字体缩放组件、改写模板残留的说明文本。</summary>
    private static void CleanRow(Transform choiceRoot, string description)
    {
        foreach (var path in new[] { "Menu Option Label", "Menu Option Text", "Description" })
        {
            var t = choiceRoot.Find(path);
            if (t == null) continue;
            var scale = t.GetComponent<ChangeTextFontScaleOnHandHeld>();
            if (scale != null) { scale.enabled = false; UnityEngine.Object.Destroy(scale); }
        }
        var desc = choiceRoot.Find("Description")?.GetComponent<Text>();
        if (desc != null) desc.text = description;
    }

    private static void AddIntRow(Transform content, string label, Func<int> get, Action<int> set,
        int min, int max, List<Selectable> selectables)
    {
        var go = UnityEngine.Object.Instantiate(_rowTemplate);
        go.name = label;
        go.transform.SetParent(content, false);
        go.SetActive(true);

        var choice = go.transform.Find("ValueChoice")?.GetComponent<MenuOptionHorizontal>();
        if (choice == null)
        {
            _log?.LogWarning($"[NativeSettings] 设置行缺少 MenuOptionHorizontal: {label}");
            return;
        }

        var setting = choice.GetComponent<MenuSetting>();
        if (setting != null) { setting.enabled = false; UnityEngine.Object.Destroy(setting); }

        int lo = Mathf.Max(min, 0);
        int cur = Mathf.Clamp(get(), lo, max);
        var options = new string[max - lo + 1];
        for (int i = 0; i < options.Length; i++) options[i] = (lo + i).ToString();

        choice.optionList = options;
        choice.selectedOptionIndex = cur - lo;
        choice.localizeText = false;
        choice.menuSetting = null;
        choice.applyButton = null;
        choice.refreshListOnChange = null;
        choice.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;

        CleanRow(choice.transform, "左右键调整 / 直接输入数字");
        var labelText = choice.transform.Find("Menu Option Label")?.GetComponent<Text>();
        if (labelText != null) labelText.text = label;
        // 关键：改了 optionList/index 后 native 的 UpdateText 只有 OnEnable 才跑一次，
        // 这里直接写 optionText，否则残留模板原值（如"开启"）。
        if (choice.optionText != null) choice.optionText.text = options[cur - lo];
        var align = choice.optionText != null ? choice.optionText.GetComponent<FixVerticalAlign>() : null;
        if (align != null) align.AlignText();

        var watcher = go.AddComponent<SettingRowWatcher>();
        int baseValue = lo;
        watcher.InitNumeric(choice, idx => { set(baseValue + idx); TuningConfig.SaveSettings(); }, lo, max);
        selectables.Add(choice);
    }

    /// <summary>中文选项列表行：optionList 直接显示可读名称，回调收到选中索引（0..N-1）。</summary>
    private static void AddChoiceRow(Transform content, string label, Func<int> get, Action<int> set,
        string[] options, List<Selectable> selectables)
    {
        var go = UnityEngine.Object.Instantiate(_rowTemplate);
        go.name = label;
        go.transform.SetParent(content, false);
        go.SetActive(true);

        var choice = go.transform.Find("ValueChoice")?.GetComponent<MenuOptionHorizontal>();
        if (choice == null) return;
        var setting = choice.GetComponent<MenuSetting>();
        if (setting != null) { setting.enabled = false; UnityEngine.Object.Destroy(setting); }

        int idx = Mathf.Clamp(get(), 0, options.Length - 1);
        choice.optionList = options;
        choice.selectedOptionIndex = idx;
        choice.localizeText = false;
        choice.menuSetting = null;
        choice.applyButton = null;
        choice.refreshListOnChange = null;
        choice.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;

        CleanRow(choice.transform, "左右键切换");
        var labelText = choice.transform.Find("Menu Option Label")?.GetComponent<Text>();
        if (labelText != null) labelText.text = label;
        if (choice.optionText != null) choice.optionText.text = options[idx];
        var align = choice.optionText != null ? choice.optionText.GetComponent<FixVerticalAlign>() : null;
        if (align != null) align.AlignText();

        var watcher = go.AddComponent<SettingRowWatcher>();
        watcher.Init(choice, v => { set(v); TuningConfig.SaveSettings(); });
        selectables.Add(choice);
    }

    private static void AddToggleRow(Transform content, string label, Func<int> get, Action<int> set,
        List<Selectable> selectables)
    {
        var go = UnityEngine.Object.Instantiate(_rowTemplate);
        go.name = label;
        go.transform.SetParent(content, false);
        go.SetActive(true);

        var choice = go.transform.Find("ValueChoice")?.GetComponent<MenuOptionHorizontal>();
        if (choice == null) return;
        var setting = choice.GetComponent<MenuSetting>();
        if (setting != null) { setting.enabled = false; UnityEngine.Object.Destroy(setting); }

        choice.optionList = new[] { "关", "开" };
        choice.selectedOptionIndex = get() == 1 ? 1 : 0;
        choice.localizeText = false;
        choice.menuSetting = null;
        choice.applyButton = null;
        choice.refreshListOnChange = null;
        choice.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;

        CleanRow(choice.transform, "当前: " + (choice.selectedOptionIndex == 1 ? "开" : "关"));
        var labelText = choice.transform.Find("Menu Option Label")?.GetComponent<Text>();
        if (labelText != null) labelText.text = label;
        if (choice.optionText != null) choice.optionText.text = choice.selectedOptionIndex == 1 ? "开" : "关";
        var align2 = choice.optionText != null ? choice.optionText.GetComponent<FixVerticalAlign>() : null;
        if (align2 != null) align2.AlignText();

        var watcher = go.AddComponent<SettingRowWatcher>();
        watcher.Init(choice, v => { set(v); TuningConfig.SaveSettings(); });
        selectables.Add(choice);
    }

    private static void AddLabelRow(Transform content, string label)
    {
        var go = UnityEngine.Object.Instantiate(_rowTemplate);
        go.name = "Label_" + label;
        go.transform.SetParent(content, false);
        go.SetActive(true);
        var choice = go.transform.Find("ValueChoice");
        if (choice != null) choice.gameObject.SetActive(false);
        var labelText = choice.transform.Find("Menu Option Label")?.GetComponent<Text>();
        if (labelText != null) labelText.text = label;
    }

    private static MenuScreen BuildPage(Page page)
    {
        var sels = new List<Selectable>();
        string title;
        switch (page)
        {
            case Page.Root:
                title = "MegaManX 设置";
                var root = new List<Selectable>();
                // 先占位，BuildScreen 会创建 Content，之后再添加按钮
                var rootScreen = BuildScreen(page, title, root);
                var rootContent = rootScreen.transform.Find("Content/Viewport/ScrollContent");
                AddButtonRow(rootContent, "伤害设置", () => Open(Page.Damage), root);
                AddButtonRow(rootContent, "功能开关", () => Open(Page.Toggle), root);
                // 【v185】能量设置仅在秘籍开启时显示；关闭秘籍则隐藏本项并已回默认。
                if (TuningConfig.Values.energyCheatUnlocked == 1)
                    AddButtonRow(rootContent, "能量设置", () => Open(Page.Energy), root);
                AddButtonRow(rootContent, "升龙设置", () => Open(Page.Uppercut), root);
                AddButtonRow(rootContent, "高速移动", () => Open(Page.HighSpeed), root);
                AddButtonRow(rootContent, "法术免疫怪处理", () => Open(Page.AttackType), root);
                AddButtonRow(rootContent, "键位设置", () => Open(Page.Keybindings), root);
                // 【v205/v1.0.4】整体人物视觉放大倍率（默认100%=原大小，实测约120%合适）；只改外观/炮口特效，不改判定。
                AddIntRow(rootContent, "人物视觉大小(%)",
                    () => Mathf.RoundToInt(TuningConfig.Values.heroVisualScaleMul * 100f),
                    x => TuningConfig.Values.heroVisualScaleMul = x / 100f, 50, 250, root);
                AddLabelRow(rootContent, "仅放大外观与特效，碰撞/判定不变；100%=原大小");
                RefreshEntries(rootScreen, root);
                return rootScreen;

            case Page.Damage:
                title = "伤害设置";
                var dmg = new List<Selectable>();
                var dmgScreen = BuildScreen(page, title, dmg);
                var dc = dmgScreen.transform.Find("Content/Viewport/ScrollContent");
                AddIntRow(dc, "X 普通弹伤害", () => TuningConfig.Values.xBusterNormalDamage, x => TuningConfig.Values.xBusterNormalDamage = x, 0, 999, dmg);
                AddIntRow(dc, "X 一蓄伤害", () => TuningConfig.Values.xCharge1Damage, x => TuningConfig.Values.xCharge1Damage = x, 0, 999, dmg);
                AddIntRow(dc, "X 二蓄伤害(裸X/猎鹰)", () => TuningConfig.Values.xCharge2Damage, x => TuningConfig.Values.xCharge2Damage = x, 0, 999, dmg);
                AddIntRow(dc, "终极甲二蓄伤害", () => TuningConfig.Values.xUltimateCharge2Damage, x => TuningConfig.Values.xUltimateCharge2Damage = x, 0, 999, dmg);
                AddIntRow(dc, "影甲月牙伤害", () => TuningConfig.Values.shadowMoonDamage, x => TuningConfig.Values.shadowMoonDamage = x, 0, 999, dmg);
                AddIntRow(dc, "Zero 光剑伤害", () => TuningConfig.Values.zeroSaberDamage, x => TuningConfig.Values.zeroSaberDamage = x, 0, 999, dmg);
                AddIntRow(dc, "天星击伤害", () => TuningConfig.Values.novaStrikeDamage, x => TuningConfig.Values.novaStrikeDamage = x, 0, 999, dmg);
                AddIntRow(dc, "円光輪每颗伤害", () => TuningConfig.Values.shadowEnkourinDamage, x => TuningConfig.Values.shadowEnkourinDamage = x, 0, 999, dmg);
                AddIntRow(dc, "猎鹰千兆飞矛伤害", () => TuningConfig.Values.falconGigaSpearDamage, x => TuningConfig.Values.falconGigaSpearDamage = x, 0, 999, dmg);
                AddIntRow(dc, "Zero 必杀每发伤害", () => TuningConfig.Values.gigaDamage, x => TuningConfig.Values.gigaDamage = x, 0, 999, dmg);
                AddIntRow(dc, "离子球伤害", () => TuningConfig.Values.plasmaBallDamage, x => TuningConfig.Values.plasmaBallDamage = x, 0, 999, dmg);
                AddIntRow(dc, "飞行盾接触伤害", () => TuningConfig.Values.falconShieldContactDamage, x => TuningConfig.Values.falconShieldContactDamage = x, 0, 999, dmg);
                AddIntRow(dc, "X 最大生命", () => TuningConfig.Values.xMaxHp, x => TuningConfig.Values.xMaxHp = x, 1, 20, dmg);
                AddIntRow(dc, "裸X天星击伤害", () => TuningConfig.Values.bareXNovaDamage, x => TuningConfig.Values.bareXNovaDamage = x, 0, 999, dmg);
                AddIntRow(dc, "终极甲入场爆发伤害", () => TuningConfig.Values.ultimateEntryBurstDamage, x => TuningConfig.Values.ultimateEntryBurstDamage = x, 0, 999, dmg);
                AddIntRow(dc, "幻梦零 绿月牙伤害", () => TuningConfig.Values.genmuWaveDamage, x => TuningConfig.Values.genmuWaveDamage = x, 0, 999, dmg);
                AddIntRow(dc, "幻梦零 空圆斩伤害", () => TuningConfig.Values.genmuCircleWaveDamage, x => TuningConfig.Values.genmuCircleWaveDamage = x, 0, 999, dmg);
                AddIntRow(dc, "幻梦零 全屏剑气伤害", () => TuningConfig.Values.genmuFullscreenDamage, x => TuningConfig.Values.genmuFullscreenDamage = x, 0, 999, dmg);
                AddIntRow(dc, "幻梦零 蓄力剑气伤害", () => TuningConfig.Values.genmuChargedWaveDamage, x => TuningConfig.Values.genmuChargedWaveDamage = x, 0, 999, dmg);
                AddIntRow(dc, "幻梦零 必杀剑气伤害", () => TuningConfig.Values.genmuGigaWaveDamage, x => TuningConfig.Values.genmuGigaWaveDamage = x, 0, 999, dmg);
                AddIntRow(dc, "天照霸 每柱伤害", () => TuningConfig.Values.tenshouhaPillarDamage, x => TuningConfig.Values.tenshouhaPillarDamage = x, 0, 999, dmg);
                AddIntRow(dc, "天照霸 出伤频率(Hz)", () => Mathf.RoundToInt(TuningConfig.Values.tenshouhaPillarHitHz), x => TuningConfig.Values.tenshouhaPillarHitHz = x, 1, 20, dmg);
                AddIntRow(dc, "升龙 火灼烧每跳", () => TuningConfig.Values.uppercutFireDotTickDamage, x => TuningConfig.Values.uppercutFireDotTickDamage = x, 0, 999, dmg);
                AddIntRow(dc, "升龙 电击每跳", () => TuningConfig.Values.uppercutElectricDotTickDamage, x => TuningConfig.Values.uppercutElectricDotTickDamage = x, 0, 999, dmg);
                AddIntRow(dc, "受击伤害缩放(%)", () => Mathf.RoundToInt(TuningConfig.Values.xHurtDamageScale * 100f), x => TuningConfig.Values.xHurtDamageScale = x / 100f, 0, 500, dmg);
                AddIntRow(dc, "円光轮旧倍率(%)", () => Mathf.RoundToInt(TuningConfig.Values.shadowEnkourinDamageMul * 100f), x => TuningConfig.Values.shadowEnkourinDamageMul = x / 100f, 0, 1000, dmg);
                AddIntRow(dc, "千兆飞矛旧倍率(%)", () => Mathf.RoundToInt(TuningConfig.Values.falconGigaSpearDamageMul * 100f), x => TuningConfig.Values.falconGigaSpearDamageMul = x / 100f, 0, 1000, dmg);
                RefreshEntries(dmgScreen, dmg);
                return dmgScreen;

            case Page.Toggle:
                title = "功能开关";
                var tg = new List<Selectable>();
                var tgScreen = BuildScreen(page, title, tg);
                var tc = tgScreen.transform.Find("Content/Viewport/ScrollContent");
                AddToggleRow(tc, "影甲手里剑", () => TuningConfig.Values.shadowShurikenEnabled, x => TuningConfig.Values.shadowShurikenEnabled = x, tg);
                AddToggleRow(tc, "影甲月牙", () => TuningConfig.Values.shadowMoonEnabled, x => TuningConfig.Values.shadowMoonEnabled = x, tg);
                AddToggleRow(tc, "影甲攀墙不下滑", () => TuningConfig.Values.shadowWallClingNoSlide, x => TuningConfig.Values.shadowWallClingNoSlide = x, tg);
                AddToggleRow(tc, "影甲尖刺免疫", () => TuningConfig.Values.shadowSpikeImmunity, x => TuningConfig.Values.shadowSpikeImmunity = x, tg);
                AddToggleRow(tc, "影甲禁空冲", () => TuningConfig.Values.shadowDisableAirDash, x => TuningConfig.Values.shadowDisableAirDash = x, tg);
                AddToggleRow(tc, "换人时停", () => TuningConfig.Values.switchFreezeEnabled, x => TuningConfig.Values.switchFreezeEnabled = x, tg);
                AddToggleRow(tc, "影甲蓄力挥剑", () => TuningConfig.Values.shadowChargeSaber, x => TuningConfig.Values.shadowChargeSaber = x, tg);
                AddToggleRow(tc, "影甲円光輪", () => TuningConfig.Values.shadowEnkourin, x => TuningConfig.Values.shadowEnkourin = x, tg);
                AddToggleRow(tc, "受击伤害同步原作", () => TuningConfig.Values.xHurtDamageSyncNative, x => TuningConfig.Values.xHurtDamageSyncNative = x, tg);
                AddToggleRow(tc, "受击视觉反馈", () => TuningConfig.Values.xHurtVisualEnabled, x => TuningConfig.Values.xHurtVisualEnabled = x, tg);
                AddToggleRow(tc, "受击击退", () => TuningConfig.Values.xHurtKnockbackEnabled, x => TuningConfig.Values.xHurtKnockbackEnabled = x, tg);
                AddToggleRow(tc, "受击顿帧", () => TuningConfig.Values.xHurtFreezeEnabled, x => TuningConfig.Values.xHurtFreezeEnabled = x, tg);
                AddToggleRow(tc, "受击粒子/特效", () => TuningConfig.Values.xHurtParticleEnabled, x => TuningConfig.Values.xHurtParticleEnabled = x, tg);
                AddToggleRow(tc, "受击原生TAKE_HIT", () => TuningConfig.Values.xHurtNativeTakeHit, x => TuningConfig.Values.xHurtNativeTakeHit = x, tg);
                AddToggleRow(tc, "受击震屏", () => TuningConfig.Values.xHurtCameraShake, x => TuningConfig.Values.xHurtCameraShake = x, tg);
                AddToggleRow(tc, "无限蓄力(终极甲)", () => TuningConfig.Values.ultimateInfiniteCharge, x => TuningConfig.Values.ultimateInfiniteCharge = x, tg);
                AddToggleRow(tc, "猎鹰飞行", () => TuningConfig.Values.falconFlightEnabled, x => TuningConfig.Values.falconFlightEnabled = x, tg);
                AddToggleRow(tc, "猎鹰无限飞行", () => TuningConfig.Values.falconFlightUnlimited, x => TuningConfig.Values.falconFlightUnlimited = x, tg);
                AddToggleRow(tc, "猎鹰千兆必杀", () => TuningConfig.Values.falconGigaEnabled, x => TuningConfig.Values.falconGigaEnabled = x, tg);
                AddToggleRow(tc, "飞行盾接触伤害", () => TuningConfig.Values.falconShieldContactDamageEnabled, x => TuningConfig.Values.falconShieldContactDamageEnabled = x, tg);
                AddToggleRow(tc, "天星击", () => TuningConfig.Values.novaStrikeEnabled, x => TuningConfig.Values.novaStrikeEnabled = x, tg);
                AddToggleRow(tc, "升龙斩", () => TuningConfig.Values.uppercutEnabled, x => TuningConfig.Values.uppercutEnabled = x, tg);
                AddToggleRow(tc, "洛克人自带二段跳/攀墙", () => TuningConfig.Values.mmxNativeMovementEnabled, x => TuningConfig.Values.mmxNativeMovementEnabled = x, tg);
                AddToggleRow(tc, "Zero 必杀", () => TuningConfig.Values.zeroGigaEnabled, x => TuningConfig.Values.zeroGigaEnabled = x, tg);
                AddToggleRow(tc, "下劈Pogo", () => TuningConfig.Values.downSlashEnabled, x => TuningConfig.Values.downSlashEnabled = x, tg);
                AddToggleRow(tc, "X8血条", () => TuningConfig.Values.x8HudEnabled, x => TuningConfig.Values.x8HudEnabled = x, tg);
                AddToggleRow(tc, "隐藏原生HUD", () => TuningConfig.Values.x8HudHideNative, x => TuningConfig.Values.x8HudHideNative = x, tg);
                AddToggleRow(tc, "双死切回大黄蜂", () => TuningConfig.Values.deathReturnHornetOnBothDown, x => TuningConfig.Values.deathReturnHornetOnBothDown = x, tg);
                AddToggleRow(tc, "对话自动换回大黄蜂", () => TuningConfig.Values.dialogueAutoRevertHornet, x => TuningConfig.Values.dialogueAutoRevertHornet = x, tg);
                AddToggleRow(tc, "蒸汽只扣血不传送", () => TuningConfig.Values.steamDamageOnlyNoTeleport, x => TuningConfig.Values.steamDamageOnlyNoTeleport = x, tg);
                // 【v210】诊断日志开关：正式包开启后立即把本 Mod 日志写入 BepInEx/LogOutput.log（重启覆盖）。
#if RELEASE
                AddToggleRow(tc, "诊断日志", () => MegaManXPlugin.DiagnosticLogging ? 1 : 0, x => MegaManXPlugin.DiagnosticLogging = x != 0, tg);
#else
                AddToggleRow(tc, "诊断日志(调试版恒开)", () => MegaManXPlugin.DiagnosticLogging ? 1 : 0, x => MegaManXPlugin.DiagnosticLogging = x != 0, tg);
#endif
                if (TuningConfig.Values.energyCheatUnlocked == 1)
                {
                    AddLabelRow(tc, "★ 秘籍已开启");
                    AddToggleRow(tc, "无限能量", () => TuningConfig.Values.energyInfinite, x => TuningConfig.Values.energyInfinite = x, tg);
                }
                RefreshEntries(tgScreen, tg);
                return tgScreen;

            case Page.Energy:
                title = "能量设置";
                var en = new List<Selectable>();
                var enScreen = BuildScreen(page, title, en);
                var ec = enScreen.transform.Find("Content/Viewport/ScrollContent");
                AddIntRow(ec, "能量上限", () => TuningConfig.Values.energyMax, x => TuningConfig.Values.energyMax = x, 1, 999, en);
                AddIntRow(ec, "进游戏默认能量", () => Mathf.RoundToInt(TuningConfig.Values.energyStart), x => TuningConfig.Values.energyStart = x, 0, 999, en);
                AddIntRow(ec, "自然回复门槛", () => Mathf.RoundToInt(TuningConfig.Values.energyRegenCap), x => TuningConfig.Values.energyRegenCap = x, 0, 999, en);
                AddIntRow(ec, "每秒回复", () => Mathf.RoundToInt(TuningConfig.Values.energyRegenPerSec), x => TuningConfig.Values.energyRegenPerSec = x, 0, 99, en);
                AddIntRow(ec, "命中回能(普通)", () => Mathf.RoundToInt(TuningConfig.Values.hitEnergyGain), x => TuningConfig.Values.hitEnergyGain = x, 0, 99, en);
                AddIntRow(ec, "命中回能(终甲)", () => Mathf.RoundToInt(TuningConfig.Values.ultimateHitGain), x => TuningConfig.Values.ultimateHitGain = x, 0, 99, en);
                AddIntRow(ec, "换甲消耗", () => Mathf.RoundToInt(TuningConfig.Values.armorSwitchCost), x => TuningConfig.Values.armorSwitchCost = x, 0, 99, en);
                AddIntRow(ec, "换终甲消耗", () => Mathf.RoundToInt(TuningConfig.Values.ultimateSwitchCost), x => TuningConfig.Values.ultimateSwitchCost = x, 0, 99, en);
                AddIntRow(ec, "换终甲门槛(需>)", () => Mathf.RoundToInt(TuningConfig.Values.ultimateUnlockEnergy), x => TuningConfig.Values.ultimateUnlockEnergy = x, 0, 999, en);
                AddIntRow(ec, "终甲每秒消耗", () => Mathf.RoundToInt(TuningConfig.Values.ultimateDrainPerSec), x => TuningConfig.Values.ultimateDrainPerSec = x, 0, 99, en);
                AddIntRow(ec, "飞行每秒消耗", () => Mathf.RoundToInt(TuningConfig.Values.falconFlightDrainPerSec), x => TuningConfig.Values.falconFlightDrainPerSec = x, 0, 99, en);
                AddIntRow(ec, "飞行盾命中消耗", () => Mathf.RoundToInt(TuningConfig.Values.falconShieldHitCost), x => TuningConfig.Values.falconShieldHitCost = x, 0, 99, en);
                AddIntRow(ec, "猎鹰千兆消耗", () => TuningConfig.Values.falconGigaCost, x => TuningConfig.Values.falconGigaCost = x, 0, 99, en);
                AddIntRow(ec, "忍者千兆消耗", () => TuningConfig.Values.shadowGigaCost, x => TuningConfig.Values.shadowGigaCost = x, 0, 99, en);
                AddIntRow(ec, "Zero特武消耗", () => TuningConfig.Values.zeroSpecialCost, x => TuningConfig.Values.zeroSpecialCost = x, 0, 99, en);
                AddLabelRow(ec, "秘籍: 按 ↑↑↓↓←→←→ 开/关本页显示（关闭即回默认）");
                RefreshEntries(enScreen, en);
                return enScreen;

            case Page.Uppercut:
                title = "升龙设置";
                var uc = new List<Selectable>();
                var ucScreen = BuildScreen(page, title, uc);
                var ucc = ucScreen.transform.Find("Content/Viewport/ScrollContent");
                AddToggleRow(ucc, "升龙斩", () => TuningConfig.Values.uppercutEnabled,
                    x => TuningConfig.Values.uppercutEnabled = x, uc);
                // 【v153】单独选择当前升龙类型：0=绿剑光(原版) / 1=火焰 / 2=电柱。
                // 选定后强制关掉测试用轮换开关，保证每次升龙固定使用所选类型。
                AddChoiceRow(ucc, "当前升龙类型",
                    () => TuningConfig.Values.uppercutElementFx,
                    x =>
                    {
                        TuningConfig.Values.uppercutElementFx = x;
                        TuningConfig.Values.uppercutElementFxCycle = 0;
                    },
                    new[] { "绿剑光(原版)", "火焰升龙", "电柱升龙" }, uc);
                AddLabelRow(ucc, "选择后固定生效，无需重开游戏");
                RefreshEntries(ucScreen, uc);
                return ucScreen;

            case Page.HighSpeed:
                title = "高速移动";
                var hs = new List<Selectable>();
                var hsScreen = BuildScreen(page, title, hs);
                var hc = hsScreen.transform.Find("Content/Viewport/ScrollContent");
                // 【v187】高速移动机制集中页：退出条件 + 原有 tuning 旋钮（默认全不改手感）。
                AddToggleRow(hc, "二段跳后退出高速移动",
                    () => TuningConfig.Values.dashExitOnDoubleJump,
                    x => TuningConfig.Values.dashExitOnDoubleJump = x, hs);
                AddToggleRow(hc, "松开方向键后退出高速移动",
                    () => TuningConfig.Values.dashExitOnDirectionRelease,
                    x => TuningConfig.Values.dashExitOnDirectionRelease = x, hs);
                AddChoiceRow(hc, "空中换向模式",
                    () => TuningConfig.Values.dashJumpSteerMode,
                    x => TuningConfig.Values.dashJumpSteerMode = x,
                    new[] { "X6原版(保持高速)", "丝之歌(降速)" }, hs);
                AddToggleRow(hc, "冲刺残影",
                    () => TuningConfig.Values.dashAfterimageEnabled,
                    x => TuningConfig.Values.dashAfterimageEnabled = x, hs);
                AddChoiceRow(hc, "残影模式",
                    () => TuningConfig.Values.dashGhostMode,
                    x => TuningConfig.Values.dashGhostMode = x,
                    new[] { "原地拖尾+收拢", "子节点跟随平移" }, hs);
                AddToggleRow(hc, "空冲保留上升动能",
                    () => TuningConfig.Values.airDashKeepRiseY,
                    x => TuningConfig.Values.airDashKeepRiseY = x, hs);
                AddToggleRow(hc, "浮空压制高速",
                    () => TuningConfig.Values.floatSlowEnabled,
                    x => TuningConfig.Values.floatSlowEnabled = x, hs);
                AddToggleRow(hc, "风场浮空压制高速",
                    () => TuningConfig.Values.windFloatSlowEnabled,
                    x => TuningConfig.Values.windFloatSlowEnabled = x, hs);
                AddToggleRow(hc, "下坠限速",
                    () => TuningConfig.Values.fallSpeedLimitEnabled,
                    x => TuningConfig.Values.fallSpeedLimitEnabled = x, hs);
                AddIntRow(hc, "下坠速度上限",
                    () => Mathf.RoundToInt(TuningConfig.Values.maxFallSpeed),
                    x => TuningConfig.Values.maxFallSpeed = x, 1, 60, hs);
                AddIntRow(hc, "冲刺速度倍率(%)",
                    () => Mathf.RoundToInt(TuningConfig.Values.dashSpeedMul * 100f),
                    x => TuningConfig.Values.dashSpeedMul = x / 100f, 10, 300, hs);
                AddIntRow(hc, "空冲速度倍率(%)",
                    () => Mathf.RoundToInt(TuningConfig.Values.airDashSpeedMul * 100f),
                    x => TuningConfig.Values.airDashSpeedMul = x / 100f, 10, 300, hs);
                AddLabelRow(hc, "退出条件默认关：保持 X6 原版高速直到落地");
                RefreshEntries(hsScreen, hs);
                return hsScreen;

            case Page.Keybindings:
                title = "键位设置";
                var kb = new List<Selectable>();
                var kbScreen = BuildScreen(page, title, kb);
                var kc = kbScreen.transform.Find("Content/Viewport/ScrollContent");
                _switchKeyButton = AddButtonRow(kc, "", () => BeginCapture(0), kb);
                _revertKeyButton = AddButtonRow(kc, "", () => BeginCapture(1), kb);
                AddButtonRow(kc, "恢复默认键位 (U / F6)", () =>
                {
                    NativeControlsIntegration.ResetKeybindings();
                    RefreshKeyLabels();
                }, kb);
                AddLabelRow(kc, "点击上方条目后按新键绑定；Esc 取消");
                AddLabelRow(kc, "支持键盘/鼠标/手柄按键；攻击/跳跃/移动/冲刺/技能工具走丝之歌原生设置");
                RefreshKeyLabels();
                RefreshEntries(kbScreen, kb);
                return kbScreen;

            default:
                title = "法术免疫怪处理";
                var at = new List<Selectable>();
                var atScreen = BuildScreen(page, title, at);
                var ac = atScreen.transform.Find("Content/Viewport/ScrollContent");
                AddIntRow(ac, "模式(0智能 1强制法术 2旧行为)",
                    () => TuningConfig.Values.attackTypeVsNailImmune,
                    x => TuningConfig.Values.attackTypeVsNailImmune = x, 0, 2, at);
                AddLabelRow(ac, "0智能=只对免疫怪用法术(推荐); 1=全用法术; 2=始终骨钉");
                RefreshEntries(atScreen, at);
                return atScreen;
        }
    }

    private static void RefreshEntries(MenuScreen screen, List<Selectable> selectables)
    {
        var list = screen.GetComponent<MenuButtonList>();
        if (list == null) { _log?.LogWarning($"[NativeSettings] RefreshEntries: {screen.name} 缺少 MenuButtonList"); return; }
        var rowsRoot = screen.transform.Find("Content/Viewport/ScrollContent");
        if (rowsRoot == null) { _log?.LogWarning($"[NativeSettings] RefreshEntries: {screen.name} 缺少 ScrollContent"); return; }

        // 所有行一次排布（不再分页）：ScrollContent 锚点=(0.5,1)、pivot=(0.5,1)，
        // 行居中对齐、从顶部往下按 RowHeight 排列。整列高度交给 ScrollContent.sizeDelta。
        int slot = 0;
        foreach (Transform c in rowsRoot)
        {
            var rt = c as RectTransform;
            if (rt == null) continue;
            // 模板行原本是横向拉伸（anchor 0→1, sizeDelta.x=0），直接改成固定锚点
            // 会把宽度变成 0，整行不可见。先记下实际宽高再写回 sizeDelta。
            float rowW = rt.rect.width > 100f ? rt.rect.width : 1920f;
            float rowH = rt.rect.height > 1f ? rt.rect.height : 90f;
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.sizeDelta = new Vector2(rowW, rowH);
            rt.anchoredPosition = new Vector2(0f, -slot * RowHeight);
            slot++;
        }
        var scr = rowsRoot as RectTransform;
        float contentH = Mathf.Max(766f, slot * RowHeight + 40f);
        if (scr != null) scr.sizeDelta = new Vector2(scr.sizeDelta.x, contentH);

        // 全部行都进导航列表；超出屏幕部分由 MenuScrollWatcher 随选中项自动滚动。
        list.entries = selectables.Where(s => s != null)
            .Select(s => new MenuButtonList.Entry { selectable = s }).ToArray();
        list.SetupActive();
        // ScrollRect 挂在 Content 上，不在 MenuScreen 根节点上。
        var scroll = screen.transform.Find("Content")?.GetComponent<ScrollRect>();
        if (scroll != null) scroll.verticalNormalizedPosition = 1f;  // 打开时滚到顶部
        _log?.LogInfo($"[NativeSettings] page={screen.name} rows={slot} contentH={contentH} viewH={scroll?.viewport.rect.height}");
    }

    // ---------------- 导航 ----------------

    /// <summary>原生没有公开的 GetActiveMenuScreen，反射找当前激活的 MenuScreen。</summary>
    private static MenuScreen FindActiveMenuScreen(UIManager ui)
    {
        try
        {
            foreach (var f in typeof(UIManager).GetFields(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (f.FieldType != typeof(MenuScreen)) continue;
                var s = f.GetValue(ui) as MenuScreen;
                if (s != null && s.gameObject.activeInHierarchy) return s;
            }
        }
        catch { }
        return null;
    }

    private static void Open(Page page)
    {
        CancelCapture();
        var ui = UIManager.instance;
        if (ui == null) return;
        bool fromBase = _stack.Count == 0;
        if (fromBase)
        {
            // 与 ModMenu 一致：记录真正处于激活状态的屏幕，而不是固定 optionsMenuScreen，
            // 否则从暂停菜单等其他入口进来时返回会错位。
            _baseScreen = FindActiveMenuScreen(ui);
            if (_baseScreen == null) _baseScreen = ui.optionsMenuScreen;
            _baseState = ui.menuState;
        }
        MenuScreen from = _stack.Count > 0 && _screens.TryGetValue(_stack.Peek(), out var curScreen)
            ? curScreen : _baseScreen;
        var screen = BuildPage(page);
        _screens[page] = screen;
        _stack.Push(page);
        _transitionBusy++;
        _transitionSince = Time.unscaledTime;
        try { ui.StartCoroutine(Transition(ui, from, screen, fromBase)); }
        catch { _transitionBusy = Mathf.Max(0, _transitionBusy - 1); ReleaseFadeLock(ui); }
    }

    public static void Back()
    {
        CancelCapture();
        // 【v170】返回协程进行中禁止重入；避免连续按返回把父页提前弹空。
        if (_stack.Count == 0 || _transitionBusy > 0) return;
        var ui = UIManager.instance;
        if (ui == null) return;
        var cur = _stack.Pop();
        if (!_screens.TryGetValue(cur, out var from) || from == null)
        {
            _log?.LogWarning($"[NativeSettings] back missing screen page={cur}");
            return;
        }
        _screens.Remove(cur);
        MenuScreen to = _stack.Count > 0 && _screens.TryGetValue(_stack.Peek(), out var parent)
            ? parent : _baseScreen;
        bool toBase = _stack.Count == 0;
        _log?.LogInfo($"[NativeSettings] back from={from.name} to={(to != null ? to.name : "null")} " +
                      $"toBase={toBase} depth={_stack.Count}");
        _transitionBusy++;
        _transitionSince = Time.unscaledTime;
        try { ui.StartCoroutine(TransitionBack(ui, from, to, toBase)); }
        catch { _transitionBusy = Mathf.Max(0, _transitionBusy - 1); ReleaseFadeLock(ui); }
    }

    /// <summary>【v170】异常兜底：释放原生 ShowMenu/HideMenu 留下的 isFadingMenu 与 UI 输入锁。</summary>
    private static void ReleaseFadeLock(UIManager ui)
    {
        try { if (ui != null) ui.isFadingMenu = false; } catch { }
        try
        {
            var f = typeof(UIManager).GetField("ih",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var ih = ui != null && f != null ? f.GetValue(ui) : null;
            var mi = ih != null ? ih.GetType().GetMethod("StartUIInput",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
            mi?.Invoke(ih, null);
        }
        catch { }
    }

    /// <summary>
    /// 【v169】确保设置页真正可见可交互：ShowMenu 的 FadeInCanvasGroup 依赖
    /// menu.ScreenCanvasGroup 引用，若引用丢失/淡入被打断，页面停在 alpha=0
    /// 就表现为「点进去是空的」。此处做幂等兜底。
    /// </summary>
    private static void EnsureVisible(MenuScreen screen)
    {
        if (screen == null) return;
        if (!screen.gameObject.activeInHierarchy) screen.gameObject.SetActive(true);
        var cg = screen.GetComponent<CanvasGroup>();
        if (cg != null)
        {
            cg.alpha = 1f;
            cg.interactable = true;
            cg.blocksRaycasts = true;
        }
        var list = screen.GetComponent<MenuButtonList>();
        if (list != null) list.SetupActive();
    }

    private static IEnumerator Transition(UIManager ui, MenuScreen from, MenuScreen to, bool fromBase)
    {
        try
        {
            ui.isFadingMenu = true;
            // 【v169】不再调用 HideCurrentMenu()：它按 ui.menuState 做 switch 派发，
            // 钟道站等状态（SAVE_PROFILES 等）没有对应 case → menu 为 null →
            // HideMenu(null) 抛 NRE 中断协程，ShowMenu(to) 永远不执行，
            // 新页面停在 BuildScreen 设的 alpha=0 → 整页「点进去是空的」。
            // 直接隐藏已知来源屏幕，与 HideCurrentMenu 对 OPTIONS_MENU 的行为等价。
            MenuScreen hide = from != null && from.gameObject.activeInHierarchy
                ? from : FindActiveMenuScreen(ui);
            if (hide == null && fromBase && ui.optionsMenuScreen != null &&
                ui.optionsMenuScreen.gameObject.activeInHierarchy)
                hide = ui.optionsMenuScreen;
            if (hide != null) yield return ui.HideMenu(hide, true);
            string fromName = from != null ? from.name : "null";
            string toName = to != null ? to.name : "null";
            _log?.LogInfo($"[NativeSettings] transition open from={fromName} to={toName} menuState={ui.menuState}");
            yield return ui.ShowMenu(to);
            EnsureVisible(to);
            var cgDone = to != null ? to.GetComponent<CanvasGroup>() : null;
            var listDone = to != null ? to.GetComponent<MenuButtonList>() : null;
            float alphaDone = cgDone != null ? cgDone.alpha : -1f;
            int rowsDone = listDone != null && listDone.entries != null ? listDone.entries.Length : -1;
            bool activeDone = to != null && to.gameObject.activeInHierarchy;
            _log?.LogInfo($"[NativeSettings] OPEN done page={toName} active={activeDone} alpha={alphaDone} rows={rowsDone}");
        }
        finally
        {
            // 【v209】最后一道保险：协程被未捕获异常打断时也不留 alpha=0 的空白页。
            try { EnsureVisible(to); } catch { }
            ReleaseFadeLock(ui);
            _transitionBusy = Mathf.Max(0, _transitionBusy - 1);
        }
    }

    private static IEnumerator TransitionBack(UIManager ui, MenuScreen from, MenuScreen to, bool toBase)
    {
        try
        {
            ui.isFadingMenu = true;
            if (from != null && from.gameObject.activeInHierarchy)
                yield return ui.HideMenu(from);
            if (from != null) UnityEngine.Object.Destroy(from.gameObject);
            if (to != null)
            {
                // 【v170】父页在打开子页时被 HideMenu 禁用，并非销毁；ShowMenu 会重新淡入。
                // 绝不能在返回过渡期让 Tick 误判栈残留而 Destroy(to)。
                yield return ui.ShowMenu(to);
                EnsureVisible(to);
            }
            else
            {
                _log?.LogWarning("[NativeSettings] back target null, fallback UIGoBack");
                _stack.Clear();
                ui.UIGoBack();
            }
            if (toBase) ui.menuState = _baseState;
            var cgBack = to != null ? to.GetComponent<CanvasGroup>() : null;
            var listBack = to != null ? to.GetComponent<MenuButtonList>() : null;
            _log?.LogInfo($"[NativeSettings] BACK done page={(to != null ? to.name : "null")} " +
                          $"active={(to != null && to.gameObject.activeInHierarchy)} " +
                          $"alpha={(cgBack != null ? cgBack.alpha : -1f)} " +
                          $"rows={(listBack != null && listBack.entries != null ? listBack.entries.Length : -1)}");
        }
        finally
        {
            ReleaseFadeLock(ui);
            _transitionBusy = Mathf.Max(0, _transitionBusy - 1);
        }
    }
}

/// <summary>
/// 滚动跟随：菜单导航用 EventSystem.currentSelectedGameObject 指向当前选中行。
/// 每帧检测选中行是否落在 ScrollRect 可视区内，不在就平滑滚动 ScrollContent 让它进入视野，
/// 这样键盘/手柄能一直选到列表底部（原生 VerticalScrollRectController 的同类机制）。
/// </summary>
public sealed class MenuScrollWatcher : MonoBehaviour
{
    private ScrollRect _scroll;
    private RectTransform _viewport;
    private RectTransform _content;
    private GameObject _lastSelected;
    private const float EdgePadding = 70f;

    public void Init(ScrollRect scroll, RectTransform viewport, RectTransform content)
    {
        _scroll = scroll;
        _viewport = viewport;
        _content = content;
    }

    private void LateUpdate()
    {
        if (_scroll == null || _viewport == null || _content == null) return;
        var es = EventSystem.current;
        if (es == null) return;
        var sel = es.currentSelectedGameObject;
        if (sel == null) return;

        // 只处理本页 ScrollContent 下的选中行。
        var rt = sel.transform as RectTransform;
        if (rt == null || !IsDescendant(rt, _content)) return;

        // 选中的可能是行内的 MenuButton / MenuOptionHorizontal 子节点，
        // 必须用「ScrollContent 的直接子项」算位置，否则所有行都算成第 0 行，永远不滚动。
        var row = rt;
        while (row.parent != null && row.parent != _content) row = row.parent as RectTransform;
        if (row == null || row.parent != _content) return;

        float viewH = Mathf.Max(1f, _viewport.rect.height);
        float maxScroll = Mathf.Max(0f, _content.rect.height - viewH);
        if (maxScroll < 1f)
        {
            if (_scroll.verticalNormalizedPosition != 1f) _scroll.verticalNormalizedPosition = 1f;
            return;
        }

        // 行按 ScrollContent 顶部往下排：anchoredPosition.y = -slot*RowHeight。
        float rowTop = -row.anchoredPosition.y;
        float rowH = Mathf.Max(1f, row.rect.height > 1f ? row.rect.height : 105f);
        // ScrollRect 的 verticalNormalizedPosition：1=顶部，0=底部。
        float cur = (1f - _scroll.verticalNormalizedPosition) * maxScroll;
        float target = cur;
        if (rowTop < cur + EdgePadding)
            target = rowTop - EdgePadding;
        else if (rowTop + rowH > cur + viewH - EdgePadding)
            target = rowTop + rowH - viewH + EdgePadding;

        target = Mathf.Clamp(target, 0f, maxScroll);
        if (Mathf.Abs(target - cur) < 0.5f) return;
        _scroll.verticalNormalizedPosition = 1f - target / maxScroll;
        if (sel != _lastSelected)
            MegaManXPlugin.Log?.LogInfo($"[NativeSettings] scroll row={row.name} top={rowTop:F0} norm={_scroll.verticalNormalizedPosition:F3}");
        _lastSelected = sel;
    }

    private static bool IsDescendant(Transform t, Transform root)
    {
        for (var p = t; p != null; p = p.parent)
            if (p == root) return true;
        return false;
    }
}

/// <summary>
/// 菜单数值行监听：原生 MenuOptionHorizontal 只改 selectedOptionIndex，这里检测变化并回写 tuning.json。
/// 数值行额外支持键盘直接输入数字（0-9 / 小键盘），停手 0.9 秒后提交，避免只能一格一格点。
/// </summary>
public sealed class SettingRowWatcher : MonoBehaviour
{
    private MenuOptionHorizontal _moh;
    private Action<int> _onChanged;
    private int _last;
    private bool _ready;

    private bool _numeric;
    private int _min;
    private int _max;
    private bool _typing;
    private string _typed = "";
    private float _lastDigitTime;

    public void Init(MenuOptionHorizontal moh, Action<int> onChanged)
    {
        _moh = moh;
        _onChanged = onChanged;
        _last = moh != null ? moh.selectedOptionIndex : 0;
        _ready = moh != null;
        _numeric = false;
    }

    public void InitNumeric(MenuOptionHorizontal moh, Action<int> onChanged, int min, int max)
    {
        Init(moh, onChanged);
        _numeric = true;
        _min = min;
        _max = max;
    }

    private void LateUpdate()
    {
        if (!_ready || _moh == null) return;
        if (_numeric) HandleNumericInput();

        int idx = _moh.selectedOptionIndex;
        if (idx == _last) return;
        _last = idx;
        _onChanged?.Invoke(idx);
    }

    private void HandleNumericInput()
    {
        var es = EventSystem.current;
        var sel = es != null ? es.currentSelectedGameObject : null;
        bool selected = sel != null && (sel == gameObject || sel.transform.IsChildOf(transform));
        if (!selected)
        {
            if (_typing) CommitTyped();
            return;
        }

        int digit = -1;
        for (int i = 0; i < 10; i++)
        {
            if (Input.GetKeyDown((KeyCode)((int)KeyCode.Alpha0 + i)) ||
                Input.GetKeyDown((KeyCode)((int)KeyCode.Keypad0 + i)))
            {
                digit = i;
                break;
            }
        }

        if (digit >= 0)
        {
            if (!_typing) { _typed = ""; _typing = true; }
            if (_typed.Length < 3) _typed += digit.ToString();
            _lastDigitTime = Time.realtimeSinceStartup;
            RefreshOptionText();
            return;
        }

        if (Input.GetKeyDown(KeyCode.Backspace) && _typing && _typed.Length > 0)
        {
            _typed = _typed.Substring(0, _typed.Length - 1);
            _lastDigitTime = Time.realtimeSinceStartup;
            RefreshOptionText();
            if (_typed.Length == 0) { _typing = false; RefreshOptionText(); }
            return;
        }

        if (_typing && Time.realtimeSinceStartup - _lastDigitTime > 0.9f)
            CommitTyped();
    }

    private void CommitTyped()
    {
        if (!_typing) return;
        int value = _typed.Length > 0 ? int.Parse(_typed) : _last + _min;
        value = Mathf.Clamp(value, _min, _max);
        _typing = false;
        _moh.selectedOptionIndex = value - _min;
        RefreshOptionText();
    }

    private void RefreshOptionText()
    {
        if (_moh.optionText == null) return;
        _moh.optionText.text = _typing
            ? _typed + "_"
            : (_min + _moh.selectedOptionIndex).ToString();
        var align = _moh.optionText.GetComponent<FixVerticalAlign>();
        if (align != null) align.AlignText();
    }
}

/// <summary>返回键接管：原生 UIGoBack 按 menuState 派发，会让 Options 直接退回主菜单，必须显式接管。</summary>
[HarmonyPatch(typeof(UIManager), "UIGoBack")]
internal static class NativeSettingsBackPatch
{
    private static bool Prefix(ref bool __result)
    {
        if (!NativeSettingsMenu.IsOpen || !NativeSettingsMenu.HasActiveSettingsPage()) return true;
        if (NativeSettingsMenu.IsTransitioning) { __result = true; return false; }
        NativeSettingsMenu.Back();
        __result = true;
        return false;
    }
}

/// <summary>UIManager.Awake 后注入入口；ModMenu 已安装时由 NativeSettingsMenu 自行跳过。</summary>
[HarmonyPatch(typeof(UIManager), "Awake")]
internal static class NativeSettingsAwakePatch
{
    private static void Postfix(UIManager __instance)
    {
        NativeSettingsMenu.Initialize(null);
    }
}

/// <summary>【v186】原生 SetState(PLAYING/INACTIVE/...) 调用 DisableScreens 时，
/// 立即销毁本 mod 自建设置页并清栈：ESC 退出 Options 不经过 UIGoBack。</summary>
[HarmonyPatch(typeof(UIManager), "DisableScreens")]
internal static class NativeSettingsDisableScreensPatch
{
    private static void Postfix()
    {
        NativeSettingsMenu.ForceCloseAll("DisableScreens", releaseInputLock: false);
    }
}

/// <summary>【v186】UIClosePauseMenu 兜底：暂停菜单关闭回游戏时同样清理。</summary>
[HarmonyPatch(typeof(UIManager), "UIClosePauseMenu")]
internal static class NativeSettingsUIClosePatch
{
    private static void Postfix()
    {
        NativeSettingsMenu.ForceCloseAll("UIClosePauseMenu", releaseInputLock: false);
    }
}
