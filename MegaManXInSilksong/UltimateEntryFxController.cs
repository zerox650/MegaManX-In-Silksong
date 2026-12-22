using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v64→v66】切换入场特效控制器——世界坐标 SpriteRenderer 序列，叠加在现有效果之上，不替换。
///
/// 两套序列：
///  A) 换终极甲（TriggerUltimate，由 CombatInput 换甲段在入场动画之前调用）：
///     中心发光 → 同心涟漪 → 放射尖刺环。
///     【v66】快速扩散到全屏、扩散途中不淡出（NoFade）；镜头震动由 CombatInput 触发。
///  B) 换回大黄蜂（TriggerHornet，由 HeroVisualController.Takeover=false 分支调用）：
///     【v66】纯白遮罩瞬间盖住人物 → 发光(延长) → silk_bomb → rune_rage → silk_sphere，
///     层级大幅提高压在宿主大黄蜂之上，消除换人硬切。
///
/// 【叠加口径】只额外 spawn SpriteRenderer，绝不改 PlaySwitchIn / FreezeMoment / HealCurrent /
/// 能量 / 判定。时停兼容：时钟用 Time.unscaledDeltaTime，FreezeMoment 期间照常播完。
/// 所有缩放/染色/时长走 tuning.json。
/// </summary>
[DefaultExecutionOrder(10005)]
public sealed class UltimateEntryFxController : MonoBehaviour
{
    public static UltimateEntryFxController Instance { get; private set; }

    private sealed class FxLayer
    {
        public GameObject Go;
        public SpriteRenderer Sr;
        public string File;
        public float Start, Life, From, To, Alpha;
        public float OffsetY; // 世界坐标相对身体中心的Y偏移（白闪上移盖住头部/角）
        public bool NoFade;      // true=扩散途中保持不透明，末段才快速淡出
        public bool ForceWhite;  // true=不吃 tint（白闪遮罩）
        public int SortOffset;   // 相对身体层的排序偏移（大黄蜂用大值盖住人物）
    }

    // 终极甲 3 层 / 大黄蜂 5 层
    private readonly FxLayer[] _ult = new FxLayer[3];
    private readonly FxLayer[] _hornet = new FxLayer[5];

    private enum Sequence { None, Ultimate, Hornet }
    private Sequence _seq;

