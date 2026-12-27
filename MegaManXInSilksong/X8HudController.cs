using System.Collections.Generic;
using BepInEx.Logging;
using HutongGames.PlayMaker;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// X8 Stage HUD 独立血条（2026-12-07 v3 定稿）。
/// 布局/血格/能量条/图标互斥全部照搬 _diag/x8_hud_compose.html v3：
///  - 主血条 30 格绿色血块，内区 x1..181 y3..12，格间距 2
///  - 副血条 30 格绿色血块，内区 x3..147 y4..12，格间距 1.6
///  - 能量条黄色填充，内区 x1..147 y1..6，满值 100
///  - 前台 X → 主血条 X 图标 + 副血条 Z 图标；前台 Zero 反之
/// 六个部件来自 assets/baked/x8_hud 透明 PNG，嵌入 DLL 读取。
/// </summary>
public sealed class X8HudController : MonoBehaviour
{
    private static X8HudController _instance;
    public static X8HudController Instance => _instance;

    private ManualLogSource _log;
    private Texture2D _main, _indicator, _energy, _sub, _iconX, _iconZ;
    private bool _ready;

    // 【2026-12-07 v4】原生血条"只隐藏渲染、不动血量"：
    // health_display FSM 所在 GameObject + 其下所有 SpriteRenderer/MeshRenderer 关掉。
    // 原生 Gesamt-HUD 的面具排就是这个 FSM 驱动的；关渲染器不影响 playerData.health，
    // 所以伤害照样扣（X8 血条读 HeroSwitchService 槽位），只是不再显示大黄蜂面具掉血动画。
    // 只在 X 接管期间隐藏，交还大黄蜂时恢复。
    private readonly List<GameObject> _nativeHealthRoots = new List<GameObject>();
    // 【2026-12-07 v7 根治】改用小骑士 mod（KnightInSilksong.ToggleKnight）同款方案：
    //   HudCanvas.instance.gameObject.SetActive(false) —— 整个原生 HUD Canvas 一次关掉。
    // IL 实锤（KIS.dll ToggleKnight 0056-0064）：切到小骑士时就是这么做的；切回 00DF SetActive(true)。
    // v6 逐 renderer 压制无效的根因：画面具的 tk2dSprite 由 HudCanvas 统一控制，
    // 血量变动/场景重建会重新启用 renderer，且 12 个 health_display FSM 根下根本没有面具本体。
    // 关整个 Canvas 后读不到原生血条世界坐标 → 先把锚点缓存为归一化坐标（分辨率无关）。
    private GameObject _nativeHudCanvas;
    private bool _nativeHudCanvasHidden;
    private Vector2 _cachedAnchorNorm = new Vector2(-1f, -1f);
    // 保留 renderer 压制作为兜底（万一某场景 HudCanvas.instance 读不到，仍能压一部分）。
    private readonly Dictionary<Renderer, bool> _nativeSaved = new Dictionary<Renderer, bool>();
    private bool _nativeHidden;

    // 【v52】照小骑士 mod 最新提交 a5c7aca（make counters available in knight mode）：
    // 单纯 SetActive(false/true) 会冻结 HudCanvas 上的 Slide Out / Globalise FSM，
    // 切回时 Counters Parent（纹章/丝槽/货币计数器）的 PositionRelativeTo.previousPos
    // 仍是切走前的旧坐标 → 第一帧算出巨大位移 → 显示错乱。
    // 正解：切走前让 FSM 走 "OUT INSTANT" 干净退出；切回时重新加 IN 转换、
    // 发 "IN"、并把 Counters Parent 的相对定位缓存重置为当前位置。
    // 【v53】Counters Parent 必须挂在一个 active 的宿主下继续更新；KIS 挂到它的
    // knight HUD，我们用一个放在屏幕外的独立宿主（绝不 SetActive(false)，否则 FSM 冻结）。
    private GameObject _counterHost;
    private PlayMakerFSM _oriSlideOut;
    private PlayMakerFSM _oriGlobalise;
    private GameObject _oriCountersParent;
    private Transform _oriCountersOldParent;
    private Vector3 _oriCountersOldPos;
    private Vector3 _oriCountersOldLocalPos;
    private bool _oriHudFsmDetached;

