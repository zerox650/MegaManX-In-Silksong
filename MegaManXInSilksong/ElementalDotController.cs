using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v125/v126】属性升龙的元素持续伤害（DoT）——燧石板(火) / 伏特丝(电) 效果移植。
///
/// 【设计目标：可移植】
/// 不依赖丝之歌特有的 NailImbuement / PoisonDamageTicks / ZapDamageTicks 字段，
/// 全部效果由本 mod 自己在 C# 层实现：命中时登记目标，按 tick 定时扣血，
/// 目标死亡/销毁自动清理。底层扣血只走两代都有的通用接口
/// （HealthManager + HitTaker.Hit，经 DamageService.DotTick），
/// 因此移植到空洞骑士（同样有 HealthManager/HitTaker）时只需改本文件的反射容错，
/// 逻辑与数值全部可复用。
///
/// 【v126 调整（用户拍板）】
/// · Zero 不加命中伤害倍率——属性效果全部由 DoT 承担。
/// · 灼烧/电击：伤害更高、tick 间隔更短、总时长更短（数值走 TuningConfig 旋钮）。
///
/// 【v129 视觉：复用丝之歌原生灼烧/电击特效】
/// · 用户要求"直接复用丝之歌的灼烧和电击特效，效果最接近原生"。
/// · 运行时反射读取原生 DamageTag 资产里的 tagLoopEffect / startEffect prefab，
///   用对象池 ObjectPoolExtensions.Spawn 附着到敌人身上（粒子/FSM 才会真正播放）。
///   火=HeroNailImbuement.nailConfigs[Fire].DamageTag；电=SpecialDamageType.Lightning 的 DamageTag。
/// · 只借特效，不挂原生 DamageTag——伤害仍由本 mod 自管的固定值(火12/电12)结算，避免 native 二次扣血。
/// · 找不到原生 prefab 时回退到 v126 程序化发光 sprite（保证不报错、移植 HK 仍可用）。
///
/// 【去重/重置】同一敌人被同元素再次命中会重置该元素的 tick 计数（燧石板"重新点燃重置持续时间"语义）。
/// 火/电两种 DoT 在同一目标上各自独立并存。
/// </summary>
[DefaultExecutionOrder(10008)]
public sealed class ElementalDotController : MonoBehaviour
{
    public static ElementalDotController Instance { get; private set; }

    private ManualLogSource _log;

    private enum Element { Fire = 1, Electric = 2 }

    private sealed class DotState
    {
        public GameObject Target;
        public HealthManager Hm;
        public Element Element;
        public int TicksLeft;
        public int TickDamage;
        public float Interval;
        public float Timer;
        // 【v126/v129 视觉】
        public GameObject FxObj;
        public GameObject StartFxObj;      // 【v133】起始特效也纳入生命周期，避免残留
        public float StartFxTimer;         // 【v133】起始特效最大存活时间
        // 【v139】循环特效独立生命周期：与 DoT tick 解耦，活满原生时长后再回收，
        // 不再被 tick 数绑死（火 1.5s / 电 0.6s）。
        public float FxTimer;
        public SpriteRenderer FxRenderer;   // 仅程序化回退用
        public bool UsesNativeFx;           // true=原生 DamageTag 特效，false=程序化 sprite
        public float Pulse;        // 每 tick 置 1，随后衰减，用于闪烁/放大
        public float Clock;        // 持续动画相位
    }

    // key = (target instanceID, element) —— 火/电各自独立；同元素重复命中会重置。
    private readonly Dictionary<long, DotState> _dots = new Dictionary<long, DotState>();

    // 程序化 sprite 缓存（回退用，只生成一次，全部目标共用）
    private static Sprite _fireSprite;
    private static Sprite _elecSprite;

    // 【v136】v135 用错 prefab 根因：Pt Burn Up / Pt Sparks 是 NailImbuementConfig.StartHitEffect
    // （EnemyHitEffectsProfile）里的「击打瞬间火星子粒子」，一闪而过、又被遮住 → 用户"完全看不到效果"。
    // 真正的持续燃烧 loop 是 DamageTag.tagLoopEffect 那一套 *_effect_generic_loop_lerp：
    //   火=Flame_effect_generic_loop_lerp (globalpoolprefabs_assets_all.bundle)
    //   电=Zap_effect_generic_loop_lerp   (localpoolprefabs_assets_shared.bundle, 用户确认显示正常)
    //   毒=Poison_effect_generic_loop_lerp
    // 三者组件脚本 path_id 完全一致 = 同一套同源特效，所以火用 Flame 版必然与电一样可见。
    // v134 用 Poison 版(毒焰)、v135 用 Pt Burn(击打火星) 都是错案，本版回到对等的 Flame loop。
    private static readonly string[] FIRE_LOOP_NAMES = { "Flame_effect_generic_loop_lerp", "Dust Fire Loop Effect", "Flint Effects" };
    private static readonly string[] FIRE_START_NAMES = { "Flintstone Enemy Ignite", "Flame_effect_hit", "Flint Effect Pt1", "Flint Effect Pt2" };
    // 电：Zap_effect_generic_loop_lerp 等在 localpoolprefabs_assets_shared.bundle（对象池 prefab）。
    private static readonly string[] ELEC_LOOP_NAMES = { "Zap_effect_generic_loop_lerp", "Zap Loop", "Zap Effect Needle", "zap particle" };
    private static readonly string[] ELEC_START_NAMES = { "Zap Damage", "Zap Effect Activator" };