    private ManualLogSource _log;
    private bool _playing;
    private float _clock;
    private float _totalLife;
    private float _timeScale = 1f;
    private FxLayer[] _activeLayers;
    private float[] _activeScales;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        DefineSequences();
        _log?.LogInfo("[ENTRYfx] EntryFxController initialized (ultimate x3 + hornet x5)");
    }

    private void DefineSequences()
    {
        // 【v67】终极甲：中心发光 → 同心涟漪 → 放射尖刺环。
        // 扩散改为 0.16~0.26s 内完成（旧版 0.34~0.60s 太慢），to 放大到全屏量级。
        _ult[0] = new FxLayer { File = "ult_entry_core.png",   Start = 0f,    Life = 0.14f, From = 0.6f, To = 4.5f,  Alpha = 1.0f, NoFade = true, SortOffset = 4 };
        _ult[1] = new FxLayer { File = "ult_entry_ripple.png", Start = 0.01f, Life = 0.18f, From = 0.5f, To = 12.0f, Alpha = 0.9f, NoFade = true, SortOffset = 5 };
        _ult[2] = new FxLayer { File = "ult_entry_spike.png",  Start = 0.03f, Life = 0.20f, From = 0.6f, To = 14.0f, Alpha = 0.85f, NoFade = true, SortOffset = 6 };

        // 【v67】大黄蜂：不透明白闪完整盖住人物 → 发光 → silk_bomb → rune_rage → silk_sphere。
        // 白闪用 192x192 实心圆盘、放到最上层并上移，避免角/披风露在圆外。
        // 整体由 hornetEntryTimeScale=0.42 压缩到约 0.35s（洛克人换人节奏）。
        _hornet[0] = new FxLayer { File = "hornet_entry_cover.png",       Start = 0f,    Life = 0.28f, From = 1.7f, To = 2.2f, Alpha = 1.0f, NoFade = true, ForceWhite = true, SortOffset = 30, OffsetY = 0.22f };
        _hornet[1] = new FxLayer { File = "hornet_entry_glow.png",        Start = 0.02f, Life = 0.55f, From = 0.7f, To = 2.2f, Alpha = 1.0f, SortOffset = 21 };
        _hornet[2] = new FxLayer { File = "hornet_entry_silk_bomb.png",   Start = 0.10f, Life = 0.50f, From = 0.8f, To = 2.0f, Alpha = 0.95f, SortOffset = 22 };
        _hornet[3] = new FxLayer { File = "hornet_entry_rune_rage.png",   Start = 0.16f, Life = 0.56f, From = 0.6f, To = 2.2f, Alpha = 0.9f, SortOffset = 23 };
        _hornet[4] = new FxLayer { File = "hornet_entry_silk_sphere.png", Start = 0.22f, Life = 0.62f, From = 0.5f, To = 2.4f, Alpha = 0.85f, SortOffset = 24 };
    }

    /// <summary>兼容旧调用名：换终极甲入场。由 CombatInput 在入场动画之前调用。</summary>
    public void Trigger() => TriggerUltimate();

    public void TriggerUltimate()
    {
        var cfg = TuningConfig.Values;
        if (cfg.ultimateEntryFxEnabled <= 0) return;
        if (!HeroVisualController.ActiveTakeover) return;
        EnsureObjects(_ult);
        Begin(_ult, cfg.ultimateEntryTintR, cfg.ultimateEntryTintG, cfg.ultimateEntryTintB,
            new[] { cfg.ultimateEntryCoreScale, cfg.ultimateEntryRippleScale, cfg.ultimateEntrySpikeScale },
            cfg.ultimateEntryTimeScale, Sequence.Ultimate);
        _log?.LogInfo("[ENTRYfx] TRIGGER ULTIMATE glow->ripple->spike (fullscreen, NoFade)");
    }

    public void TriggerHornet()
    {
        var cfg = TuningConfig.Values;
        if (cfg.hornetEntryFxEnabled <= 0) return;
        // 交还大黄蜂后 ActiveTakeover 已 false，这里不要求接管态。
        // v67: 白闪遮罩可关；白闪缩放/上移/层级走 tuning，并置于所有符文层之上。
        _hornet[0].Life = cfg.hornetEntryCoverEnabled > 0 ? 0.28f : 0f;
        _hornet[0].OffsetY = cfg.hornetEntryCoverOffsetY;
        _hornet[0].SortOffset = cfg.hornetEntrySortOffset + 10;
        _hornet[1].Life = Mathf.Max(0.05f, cfg.hornetEntryGlowLife);
        for (int i = 1; i < _hornet.Length; i++)
            _hornet[i].SortOffset = cfg.hornetEntrySortOffset + i;
        EnsureObjects(_hornet);
        Begin(_hornet, cfg.hornetEntryTintR, cfg.hornetEntryTintG, cfg.hornetEntryTintB,
            new[] { cfg.hornetEntryCoverScale, cfg.hornetEntryGlowScale, cfg.hornetEntrySilkBombScale,
                    cfg.hornetEntryRuneRageScale, cfg.hornetEntrySilkSphereScale },
            cfg.hornetEntryTimeScale, Sequence.Hornet);
        _log?.LogInfo("[ENTRYfx] TRIGGER HORNET cover->glow->silkBomb->runeRage->silkSphere");
    }

    private void Begin(FxLayer[] layers, float tr, float tg, float tb,
        float[] scales, float timeScale, Sequence seq)
    {
        Color tint = new Color(Mathf.Clamp01(tr), Mathf.Clamp01(tg), Mathf.Clamp01(tb), 1f);
        int bodyOrder = HeroVisualController.Instance != null ? HeroVisualController.Instance.BodySortingOrder : 0;
        int bodyLayer = HeroVisualController.Instance != null ? HeroVisualController.Instance.BodySortingLayerID : 0;
        for (int i = 0; i < layers.Length; i++)
        {
            var L = layers[i];
            if (L.Go == null || L.Sr == null) continue;
            L.Sr.color = L.ForceWhite ? new Color(1f, 1f, 1f, 1f) : tint;
            L.Sr.sortingLayerID = bodyLayer;
            L.Sr.sortingOrder = bodyOrder + L.SortOffset;
            L.Go.SetActive(false);
        }
        _clock = 0f;
        _seq = seq;
        _playing = true;
        _totalLife = 0f;
        foreach (var L in layers) _totalLife = Mathf.Max(_totalLife, L.Start + L.Life);
        _timeScale = Mathf.Max(0.1f, timeScale);
        _activeLayers = layers;
        _activeScales = scales;
        PlaceAll(Center());
        Animate();
    }

    private Vector2 Center()
    {
        var hero = HeroController.instance;
        // 交还大黄蜂后 ActiveTakeover=false，自绘人偶已隐藏 → 用宿主大黄蜂碰撞盒中心。
        if (hero == null || !HeroVisualController.ActiveTakeover)
        {
            if (hero != null)
            {
                var col = hero.GetComponent<BoxCollider2D>();
                if (col != null) return col.bounds.center;
                return new Vector2(hero.transform.position.x, hero.transform.position.y);
            }
            return Vector2.zero;
        }
        var hv = HeroVisualController.Instance;
        return hv != null ? hv.DollCenterWorld
             : hero != null ? new Vector2(hero.transform.position.x, hero.transform.position.y)
             : Vector2.zero;
    }

    private void EnsureObjects(FxLayer[] layers)
    {
        for (int i = 0; i < layers.Length; i++)
        {
            var L = layers[i];
            if (L.Go != null) continue;
            L.Go = Make(L.File, L.SortOffset);
            L.Sr = L.Go != null ? L.Go.GetComponent<SpriteRenderer>() : null;
        }
    }

    private GameObject Make(string file, int sortOffset)
    {
        var frames = BakedSpriteSheet.GetEffectFrames(file);
        if (frames == null || frames.Length == 0)
        {
            _log?.LogWarning($"[ENTRYfx] sprite missing: {file}");
            return null;
        }
        var go = new GameObject("EntryFx " + file);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = frames[0];
        var hv = HeroVisualController.Instance;
        sr.sortingLayerID = hv != null ? hv.BodySortingLayerID : 0;
        sr.sortingOrder = (hv != null ? hv.BodySortingOrder : 0) + sortOffset;
        go.SetActive(false);
        return go;
    }

    private void PlaceAll(Vector2 c)
    {
        if (_activeLayers == null) return;
        foreach (var L in _activeLayers)
            if (L.Go != null)
                L.Go.transform.position = new Vector3(c.x, c.y + L.OffsetY, 0f);
    }

    private void Update()
    {
        if (!_playing || _activeLayers == null) return;
        var cfg = TuningConfig.Values;
        if (_seq == Sequence.Ultimate && cfg.ultimateEntryFxEnabled <= 0) { Stop(); return; }
        if (_seq == Sequence.Hornet && cfg.hornetEntryFxEnabled <= 0) { Stop(); return; }

        // unscaledDeltaTime：换人/换甲的 FreezeMoment 时停期间特效照常播放。
        _clock += Time.unscaledDeltaTime / _timeScale;
        if (_clock >= _totalLife) { Stop(); return; }

        PlaceAll(Center());
        Animate();
    }

    private void Animate()
    {
        if (_activeLayers == null || _activeScales == null) return;
        bool noFadeUlt = TuningConfig.Values.ultimateEntryFadeOut <= 0;
        for (int i = 0; i < _activeLayers.Length; i++)
        {
            var L = _activeLayers[i];
            float mul = Mathf.Max(0.1f, i < _activeScales.Length ? _activeScales[i] : 1f);
            bool noFade = L.NoFade && ((_seq == Sequence.Ultimate && noFadeUlt) || _seq == Sequence.Hornet);
            // 【v67】终极甲用略陡的 ease（pow 0.75），扩散一开始就更猛。
            float easePow = _seq == Sequence.Ultimate ? 0.5f : 1f;
            AnimateLayer(L.Go, L.Sr, _clock, L.Start, L.Life, L.From * mul, L.To * mul, L.Alpha, noFade, easePow);
        }
    }

    private static void AnimateLayer(GameObject go, SpriteRenderer sr, float clock,
        float start, float life, float from, float to, float alpha0, bool noFade, float easePow = 1f)
    {
        if (go == null || sr == null) return;
        float t = clock - start;
        if (t < 0f || t > life || life <= 0f) { go.SetActive(false); return; }
        go.SetActive(true);
        float frac = Mathf.Clamp01(t / life);
        float ease = easePow <= 0f ? frac : Mathf.Pow(frac, easePow);
        float s = Mathf.Lerp(from, to, ease);
        go.transform.localScale = new Vector3(s, s, 1f);
        Color c = sr.color;
        if (noFade)
            // 不逐帧变淡：前 85% 满 alpha，最后 15% 快速收尾避免残留硬切。
            c.a = frac < 0.92f ? alpha0 : alpha0 * (1f - (frac - 0.92f) / 0.08f);
        else
            c.a = Mathf.Clamp01(alpha0 * (1f - frac));
        sr.color = c;
    }

    private void Stop()
    {
        _playing = false;
        _seq = Sequence.None;
        foreach (var L in _ult) if (L.Go != null) L.Go.SetActive(false);
        foreach (var L in _hornet) if (L.Go != null) L.Go.SetActive(false);
    }

    private void OnDisable()
    {
        Stop();
    }
}
