using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-09 v8】X6 影甲 C 键円光輪（Enkourin）。
///
/// 用户定案：
///   · 人物动作参考猎鹰千兆——一次性播完锁末帧；空中可原地悬停；
///   · 视觉效果 = 两颗月牙边自转边绕人物公转；
///   · 伤害 = 两颗独立的跟随判定盒，照搬等离子残留球 linger 机制（默认每 3 tick 一次），
///     单次伤害 = XBusterDamage × shadowEnkourinDamageMul（默认 3）。
///
/// 无敌与悬停口径完全照抄 FalconGigaController（cState.shadowDashing 重锁 + gravityScale=0）。
/// </summary>
[DefaultExecutionOrder(10004)]
public sealed class ShadowEnkourinController : MonoBehaviour
{
    public static ShadowEnkourinController Instance { get; private set; }
    public bool IsActive => _active;
    public bool ShadowDashInvulnerabilityOn => _invulnOn;

    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private HeroVisualController _visual;
    private Sprite[] _moonFrames;
    private GameObject _moonA;
    private GameObject _moonB;
    private SpriteRenderer _srA;
    private SpriteRenderer _srB;
    private System.Reflection.FieldInfo _shadowDashingField;
    private bool _active;
    private bool _invulnOn;
    private bool _takeNoDamageOn;
    private bool _airAtTrigger;
    private int _fixedFrames;
    private float _timer;
    private float _angleDeg;    // 公转角（决定两颗月牙的位置）
    private float _spinDeg;     // 【v18】自转角（决定月牙自身朝向，比公转更快）
    private bool _released;     // 蓄力阶段 false，释放后才创建月牙/判定
    private float _releaseElapsed;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[SHADOW-ENKOURIN] ShadowEnkourinController initialized");
    }

    /// <summary>由 CombatManager 的 C 键分流调用（X + 影甲外观）。</summary>
    public bool Trigger(int facing)
    {
        if (_active) return false;
        if (!HeroVisualController.ActiveTakeover) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.X
            || TuningConfig.Values.xArmorVisual != 2
            || TuningConfig.Values.shadowEnkourin == 0) return false;

        _hero = HeroController.instance;
        _visual = HeroVisualController.Instance;
        if (_hero == null || _hero.cState == null) return false;

        // 【v58】忍者甲千兆(円光輪)：每次消耗能量（默认10），不足则不发动。
        float gigaCost = TuningConfig.Values.shadowGigaCost;
        if (!EnergySystem.CanSpend(gigaCost))
        {
            _log?.LogInfo($"[ENERGY] Shadow giga DENIED energy={EnergySystem.Current}/{EnergySystem.Max} need={gigaCost}");
            return false;
        }
        EnergySystem.Spend(gigaCost, "shadow-giga");

        _rb = _hero.GetComponent<Rigidbody2D>();
        _airAtTrigger = !_hero.cState.onGround;
        _active = true;
        _timer = 0f;
        _fixedFrames = 0;
        _released = false;
        _releaseElapsed = 0f;
        _angleDeg = facing >= 0 ? 0f : 180f;
        _spinDeg = _angleDeg;
        _hero.cState.facingRight = facing >= 0;

        // 与其他位移/必杀状态互斥
        FalconFlightController.Instance?.Cancel();
        MegaDashController.Instance?.CancelForNovaStrike();
        ZeroUppercutController.Instance?.Cancel();
        _visual?.CancelSpecialPose();

        if (_rb != null)
        {
            _rb.linearVelocity = Vector2.zero;
            _rb.gravityScale = 0f;
        }

        var cfg = TuningConfig.Values;
        // 【v18 X6 起步】先锁住“拔剑”第一帧蓄力（无光剑下劈素材 f0），不创建月牙。
        var drawFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Shadow, "downslash_body");
        _visual?.StartShadowEnkourinChargePose(drawFrames, drawFrames,
            cfg.shadowEnkourinFps, Mathf.Max(0.1f, cfg.shadowEnkourinDuration), _airAtTrigger);

        if (cfg.shadowEnkourinInvuln != 0)
        {
            ApplyInvulnerability();
            try { _hero.SetTakeNoDamage(); _takeNoDamageOn = true; } catch { }
        }
        _log?.LogInfo($"[SHADOW-ENKOURIN] trigger air={_airAtTrigger} dir={(facing >= 0 ? 1 : -1)} " +
                      $"charge={cfg.shadowEnkourinChargeSeconds:0.00}");
        return true;
    }

    /// <summary>
    /// 【v18】蓄力结束→释放千兆：播无光剑下劈前 7 帧并停在第 7 帧；
    /// 月牙从 f0→f3 渐变出现，之后第四/第五帧(f3/f4)循环，自转与判定同时开始。
    /// </summary>
    private void Release()
    {
        if (_released || !_active) return;
        _released = true;
        _releaseElapsed = 0f;
        var cfg = TuningConfig.Values;
        var drawFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Shadow, "downslash_body");
        float total = Mathf.Max(0.1f, cfg.shadowEnkourinDuration);
        float charge = Mathf.Min(total - 0.1f, Mathf.Max(0.05f, cfg.shadowEnkourinChargeSeconds));
        _visual?.StartShadowEnkourinReleasePose(drawFrames, drawFrames,
            cfg.shadowEnkourinFps, Mathf.Max(0.05f, total - charge), _airAtTrigger);

        CreateMoons();
        int dmg = cfg.shadowEnkourinDamage > 0
            ? cfg.shadowEnkourinDamage
            : Mathf.Max(1, Mathf.RoundToInt(DamageService.XBusterDamage() * cfg.shadowEnkourinDamageMul));
        Vector2 c = _visual != null ? _visual.DollCenterWorld
                    : new Vector2(_hero.transform.position.x, _hero.transform.position.y);
        Vector2[] spots = OrbitSpots(c);
        BusterProjectiles.Instance?.SpawnEnkourinCuts(spots[0], spots[1], dmg, total - charge + 0.1f);
        _log?.LogInfo($"[SHADOW-ENKOURIN] release dmg={dmg} moons={_moonFrames?.Length ?? 0}");
    }

    private void CreateMoons()
    {
        DestroyMoons();
        _moonFrames = BakedSpriteSheet.GetEffectFrames("shadow_moon.png");
        if (_moonFrames == null || _moonFrames.Length == 0) return;
        _moonA = MakeMoon("Shadow Enkourin Moon A");
        _moonB = MakeMoon("Shadow Enkourin Moon B");
        _srA = _moonA != null ? _moonA.GetComponent<SpriteRenderer>() : null;
        _srB = _moonB != null ? _moonB.GetComponent<SpriteRenderer>() : null;
    }

    private GameObject MakeMoon(string name)
    {
        var go = new GameObject(name);
        var sr = go.AddComponent<SpriteRenderer>();
        // 【v18】从 f0 细月牙开始，渐变到 f3/f4 后循环。
        sr.sprite = _moonFrames[0];
        int layer = _visual != null ? _visual.BodySortingLayerID : 0;
        int order = (_visual != null ? _visual.BodySortingOrder : 0) + 2;
        sr.sortingLayerID = layer;
        sr.sortingOrder = order;
        return go;
    }

    private void DestroyMoons()
    {
        if (_moonA != null) Destroy(_moonA);
        if (_moonB != null) Destroy(_moonB);
        _moonA = _moonB = null;
        _srA = _srB = null;
    }

    private Vector2[] OrbitSpots(Vector2 center)
    {
        var cfg = TuningConfig.Values;
        // 【v60】视觉跟随放大后的人偶(VisualScale≈4.52)；判定盒半径在 BusterProjectiles.SpawnEnkourinCuts
        // 仍用 CharacterScale(≈3.26)，两处刻意分离，避免把判定放大成隔空打怪。
        float scale = _visual != null ? _visual.VisualScale : 1f;
        float radius = cfg.shadowEnkourinOrbitRadiusPx / BakedSpriteSheet.PixelsPerUnit * scale;
        float a = _angleDeg * Mathf.Deg2Rad;
        return new[]
        {
            center + new Vector2(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius),
            center - new Vector2(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius),
        };
    }

    private void FixedUpdate()
    {
        if (!_active) return;
        var cfg = TuningConfig.Values;

        // 【2026-12-09 v13】用户要求：円光輪期间全程原地不动、不接受移动输入。
        // 旧版第 falconGigaUnlockFrame 帧解锁并允许方向微调 → 实测「特殊攻击时还可以移动」。
        // 正解：全程锁 X/Y 速度 + gravityScale=0，与 FalconGiga / 天星击同口径，直到 Cancel。
        _fixedFrames++;
        if (_rb != null)
        {
            _rb.gravityScale = 0f;
            _rb.linearVelocity = Vector2.zero;
        }
        if (_invulnOn) ApplyInvulnerability();

        _angleDeg += cfg.shadowEnkourinOrbitDegPerSec * Time.fixedDeltaTime;
        if (_angleDeg >= 360f) _angleDeg -= 360f;
        if (_angleDeg < 0f) _angleDeg += 360f;
        // 【v18】自转与公转解耦：位置仍按 orbit 角度，月牙自身朝向按更快的 spin 角度。
        _spinDeg += cfg.shadowEnkourinSpinDegPerSec * Time.fixedDeltaTime;
        if (_spinDeg >= 360f) _spinDeg -= 360f;
        if (_spinDeg < 0f) _spinDeg += 360f;

        // 蓄力阶段只有人物拔剑定格，不放月牙/判定。
        if (!_released) return;
        float total = Mathf.Max(0.1f, cfg.shadowEnkourinDuration);
        float charge = Mathf.Min(total - 0.1f, Mathf.Max(0.05f, cfg.shadowEnkourinChargeSeconds));
        _releaseElapsed = Mathf.Max(0f, _timer - charge);

        Vector2 c = _visual != null ? _visual.DollCenterWorld
                    : _hero != null ? new Vector2(_hero.transform.position.x, _hero.transform.position.y)
                    : Vector2.zero;
        Vector2[] spots = OrbitSpots(c);
        BusterProjectiles.Instance?.SetEnkourinPositions(spots[0], spots[1]);

        if (_moonFrames == null || _moonFrames.Length == 0) return;
        // 【v18】起步 f0→f1→f2→f3 渐变出现；之后只在第四/第五帧(f3/f4)循环。
        int frame;
        float intro = Mathf.Max(0.05f, cfg.shadowEnkourinMoonIntroSeconds);
        if (_releaseElapsed < intro)
            frame = Mathf.Clamp(Mathf.FloorToInt(_releaseElapsed / intro * 4f), 0, 3);
        else
        {
            float phase = (_releaseElapsed - intro) * Mathf.Max(1f, cfg.shadowEnkourinMoonLoopFps);
            frame = (Mathf.FloorToInt(phase) & 1) == 0 ? 3 : 4;
        }
        Sprite moonSprite = _moonFrames[Mathf.Clamp(frame, 0, _moonFrames.Length - 1)];
        // 【v60】月牙视觉跟随人偶放大(VisualScale)；円光輪判定盒仍用 CharacterScale 口径，不动。
        float scale = (_visual != null ? _visual.VisualScale : 1f)
                      * Mathf.Max(0.1f, cfg.shadowEnkourinMoonScale);
        Quaternion rot = Quaternion.Euler(0f, 0f, _spinDeg);
        ApplyMoon(_moonA, _srA, spots[0], rot, scale, moonSprite);
        Quaternion rotB = Quaternion.Euler(0f, 0f, _spinDeg + 180f);
        ApplyMoon(_moonB, _srB, spots[1], rotB, scale, moonSprite);
    }

    private static void ApplyMoon(GameObject go, SpriteRenderer sr, Vector2 pos,
                                  Quaternion rot, float scale, Sprite sprite)
    {
        if (go == null) return;
        go.transform.position = new Vector3(pos.x, pos.y, -0.002f);
        go.transform.rotation = rot;
        go.transform.localScale = new Vector3(-scale, scale, 1f);
        if (sr != null) sr.sprite = sprite;
    }

    private void Update()
    {
        if (!_active) return;
        _timer += Time.deltaTime;
        var cfg = TuningConfig.Values;
        float total = Mathf.Max(0.1f, cfg.shadowEnkourinDuration);
        float charge = Mathf.Min(total - 0.1f, Mathf.Max(0.05f, cfg.shadowEnkourinChargeSeconds));
        if (!_released && _timer >= charge) Release();
        if (_timer >= total) Cancel();
    }

    /// <summary>技能结束（或切人/死亡）清理。公开给 CombatManager / 插件卸载调用。</summary>
    public void CancelPublic() { Cancel(); }

    private void Cancel()
    {
        if (!_active) return;
        _active = false;
        _timer = 0f;
        _fixedFrames = 0;
        _released = false;
        _releaseElapsed = 0f;

        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearInvulnerability();
        ClearStuckDamageState();
        DestroyMoons();
        BusterProjectiles.Instance?.ClearEnkourin();
        _visual?.CancelGigaPose();
        if (_rb != null)
        {
            _rb.gravityScale = 1f;
            if (_airAtTrigger) _rb.linearVelocity = new Vector2(_rb.linearVelocity.x, Mathf.Min(0f, _rb.linearVelocity.y));
        }
        _log?.LogInfo("[SHADOW-ENKOURIN] end");
    }

    private void OnDisable() { if (_active) Cancel(); }

    // ---- 无敌：与 FalconGiga / NovaStrike 完全同一套 ----
    private void ApplyInvulnerability()
    {
        try
        {
            if (_hero == null) return;
            if (_shadowDashingField == null)
            {
                var cf = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object cstate = cf?.GetValue(_hero);
                if (cstate != null)
                    _shadowDashingField = cstate.GetType().GetField("shadowDashing",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            if (_shadowDashingField != null)
            {
                var cf2 = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                _shadowDashingField.SetValue(cf2?.GetValue(_hero), true);
                _invulnOn = true;
            }
        }
        catch { }
    }

    private void ClearInvulnerability()
    {
        try
        {
            if (_hero != null && _shadowDashingField != null)
            {
                var cf = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                _shadowDashingField.SetValue(cf?.GetValue(_hero), false);
            }
        }
        catch { }
        _invulnOn = false;
    }

    private void ClearStuckDamageState()
    {
        if (_hero == null || _hero.cState == null) return;
        try
        {
            var f = typeof(HeroController).GetField("cState",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            object cs = f?.GetValue(_hero);
            if (cs == null) return;
            string[] flags = { "no_input", "recoiling", "castRecoiling" };
            var t = cs.GetType();
            for (int i = 0; i < flags.Length; i++)
            {
                var ff = t.GetField(flags[i],
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (ff != null) ff.SetValue(cs, false);
            }
        }
        catch { }
    }
}
