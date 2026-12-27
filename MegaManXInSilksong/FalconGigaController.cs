using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-06】X5 猎鹰甲千兆攻击——本版只装动作/站定/无敌，招式效果后续再接。
///
/// 用户设定：
///   · 发动时人物静止；空中发动可原地悬停；
///   · giga_attack 官方 Giga Attack = band17 10 帧：地面 c7-c11 / 空中 c12-c16。
///     播放 = 帧1起手一次 → 帧2/3 蓄力循环 → 释放切 帧4/5 循环（星号在第4帧）。
///   · 整套动作 0.6s（falconGigaDuration），全程原地不动+无敌（v13 用户定案）。
/// 无敌照搬 ZeroGiga：cState.shadowDashing 每帧重锁 + NovaInvulnShared Prefix 短路伤害。
/// </summary>
[DefaultExecutionOrder(10003)]
public sealed class FalconGigaController : MonoBehaviour
{
    public static FalconGigaController Instance { get; private set; }

    public bool IsActive => _active;
    public bool ShadowDashInvulnerabilityOn => _invulnOn;

    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private System.Reflection.FieldInfo _shadowDashingField;
    private bool _active;
    private bool _invulnOn;
    private bool _takeNoDamageOn;
    private bool _airAtTrigger;
    private int _fixedFrames;
    private float _timer;
    private float _spearWaveTimer;
    private bool _sfxPending;     // 【v201】千兆音效按「波峰对齐释放」倒计时后再播
    private float _sfxDelayTimer;
    private bool _released;   // 【v18】蓄力两帧循环结束、开始释放针雨
    private int _waveIndex;   // 【v18】分道扫描波次

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[FALCON-GIGA] FalconGigaController initialized");
    }

    /// <summary>由 CombatManager 的 C 键分流调用（X + 猎鹰外观）。</summary>
    public bool Trigger(int facing)
    {
        if (_active) return false;
        if (!HeroVisualController.ActiveTakeover) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.X
            || TuningConfig.Values.xArmorVisual != 1
            || TuningConfig.Values.falconGigaEnabled == 0) return false;

        _hero = HeroController.instance;
        if (_hero == null || _hero.cState == null) return false;

        // 【v58】猎鹰千兆：每次消耗能量（默认10），不足则不发动。
        float gigaCost = TuningConfig.Values.falconGigaCost;
        if (!EnergySystem.CanSpend(gigaCost))
        {
            _log?.LogInfo($"[ENERGY] Falcon giga DENIED energy={EnergySystem.Current}/{EnergySystem.Max} need={gigaCost}");
            return false;
        }
        EnergySystem.Spend(gigaCost, "falcon-giga");

        _rb = _hero.GetComponent<Rigidbody2D>();
        _airAtTrigger = !_hero.cState.onGround;
        _active = true;
        _timer = 0f;
        _fixedFrames = 0;
        _spearWaveTimer = 0f;
        _released = false;
        _waveIndex = 0;
        _hero.cState.facingRight = facing >= 0;

        // 与其他位移状态互斥；空中发动时先取消飞行，避免飞行帧/尾焰压过必杀动作。
        FalconFlightController.Instance?.Cancel();
        MegaDashController.Instance?.CancelForNovaStrike();
        ZeroUppercutController.Instance?.Cancel();
        HeroVisualController.Instance?.CancelSpecialPose();

        if (_rb != null)
        {
            _rb.linearVelocity = Vector2.zero;
            _rb.gravityScale = 0f;
        }

        var cfg = TuningConfig.Values;
        // 【v28 用户截图定案】地面 f0=c7 起手一次 → f1=c8/f2=c9 循环蓄力；
        // 空中 f5=c12 → f6=c13/f7=c14。释放阶段切 f3/f4（空 f8/f9）两帧循环。
        // 针雨等释放阶段才开始。
        HeroVisualController.Instance?.StartFalconGigaChargePose(
            BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, "giga_attack"),
            cfg.falconGigaFps, cfg.falconGigaDuration, _airAtTrigger);

        ApplyInvulnerability();
        try { _hero.SetTakeNoDamage(); _takeNoDamageOn = true; } catch { }
        // 【v201 用户定案】把音效最高点（X5 NEW-26 的 10ms RMS 峰值≈0.30s）精确对齐
        // 「开始释放」时刻（charge≈0.80s）：播放起点 = charge - peak + 手动微调帧。
        // 这样前段爬升仍贴合蓄力尾段，波峰恰好落在释放/针雨发动那一帧，且与帧率无关。
        float total0 = Mathf.Max(0.1f, cfg.falconGigaDuration);
        float charge0 = Mathf.Min(total0 - 0.1f, Mathf.Max(0.05f, cfg.falconGigaChargeSeconds));
        float peak = AudioManager.ClipPeakOffsetSeconds(AudioManager.FalconGiga);
        _sfxDelayTimer = Mathf.Max(0f, charge0 - peak
                                      + Mathf.Max(0, cfg.falconGigaSfxDelayFrames) / 60f);
        _sfxPending = true;
        _log?.LogInfo($"[FALCON-GIGA] trigger air={_airAtTrigger} dir={(facing >= 0 ? 1 : -1)} " +
                      $"charge={charge0:0.00} sfx={AudioManager.FalconGiga} peak={peak:0.000} " +
                      $"sfxDelay={_sfxDelayTimer:0.000}s");
        return true;
    }

    /// <summary>【v18】蓄力结束→释放：后两帧循环到技能结束，同时开始 Spear Storm。</summary>
    private void Release()
    {
        if (_released || !_active) return;
        _released = true;
        var cfg = TuningConfig.Values;
        float total = Mathf.Max(0.1f, cfg.falconGigaDuration);
        float charge = Mathf.Min(total - 0.1f, Mathf.Max(0.05f, cfg.falconGigaChargeSeconds));
        HeroVisualController.Instance?.SwitchFalconGigaReleasePose(
            BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, "giga_attack"),
            cfg.falconGigaFps, Mathf.Max(0.05f, total - charge), _airAtTrigger);
        if (cfg.falconGigaSpearStorm != 0)
        {
            SpawnSpearWave();
            _spearWaveTimer = Mathf.Max(0.02f, cfg.falconGigaSpearInterval);
        }
        _log?.LogInfo($"[FALCON-GIGA] release spear={cfg.falconGigaSpearStorm} dur={total - charge:0.00}");
    }

    private void FixedUpdate()
    {
        if (!_active || _rb == null) return;
        if (_invulnOn) ApplyInvulnerability();

        // 【2026-12-09 v13】用户要求：特殊攻击从触发到完成全程原地不动、不接受移动输入。
        // 旧版第 falconGigaUnlockFrame 帧解锁并允许方向微调（空中还按 HorizontalInput 飞），
        // 实测「释放特殊攻击时还可以移动」。正解：全程锁 X/Y 速度 + gravityScale=0，
        // 与天星击同口径，直到 Cancel() 才恢复物理。
        _fixedFrames++;
        _rb.gravityScale = 0f;
        _rb.linearVelocity = Vector2.zero;
    }

    private void Update()
    {
        if (!_active) return;
        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) { Cancel(); return; }
        _timer += Time.deltaTime;
        // 【v201】按时间倒计时播千兆音效，使响度峰值与 Release() 同帧。
        if (_sfxPending)
        {
            _sfxDelayTimer -= Time.deltaTime;
            if (_sfxDelayTimer <= 0f)
            {
                _sfxPending = false;
                AudioManager.StopLoop();
                AudioManager.Play(AudioManager.FalconGiga, 1f);
                _log?.LogInfo($"[FALCON-GIGA] sfx fired t={_timer:0.000} sfx={AudioManager.FalconGiga}");
            }
        }
        var cfg = TuningConfig.Values;
        float total = Mathf.Max(0.1f, cfg.falconGigaDuration);
        float charge = Mathf.Min(total - 0.1f, Mathf.Max(0.05f, cfg.falconGigaChargeSeconds));
        if (!_released && _timer >= charge) Release();
        // 针雨只在释放阶段按固定间隔持续生成。
        if (_released && cfg.falconGigaSpearStorm != 0)
        {
            _spearWaveTimer -= Time.deltaTime;
            if (_spearWaveTimer <= 0f)
            {
                SpawnSpearWave();
                _spearWaveTimer = Mathf.Max(0.02f, cfg.falconGigaSpearInterval);
            }
        }
        if (_timer >= total) Cancel();
    }

    /// <summary>生成一波上下针弹：默认按主相机视口全屏随机；无相机时回退为人物周围 spread。</summary>
    private void SpawnSpearWave()
    {
        var cfg = TuningConfig.Values;
        int n = Mathf.Max(1, cfg.falconGigaSpearPerWave);
        float spread = Mathf.Max(10f, cfg.falconGigaSpearSpreadPx) / BakedSpriteSheet.PixelsPerUnit;
        float cx = _hero != null ? _hero.transform.position.x : 0f;
        float cy = _hero != null ? _hero.transform.position.y : 0f;
        // 上下边缘相对中心的偏移：默认 1.4 倍确保从画面外飞入。
        float edgeY = spread * 1.4f;

        // 【v14】伤害口径是全屏，视觉也必须全屏：直接取主相机正交视口边界，
        // 不再围绕人物 ±260px。这样屏幕左右边缘同样有针落下；镜头中心跟随相机，
        // 角色站在画面任一侧都不会只看到半边针雨。
        Camera cam = Camera.main;
        if (cam == null) cam = Camera.current;
        if (cam == null) cam = UnityEngine.Object.FindFirstObjectByType<Camera>();
        if (cfg.falconGigaSpearFullScreen != 0 && cam != null)
        {
            float halfH = cam.orthographic
                ? cam.orthographicSize
                : Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad)
                  * Mathf.Abs(cam.transform.position.z);
            float halfW = halfH * Mathf.Max(0.1f, cam.aspect) * 0.96f;
            spread = Mathf.Max(spread, halfW);
            cx = cam.transform.position.x;
            cy = cam.transform.position.y;
            float spearHalf = 52f / BakedSpriteSheet.PixelsPerUnit
                              * Mathf.Max(0.1f, cfg.falconGigaSpearScale);
            edgeY = halfH + spearHalf + 1f;
        }

        // 【v32 用户定案】针雨单发固定 10 点；damage<=0 时回退旧倍率算法。
        int dmg = cfg.falconGigaSpearDamage > 0
            ? Mathf.Max(1, cfg.falconGigaSpearDamage)
            : Mathf.Max(1, Mathf.RoundToInt(DamageService.XBusterDamage() * cfg.falconGigaSpearDamageMul));
        var bp = BusterProjectiles.Instance;
        if (bp == null) return;
        float visualScale = Mathf.Max(0.1f, cfg.falconGigaSpearScale);
        // 【v18 视觉重做】不再纯随机糊屏：按固定分道随波次横向扫过，上下道错半格，
        // 再叠加小抖动/缩放/速度变化，保留 X6 那种“有节奏的针雨”而不是噪点。
        int lanes = Mathf.Max(2, cfg.falconGigaSpearLanes);
        float span = Mathf.Max(0.1f, spread * 2f);
        float laneStep = span / lanes;
        float jitter = Mathf.Max(0f, cfg.falconGigaSpearJitterPx) / BakedSpriteSheet.PixelsPerUnit;
        float scaleVar = Mathf.Clamp01(cfg.falconGigaSpearScaleVariance);
        float speedVar = Mathf.Clamp01(cfg.falconGigaSpearSpeedVariance);
        // 【v177】每波 n 发直接按 span/n 均匀铺满全屏，不再隐含 n == lanes/2 的假设。
        // 旧版 i*laneStep*2 在 PerWave=4 / Lanes=12 时只覆盖左半屏 → 实测"画面一大片空荡"。
        float colStep = span / Mathf.Max(1, n);
        float scan = colStep * 0.37f;
        int wave = _waveIndex++;

        // 【v32 用户定案·针雨重做】
        //  ① 密度：每波只生成 n 发（原上下各 n=12/波 → 现 n=4/波），大幅降低。
        //  ② 分布：按「列」交替方向 —— 偶数列从上往下、奇数列从下往上，
        //     相邻两列方向相反，符合用户「一列往上、下一列往下」的描述。
        //  ③ 速度/尺寸：speed 320→180、scale 1.25→0.70（在 TuningConfig 迁移）。
        if (cfg.falconGigaSpearPattern == 0)
        {
            for (int i = 0; i < n; i++)
            {
                // 列位置：按波次横向扫描 + 等距列步长，n 发铺满 [-spread, +spread)。
                float raw = -spread + wave * scan + i * colStep;
                float ox = ((raw % span) + span) % span - spread + Random.Range(-jitter, jitter);
                bool fromTop = ((i + wave) & 1) == 0;   // 列交替：偶上奇下，波次错开
                float s = visualScale * (1f + Random.Range(-scaleVar, scaleVar));
                float v = cfg.falconGigaSpearSpeed * (1f + Random.Range(-speedVar, speedVar));
                float y = cy + (fromTop ? edgeY : -edgeY);
                bp.SpawnGigaSpear(new Vector2(cx + ox, y), fromTop, v, dmg, s);
            }
        }
        else
        {
            // 旧版随机抖满屏（回退用）
            for (int i = 0; i < n; i++)
            {
                float raw = -spread + wave * scan + i * laneStep;
                float oxTop = ((raw % span) + span) % span - spread + Random.Range(-jitter, jitter);
                float oxBottom = ((raw + laneStep * 0.5f) % span + span) % span - spread + Random.Range(-jitter, jitter);
                float sTop = visualScale * (1f + Random.Range(-scaleVar, scaleVar));
                float sBot = visualScale * (1f + Random.Range(-scaleVar, scaleVar));
                float vTop = cfg.falconGigaSpearSpeed * (1f + Random.Range(-speedVar, speedVar));
                float vBot = cfg.falconGigaSpearSpeed * (1f + Random.Range(-speedVar, speedVar));
                bp.SpawnGigaSpear(new Vector2(cx + oxTop, cy + edgeY), true, vTop, dmg, sTop);
                bp.SpawnGigaSpear(new Vector2(cx + oxBottom, cy - edgeY), false, vBot, dmg, sBot);
            }
        }
    }

    private void Cancel()
    {
        if (!_active) return;
        _active = false;
        _timer = 0f;
        _fixedFrames = 0;
        _sfxPending = false;
        _released = false;
        _waveIndex = 0;

        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearInvulnerability();
        ClearStuckDamageState();
        HeroVisualController.Instance?.CancelGigaPose();
        if (_rb != null)
        {
            _rb.gravityScale = 1f;
            if (_airAtTrigger) _rb.linearVelocity = new Vector2(_rb.linearVelocity.x, Mathf.Min(0f, _rb.linearVelocity.y));
        }
        _log?.LogInfo("[FALCON-GIGA] end");
    }

    private void OnDisable() { if (_active) Cancel(); }

    // ---- 无敌：与天星击 / ZeroGiga 完全同一套 ----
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