    // 原生特效 prefab 缓存（第一次命中时延迟加载）
    private static GameObject _nativeFireLoop;
    private static GameObject _nativeFireStart;
    private static GameObject _nativeElecLoop;
    private static GameObject _nativeElecStart;
    private static bool _nativeFireResolved;
    private static bool _imbuementFireResolved;   // 【v133】已从 HeroNailImbuement 的 Fire DamageTag 取到真实 prefab
    private static bool _nativeElecResolved;
    private static float _nativeLastTryTime = -999f;
    private static bool _nativeDumpDone;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        EnsureSprites();
        // 原生特效改到第一次命中(Apply)时延迟加载：此时特效 prefab 才进内存。
        _log?.LogInfo("[ELEMdot] ElementalDotController initialized (v131, load native fx by prefab name on first hit)");
    }

    /// <summary>
    /// 【v131 重写】按 prefab 名字加载丝之歌原生特效。
    /// 路线：①从内存已加载 GameObject 按名字精确匹配（Dust Fire Loop Effect 等已在内存）；
    ///       ②用 Addressables 按 key 加载（Zap_effect_generic_loop_lerp 等在对象池 bundle）。
    /// 不再依赖"装备了工具才有的 DamageTag 字段"——那是 v129/v130 全空的根因。
    /// </summary>
    private void TryLoadNativeFx()
    {
        if (_nativeFireResolved && _nativeElecResolved) return;
        if (Time.realtimeSinceStartup - _nativeLastTryTime < 0.4f) return;
        _nativeLastTryTime = Time.realtimeSinceStartup;
        try
        {
            if (!_nativeDumpDone) { DumpFxNames(); _nativeDumpDone = true; }

            if (!_nativeFireResolved)
            {
                // 【v133】优先从 HeroNailImbuement 的 Fire DamageTag 取真实特效，
                // vs129/v130 失败是因为只看了装备状态；这里直接读序列化 nailConfigs 数组。
                TryResolveFireFxFromImbuement();
                if (!_nativeFireResolved)
                {
                    _nativeFireLoop = FindFxByNames(FIRE_LOOP_NAMES, "FIRE-loop");
                    _nativeFireStart = FindFxByNames(FIRE_START_NAMES, "FIRE-start");
                    if (_nativeFireLoop != null)
                    {
                        _log?.LogInfo($"[ELEMdot] native FIRE fx: loop={_nativeFireLoop.name} start={( _nativeFireStart ? _nativeFireStart.name : "none" )}");
                        _nativeFireResolved = true;
                    }
                    // 没找到不设 resolved，下次命中继续（资产可能刚加载进来）
                }
            }

            if (!_nativeElecResolved)
            {
                _nativeElecLoop = FindFxByNames(ELEC_LOOP_NAMES, "ELEC-loop");
                _nativeElecStart = FindFxByNames(ELEC_START_NAMES, "ELEC-start");
                if (_nativeElecLoop != null)
                {
                    _log?.LogInfo($"[ELEMdot] native ELEC fx: loop={_nativeElecLoop.name} start={( _nativeElecStart ? _nativeElecStart.name : "none" )}");
                    _nativeElecResolved = true;
                }
            }
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[ELEMdot] TryLoadNativeFx failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【v133】从 HeroNailImbuement.nailConfigs[(int)NailElements.Fire].DamageTag 读真实特效。
    /// 这是大黄蜂火刀实际用的 DamageTag，startEffect/tagLoopEffect 就是我们要复用的原生视觉。
    /// v129/v130 失败是因为只看装备状态；这里直接读序列化字段，不依赖是否装备工具。
    /// </summary>
    private bool TryResolveFireFxFromImbuement()
    {
        if (_imbuementFireResolved) return _nativeFireLoop != null;
        try
        {
            var hero = HeroController.instance;
            if (hero == null) return false;
            Component imbuement = null;
            var t = System.Type.GetType("HeroNailImbuement, Assembly-CSharp");
            if (t != null) imbuement = hero.GetComponent(t);
            if (imbuement == null) return false;

            const System.Reflection.BindingFlags bf =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance;

            var configsField = imbuement.GetType().GetField("nailConfigs", bf);
            var configs = configsField != null ? configsField.GetValue(imbuement) as System.Array : null;
            if (configs == null || configs.Length < 2) return false;   // Fire = 1

            var fireCfg = configs.GetValue(1);
            if (fireCfg == null) return false;
            var dtField = fireCfg.GetType().GetField("DamageTag", bf);
            var damageTag = dtField != null ? dtField.GetValue(fireCfg) : null;
            if (damageTag == null) return false;

            var start = GetFxField(damageTag, "startEffect", bf);
            var loop = GetFxField(damageTag, "tagLoopEffect", bf);
            object hits = null;
            var hitsField = fireCfg.GetType().GetField("HitsToTag", bf);
            if (hitsField != null) hits = hitsField.GetValue(fireCfg);

            _log?.LogInfo($"[ELEMdot] imbuement FIRE tag={damageTag.GetType().Name} " +
                          $"start={( start ? start.name : "none" )} loop={( loop ? loop.name : "none" )} hitsToTag={hits}");

            // 【v135】imbuement 的 Fire DamageTag 可能指向毒 tag（Venom Nail 复用），
            // 毒焰绝不能当火刀灼烧——命中毒名就放弃这条路，回退到白名单找真火焰粒子。
            if (IsPoisonFx(loop ? loop.name : "") || IsPoisonFx(start ? start.name : ""))
            {
                _log?.LogInfo($"[ELEMdot] imbuement FIRE tag is poison fx, reject (loop={(loop ? loop.name : "none")} start={(start ? start.name : "none")})");
                _imbuementFireResolved = true;
                return false;
            }
            if (loop != null)
            {
                _nativeFireLoop = loop;
                _nativeFireStart = start;
                _nativeFireResolved = true;
                _imbuementFireResolved = true;
                return true;
            }
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[ELEMdot] read imbuement fire fx failed: {e.Message}");
        }
        return false;
    }

    /// <summary>按候选名找原生特效 prefab：先查内存已加载对象，再用 Addressables 按 key 加载。</summary>
    private GameObject FindFxByNames(string[] names, string tag)
    {
        // 【v135】火刀用的是真火焰粒子，不是毒 tag；FIRE/ELEC 一律排除毒名特效。
        bool skipPoison = true;
        // ①内存已加载对象（Resources.FindObjectsOfTypeAll 包含未实例化的 prefab/asset）
        var all = Resources.FindObjectsOfTypeAll<GameObject>();
        for (int n = 0; n < names.Length; n++)
        {
            if (skipPoison && IsPoisonFx(names[n])) continue;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].name == names[n])
                {
                    _log?.LogInfo($"[ELEMdot] {tag} found in memory: {names[n]}");
                    return all[i];
                }
            }
        }
        // ②Addressables 按 key 加载（同步等待，仅第一次命中发生）
        for (int n = 0; n < names.Length; n++)
        {
            if (skipPoison && IsPoisonFx(names[n])) continue;
            var go = LoadFxByAddressable(names[n]);
            if (go != null)
            {
                _log?.LogInfo($"[ELEMdot] {tag} loaded via Addressables: {names[n]}");
                return go;
            }
        }
        _log?.LogWarning($"[ELEMdot] {tag} none of [{string.Join(", ", names)}] available");
        return null;
    }

    /// <summary>毒类特效名识别：【v135】火/电一律排除毒特效（v134 误把毒焰当火已修正）。</summary>
    private static bool IsPoisonFx(string name)
    {
        return !string.IsNullOrEmpty(name)
            && (name.IndexOf("poison", System.StringComparison.OrdinalIgnoreCase) >= 0
             || name.IndexOf("toxic", System.StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>反射调用 Addressables.LoadAssetAsync&lt;GameObject&gt;(key).WaitForCompletion()。</summary>
    private GameObject LoadFxByAddressable(string key)
    {
        try
        {
            var addrType = System.Type.GetType("UnityEngine.AddressableAssets.Addressables, Unity.Addressables");
            if (addrType == null) return null;
            var methods = addrType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            System.Reflection.MethodInfo generic = null;
            foreach (var m in methods)
            {
                if (m.Name != "LoadAssetAsync" || !m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(object)) { generic = m; break; }
            }
            if (generic == null) return null;
            var mi = generic.MakeGenericMethod(typeof(GameObject));
            object handle = mi.Invoke(null, new object[] { key });
            if (handle == null) return null;
            var ht = handle.GetType();
            var wfc = ht.GetMethod("WaitForCompletion");
            if (wfc != null) wfc.Invoke(handle, null);   // AsyncOperationHandle 是 struct，invoke 会原地更新
            var statusProp = ht.GetProperty("Status");
            object status = statusProp != null ? statusProp.GetValue(handle, null) : null;
            var resultProp = ht.GetProperty("Result");
            var go = resultProp != null ? resultProp.GetValue(handle, null) as GameObject : null;
            if (go == null) _log?.LogDebug($"[ELEMdot] Addressables key '{key}' status={status} result=null");
            return go;
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[ELEMdot] Addressables key '{key}' failed: {e.Message}");
            return null;
        }
    }

    /// <summary>一次性 dump：列出内存里名字含特效关键词的 GameObject，便于核对真实 prefab 名。</summary>
    private void DumpFxNames()
    {
        var all = Resources.FindObjectsOfTypeAll<GameObject>();
        int count = 0;
        string[] keys = { "fire", "flint", "coal", "burn", "ignite", "zap", "volt", "lightning", "spark", "imbu", "flame" };
        foreach (var go in all)
        {
            if (go == null) continue;
            string nm = go.name;
            bool hit = false;
            for (int k = 0; k < keys.Length; k++)
                if (nm.IndexOf(keys[k], System.StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
            if (!hit) continue;
            count++;
            if (count <= 60) _log?.LogInfo($"[ELEMdot][dump] GO '{nm}' active={go.activeInHierarchy}");
        }
        _log?.LogInfo($"[ELEMdot][dump] fx-named GameObject total={count} (of {all.Length} loaded)");
    }

    private static GameObject GetFxField(object tag, string fieldName, System.Reflection.BindingFlags bf)
    {
        var f = tag.GetType().GetField(fieldName, bf);
        return f != null ? f.GetValue(tag) as GameObject : null;
    }

    /// <summary>
    /// 升龙命中敌人后调用：按 fxMode 给目标挂对应 DoT。
    /// fxMode: 1=火(灼烧) 2=电(电击)；0=原版绿剑光不挂 DoT。
    /// </summary>
    public void Apply(GameObject target, int fxMode)
    {
        if (target == null || (fxMode != 1 && fxMode != 2)) return;
        var cfg = TuningConfig.Values;
        bool isFire = fxMode == 1;
        if (isFire && cfg.uppercutFireDotEnabled == 0) return;
        if (!isFire && cfg.uppercutElectricDotEnabled == 0) return;

        var hm = target.GetComponent<HealthManager>();
        if (hm == null) return;   // 只打真敌人，器物/机关不挂 DoT

        // 【v130】命中时（场景/角色资产已进内存）才尝试加载原生特效，修复启动期加载必然失败的问题。
        TryLoadNativeFx();

        int ticks = isFire ? cfg.uppercutFireDotTicks : cfg.uppercutElectricDotTicks;
        if (ticks <= 0) return;
        int tickDamage = ComputeTickDamage(isFire, cfg);
        float interval = isFire ? cfg.uppercutFireDotInterval : cfg.uppercutElectricDotInterval;
        if (interval < 0.05f) interval = 0.05f;

        Element elem = isFire ? Element.Fire : Element.Electric;
        long key = MakeKey(target.GetInstanceID(), elem);
        if (_dots.TryGetValue(key, out var exist))
        {
            // 重新点燃：重置 tick 数与计时（燧石板语义）。伤害/间隔按当前配置刷新。
            exist.TicksLeft = ticks;
            exist.TickDamage = tickDamage;
            exist.Interval = interval;
            exist.Timer = 0f;
            exist.Pulse = 1f;
            // 【v139】重新命中=重新点燃：重建循环特效，让火焰/电击从头播放并重置生命周期。
            // 旧特效先停粒子回收，避免对象池残留导致"看不出重新触发"。
            if (exist.FxObj != null)
            {
                if (exist.UsesNativeFx) StopAndRecycleFx(exist.FxObj);
                else Object.Destroy(exist.FxObj);
                exist.FxObj = null;
            }
            if (exist.StartFxObj != null) { StopAndRecycleFx(exist.StartFxObj); exist.StartFxObj = null; }
            EnsureVisual(exist, cfg);
        }
        else
        {
            var st = new DotState
            {
                Target = target,
                Hm = hm,
                Element = elem,
                TicksLeft = ticks,
                TickDamage = tickDamage,
                Interval = interval,
                Timer = 0f,
                Pulse = 1f,
                Clock = 0f,
            };
            _dots[key] = st;
            EnsureVisual(st, cfg);
        }
        _log?.LogInfo($"[DOT] apply elem={(isFire ? "FIRE" : "ELEC")} target={target.name} " +
                      $"ticks={ticks} dmg/tick={tickDamage} interval={interval:0.00} visual={cfg.uppercutDotVisualEnabled}");
    }

    private static int ComputeTickDamage(bool isFire, TuningValues cfg)
    {
        // 【v128】三套伤害完全独立、均为固定值，无任何倍率/骨钉/光剑伤害依赖：
        //   升龙命中 = 独立光剑伤害(zeroSaberDamage，在 ZeroUppercutController 处设置)
        //   火灼烧每tick = uppercutFireDotTickDamage（独立固定值）
        //   电击每tick   = uppercutElectricDotTickDamage（独立固定值）
        // 调整伤害只改对应固定值，互不影响；代码里不再有任何相乘倍率。
        if (isFire) return Mathf.Max(1, cfg.uppercutFireDotTickDamage);
        return Mathf.Max(1, cfg.uppercutElectricDotTickDamage);
    }

    private static long MakeKey(int instanceId, Element elem)
        => ((long)instanceId << 2) | (int)elem;

    private void Update()
    {
        if (_dots.Count == 0) return;
        // 用 unscaled 时间：顿帧/慢动作不影响 DoT 节奏（与战斗顿帧解耦）。
        float dt = Time.unscaledDeltaTime;
        var cfg = TuningConfig.Values;
        var remove = new List<long>();
        foreach (var kv in _dots)
        {
            var st = kv.Value;
            // 目标销毁 / 死亡：自动清理（含视觉对象）。
            if (st.Target == null || st.Hm == null || IsDead(st.Hm))
            {
                DestroyVisual(st);
                remove.Add(kv.Key);
                continue;
            }
            st.Timer += dt;
            st.Clock += dt;
            // 【v133】起始特效最多存活 1.2s，防残留。
            if (st.StartFxObj != null)
            {
                st.StartFxTimer -= dt;
                if (st.StartFxTimer <= 0f)
                {
                    StopAndRecycleFx(st.StartFxObj);
                    st.StartFxObj = null;
                }
            }
            // 首个 tick 立即在 interval 后触发；循环期间只要 dt 足够就连续扣。
            while (st.Timer >= st.Interval && st.TicksLeft > 0)
            {
                st.Timer -= st.Interval;
                st.TicksLeft--;
                st.Pulse = 1f;   // 每 tick 触发一次视觉脉冲
                bool ok = DamageService.DotTick(st.Target, st.TickDamage, 0f);
                _log?.LogDebug($"[DOT] tick elem={st.Element} target={st.Target.name} " +
                               $"dmg={st.TickDamage} left={st.TicksLeft} ok={ok}");
            }
            // 【v139】循环特效独立生命周期：do damage 结束(ticksLeft<=0)后不再销毁视觉，
            // 让火焰/电击继续烧到 FxTimer 归零（火1.5s/电0.6s），对齐原生"怪身上着火"。
            if (st.FxTimer > 0f)
            {
                st.FxTimer -= dt;
                if (st.FxTimer <= 0f && st.FxObj != null)
                {
                    if (st.UsesNativeFx) StopAndRecycleFx(st.FxObj);
                    else Object.Destroy(st.FxObj);
                    st.FxObj = null;
                    st.FxRenderer = null;
                    _log?.LogDebug($"[DOT][v139] loop fx expired elem={st.Element} target={st.Target.name}");
                }
            }
            UpdateVisual(st, cfg, dt);
            // 【v139】只有伤害结束 且 视觉生命周期也结束，才移除条目；保证特效不再被 tick 数提前掐断。
            if (st.TicksLeft <= 0 && st.FxTimer <= 0f)
            {
                DestroyVisual(st);
                remove.Add(kv.Key);
            }
        }
        for (int i = 0; i < remove.Count; i++) _dots.Remove(remove[i]);
    }

    // ==================== 【v126 视觉特效：程序化火焰/电击】 ====================

    /// <summary>用 Texture2D 程序化生成两种元素的发光 sprite（不依赖任何游戏素材）。</summary>
    private static void EnsureSprites()
    {
        // 【v130】放大 + 提亮：96px + PPU 40 ≈ 2.4 世界单位（原 64px/PPU100 ≈ 0.64），明显可见。
        if (_fireSprite == null) _fireSprite = MakeGlowSprite(new Color(1f, 0.85f, 0.45f), new Color(1f, 0.20f, 0.03f), 96);
        if (_elecSprite == null) _elecSprite = MakeGlowSprite(new Color(0.80f, 0.97f, 1f), new Color(0.10f, 0.45f, 1f), 96);
    }

    /// <summary>
    /// 生成"中心亮、边缘透明"的径向发光贴图，附加锯齿状闪电/火焰边缘扰动，半透明叠加感。
    /// </summary>
    private static Sprite MakeGlowSprite(Color core, Color edge, int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.filterMode = FilterMode.Bilinear;
        tex.wrapMode = TextureWrapMode.Clamp;
        var px = new Color[size * size];
        float half = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                // 边缘扰动：让轮廓不是完美圆，更像火焰/电弧
                float ang = Mathf.Atan2(dy, dx);
                float wobble = 0.10f * Mathf.Sin(ang * 5f) + 0.06f * Mathf.Sin(ang * 9f + 1.3f);
                float rr = r - wobble * r;
                float a = Mathf.Clamp01(1f - rr);
                a = Mathf.Pow(a, 1.3f);   // 【v130】边缘淡出略缓，主体更实（原 a*a 太淡）
                Color c = Color.Lerp(edge, core, Mathf.Clamp01(1f - r * 1.4f));
                c.a = a;
                px[y * size + x] = c;
            }
        }
        tex.SetPixels(px);
        tex.Apply(false, true);
        // 【v130】PPU 40：96px → 约 2.4 世界单位（原 100 让它只有 0.64，太小看不见）。
        return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 40f, 0, SpriteMeshType.FullRect);
    }

    private void EnsureVisual(DotState st, TuningValues cfg)
    {
        if (cfg.uppercutDotVisualEnabled == 0) return;

        // 【v129】优先复用丝之歌原生 DamageTag 特效（最接近原生表现）。
        GameObject loopPrefab = st.Element == Element.Fire ? _nativeFireLoop : _nativeElecLoop;
        GameObject startPrefab = st.Element == Element.Fire ? _nativeFireStart : _nativeElecStart;
        if (loopPrefab != null)
        {
            try
            {
                // 【v136】严格对齐原生 DamageTag.OnBegin：
                //   startEffect.Spawn(worldPos with prefab.localPosition.z)
                //   loopEffect.Spawn(owner.transform, prefab.localPosition); SetPositionZ(prefab.localPosition.z)
                //   FollowTransform.Target = null; ParticleEffectsLerpEmission.Play(startDelay+delayPerHit*totalHitLimit)
                if (startPrefab != null)
                {
                    Vector3 wp = st.Target.transform.position;
                    wp.z = startPrefab.transform.localPosition.z;   // 【v136】原生用 prefab 自身 localPosition.z
                    var startGo = ObjectPoolExtensions.Spawn(startPrefab, wp);
                    st.StartFxObj = startGo;
                    st.StartFxTimer = 1.2f;
                    _log?.LogDebug($"[DOT] native start fx spawned elem={st.Element} name={startGo.name} z={wp.z:0.00}");
                }
                // 循环特效：局部位置用 prefab 自身的 localPosition（原生 tagDamageEffectPos 通常=0，
                // 关键在 prefab 自带 localPosition——它决定了特效相对敌人中心的偏移）。
                // 【v140】恢复原生 DamageTag.OnBegin 的 spawn 方式：loop 作为敌人子物体 spawn，
                // 位置用 prefab 自身 localPosition（原生 tagDamageEffectPos 通常=0，等价）。
                // 关键根因修复不在挂点而在发射率：见下方 emission 段——v138/v139 把 emission
                // 从 prefab 原始的 30/40/20 压到 1f，火焰强度只剩 1/30，肉眼几乎不可见。
                Vector3 prefabLocal = loopPrefab.transform.localPosition;
                // 【v140 位置根因】原生 OnBegin 用 owner.TagDamageEffectPos（敌人碰撞体中心附近的挂点）
                // 作世界坐标 spawn。v131-v139 误用 prefab.localPosition(=0,0,0) 作局部坐标，火焰落在
                // 敌人 transform 原点——草丛类目标原点在脚底/地下，被模型地形盖住，只剩空中 start fx 可见。
                // 改为世界坐标：位置=敌人碰撞体中心，z=prefab 原始 z；再用 FollowTransform.Target=敌人跟随。
                Vector3 center = st.Target.transform.position;
                try
                {
                    var col = st.Target.GetComponent<Collider2D>();
                    if (col != null) center = col.bounds.center;
                }
                catch { }
                Vector3 fxWorld = new Vector3(center.x, center.y, prefabLocal.z);
                var loopGo = ObjectPoolExtensions.Spawn(loopPrefab, fxWorld);
                try
                {
                    // Target 是属性（setter 会算 offset），不是字段——v139 用 GetField 永远取不到。
                    int bound = 0;
                    foreach (var comp in loopGo.GetComponents<MonoBehaviour>())
                    {
                        if (comp == null || comp.GetType().Name != "FollowTransform") continue;
                        var tp = comp.GetType().GetProperty("Target",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (tp != null && tp.PropertyType == typeof(Transform)) { tp.SetValue(comp, st.Target.transform, null); bound++; }
                    }
                    _log?.LogDebug($"[DOT] world spawn elem={st.Element} pos=({fxWorld.x:0.00},{fxWorld.y:0.00},{fxWorld.z:0.00}) followBound={bound}");
                }
                catch (System.Exception ze) { _log?.LogDebug($"[DOT] FollowTransform bind skipped: {ze.Message}"); }
                // 对齐原生火刀 LagHits 时长：StartDelay(0.3)+HitDelay(0.4)*HitCount(3)=1.5s。
                float dur = st.Element == Element.Fire ? 1.5f : st.TicksLeft * st.Interval;
                if (dur < 0.1f) dur = 0.5f;
                // 【v139】循环特效独立生命周期：不再被 DoT tick 数绑死，活满 dur 后才回收。
                st.FxTimer = dur;

                // 【v139】禁用 ParticleEffectsScaleToCollider：它会在 Start() 按敌人碰撞体面积
                // 把特效缩到 (colArea / 2.6) 倍——目标碰撞体小(如 Song Reed)时火焰被缩到看不见。
                // 禁用后保持 prefab 原始尺寸；同时把 TotalMultiplier 设回 1 防止残留缩放。
                int disabledScalers = 0;
                try
                {
                    foreach (var comp in loopGo.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (comp == null) continue;
                        var cn = comp.GetType().Name;
                        if (cn == "ParticleEffectsScaleToCollider" || cn == "ParticleEffectsScaleTarget")
                        {
                            comp.enabled = false;
                            disabledScalers++;
                        }
                    }
                }
                catch (System.Exception se) { _log?.LogDebug($"[DOT] disable scaler skipped: {se.Message}"); }
                // 对象池复用时上一轮可能已被缩小，强制恢复 prefab 原始尺寸。
                loopGo.transform.localScale = loopPrefab.transform.localScale;
                // 【v138 根因】v137 日志 tuned=1 ps=3/3 但依然看不到火焰——反编译 prefab 找到两个确定性差异：
                //  ① 火 loop 的 3 个粒子(Flame/embers/Smoke Burst) renderer 全在 Sorting Layer 0/order 0，
                //     挂在敌人 body 之下被盖住；电的 Pt Antic 在 Sorting Layer 13，所以电击可见、火不可见。
                //  ② 火/电 emissionMultiplierCurve 方向相反（火 1→0、电 0→1），SetEmissionMultiplier(1f)
                //     会先经曲线 Evaluate 换算，结果不确定；直接写 rateOverTimeMultiplier=1f 可绕过曲线。
                // 修复：提升粒子 renderer 到 body 同层 order+2；直接拉满发射率；保持 hasStarted=false
                //   避免 ParticleEffectsLerpEmission.Update 走 ShouldRecycle 提前回收；
                //   DoT 结束 DestroyVisual→StopAndRecycleFx 主动停粒子并回收，保证特效消失不残留。
                // 【v138 渲染层级修复】反编译 prefab：火 loop 的 3 个粒子(Flame/embers/Smoke Burst)
                // renderer 全在 Sorting Layer 0 / order 0，挂在敌人 body（高 order）之下会被盖住；
                // 电的 Pt Antic 在 Sorting Layer 13，所以电击可见而火不可见。
                // 把粒子 renderer 提到与敌人 body 同层、order+2，保证"怪身上着火"真正可见。
                int bodyOrder = 0, sortedCount = 0;
                try
                {
                    var bodySr = st.Target.GetComponentInChildren<SpriteRenderer>();
                    int layerId = bodySr != null ? bodySr.sortingLayerID : 0;
                    bodyOrder = bodySr != null ? bodySr.sortingOrder : 0;
                    // 【v140】v138/v139 只提到 bodyOrder+2（草丛 body=0 → order=2），仍被场景前景盖住。
                    // 程序化回退用 order=900 用户能看到，说明需要更高 order。这里强制 ≥900。
                    foreach (var r in loopGo.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null) continue;
                        r.sortingLayerID = layerId;
                        r.sortingOrder = Mathf.Max(900, bodyOrder + 2);
                        sortedCount++;
                    }
                }
                catch (System.Exception re) { _log?.LogDebug($"[DOT] sorting fix skipped: {re.Message}"); }

                int tunedComps = 0, psTotal = 0, psPlaying = 0, psRate = 0;
                float rateSum = 0f;
                try
                {
                    foreach (var comp in loopGo.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (comp == null || comp.GetType().Name != "ParticleEffectsLerpEmission") continue;
                        var ct = comp.GetType();
                        var hs = ct.GetField("hasStarted",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (hs != null && hs.FieldType == typeof(bool)) hs.SetValue(comp, false);
                        // 【v140】把 TotalMultiplier 显式设回 1：ParticleEffectsScaleToCollider 的 OnEnable
                        // 可能已按敌人碰撞体把 TotalMultiplier 压小（我们在上面禁用了它，但对象池复用
                        // 会残留上一次的 TotalMultiplier）。这样 emission = initial * lerp * 1 保持满值。
                        var tm = ct.GetProperty("TotalMultiplier",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (tm != null && tm.CanWrite) tm.SetValue(comp, 1f, null);
                        tunedComps++;
                    }
                    var systems = loopGo.GetComponentsInChildren<ParticleSystem>(true);
                    psTotal = systems.Length;
                    for (int i = 0; i < systems.Length; i++)
                    {
                        var ps = systems[i];
                        if (ps == null) continue;
                        var em = ps.emission;
                        em.enabled = true;
                        // 【v140】不要强制 rateOverTimeMultiplier=1 —— 那是"乘数"，乘在 prefab 原始
                        // rateOverTime 上；强行写 1 反而可能覆盖 OnEnable 设好的满值。这里只在发射率
                        // 为 0 时兜底拉起，并记录真实值供诊断。
                        float r = em.rateOverTimeMultiplier;
                        if (r <= 0.01f) { em.rateOverTimeMultiplier = 1f; r = em.rateOverTimeMultiplier; }
                        rateSum += r;
                        ps.Play(true);
                        if (ps.isPlaying) psPlaying++;
                        if (r > 0.5f) psRate++;
                    }
                }
                catch (System.Exception pe) { _log?.LogDebug($"[DOT] emission tune skipped: {pe.Message}"); }
                st.FxObj = loopGo;
                st.UsesNativeFx = true;
                st.FxRenderer = null;
                _log?.LogInfo($"[DOT][v140] loop fx elem={st.Element} name={loopGo.name} dur={dur:0.00} z={prefabLocal.z:0.00} active={loopGo.activeInHierarchy} tuned={tunedComps} ps={psPlaying}/{psTotal} rate={psRate}/{psTotal} rateSum={rateSum:0.0} sorted={sortedCount} bodyOrder={bodyOrder} scalersOff={disabledScalers} scale={loopGo.transform.localScale.x:0.00}");
                return;
            }
            catch (System.Exception e)
            {
                _log?.LogWarning($"[DOT] native fx spawn failed, fallback procedural: {e.Message}");
                st.FxObj = null;
                st.UsesNativeFx = false;
            }
        }

        // 回退：v126 程序化发光 sprite。
        EnsureSprites();
        var go = new GameObject($"MegaManX {st.Element} DoT fx");
        go.transform.SetParent(st.Target.transform, false);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = st.Element == Element.Fire ? _fireSprite : _elecSprite;
        sr.color = new Color(1f, 1f, 1f, 1f);
        sr.sortingOrder = 900;
        try
        {
            var bodySr = st.Target.GetComponentInChildren<SpriteRenderer>();
            if (bodySr != null)
            {
                sr.sortingLayerID = bodySr.sortingLayerID;
                // 【v130】原 bodySr.sortingOrder+2（火目标 body=0 → order=2）被场景盖住；强制至少 900。
                sr.sortingOrder = Mathf.Max(900, bodySr.sortingOrder + 2);
            }
        }
        catch { }
        st.FxObj = go;
        st.FxRenderer = sr;
        st.UsesNativeFx = false;
        PositionVisual(st, cfg);
        _log?.LogDebug($"[DOT] procedural visual created elem={st.Element} target={st.Target.name} order={sr.sortingOrder}");
    }

    private static void PositionVisual(DotState st, TuningValues cfg)
    {
        if (st.FxObj == null) return;
        Vector3 center = st.Target.transform.position;
        try
        {
            var col = st.Target.GetComponent<Collider2D>();
            if (col != null) center = new Vector3(col.bounds.center.x, col.bounds.center.y, 0f);
        }
        catch { }
        // SetParent(false) 后是局部坐标：把世界目标点转回父节点局部空间。
        Vector3 local = st.Target.transform.InverseTransformPoint(center);
        st.FxObj.transform.localPosition = local + new Vector3(0f, cfg.uppercutDotVisualOffsetY, 0f);
    }

    private void UpdateVisual(DotState st, TuningValues cfg, float dt)
    {
        if (st.FxObj == null) return;
        if (cfg.uppercutDotVisualEnabled == 0)
        {
            st.FxObj.SetActive(false);
            return;
        }
        if (!st.FxObj.activeSelf) st.FxObj.SetActive(true);

        // 【v129】原生特效：位置跟随由自带 FollowTransform 处理，粒子/FSM 自播；
        // 不手动缩放/旋转/改色，否则会破坏原生粒子表现。
        if (st.UsesNativeFx) return;

        // 程序化回退：脉冲每 tick 置 1，随后指数衰减；持续动画用 Clock 做呼吸。
        PositionVisual(st, cfg);
        if (st.Pulse > 0f) st.Pulse = Mathf.Max(0f, st.Pulse - dt * 4.0f);
        float breathe = 0.85f + 0.15f * Mathf.Sin(st.Clock * 12f);
        float pulseScale = 1f + 0.6f * st.Pulse;
        float scale = Mathf.Max(0.05f, cfg.uppercutDotVisualScale) * breathe * pulseScale;
        st.FxObj.transform.localScale = new Vector3(scale, scale, 1f);

        float alpha = Mathf.Clamp01(0.75f + 0.25f * st.Pulse);
        Color baseCol = st.Element == Element.Fire
            ? new Color(1.0f, 0.78f, 0.42f)
            : new Color(0.72f, 0.94f, 1.0f);
        Color flash = st.Element == Element.Fire
            ? new Color(1f, 0.95f, 0.72f)
            : new Color(0.92f, 0.98f, 1f);
        if (st.FxRenderer != null)
            st.FxRenderer.color = Color.Lerp(baseCol, flash, st.Pulse) * new Color(1f, 1f, 1f, alpha);

        st.FxObj.transform.localRotation = Quaternion.Euler(0f, 0f, st.Clock * (st.Element == Element.Fire ? 90f : 220f));
    }

    /// <summary>
    /// 【v134】复刻 Flintstone 的 poisonHueShift=-0.35：把毒 tag 的绿焰染成火刀橙红。
    /// 直接改 spawn 出来的实例材质，不污染共享材质。
    /// </summary>
    private void ApplyFireHueShift(GameObject go)
    {
        if (go == null) return;
        int changed = 0;
        try
        {
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                var mat = r.material;   // 实例化材质，避免影响全局毒特效
                if (mat == null) continue;
                mat.SetFloat("_HueShift", -0.35f);
                mat.EnableKeyword("CAN_HUESHIFT");
                mat.DisableKeyword("RECOLOUR");
                changed++;
            }
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[DOT] fire hue shift skipped: {e.Message}");
        }
        _log?.LogDebug($"[DOT] fire hue shift applied renderers={changed}");
    }

    /// <summary>
    /// 【v133】对齐原生 DamageTagInfo.StopLoopEffect：先停掉全部子级粒子，再回收对象池。
    /// 只 Recycle 不停粒子会导致对象复用后继续发射 → 玩家看到"特效不会消失"。
    /// </summary>
    private void StopAndRecycleFx(GameObject go)
    {
        if (go == null) return;
        try
        {
            var systems = go.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
                systems[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            foreach (var comp in go.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (comp == null || comp.GetType().Name != "ParticleEffectsLerpEmission") continue;
                var stop = comp.GetType().GetMethod("Stop");
                if (stop != null) stop.Invoke(comp, null);
            }
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[DOT] stop fx skipped: {e.Message}");
        }
        try { go.Recycle(); }
        catch { Object.Destroy(go); }
    }

    private void DestroyVisual(DotState st)
    {
        if (st.StartFxObj != null)
        {
            StopAndRecycleFx(st.StartFxObj);
            st.StartFxObj = null;
        }
        if (st.FxObj != null)
        {
            // 原生特效：先停子粒子再回收；程序化对象直接销毁。
            if (st.UsesNativeFx) StopAndRecycleFx(st.FxObj);
            else Object.Destroy(st.FxObj);
            st.FxObj = null;
            st.FxRenderer = null;
            st.UsesNativeFx = false;
        }
    }

    private static bool IsDead(HealthManager hm)
    {
        try
        {
            var f = typeof(HealthManager).GetField("isDead",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance);
            if (f != null && f.FieldType == typeof(bool)) return (bool)f.GetValue(hm);
        }
        catch { }
        return false;
    }

    private void OnDisable()
    {
        // 场景切换/禁用时清理全部视觉对象，避免残留。
        foreach (var kv in _dots) DestroyVisual(kv.Value);
        _dots.Clear();
    }

    /// <summary>供诊断：当前活跃 DoT 条目数。</summary>
    public int ActiveDotCount => _dots.Count;
}