    private const int CellCount = 30;

    private static readonly Color Green = new Color(0f, 226f / 255f, 26f / 255f, 1f);
    private static readonly Color Yellow = new Color(1f, 204f / 255f, 0f, 1f);

    // 工作台 v3 定稿坐标（逻辑像素，基于 BASE=3 / 原点 40,40 的布局）
    private struct Layer
    {
        public float X, Y, S;
        public Layer(float x, float y, float s) { X = x; Y = y; S = s; }
    }
    private static readonly Layer LMain = new Layer(68f, 43f, 1f);
    private static readonly Layer LIndicator = new Layer(0f, 39f, 1f);
    private static readonly Layer LEnergy = new Layer(67.33333333333344f, 57.99999999999998f, 1f);
    private static readonly Layer LSub = new Layer(45.99999999999988f, 89.66666666666674f, 1f);
    // X/Z 主副图标各自叠加在同一血条框内，尺寸不同
    private static readonly Layer LIconXMain = new Layer(33.88888888888891f, 41.59259259259257f, 0.9f);
    private static readonly Layer LIconZMain = new Layer(34.6296296296296f, 40.851851851851784f, 0.9f);
    private static readonly Layer LIconXSub = new Layer(19.974358974359035f, 81.15384615384612f, 0.65f);
    private static readonly Layer LIconZSub = new Layer(20.824175824175768f, 80.78754578754577f, 0.65f);

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        _instance = this;
        _main = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.1_main_hp.png");
        _indicator = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.2_indicator.png");
        _energy = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.3_energy.png");
        _sub = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.4_sub_hp.png");
        _iconX = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.5_icon_X.png");
        _iconZ = BakedSpriteSheet.GetEmbeddedTexture(".Assets.x8_hud.6_icon_Z.png");
        _ready = _main != null && _indicator != null && _energy != null
                 && _sub != null && _iconX != null && _iconZ != null;
        _log?.LogInfo($"[X8HUD] initialized={_ready} textures(main={_main?.width ?? 0}x{_main?.height ?? 0})");
    }

    private void Update()
    {
        if (!_ready || TuningConfig.Values.x8HudEnabled == 0) { RestoreNative(); return; }
        // 【2026-12-07 主菜单残留根治】非游玩态（主菜单=1/加载=2）必须恢复原生 HUD 并停用 X8 HUD：
        // 退出存档回主菜单后 Takeover 仍为 true，旧逻辑只看 Takeover → X8 血条继续绘制、
        // HudCanvas 一直被隐藏。现在与所有 mod 输入统一走 MegaManXPlugin.InGameplay()。
        // 【v195】Journal/角色面板/设置页打开时 GameState 仍是游玩态，OnGUI 的 X8 血条
        // 不会跟着菜单暗幕一起变暗（OnGUI 在 Canvas 之后绘制），所以 OnGUI 里直接停画。
        // ★但绝不能在这里调用 RestoreNative()：那会触发 AttachOriHudFsm（Slide Out IN /
        // Globalise on / 480 个 renderer 恢复）把原生血条交还大黄蜂，关面板又 Detach 一次，
        // 反复抖动 FSM 与 HealthSpecialHealIndicator 状态 → 某一格血永久发光。
        // 菜单期间保持接管态 HUD 状态冻结，只停 X8 绘制；回到主菜单/加载态才真正 RestoreNative。
        if (!MegaManXPlugin.InGameplay()) { RestoreNative(); return; }
        if (MegaManXPlugin.MenuBlocksGameplay()) return;
        var visual = HeroVisualController.Instance;
        bool takeover = visual != null && visual.Takeover;
        if (!takeover) { RestoreNative(); return; }

        // 先缓存原生血条锚点（必须在本帧隐藏 HudCanvas 之前读，Canvas 一关 bounds 就失效）。
        // 只在尚未缓存时读一次，缓存为归一化坐标，分辨率变化仍正确。
        if (_cachedAnchorNorm.x < 0f)
        {
            if (_nativeHealthRoots.Count == 0) LocateNativeHealth();
            Vector2 a = NativeHealthCenterOnScreen();
            if (a.x > 0f && Screen.width > 0 && Screen.height > 0)
            {
                _cachedAnchorNorm = new Vector2(a.x / Screen.width, a.y / Screen.height);
                _log?.LogInfo($"[X8HUD] anchor cached (norm={_cachedAnchorNorm.x:0.000},{_cachedAnchorNorm.y:0.000})");
            }
        }
        // 小骑士 mod 同款：整关/整开 HudCanvas；renderer 压制继续兜底。
        if (TuningConfig.Values.x8HudHideNative != 0) HideNative(); else RestoreNative();
    }
    private float _nextLocate;
    private float _nextAnchorLog;

    /// <summary>
    /// 原生面具排的"视觉中心"：取所有 health_display 根节点下渲染器的包围盒，
    /// 用 HUD 相机投影到屏幕像素（左上角原点）。比单个 FSM 根节点坐标可靠。
    /// 读不到返回 (-1,-1)。
    /// </summary>
    private Vector2 NativeHealthCenterOnScreen()
    {
        if (_nativeHealthRoots.Count == 0) return new Vector2(-1f, -1f);
        try
        {
            var gc = GameCameras.instance;
            if (gc == null || gc.hudCamera == null) return new Vector2(-1f, -1f);
            var cam = gc.hudCamera;
            bool has = false;
            Vector3 min = Vector3.zero, max = Vector3.zero;
            for (int r = 0; r < _nativeHealthRoots.Count; r++)
            {
                var root = _nativeHealthRoots[r];
                if (root == null) continue;
                var arr = root.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] == null) continue;
                    var b = arr[i].bounds;
                    if (!has) { min = b.min; max = b.max; has = true; }
                    else { min = Vector3.Min(min, b.min); max = Vector3.Max(max, b.max); }
                }
            }
            Vector3 world = has ? (min + max) * 0.5f : _nativeHealthRoots[0].transform.position;
            Vector3 sp = cam.WorldToScreenPoint(world);
            return new Vector2(sp.x, Screen.height - sp.y);
        }
        catch { return new Vector2(-1f, -1f); }
    }

    private void LocateNativeHealth()
    {
        _nativeHealthRoots.Clear();
        _nativeSavedRootCount = -1;   // 【v161】根节点重建后强制刷新 renderer 缓存
        try
        {
            var fsms = FindObjectsOfType<PlayMakerFSM>(true);
            for (int i = 0; i < fsms.Length; i++)
            {
                // HealthSpecialHealIndicator.Awake 用 FSMUtility.LocateFSM(parent,"health_display")，
                // 即血条 FSM 名就是 health_display。场景里可能有多个克隆，全部收集。
                if (fsms[i] != null && fsms[i].FsmName == "health_display")
                {
                    var go = fsms[i].gameObject;
                    if (go != null && !_nativeHealthRoots.Contains(go)) _nativeHealthRoots.Add(go);
                }
            }
            if (_nativeHealthRoots.Count > 0 && _log != null)
                _log.LogInfo($"[X8HUD] native health roots found: {_nativeHealthRoots.Count}");
        }
        catch { }
    }

    // 【v161 性能根治】接管态每帧 HideNative() 对 12 个原生血条根节点做
    // GetComponentsInChildren<Renderer>(true)，是「换洛克人后整个游戏持续掉帧」的主因。
    // 改为缓存 renderer 列表：每帧仅遍历缓存压 enabled=false，0.5s 低频增量刷新。
    private float _nativeSavedNextRefresh;
    private int _nativeSavedRootCount = -1;

    private void RefreshNativeSaved()
    {
        for (int r = 0; r < _nativeHealthRoots.Count; r++)
        {
            var root = _nativeHealthRoots[r];
            if (root == null) continue;
            var arr = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < arr.Length; i++)
            {
                var rend = arr[i];
                if (rend == null) continue;
                // 【v162 修复】必须记录 renderer 的真实 enabled 原值，绝不能写死 true：
                // 接管期血条 FSM 会把空血格等层设成 false，写死 true 后交还大黄蜂会把这些
                // 本该隐藏的血条层全部打开，造成血条发光/叠加错乱。已缓存条目不覆写原值，
                // 只登记新出现的 renderer（此时它尚未被本帧压制，读到的就是游戏真实状态）。
                if (!_nativeSaved.ContainsKey(rend)) _nativeSaved[rend] = rend.enabled;
            }
        }
        _nativeSavedRootCount = _nativeHealthRoots.Count;
        _nativeSavedNextRefresh = Time.unscaledTime + 0.5f;
    }

    private void HideNative()
    {
        // 【v53 根治】最新版 KIS（a5c7aca 之后）已经不再 SetActive(false) 原生 HudCanvas：
        // 关 Canvas 会冻结 Slide Out / Globalise，FSM 事件全部白做；Counters Parent
        // 被冻在旧坐标，切回时必然错乱。改为保持 Canvas active，只用 FSM 干净滑出 +
        // 把 Counters Parent 移到屏幕外宿主，并保留 renderer 压制隐藏面具。
        if (!_oriHudFsmDetached) DetachOriHudFsm();
        // 首次或根节点数量/有效性变化或每 0.5s 才做组件扫描，平时零扫描。
        bool needRefresh = _nativeSavedRootCount != _nativeHealthRoots.Count
                           || Time.unscaledTime >= _nativeSavedNextRefresh;
        if (!needRefresh)
        {
            for (int r = 0; r < _nativeHealthRoots.Count; r++)
                if (_nativeHealthRoots[r] == null) { needRefresh = true; break; }
        }
        if (needRefresh) RefreshNativeSaved();
        // 【兜底】renderer 压制继续保留：面具/血条本体仍要藏起来（零分配热路径）。
        foreach (var kv in _nativeSaved)
        {
            var rend = kv.Key;
            if (rend != null && rend.enabled) rend.enabled = false;
        }
        // 仅在低频刷新时清理已销毁条目，避免每帧分配 List。
        if (needRefresh)
        {
            System.Collections.Generic.List<Renderer> dead = null;
            foreach (var kv in _nativeSaved)
                if (kv.Key == null) (dead ??= new System.Collections.Generic.List<Renderer>()).Add(kv.Key);
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) _nativeSaved.Remove(dead[i]);
        }
        _nativeHidden = true;
    }

    // 【v195】原生血格的"特殊治疗指示"发光层（HealthSpecialHealIndicator）：
    // 反编译 Assembly-CSharp.decompiled.cs:13604-13745 证实每个血格挂一个，
    // 由私有 isUp + OnUpdateEvent() 决定 meshRenderer.enabled（Warrior/Witch 治疗上限预览）。
    // 接管期我们把它的 renderer 压成 false，但组件内部 isUp 可能仍为 true；
    // 交还时按旧缓存恢复 enabled=true 后，游戏不会再触发 OnUpdateEvent →
    // 那一格（用户截图为左起第 5 格）永久发白光。切换回大黄蜂时强制按当前血量重算。
    private static readonly System.Reflection.FieldInfo _healIndIsUp =
        typeof(HealthSpecialHealIndicator).GetField("isUp",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.FieldInfo _healIndMesh =
        typeof(HealthSpecialHealIndicator).GetField("meshRenderer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.MethodInfo _healIndUpdate =
        typeof(HealthSpecialHealIndicator).GetMethod("OnUpdateEvent",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private void ResetSpecialHealIndicators()
    {
        int total = 0, keptOn = 0;
        for (int r = 0; r < _nativeHealthRoots.Count; r++)
        {
            var root = _nativeHealthRoots[r];
            if (root == null) continue;
            var inds = root.GetComponentsInChildren<HealthSpecialHealIndicator>(true);
            for (int i = 0; i < inds.Length; i++)
            {
                var ind = inds[i];
                if (ind == null) continue;
                total++;
                var mr = _healIndMesh?.GetValue(ind) as MeshRenderer;
                if (mr != null) mr.enabled = false;
                _healIndIsUp?.SetValue(ind, false);
                _healIndUpdate?.Invoke(ind, null);   // ShouldBeUp=true 会自行 enabled=true + 播 upAnim
                if (mr != null && mr.enabled) keptOn++;
            }
        }
        if (total > 0)
            _log?.LogInfo($"[X8HUD] v195 heal indicators reset total={total} keptOn={keptOn}");
    }

    private void RestoreNative()
    {
        // 【v53】HudCanvas 全程 active，无需 SetActive(true)；只需让 Slide Out /
        // Globalise 干净滑入、Counters Parent 挂回原位并复位相对定位。
        bool wasHidden = _nativeHidden;
        _nativeHudCanvasHidden = false;
        if (_oriHudFsmDetached) AttachOriHudFsm();
        int savedOn = 0, savedOff = 0;
        foreach (var kv in _nativeSaved)
        {
            if (kv.Key != null)
            {
                kv.Key.enabled = kv.Value;
                if (kv.Value) savedOn++; else savedOff++;
            }
        }
        _nativeSaved.Clear();
        _nativeSavedRootCount = -1;
        _nativeSavedNextRefresh = 0f;
        // 【v171】菜单/非接管期每帧都会走到这里且缓存本就为空，空恢复不再刷屏淹没存档诊断
        if (savedOn + savedOff > 0)
            _log?.LogInfo($"[X8HUD] v162 restore saved={savedOn + savedOff} on={savedOn} off={savedOff}");
        _nativeHidden = false;
        // 只在真正从接管隐藏态交还时重算特殊治疗指示，避免非接管期每帧扫描。
        if (wasHidden) ResetSpecialHealIndicators();
        // 缓存锚点保留（同一局分辨率不变，下次接管直接用），不清。
    }

    /// <summary>【v52】在 HudCanvas 子树里按 FSM 名找状态机（含 inactive）。</summary>
    private PlayMakerFSM FindHudFsm(string fsmName)
    {
        try
        {
            var hc = HudCanvas.instance;
            if (hc == null || hc.gameObject == null) return null;
            var fsms = hc.gameObject.GetComponentsInChildren<PlayMakerFSM>(true);
            for (int i = 0; i < fsms.Length; i++)
                if (fsms[i] != null && fsms[i].FsmName == fsmName) return fsms[i];
        }
        catch { }
        return null;
    }

    /// <summary>【v52】小骑士 mod FsmUtil.RemoveTransition 的同款实现（项目里没有它的扩展方法）。</summary>
    private static void RemoveHudTransition(PlayMakerFSM fsm, string fromStateName, string onEventName)
    {
        var state = fsm.Fsm.GetState(fromStateName);
        if (state == null) return;
        var old = state.Transitions;
        var kept = new List<FsmTransition>();
        for (int i = 0; i < old.Length; i++)
            if (old[i] != null && old[i].EventName != onEventName) kept.Add(old[i]);
        state.Transitions = kept.ToArray();
    }

    /// <summary>【v52】小骑士 mod FsmUtil.AddTransition 的同款实现。</summary>
    private static void AddHudTransition(PlayMakerFSM fsm, string fromStateName, string onEventName, string toStateName)
    {
        var state = fsm.Fsm.GetState(fromStateName);
        var target = fsm.Fsm.GetState(toStateName);
        if (state == null || target == null) return;
        var old = state.Transitions;
        var next = new FsmTransition[old.Length + 1];
        for (int i = 0; i < old.Length; i++) next[i] = old[i];
        next[old.Length] = new FsmTransition
        {
            ToState = toStateName,
            ToFsmState = target,
            FsmEvent = FsmEvent.GetFsmEvent(onEventName)
        };
        state.Transitions = next;
    }

    /// <summary>【v52】重置 Counters Parent 的 PositionRelativeTo.previousPos，避免切回时算出巨大位移。</summary>
    private void ResetCountersPreviousPos()
    {
        if (_oriCountersParent == null) return;
        try
        {
            var comp = _oriCountersParent.GetComponent("PositionRelativeTo");
            if (comp == null) return;
            var f = comp.GetType().GetField("previousPos",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic);
            if (f != null) f.SetValue(comp, _oriCountersParent.transform.position);
        }
        catch { }
    }

    /// <summary>【v52】小骑士 mod DisableOriHud：OUT INSTANT + 关 Globalise + 复位计数器定位。</summary>
    private void DetachOriHudFsm()
    {
        try
        {
            _oriSlideOut = FindHudFsm("Slide Out");
            _oriGlobalise = FindHudFsm("Globalise");
            if (_oriSlideOut != null)
            {
                var cv = _oriSlideOut.FsmVariables.FindFsmGameObject("Counters Parent");
                _oriCountersParent = cv != null ? cv.Value : null;
                if (_oriCountersParent != null)
                {
                    _oriCountersOldParent = _oriCountersParent.transform.parent;
                    _oriCountersOldPos = _oriCountersParent.transform.position;
                    _oriCountersOldLocalPos = _oriCountersParent.transform.localPosition;
                    // KIS 把 Counters Parent 挂到活跃的 knight HUD 让它继续更新；
                    // 我们挂到屏幕外的 active 宿主，效果相同但不会在接管期显示纹章/丝槽。
                    if (_counterHost == null)
                    {
                        _counterHost = new GameObject("MMX_HUD_CounterHost");
                        UnityEngine.Object.DontDestroyOnLoad(_counterHost);
                    }
                    _counterHost.transform.position = new Vector3(0f, -500f, 0f);
                    _oriCountersParent.transform.SetParent(_counterHost.transform, false);
                    _oriCountersParent.transform.position = new Vector3(0f, -500f, 0f);
                }
                RemoveHudTransition(_oriSlideOut, "Out", "IN");
                _oriSlideOut.SendEvent("OUT INSTANT");
                // KIS 对应 HudCanvas.transform.SetScale2D(Vector2.one)
                if (_oriSlideOut.gameObject != null)
                    _oriSlideOut.gameObject.transform.localScale = Vector3.one;
            }
            if (_oriGlobalise != null) _oriGlobalise.enabled = false;
            ResetCountersPreviousPos();
            _log?.LogInfo($"[X8HUD] v52 detach FSM: slide={_oriSlideOut != null} globalise={_oriGlobalise != null} counters={(_oriCountersParent != null ? _oriCountersParent.name : "<null>")}");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[X8HUD] v52 detach FSM failed: {e.Message}");
        }
        _oriHudFsmDetached = true;   // 无论成败只做一次，避免每帧刷日志/重复改 FSM
    }

    /// <summary>【v52】小骑士 mod EnableOriHud：Globalise 开 + 重新加 IN 转换 + 发 IN。</summary>
    private void AttachOriHudFsm()
    {
        try
        {
            if (_oriGlobalise != null) _oriGlobalise.enabled = true;
            if (_oriCountersParent != null)
            {
                _oriCountersParent.transform.SetParent(_oriCountersOldParent, false);
                _oriCountersParent.transform.localPosition = _oriCountersOldLocalPos;
                _oriCountersParent.transform.position = _oriCountersOldPos;
            }
            ResetCountersPreviousPos();
            if (_oriSlideOut != null)
            {
                AddHudTransition(_oriSlideOut, "Out", "IN", "In Wait");
                _oriSlideOut.SendEvent("IN");
            }
            _log?.LogInfo("[X8HUD] v52 attach FSM: Globalise on + Slide Out IN + counters previousPos reset");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[X8HUD] v52 attach FSM failed: {e.Message}");
        }
        _oriHudFsmDetached = false;
        _oriSlideOut = null;
        _oriGlobalise = null;
        _oriCountersParent = null;
    }

    private void OnDisable() => RestoreNative();

    private void OnGUI()
    {
        if (!_ready || TuningConfig.Values.x8HudEnabled == 0) return;
        if (!MegaManXPlugin.InGameplay()) return;   // 主菜单/加载期不画 X8 血条
        if (MegaManXPlugin.MenuBlocksGameplay()) return;   // v194：人物面板/设置/Journal 打开时不画
        var visual = HeroVisualController.Instance;
        if (visual == null || !visual.Takeover) return;

        var st = TuningConfig.Values;
        // 【对齐小骑士血条 mod（Silksong_HealthBar.dll）】它自建 CanvasScaler：
        // ScaleWithScreenSize + referenceResolution(1920,1080)，默认 matchWidthOrHeight=0.5，
        // 即缩放 = sqrt(W/1920 * H/1080)。这里在 OnGUI 里用同款几何平均，
        // 并已把 x8HudScale 从 1.5 重标定为 1.2617，使当前 3440x1369 下视觉大小不变。
        float screenScale = Mathf.Clamp(
            Mathf.Sqrt((Screen.width / 1920f) * (Screen.height / 1080f)), 0.75f, 2f);
        float s = Mathf.Max(0.5f, st.x8HudScale * screenScale);

        // 【v5 动态锚定】直接把主绿条的视觉中心对齐到原生面具排中心，
        // 不再使用硬编码 offset（超宽屏 3440x1369 时旧 offsetY=-104 把绿条算到 y=-44，
        // 整套 HUD 跑到屏幕外）。读不到原生中心时退回实机截图量出的归一化位置。
        // 【v7】优先用缓存的归一化锚点（HudCanvas 已关，实时读不到 bounds）；
        // 尚未缓存时（如首帧）才实时读一次。
        Vector2 anchor;
        bool dynamicAnchor = _cachedAnchorNorm.x > 0f;
        if (dynamicAnchor)
            anchor = new Vector2(_cachedAnchorNorm.x * Screen.width, _cachedAnchorNorm.y * Screen.height);
        else
        {
            anchor = NativeHealthCenterOnScreen();
            dynamicAnchor = anchor.x > 0f && anchor.y > 0f && anchor.x < Screen.width && anchor.y < Screen.height;
            if (!dynamicAnchor)
                anchor = new Vector2(Screen.width * 0.492f, Screen.height * 0.106f);
        }
        float greenCenterLocalX = LMain.X + 1f + 181f * 0.5f;
        float greenCenterLocalY = LMain.Y + 3f + 10f * 0.5f;
        // 【2026-12-07 用户实测】血条位置整体再往左移一点：屏幕像素 X 微调。
        float ox = anchor.x - greenCenterLocalX * s + st.x8HudAnchorShiftX;
        float oy = anchor.y - greenCenterLocalY * s;
        // 屏幕边界钳制：整套 HUD 不许被裁到屏幕外。
        float hudW = Mathf.Max(LMain.X + (_main != null ? _main.width : 0f),
                               LIndicator.X + (_indicator != null ? _indicator.width : 0f)) * s;
        float hudH = Mathf.Max(LSub.Y + (_sub != null ? _sub.height : 0f),
                               LIndicator.Y + (_indicator != null ? _indicator.height : 0f)) * s;
        ox = Mathf.Clamp(ox, 0f, Mathf.Max(0f, Screen.width - hudW));
        oy = Mathf.Clamp(oy, 0f, Mathf.Max(0f, Screen.height - hudH));

        if (_log != null && Time.unscaledTime >= _nextAnchorLog)
        {
            _nextAnchorLog = Time.unscaledTime + 5f;
            _log.LogInfo($"[X8HUD][ANCHOR] screen={Screen.width}x{Screen.height} ss={screenScale:0.000} s={s:0.000} " +
                $"anchor=({anchor.x:0.0},{anchor.y:0.0}) dynamic={dynamicAnchor} " +
                $"greenTopLeft=({ox + (LMain.X + 1f) * s:0.0},{oy + (LMain.Y + 3f) * s:0.0}) " +
                $"offset=({ox:0.0},{oy:0.0}) hide={_nativeHidden}");
        }

        GUI.depth = -1000;

        // 顺序与工作台一致：主血条 → 指示器 → 能量条 → 副血条 → 图标
        DrawLayer(_main, LMain, ox, oy, s);
        DrawLayer(_indicator, LIndicator, ox, oy, s);
        DrawLayer(_energy, LEnergy, ox, oy, s);
        DrawLayer(_sub, LSub, ox, oy, s);

        var sw = HeroSwitchService.Instance;
        CharacterId active = sw.ActiveCharacter;
        CharacterId other = active == CharacterId.X ? CharacterId.Zero : CharacterId.X;
        // 【2026-12-07】血条上限用洛克人独立 xMaxHp=30（30格 ↔ 30血一一对应）。
        // 旧代码用宿主 playerData.maxHealth=7 → 7血映射到30格，一次掉4格还7次就空。
        int maxHp = HeroSwitchService.MaxHp;
        int hpMain = Mathf.Clamp(sw.GetHp(active), 0, maxHp);
        int hpSub = Mathf.Clamp(sw.GetHp(other), 0, maxHp);
        int cellsMain = Mathf.RoundToInt(CellCount * (float)hpMain / maxHp);
        int cellsSub = Mathf.RoundToInt(CellCount * (float)hpSub / maxHp);

        DrawCells(ox, oy, s, LMain, 1f, 3f, 181f, 10f, 2f, cellsMain, Green);
        DrawCells(ox, oy, s, LSub, 3f, 4f, 145f, 9f, 1.6f, cellsSub, Green);

        // 【v58】能量条：显示能量系统当前值 / 上限（满格=100）。
        float energy = Mathf.Clamp01((float)EnergySystem.Current / (float)Mathf.Max(1, EnergySystem.Max));
        FillRect(ox, oy, s, LEnergy, 1f, 1f, 147f * energy, 6f, Yellow);

        // 前台 X → 主 X / 副 Z；前台 Zero → 主 Z / 副 X
        if (active == CharacterId.X)
        {
            DrawLayer(_iconX, LIconXMain, ox, oy, s);
            DrawLayer(_iconZ, LIconZSub, ox, oy, s);
        }
        else
        {
            DrawLayer(_iconZ, LIconZMain, ox, oy, s);
            DrawLayer(_iconX, LIconXSub, ox, oy, s);
        }
    }

    private static void DrawLayer(Texture2D tex, Layer l, float ox, float oy, float s, float alpha = 1f)
    {
        if (tex == null) return;
        Color old = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, alpha);
        GUI.DrawTexture(new Rect(ox + l.X * s, oy + l.Y * s, tex.width * l.S * s, tex.height * l.S * s),
                        tex, ScaleMode.StretchToFill, true);
        GUI.color = old;
    }

    private static void DrawCells(float ox, float oy, float s, Layer l,
                                  float innerX, float innerY, float innerW, float innerH, float gap,
                                  int filled, Color color)
    {
        float cellW = (innerW - (CellCount - 1) * gap) / CellCount;
        for (int i = 0; i < filled && i < CellCount; i++)
        {
            float rx = innerX + i * (cellW + gap);
            FillRect(ox, oy, s, l, rx, innerY, cellW, innerH, color);
        }
    }

    private static void FillRect(float ox, float oy, float s, Layer l,
                                 float x, float y, float w, float h, Color color)
    {
        if (w <= 0f || h <= 0f) return;
        Color old = GUI.color;
        GUI.color = color;
        GUI.DrawTexture(new Rect(ox + (l.X + x * l.S) * s, oy + (l.Y + y * l.S) * s,
                                 w * l.S * s, h * l.S * s),
                        Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
        GUI.color = old;
    }
}
