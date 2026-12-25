using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-06】Zero 必杀技统一控制器（用户实机重排按键）：
///   Tenshouha  天照霸  (↑+C)：砸地 → 一道巨型光柱从画面上方降下砸敌，纵向极远、横向很窄（X8）。
///   Messenkou  真·灭闪光(单按C)：砸地 → 地面多处垂直上射光弹（X6 / Shin Messenkou 素材）。
///   Rakuhouha  落凤破  (↓/←/→+C)：砸地 → 从地平线向上扇形喷出能量弹、穿墙、全程无敌（X4）。
///
/// 【第一版实现边界】本机无 X4/X8 的 Zero 大图、X6 帧表也无 giga 动画，
/// 故人物姿势沿用现有帧（不锁帧），特效用程序化 SpriteRenderer（白块拉伸）实现，
/// 让三种效果先跑起来看手感/方向/判定。后续补真实素材再做逐帧对齐。
///
/// 无敌照搬天星击：cState.shadowDashing 位 + NovaInvulnShared Prefix 短路所有伤害通道。
/// 判定盒、目标过滤与 NovaStrikeController.DoHitbox 同一套口径。
/// </summary>
[DefaultExecutionOrder(10002)]
public sealed class ZeroGigaController : MonoBehaviour
{
    public static ZeroGigaController Instance { get; private set; }

    public enum GigaKind { None, Tenshouha, Messenkou, Rakuhouha }

    private enum Phase { None, Slam, Active, Recover }

    private Phase _phase = Phase.None;
    private GigaKind _kind = GigaKind.None;
    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private float _timer;
    private int _dir;
    // 【2026-12-06】第 N 物理帧解锁移动（站定锁只在前 N 帧），无敌不缩短。
    private int _fixedFrames;
    private bool _controlUnlocked;
    // 【v31】震动改为身体第 4 帧(idx=3)一次性触发；清零在 Trigger。
    private bool _gigaShakeFired;

    // ---- 无敌 ----
    private System.Reflection.FieldInfo _shadowDashingField;
    private bool _shadowDashInvulnOn;
    private bool _takeNoDamageOn;
    public bool IsActive => _phase != Phase.None;
    public bool ShadowDashInvulnerabilityOn => _shadowDashInvulnOn;

    // ---- 命中去重（v34）----
    // 去重键已从"整次必杀"下沉到"每个 Fx/弹体"，见 Fx.HitTargets。

    // ---- 程序化特效 ----
    private sealed class Fx
    {
        public GameObject go;
        public SpriteRenderer sr;
        public Vector2 Pos;
        public Vector2 Vel;
        public float Life;
        public float Age;
        public float Width;
        public float Height;
        // 【v60】Width/Height = 视觉尺寸(VisualScale 口径)；HitWidth/HitHeight = 判定尺寸(CharacterScale 口径)。
        // 二者分离，视觉随人偶放大但判定仍保持 1.5 口径，避免隔空打怪回退。
        public float HitWidth;
        public float HitHeight;
        // 判定盒中心相对视觉 Pos 的偏移（天照霸光柱视觉变高后，判定中心要钉回原高度）。
        public Vector2 HitOffset;
        public bool Dead;
        // 【2026-12-06】4 帧循环炮弹动画 / 延迟出现。
        public Sprite[] Frames;      // 非空则按 ShotFps 循环切帧
        public float FrameFps;
        public float Delay;          // 延迟秒数，未到不显示、不移动、不参与判定（真灭闪光错峰）
        // 【2026-12-06】飞离人物后才显示：Delay 期间不动，HideUntilAge 期间照常移动但隐藏。
        // 落凤破炮弹从人物脚底出发，若立刻显示会盖住人物 → 先飞一小段再显现。
        public float HideUntilAge;
        public float FrameScale = 1f; // sprite 自然尺寸的世界缩放倍数（防压扁）
        public bool BehindHero;      // 落凤破炮弹放人物图层后面
        // 【v34】每个弹体/特效各自记录命中过的敌人：同一敌人可被多发各打一次，
        // 但同一个弹体持续存在时不会每帧重复结算。
        public readonly System.Collections.Generic.HashSet<int> HitTargets =
            new System.Collections.Generic.HashSet<int>();
    }
    private readonly List<Fx> _fx = new List<Fx>();

    // ---- 【2026-12-21】幻梦零天照霸：程序化环绕光柱 ----
    // 用户定案：旋转=平移环绕（人物站圆心，6 条光柱沿圆周移动），移动同时闪烁。
    // 先做纯程序化效果，不引入新素材；判定仍由大剑气负责，光柱只做视觉。
    private sealed class PillarFx
    {
        public GameObject go;
        public SpriteRenderer sr;
        public float StartAngleDeg;   // 初始相位（6 柱均分 60°）
        public float WidthFactor;     // 由细到粗：0.70 ~ 1.15
        public float FlickerPhase;    // 闪烁相位错开
        public float BaseAlpha;
        public float X;               // 当前帧光柱中心 X（判定用）
        public float HitWidth;        // 当前帧光柱宽度（判定用）
        public float HitHeight;       // 当前帧光柱高度（判定用，贯穿屏幕）
        public bool Dead;
    }
    private readonly List<PillarFx> _pillars = new List<PillarFx>();
    private float _pillarTime;
    private float _pillarHitTimer;    // 光柱出伤节流计时（1/tenshouhaPillarHitHz 秒一轮）

    private static Sprite _whiteSprite;
    private static Sprite WhiteSprite
    {
        get
        {
            if (_whiteSprite == null)
                _whiteSprite = Sprite.Create(Texture2D.whiteTexture,
                    new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f), 1f);
            return _whiteSprite;
        }
    }

    /// <summary>
    /// 程序化光柱贴图（按用户提供的 Zero 天照霸视频 2~4s 调色）：
    /// 中央亮白核心 + 两侧青色外晕，横向仅外缘渐隐，纵向两端轻微淡出。
    /// 仍是程序化生成，不依赖任何外部素材；PixelsPerUnit=32（贴图边长），
    /// 使 sprite 原始世界尺寸为 1×1，localScale 直接等于目标世界尺寸。
    /// 【2026-12-21 根因】旧值 PPU=1 让 32px 贴图变成 32 世界单位，
    /// 再乘按 world 算出的 localScale → 实际放大 32 倍，整屏泛白。
    /// </summary>
    private static Sprite _pillarSprite;
    private static Sprite PillarSprite
    {
        get
        {
            if (_pillarSprite == null)
            {
                const int w = 32, h = 32;
                var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    name = "ZeroTenshouhaPillar"
                };
                var colors = new Color[w * h];
                Color core = new Color(1f, 1f, 1f, 1f);
                Color mid = new Color(0.88f, 1f, 1f, 1f);
                Color edge = new Color(0.32f, 0.86f, 1f, 1f);
                for (int y = 0; y < h; y++)
                {
                    float v = (y + 0.5f) / h;
                    float end = Mathf.Clamp01(Mathf.Min(v, 1f - v) / 0.06f);
                    float endFade = Mathf.Lerp(0.55f, 1f, Mathf.SmoothStep(0f, 1f, end));
                    for (int x = 0; x < w; x++)
                    {
                        float d = Mathf.Abs((x + 0.5f) / w - 0.5f) * 2f; // 0=中心 1=边缘
                        Color c;
                        float a;
                        if (d < 0.40f)
                        {
                            c = core;
                            a = 1f;
                        }
                        else
                        {
                            float k = Mathf.Clamp01((d - 0.40f) / 0.60f);
                            c = k < 0.5f
                                ? Color.Lerp(mid, edge, k * 2f)
                                : edge;
                            a = 1f - Mathf.SmoothStep(0f, 1f, k);
                        }
                        colors[y * w + x] = new Color(c.r, c.g, c.b, a * endFade);
                    }
                }
                tex.SetPixels(colors);
                tex.Apply();
                _pillarSprite = Sprite.Create(tex, new Rect(0, 0, w, h),
                    new Vector2(0.5f, 0.5f), 32f);
            }
            return _pillarSprite;
        }
    }

    // 【2026-12-06 蓝屏根治 + 素材引入】已删除程序化 OrbSprite：
    // 旧代码 Sprite.Create(tex, ..., pixelsPerUnit=1f) 把 64px 当 64 世界单位，
    // 再乘 localScale 0.56f ≈ 36 世界单位 → 整屏青蓝色 = 用户看到的"全屏蓝屏"。
    // 真灭闪光/落凤破现在共用 X5 Shin Messenkou 真炮弹帧 shot_20~23（BakedSpriteSheet
    // 按 PixelsPerUnit=100 建 Sprite，尺寸天然正确）。天照霸仍用 WhiteSprite 光柱。

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[GIGA] ZeroGigaController initialized");
    }

    /// <summary>由 CombatManager 在 C+方向键分流后调用。</summary>
    public bool Trigger(GigaKind kind, int facingRight)
    {
        if (_phase != Phase.None) return false;
        if (kind == GigaKind.None) return false;

        _hero = HeroController.instance;
        if (_hero == null) return false;
        // 【2026-12-21 用户反馈】幻梦零上加特效攻击(↑+C)必须能在空中释放（人物停空）。
        // 仅此招放开地面限制；其余必杀(真灭闪光/落凤破/普通天照霸)仍只能地面。
        bool genmuTenshouha = kind == GigaKind.Tenshouha && GenmuStateController.Active;
        bool onGround = _hero.cState != null && _hero.cState.onGround;
        if (!onGround && !genmuTenshouha) return false;

        // 【v58】Zero 特殊攻击(必杀)：每次消耗能量（默认10），不足则不发动。
        // 【2026-12-22 用户定案】幻梦零状态下所有特殊攻击都不消耗能量：
        // 幻梦零形态本身已有每秒耗能与命中回能(+2)闭环，特殊攻击再扣一次 spCost 会
        // 让形态瞬间掉出能量门槛。这里对该状态跳过扣除与门槛检查（持续形态耗能照常）。
        float spCost = GenmuStateController.Active ? 0f : TuningConfig.Values.zeroSpecialCost;
        if (!EnergySystem.CanSpend(spCost))
        {
            _log?.LogInfo($"[ENERGY] Zero special DENIED energy={EnergySystem.Current}/{EnergySystem.Max} need={spCost}");
            return false;
        }
        if (spCost > 0f) EnergySystem.Spend(spCost, "zero-special");

        _rb = _hero.GetComponent<Rigidbody2D>();

        _kind = kind;
        _dir = facingRight >= 0 ? 1 : -1;
        _timer = 0f;
        _fixedFrames = 0;
        _controlUnlocked = false;
        _gigaShakeFired = false;
        CancelInvoke(nameof(ShortenGigaShake));
        ClearFx();
        _phase = Phase.Slam;

        // 站定砸地：水平动量归零、锁重力（宿主每物理帧会恢复，FixedUpdate 重锁）。
        if (_rb != null)
        {
            _rb.linearVelocity = new Vector2(0f, 0f);
            _rb.gravityScale = 0f;
        }

        // 朝向对齐触发方向。
        var cs = _hero.cState;
        if (cs != null) cs.facingRight = _dir > 0;

        // 取消冲刺/升龙斩/天星击的速度争夺。
        MegaDashController.Instance?.CancelForNovaStrike();
        ZeroUppercutController.Instance?.Cancel();
        // 清掉上一段旧必杀（雷神掌）残留的身体帧/剑光/特效，避免与真炮弹同屏。
        HeroVisualController.Instance?.CancelSpecialPose();
        // 【2026-12-21 上加特效攻击】↑+C 仅在【幻梦零状态】换成「大光剑剑气」；
        // 普通 Zero 的天照霸保持原版（X5 body_01~11 + flash_13/14 + 光柱），不动。
        // 单按C(真灭闪光)/↓+C(落凤破)也仍用 X5 Shin Messenkou body_01~11 + flash_13/14。
        if (kind == GigaKind.Tenshouha && GenmuStateController.Active)
        {
            HeroVisualController.Instance?.FireGenmuGigaPose();
        }
        else
        {
            var bodyFrames = BakedSpriteSheet.GetZeroGigaBodyFrames();
            var flashFrames = BakedSpriteSheet.GetZeroGigaFlashFrames();
            var vc = TuningConfig.Values;
            HeroVisualController.Instance?.StartGigaPose(bodyFrames, flashFrames, vc.gigaBodyFps, 0f);
        }

        ApplyInvulnerability();
        try { _hero.SetTakeNoDamage(); _takeNoDamageOn = true; } catch { }
        // 【2026-12-06 半透明闪烁根治】去掉 StartInvulnerable(3f)：宿主无敌 shader
        // 会让人物全身半透明闪烁。无敌已由 cState.shadowDashing + NovaInvulnShared
        // Prefix 短路全部伤害通道提供，SetTakeNoDamage 再兜住 hazard，足够。
        // 收尾原有的 StartInvulnerable(0.02f) 也去掉，避免同一闪烁一闪。

        // 【2026-12-07 用户实测】boss_z_PG08_ID03=Zero 特殊武器音；
        // VO_PL01 ID10=特殊攻击角色语音，按 zeroSpecialVoiceChance 随机叠加。
        // 【2026-12-21 用户反馈】幻梦零上加特效攻击改用挥剑音效、且对准挥砍帧——
        // 这里跳过默认必杀音，改由 BeginActive() 在挥砍/释放帧播 ZeroSlash。
        bool genmuGiga = kind == GigaKind.Tenshouha && GenmuStateController.Active;
        if (!genmuGiga) AudioManager.PlayZeroSpecial();
        // 【v31】震动不再在 Trigger 瞬间发出：用户要求对齐身体第 4 帧（idx=3，
        // flash_13 爆发帧）。改由 LateUpdate 读取 HeroVisualController.GigaBodyFrameIndex
        // 后一次性触发，并把原生 BigShake 的 1.0s 时长压到 0.2s（保留原幅度）。
        _log?.LogInfo($"[GIGA] trigger kind={kind} dir={_dir} shake=pending@frame4");
        return true;
    }

    private void FixedUpdate()
    {
        if (_phase == Phase.None || _rb == null) return;
        // 无敌全程重锁到技能结束（不随移动解锁而缩短）。
        if (_shadowDashInvulnOn) ApplyInvulnerability();

        // 【2026-12-21 用户定案】幻梦零 ↑+C 在人物帧(21帧pose≈0.7s)播放完前必须定住、
        // 不被其他输入打断（地面/空中都锁）。用专用锁帧数覆盖 pose 全程，其余必杀沿用原值。
        bool genmuGiga = _kind == GigaKind.Tenshouha && GenmuStateController.Active;
        int unlockAt = genmuGiga
            ? Mathf.Max(1, TuningConfig.Values.genmuGigaControlLockFrames)
            : Mathf.Max(1, TuningConfig.Values.gigaUnlockFrame);
        if (!_controlUnlocked && _fixedFrames >= unlockAt)
        {
            // 【2026-12-06】第 N 物理帧解锁：交还物理控制，允许被其他动作打断/移动。
            _controlUnlocked = true;
            _rb.gravityScale = 1f;
            ClearStuckDamageState();   // 清 no_input，恢复移动输入
            _log?.LogInfo($"[GIGA] control unlocked at frame {_fixedFrames} (invuln stays)");
        }
        if (_controlUnlocked) return;  // 解锁后不再压重力/速度

        // 前 N 帧：站定（宿主每物理帧恢复重力 → 每帧压回 0）。
        _rb.gravityScale = 0f;
        _rb.linearVelocity = new Vector2(0f, 0f);
        _fixedFrames++;
    }

    private void Update()
    {
        if (_phase == Phase.None) return;
        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) { Cancel(); return; }

        float dt = Time.deltaTime;
        _timer += dt;
        TickFx(dt);
        TickPillars(dt);

        var cfg = TuningConfig.Values;
        switch (_phase)
        {
            case Phase.Slam:
                // 【2026-12-21 上加特效攻击】大剑气要等 21 帧 pose 播到挥剑帧(f11)才发，
                // 否则剑气在人物还在蓄力时就飞出去了。
                float slamTime = (_kind == GigaKind.Tenshouha && GenmuStateController.Active)
                    ? Mathf.Max(0.05f, cfg.genmuGigaReleaseDelay)
                    : Mathf.Max(0.05f, cfg.gigaSlamTime);
                if (_timer >= slamTime)
                    BeginActive();
                break;
            case Phase.Active:
                DoHitbox();
                if (_timer >= Mathf.Max(0.05f, cfg.gigaActiveTime))
                    BeginRecover();
                break;
            case Phase.Recover:
                if (_timer >= Mathf.Max(0.05f, cfg.gigaRecoverTime))
                    Cancel();
                break;
        }
    }

    /// <summary>
    /// 【v31】震动对齐身体第 4 帧（0-based idx=3，X5 flash_13 爆发帧）。
    /// DefaultExecutionOrder=10002 保证晚于 HeroVisualController.LateUpdate，
    /// 同帧即可读到最终生效的身体帧号；只触发一次，不再用 Trigger 时间估算。
    /// </summary>
    private void LateUpdate()
    {
        if (_phase == Phase.None || _gigaShakeFired) return;
        // 【2026-12-21】幻梦零状态上加特效攻击改用 21 帧 pose，旧的 X5 body 第4帧震动对齐已不适用，
        // 避免蓄力早期(f3)就震动 → 仅幻梦零 Tenshouha 跳过旧震动。
        // 普通 Zero 天照霸仍用 X5 body，震动照旧。
        if (_kind == GigaKind.Tenshouha && GenmuStateController.Active)
        {
            _gigaShakeFired = true;
            return;
        }
        if (TuningConfig.Values.zeroUppercutLandingShake == 0)
        {
            _gigaShakeFired = true;
            return;
        }
        var visual = HeroVisualController.Instance;
        if (visual == null || visual.GigaBodyFrameIndex < 3) return;

        _gigaShakeFired = true;
        visual.TriggerGameplayCameraShake("BigShake");
        // 原生 BigShake = 1.0s。To Big Shake 状态会先把变量写回 1.0，
        // 所以延迟 0.03s（约 2 帧）再改变量，避免被状态动作覆盖。
        CancelInvoke(nameof(ShortenGigaShake));
        Invoke(nameof(ShortenGigaShake), 0.03f);
        _log?.LogInfo($"[GIGAshake] fired at body frame 4 (idx=3) cue=BigShake target={Mathf.Max(0.05f, TuningConfig.Values.zeroGigaShakeSeconds):0.00}s");
    }

    /// <summary>
    /// 保留 BigShake 原生幅度(0.5)，只把 FSM 计时变量压短。
    /// CameraShake FSM 实测：ShakingBig 的 ShakePositionV2 Extents=0.5/0.5，
    /// FloatAdd 每帧 -1×dt，FloatCompare 在 Big Shake Time <= 0 时发 DoneShaking。
    /// </summary>
    private void ShortenGigaShake()
    {
        if (_phase == Phase.None) return;
        try
        {
            var gc = GameCameras.SilentInstance;
            var fsm = gc != null ? gc.cameraShakeFSM : null;
            if (fsm == null || fsm.FsmVariables == null) return;
            var f = fsm.FsmVariables.FindFsmFloat("Big Shake Time");
            if (f == null)
            {
                _log?.LogWarning("[GIGAshake] FSM variable 'Big Shake Time' missing");
                return;
            }
            float sec = Mathf.Max(0.05f, TuningConfig.Values.zeroGigaShakeSeconds);
            f.Value = sec;
            _log?.LogInfo($"[GIGAshake] BigShake Time -> {sec:0.00}s (native 1.00s)");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[GIGAshake] shorten failed: {e.Message}");
        }
    }

    private void BeginActive()
    {
        _phase = Phase.Active;
        _timer = 0f;
        var cfg = TuningConfig.Values;
        Vector2 center = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.DollCenterWorld
            : (Vector2)_hero.transform.position;

        switch (_kind)
        {
            case GigaKind.Tenshouha:
                // 【2026-12-21 用户纠正】幻梦零 ↑+C 只发大剑气，不加光柱；
                // 6 条环绕光柱属于【普通 Zero 天照霸】，替换原单道白光柱。
                if (GenmuStateController.Active)
                {
                    // 挥剑音效对准挥砍帧（=大剑气释放帧 BeginActive）。
                    AudioManager.Play(AudioManager.ZeroSlash);
                    SpawnGenmuGigaWave(center, cfg);
                }
                else if (cfg.tenshouhaPillarsEnabled > 0)
                {
                    SpawnTenshouhaOrbitPillars(cfg);
                }
                else SpawnTenshouhaBeam(center, cfg);
                break;
            case GigaKind.Messenkou:
                SpawnMessenkouShots(center, cfg);
                break;
            case GigaKind.Rakuhouha:
                SpawnRakuhouhaShots(center, cfg);
                break;
        }
        _log?.LogInfo($"[GIGA] active kind={_kind} center={center} fx={_fx.Count}");
    }

    /// <summary>天照霸：一道巨型光柱从画面上方降下，纵向极远、横向很窄。持续整段 Active。</summary>
    private void SpawnTenshouhaBeam(Vector2 center, TuningValues cfg)
    {
        var hv = HeroVisualController.Instance;
        float visScale = hv != null ? hv.VisualScale : 1f;
        float hitScale = hv != null ? hv.CharacterScale : 1f;
        // 【v60】视觉跟随放大后的人偶；判定盒仍钉在 1.5 口径，避免隔空打怪回退。
        float visUnit = visScale / BakedSpriteSheet.PixelsPerUnit;
        float hitUnit = hitScale / BakedSpriteSheet.PixelsPerUnit;
        float w = Mathf.Max(0.2f, cfg.gigaBeamWidthPx * visUnit);
        float h = Mathf.Max(2f, cfg.gigaBeamHeightPx * visUnit);
        // 光柱中心对齐角色 X，底边贴角色脚底附近，整段覆盖头顶极远。
        float y = center.y + h * 0.5f - 0.5f;
        var fx = AddFx(new Vector2(center.x, y), new Vector2(w, h),
                       new Color(0.75f, 0.95f, 1f, 0.95f), Mathf.Max(0.1f, cfg.gigaActiveTime), false);
        fx.Width = w; fx.Height = h;
        float hw = Mathf.Max(0.2f, cfg.gigaBeamWidthPx * hitUnit);
        float hh = Mathf.Max(2f, cfg.gigaBeamHeightPx * hitUnit);
        float hitY = center.y + hh * 0.5f - 0.5f;
        fx.HitWidth = hw; fx.HitHeight = hh;
        // 判定中心钉回旧口径高度：视觉顶点上移，但判定底边仍在原来的脚底位置。
        fx.HitOffset = new Vector2(0f, hitY - y);
        _beamCenter = new Vector2(center.x, hitY);
        _beamSize = new Vector2(hw, hh);
    }
    private Vector2 _beamCenter;
    private Vector2 _beamSize;

    /// <summary>
    /// 【2026-12-21 上加特效攻击】大光剑剑气：从角色手部前方朝面向发射一道独立大剑气。
    /// 与人物 pose 分离，飞行距离只由 speed/life 决定（原版连接点4：バスターR）。
    /// 伤害用 gigaDamage 口径；命中判定走 BusterProjectiles 自己的投射物逻辑。
    /// </summary>
    private void SpawnGenmuGigaWave(Vector2 center, TuningValues cfg)
    {
        var hv = HeroVisualController.Instance;
        float visScale = hv != null ? hv.VisualScale : 1f;

        // 【v148 用户定案】X 以人物位置为准，Y 固定在【屏幕中间】（相机 Y）：
        // 12-21 曾把 X/Y 全钉在相机位置（人物在画面边缘时剑气凭空从屏幕中间冒出），
        // v147 又全改回人物中心；这次只取相机 Y，X 仍跟人物手部，兼顾两者。
        Camera cam = Camera.main != null ? Camera.main : Camera.current;
        if (cam == null) cam = UnityEngine.Object.FindFirstObjectByType<Camera>();
        float originY = cam != null ? cam.transform.position.y : center.y;
        Vector2 origin = new Vector2(center.x, originY);

        float offX = 26f / BakedSpriteSheet.PixelsPerUnit * visScale;
        float offY = cfg.genmuGigaWaveYOffsetPx / BakedSpriteSheet.PixelsPerUnit * visScale;
        Vector2 from = new Vector2(origin.x + _dir * offX, origin.y + offY);
        float speed = Mathf.Max(1f, cfg.genmuGigaWaveSpeed);
        float life = Mathf.Max(0.1f, cfg.genmuGigaWaveLife);
        int dmg = Mathf.Max(1, cfg.genmuGigaWaveDamage);
        float scale = 2.2f;  // 大月牙相对标准弹的放大
        BusterProjectiles.Instance?.SpawnGenmuBigWave(from, _dir > 0, dmg, speed, life, scale);
        _log?.LogInfo($"[GENMU] giga big wave from={from} dir={_dir} dmg={dmg} speed={speed:0.0} life={life:0.00}");
    }

    /// <summary>
    /// 【2026-12-21 用户定案】普通 Zero 天照霸程序化光柱：
    /// 6 条青白光柱以人物为圆心，沿圆周【平移环绕】（不是自转）；
    /// 宽度由细到粗，环绕过程中各自闪烁。光柱贯穿屏幕。
    /// 【2026-12-22】补上伤害：tenshouhaPillarDamage=10，出伤频率 tenshouhaPillarHitHz=3 次/秒。
    /// </summary>
    private void SpawnTenshouhaOrbitPillars(TuningValues cfg)
    {
        ClearPillars();
        // 设成正好一个间隔：下一帧 TickPillars 填好几何后立即出第一波，之后稳定按 3Hz 节流。
        _pillarHitTimer = 1f / Mathf.Max(0.1f, cfg.tenshouhaPillarHitHz);

        int count = Mathf.Max(1, cfg.tenshouhaPillarCount);
        var heroMesh = _hero != null ? _hero.GetComponent<MeshRenderer>() : null;
        int heroOrder = heroMesh != null ? heroMesh.sortingOrder : 60;
        int layer = heroMesh != null ? heroMesh.sortingLayerID : 0;

        // 由细到粗：第 1 条略细，第 6 条略粗；按视频 2~4s 的柱宽收敛，不再极端悬殊。
        float minFactor = 0.70f, maxFactor = 1.15f;
        for (int i = 0; i < count; i++)
        {
            float t = count > 1 ? (float)i / (count - 1) : 0f;
            var go = new GameObject("Zero Tenshouha Pillar");
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = PillarSprite;
            // 【2026-12-21 用户定案】前后层级每帧按环绕相位动态切换（见 TickPillars）：
            // 右→左半圈在人物前(sortingOrder=人物+6)，左→右半圈在人物后(同人物 order + z 更大，与气焰同口径)。
            // 这里只给初始值，Tick 第一帧即覆盖。
            sr.sortingLayerID = layer;
            sr.sortingOrder = heroOrder + 6;
            go.transform.position = new Vector3(0f, 0f, 0f);
            // 初始全隐藏，等 TickPillars 第一帧统一上位置/颜色/尺寸。
            sr.enabled = false;
            _pillars.Add(new PillarFx
            {
                go = go,
                sr = sr,
                StartAngleDeg = 360f * i / count,
                WidthFactor = Mathf.Lerp(minFactor, maxFactor, t),
                FlickerPhase = (float)i / count,
                BaseAlpha = Mathf.Clamp01(cfg.tenshouhaPillarAlpha)
            });
        }
        _log?.LogInfo($"[TENSHOUHA] orbit pillars spawned count={count} radius={cfg.tenshouhaOrbitRadiusPx:0} speed={cfg.tenshouhaOrbitSpeedDegPerSec:0} hz={cfg.tenshouhaFlickerHz:0} dmg={cfg.tenshouhaPillarDamage} hitHz={cfg.tenshouhaPillarHitHz:0.00}");
    }

    /// <summary>每帧更新环绕位置、宽度成长与闪烁。光柱保持竖直，只平移不旋转。</summary>
    private void TickPillars(float dt)
    {
        if (_pillars.Count == 0) return;
        var cfg = TuningConfig.Values;
        if (cfg.tenshouhaPillarsEnabled <= 0) { ClearPillars(); return; }
        // 光柱只属于普通 Zero 天照霸；中途切入幻梦零时同步消失，不留残影。
        if (_kind == GigaKind.Tenshouha && GenmuStateController.Active) { ClearPillars(); return; }

        _pillarTime += dt;
        float t = _pillarTime;
        var hv = HeroVisualController.Instance;
        float visScale = hv != null ? hv.VisualScale : 1f;
        float unit = visScale / BakedSpriteSheet.PixelsPerUnit;
        Vector2 center = _hero != null
            ? (Vector2)_hero.transform.position
            : (hv != null ? hv.DollCenterWorld : Vector2.zero);

        float radius = Mathf.Max(0.1f, cfg.tenshouhaOrbitRadiusPx * unit);
        float speed = cfg.tenshouhaOrbitSpeedDegPerSec;
        float hz = Mathf.Max(0.1f, cfg.tenshouhaFlickerHz);
        float screenH = GetCameraWorldHeight();
        // 【2026-12-21 用户反馈"部分光柱没到顶"】光柱是竖直长条，Y 不再跟着 sin 圆周起伏，
        // 统一钉在角色中心高度，高度按相机世界高度取满并上下各留 1 屏余量 → 任何相位都贯穿整屏。
        float height = screenH * 3f + 4f;
        float baseY = center.y;
        float grow = Mathf.Lerp(0.55f, 1f, Mathf.Clamp01(t / 0.18f));

        var heroMesh = _hero != null ? _hero.GetComponent<MeshRenderer>() : null;
        int heroOrder = heroMesh != null ? heroMesh.sortingOrder : 60;
        float heroZ = _hero != null ? _hero.transform.position.z : 0f;
        // alpha 不降（用户要求）：始终用配置的不透明度；闪烁改走颜色亮度 RGB，不碰 alpha。
        float alpha = Mathf.Clamp01(cfg.tenshouhaPillarAlpha);

        for (int i = 0; i < _pillars.Count; i++)
        {
            var p = _pillars[i];
            if (p.Dead || p.go == null) continue;
            float angle = (p.StartAngleDeg + t * speed) * Mathf.Deg2Rad;
            // 水平环绕：X 沿圆周左右移动；Y 固定角色中心高度，保证到顶到底。
            float x = center.x + Mathf.Cos(angle) * radius;
            float sinA = Mathf.Sin(angle);

            // 【用户定案】单个光柱：右→左(sin>=0)在人物前；左→右(sin<0)在人物后。
            // speed 为正=逆时针：angle 0→180 时 cos 从 +1 到 -1（右→左）且 sin>=0 → 前；
            // angle 180→360 时 cos 从 -1 到 +1（左→右）且 sin<0 → 后。与气焰同口径：
            // 后 = sortingOrder 同人物 + z 更大(0.0015)，前 = sortingOrder 人物+6。
            // 切换发生在最左/最右极值点(sin≈0)，此时光柱离人物最远，视觉上无跳变。
            bool front = sinA >= 0f;
            p.sr.sortingOrder = front ? heroOrder + 6 : heroOrder;
            float z = front ? heroZ - 0.0015f : heroZ + 0.0015f;
            p.go.transform.position = new Vector3(x, baseY, z);

            float w = Mathf.Max(0.02f, cfg.tenshouhaPillarBaseWidthPx * unit * p.WidthFactor * grow);
            p.go.transform.localScale = new Vector3(w, height, 1f);
            // 判定几何与视觉同步（光柱竖直贯穿屏幕，判定高度同视觉高度）。
            p.X = x;
            p.HitWidth = w;
            p.HitHeight = height;

            // 闪烁只改亮度 RGB，alpha 恒为配置值（不降低不透明度）。
            float wave = Mathf.Sin(2f * Mathf.PI * (hz * t + p.FlickerPhase));
            float bright = Mathf.Lerp(0.72f, 1f, (wave * 0.5f + 0.5f));
            float cut = Mathf.Sin(2f * Mathf.PI * (hz * 0.27f * t + p.FlickerPhase * 1.7f));
            if (cut > 0.90f) bright *= 0.72f;
            p.sr.color = new Color(bright, bright, bright, alpha);
            if (!p.sr.enabled) p.sr.enabled = true;
        }

        // 【2026-12-22】按固定频率出伤（tenshouhaPillarHitHz，默认 3 次/秒）：
        // 每条光柱独立结算——同一波内同一敌人被 N 条柱覆盖就吃 N×10 点，
        // 不做跨柱伤害计数限制；低帧率时限制 timer 不超过一个间隔，不积压连发。
        float hitInterval = 1f / Mathf.Max(0.1f, cfg.tenshouhaPillarHitHz);
        _pillarHitTimer += dt;
        if (_pillarHitTimer >= hitInterval)
        {
            _pillarHitTimer = Mathf.Min(_pillarHitTimer - hitInterval, hitInterval);
            DoPillarHitbox(cfg, center);
        }
    }

    /// <summary>
    /// 天照霸环绕光柱出伤波：按当前各柱位置/宽度做全屏竖直 OverlapBox，
    /// 命中统一走 DamageService.Hit（伤害 tenshouhaPillarDamage=10）。
    /// 每条光柱独立结算（同一柱的多个 collider 对同一目标仍只算一次），
    /// 不做跨柱伤害计数限制；频率由 TickPillars 的 hitInterval 控制。
    /// </summary>
    private void DoPillarHitbox(TuningValues cfg, Vector2 center)
    {
        if (_pillars.Count == 0 || _hero == null) return;
        int dmg = Mathf.Max(1, cfg.tenshouhaPillarDamage);
        float hitboxScale = Mathf.Max(0.1f, cfg.gigaHitboxScale);
        for (int i = 0; i < _pillars.Count; i++)
        {
            var p = _pillars[i];
            if (p.Dead || p.go == null || p.HitWidth <= 0f || p.HitHeight <= 0f) continue;
            // 去重范围仅限本柱：同一柱的 hurtbox/外层盒归属同一个敌人时只算一次，
            // 不同柱之间各自独立打出 10 点，不做全局伤害计数限制。
            var hitThisPillar = new HashSet<int>();
            Vector2 size = new Vector2(p.HitWidth * hitboxScale, p.HitHeight);
            Collider2D[] found = Physics2D.OverlapBoxAll(new Vector2(p.X, center.y), size, 0f);
            for (int k = 0; k < found.Length; k++)
            {
                GameObject hitTarget;
                if (!TryResolveHitTarget(found[k], out hitTarget)) continue;
                int id = hitTarget.GetInstanceID();
                if (!hitThisPillar.Add(id)) continue;
                // 光柱在人物右侧 → 向左击退(180)，在左侧 → 向右击退(0)。
                float angle = p.X >= center.x ? 180f : 0f;
                DamageService.Hit(hitTarget, dmg, angle, melee: true,
                                  stun: cfg.gigaStun, ignoreInvulnerable: true, noEnergy: true);
            }
        }
    }

    /// <summary>取当前相机纵向世界高度；正交相机直接用 orthographicSize，透视相机按距离估算。</summary>
    private static float GetCameraWorldHeight()
    {
        Camera cam = Camera.main != null ? Camera.main : Camera.current;
        if (cam == null) cam = UnityEngine.Object.FindFirstObjectByType<Camera>();
        if (cam == null) return 14f;
        if (cam.orthographic) return Mathf.Max(4f, cam.orthographicSize * 2f);
        float dist = cam.transform.position.z + 10f;
        return Mathf.Max(4f, 2f * Mathf.Abs(dist) * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
    }

    /// <summary>
    /// 【2026-12-06 三次重做】真·灭闪光（X5 Shin Messenkou）：
    /// 原版 = 人物脚底地面先喷出 ground_15~19 地面特效一次，随后炮弹从该处升起。
    /// 9 枚，中心先出，两侧按 |i-center| 依次延迟出现（参考图：中心最高、两侧依次变矮，
    /// 是"出现时间差"造成的高度差，不是不同射程）。炮弹 shot_20~23 四帧循环播放。
    /// </summary>
    private void SpawnMessenkouShots(Vector2 center, TuningValues cfg)
    {
        int count = Mathf.Max(1, cfg.gigaMessenkouCount);
        // 【v60】视觉/判定分离：视觉 VisualScale，判定 CharacterScale。
        var hv = HeroVisualController.Instance;
        float visScale = hv != null ? hv.VisualScale : 1f;
        float hitScale = hv != null ? hv.CharacterScale : 1f;
        float spread = Mathf.Max(0.5f, cfg.gigaMessenkouSpread);
        float speed = Mathf.Max(1f, cfg.gigaShotSpeed);
        float stagger = Mathf.Max(0f, cfg.gigaMessenkouStagger);
        float groundY = center.y - 1f;
        var frames = BakedSpriteSheet.GetZeroGigaShotFrames();
        int centerIdx = (count - 1) / 2;
        for (int i = 0; i < count; i++)
        {
            float t = count == 1 ? 0.5f : i / (float)(count - 1);
            float x = center.x + (t - 0.5f) * spread;
            float delay = Mathf.Abs(i - centerIdx) * stagger;
            // 地面特效：每处炮弹升起处播放一次（短寿命、不移动）。
            SpawnGroundBurst(new Vector2(x, groundY), cfg, delay, visScale, hitScale);
            // 炮弹：延迟后出现，4 帧循环。
            SpawnShotFrames(new Vector2(x, groundY), frames, new Vector2(0f, speed), 0f,
                            visScale, hitScale, cfg, delay, false, 1f, 0f, Mathf.Max(0.2f, cfg.gigaActiveTime) + 0.5f);
        }
    }

    /// <summary>落凤破(X4)：9 颗炮弹以脚底为圆心沿完整上半圆等角铺开、径向飞出。
    /// 与真灭闪光共用 shot_20~23 四帧循环炮弹；地面特效在中心升起处播一次；
    /// 炮弹图层放人物后面（sortingOrder -1）；弹体沿径向旋转（默认尖头朝上）。</summary>
    private void SpawnRakuhouhaShots(Vector2 center, TuningValues cfg)
    {
        int count = Mathf.Max(2, cfg.gigaRakuhouhaCount);
        // 【v60】视觉/判定分离：视觉 VisualScale，判定 CharacterScale。
        var hv = HeroVisualController.Instance;
        float visScale = hv != null ? hv.VisualScale : 1f;
        float hitScale = hv != null ? hv.CharacterScale : 1f;
        float speed = Mathf.Max(1f, cfg.gigaShotSpeed);
        float spread = Mathf.Clamp(cfg.gigaRakuhouhaSpreadDeg, 1f, 180f);
        float groundY = center.y - 1f;
        var frames = BakedSpriteSheet.GetZeroGigaShotFrames();
        float mag = Mathf.Max(0.5f, cfg.gigaRakuhouhaOrbPx / 26f);  // 原弹宽约26px → 目标口径
        // 【2026-12-06】炮弹飞离人物后才显示：从脚底出发立刻显示会盖住人物，
        // 用 HideUntilAge 让弹先飞一小段（照常移动但不显示/不判定），再显现。
        float hideTime = Mathf.Max(0f, cfg.gigaRakuhouhaHideTime);
        SpawnGroundBurst(new Vector2(center.x, groundY), cfg, 0f, visScale, hitScale);
        for (int i = 0; i < count; i++)
        {
            float t = count == 1 ? 0.5f : i / (float)(count - 1);
            float angDeg = 90f + spread * (0.5f - t);
            float ang = angDeg * Mathf.Deg2Rad;
            float vx = Mathf.Cos(ang);   // 左右都有，不乘 _dir
            float vy = Mathf.Sin(ang);   // 恒 >=0，不下钻地
            SpawnShotFrames(new Vector2(center.x, groundY), frames, new Vector2(vx, vy) * speed,
                            angDeg - 90f, visScale, hitScale, cfg, 0f, true, mag, hideTime,
                            Mathf.Max(0.3f, cfg.gigaActiveTime) + 0.6f);
        }
    }

    /// <summary>地面升起特效 ground_15~19，在炮弹出现处播放一次。</summary>
    private void SpawnGroundBurst(Vector2 pos, TuningValues cfg, float delay, float visScale, float hitScale)
    {
        var frames = BakedSpriteSheet.GetZeroGigaGroundFrames();
        if (frames == null || frames.Length == 0) return;
        Sprite sp = frames[0];
        // sprite 自然尺寸 = rect/PPU；localScale 只乘角色缩放（不再把世界尺寸当缩放 → 防压扁）。
        Vector2 natural = new Vector2(sp.rect.width, sp.rect.height) / BakedSpriteSheet.PixelsPerUnit;
        float mag = Mathf.Max(0.8f, cfg.gigaGroundFxScale);
        var fx = AddFx(pos, natural, Color.white, Mathf.Max(0.08f, cfg.gigaGroundFxTime), false);
        fx.sr.sprite = sp;
        fx.Frames = frames;
        fx.FrameFps = Mathf.Max(1f, cfg.gigaGroundFxFps);
        // 【v60】视觉随人偶放大；判定盒仍按旧口径(CharacterScale)算，DoSweep 用 HitWidth/HitHeight。
        fx.FrameScale = visScale * mag;
        fx.Delay = delay;
        fx.Width = natural.x * visScale * mag; fx.Height = natural.y * visScale * mag;
        fx.HitWidth = natural.x * hitScale * mag; fx.HitHeight = natural.y * hitScale * mag;
    }

    /// <summary>
    /// 生成一发循环炮弹。关键根治：sprite 已按 PixelsPerUnit=100 建好自然世界尺寸，
    /// localScale 只能乘"角色缩放 × 放大倍数"，绝不把 size 当 localScale
    /// （旧代码 26px→0.26 后又 ×0.26 = 宽被压成 1/4 = 用户所见"压扁"）。
    /// </summary>
    private void SpawnShotFrames(Vector2 pos, Sprite[] frames, Vector2 vel, float rotateDeg,
                                 float visScale, float hitScale, TuningValues cfg, float delay, bool behindHero,
                                 float mag, float hideTime, float life)
    {
        Sprite sp = frames != null && frames.Length > 0 ? frames[0] : null;
        Vector2 natural = sp != null
            ? new Vector2(sp.rect.width, sp.rect.height) / BakedSpriteSheet.PixelsPerUnit
            : new Vector2(Mathf.Max(0.12f, cfg.gigaShotWidthPx),
                          Mathf.Max(0.4f, cfg.gigaShotHeightPx)) / BakedSpriteSheet.PixelsPerUnit;
        var fx = AddFx(pos, natural, Color.white, life, behindHero);
        if (sp != null)
        {
            fx.sr.sprite = sp;
            fx.Frames = frames;
            fx.FrameFps = Mathf.Max(1f, cfg.gigaShotFps);
            if (Mathf.Abs(rotateDeg) > 0.01f)
                fx.go.transform.rotation = Quaternion.Euler(0f, 0f, rotateDeg);
        }
        // 【v60】视觉随人偶放大；判定盒按旧口径(CharacterScale)，DoSweep 用 HitWidth/HitHeight。
        fx.FrameScale = visScale * mag;
        fx.Delay = delay;
        fx.HideUntilAge = hideTime;
        fx.Vel = vel;
        fx.Width = natural.x * visScale * mag; fx.Height = natural.y * visScale * mag;
        fx.HitWidth = natural.x * hitScale * mag; fx.HitHeight = natural.y * hitScale * mag;
        // 延迟出场的弹先隐藏，TickFx 到点才显示。
        if (delay > 0f && fx.sr != null) fx.sr.enabled = false;
        // 飞离人物期：照常移动但隐藏（与 Delay 不同，HideUntilAge 不冻结位置）。
        if (hideTime > 0f && fx.sr != null) fx.sr.enabled = false;
    }

    private Fx AddFx(Vector2 pos, Vector2 size, Color color, float life, bool behindHero)
    {
        var go = new GameObject("ZeroGiga FX");
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = WhiteSprite;
        sr.color = color;
        var heroMesh = _hero != null ? _hero.GetComponent<MeshRenderer>() : null;
        sr.sortingLayerID = heroMesh != null ? heroMesh.sortingLayerID : 0;
        // 【2026-12-06 遮挡根治】旧值 -1 让炮弹落到地形层后面被场景挡住；
        // 改为可配偏移（默认 +2：视觉贴身但稳定在前）。地面特效/光柱/真灭闪光仍 +6。
        int order = behindHero ? TuningConfig.Values.gigaRakuhouhaSortOffset : 6;
        sr.sortingOrder = heroMesh != null ? heroMesh.sortingOrder + order : (behindHero ? 42 : 60);
        go.transform.position = new Vector3(pos.x, pos.y, 0f);
        // 白块光柱（无 Frames）沿用旧口径：size 即世界尺寸；真素材由 SpawnShot/SpawnGround 覆写 FrameScale。
        go.transform.localScale = new Vector3(size.x, size.y, 1f);
        var fx = new Fx { go = go, sr = sr, Pos = pos, Life = life, Age = 0f, Width = size.x, Height = size.y };
        _fx.Add(fx);
        return fx;
    }

    private void TickFx(float dt)
    {
        for (int i = 0; i < _fx.Count; i++)
        {
            var fx = _fx[i];
            if (fx.Dead) continue;
            fx.Age += dt;
            // 延迟出场：未到点不移动、不显示、不参与判定。
            if (fx.Age < fx.Delay) continue;
            float age = fx.Age - fx.Delay;
            // 【2026-12-06】飞离人物期：照常移动位置（不冻结），但保持隐藏。
            // 到 HideUntilAge 才显现，避免炮弹生成瞬间叠在人物身上遮挡。
            fx.Pos += fx.Vel * dt;
            if (fx.go != null) fx.go.transform.position = new Vector3(fx.Pos.x, fx.Pos.y, 0f);
            bool hiddenByFlyOut = age < fx.HideUntilAge;
            if (fx.sr != null)
            {
                if (hiddenByFlyOut) fx.sr.enabled = false;
                else if (!fx.sr.enabled) fx.sr.enabled = true;
            }
            // 4 帧循环：炮弹与地面特效都按各自帧率切帧。
            if (fx.Frames != null && fx.Frames.Length > 0 && fx.sr != null)
            {
                int idx = Mathf.FloorToInt(age * fx.FrameFps) % fx.Frames.Length;
                if (fx.sr.sprite != fx.Frames[idx]) fx.sr.sprite = fx.Frames[idx];
                if (fx.go != null)
                {
                    float s = fx.FrameScale;
                    fx.go.transform.localScale = new Vector3(s, s, 1f);
                }
            }
            // 天照霸光柱：整段常驻，尾部淡出；其它弹到寿命销毁。
            if (fx.Age >= fx.Life)
            {
                fx.Dead = true;
                // 【2026-12-06】旧代码只标记 Dead 却不隐藏 GameObject，
                // 地面特效末帧一直留在画面上="不消失/尾帧停顿"。播完立即隐藏。
                if (fx.go != null) fx.go.SetActive(false);
                continue;
            }
            if (fx.sr != null && (_kind == GigaKind.Tenshouha))
            {
                float a = Mathf.Clamp01((fx.Life - fx.Age) / 0.2f);
                fx.sr.color = new Color(0.75f, 0.95f, 1f, a);
            }
        }
    }

    private void ClearFx()
    {
        for (int i = 0; i < _fx.Count; i++)
            if (_fx[i].go != null) Destroy(_fx[i].go);
        _fx.Clear();
        ClearPillars();
    }

    private void ClearPillars()
    {
        for (int i = 0; i < _pillars.Count; i++)
            if (_pillars[i].go != null) Destroy(_pillars[i].go);
        _pillars.Clear();
        _pillarTime = 0f;
        _pillarHitTimer = 0f;
    }

    /// <summary>
    /// 目标过滤：与 DoHitbox 同一套口径，排除主角、感知/地形/拾取盒与死亡敌人，
    /// 只保留 HealthManager 或 IHitResponder 宿主。
    /// </summary>
    private static bool TryResolveHitTarget(Collider2D col, out GameObject hitTarget)
    {
        hitTarget = null;
        if (col == null) return false;
        if (col.GetComponentInParent<HeroController>() != null) return false;
        string cn = col.name;
        if (cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            cn.IndexOf("Alert", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            cn.IndexOf("Detector", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            cn.Contains("Terrain Box") || cn.Contains("Physics Pusher") ||
            cn.Contains("Pickup") || cn.Contains("Check"))
            return false;
        if (col.GetComponentInParent<CurrencyObjectBase>() != null) return false;
        var hm = col.GetComponentInParent<HealthManager>();
        if (hm != null)
        {
            if (hm.isDead) return false;
            hitTarget = hm.gameObject;
            return true;
        }
        var all = col.GetComponentsInParent<MonoBehaviour>(true);
        for (int r = 0; r < all.Length; r++)
            if (all[r] is IHitResponder) { hitTarget = all[r].gameObject; return true; }
        return false;
    }

    /// <summary>每帧对当前所有特效盒做判定（去重），命中统一走 DamageService.Hit。</summary>
    private void DoHitbox()
    {
        if (_hero == null) return;
        var cfg = TuningConfig.Values;
        // 环绕光柱分支的伤害由 DoPillarHitbox 按 3Hz 结算，不重复走 _fx 判定。
        if (_kind == GigaKind.Tenshouha && !GenmuStateController.Active && cfg.tenshouhaPillarsEnabled > 0)
            return;
        int dmg = Mathf.Max(1, cfg.gigaDamage);

        for (int f = 0; f < _fx.Count; f++)
        {
            var fx = _fx[f];
            if (fx.Dead) continue;
            if (fx.Age < fx.Delay || (fx.sr != null && !fx.sr.enabled)) continue;  // 延迟/飞离人物期不判定
            // 【v60】判定一律用 HitWidth/HitHeight(旧 CharacterScale 口径)，绝不用放大后的视觉 Width/Height。
            // 旧特效（未显式赋值 HitWidth）回退到 Width/Height，兼容历史存档/路径。
            float hw = fx.HitWidth > 0f ? fx.HitWidth : fx.Width;
            float hh = fx.HitHeight > 0f ? fx.HitHeight : fx.Height;
            Vector2 size = new Vector2(hw, hh) * Mathf.Max(0.1f, cfg.gigaHitboxScale);
            Vector2 hitCenter = fx.Pos + fx.HitOffset;
            // 弹体扫掠：高速时补采样，避免穿过敌人。
            Collider2D[] found = Physics2D.OverlapBoxAll(hitCenter, size, 0f);
            for (int i = 0; i < found.Length; i++)
            {
                GameObject hitTarget;
                if (!TryResolveHitTarget(found[i], out hitTarget)) continue;
                int id = hitTarget.GetInstanceID();
                // 【v34 用户定案】不再"同一敌人一次必杀只结算一次"：
                // 按敌人碰到球的数量逐发结算，每发 gigaDamage=50；
                // 同一弹体/光柱对同一敌人仍只算一次（HitTargets 跟随 Fx 生命周期）。
                if (!fx.HitTargets.Add(id)) continue;
                float angle = fx.Vel.x >= 0f ? 0f : 180f;
                // 落凤破穿墙、天照霸/灭闪光是光柱光弹——都不被地形挡，判定只看目标。
                // 忽略目标命中无敌帧，保证同一次必杀里多颗球能逐发结算。
                // 【v58】Zero 必杀=特殊攻击，命中不回能
                DamageService.Hit(hitTarget, dmg, angle, melee: true,
                                  stun: cfg.gigaStun, ignoreInvulnerable: true, noEnergy: true);
            }
        }
    }

    private void BeginRecover()
    {
        _phase = Phase.Recover;
        _timer = 0f;
        ClearFx();
    }

    private void Cancel()
    {
        _phase = Phase.None;
        _kind = GigaKind.None;
        _timer = 0f;
        // 【v31】技能提前结束/被打断时不要再回头改相机 FSM 变量。
        CancelInvoke(nameof(ShortenGigaShake));
        ClearFx();
        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearInvulnerability();
        ClearStuckDamageState();
        HeroVisualController.Instance?.CancelGigaPose();
        // 交还重力与速度控制。
        if (_rb != null) _rb.gravityScale = 1f;
        // 不再 StartInvulnerable(0.02f)：那是宿主半透明闪烁的直接来源。
    }

    private void OnDisable() { if (_phase != Phase.None) Cancel(); }

    // ---- 无敌（照搬 NovaStrike）----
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
                if (cstate == null) return;
                _shadowDashingField = cstate.GetType().GetField("shadowDashing",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            if (_shadowDashingField == null) return;
            var f = typeof(HeroController).GetField("cState",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            object cs = f?.GetValue(_hero);
            if (cs == null) return;
            _shadowDashingField.SetValue(cs, true);
            _shadowDashInvulnOn = true;
        }
        catch { }
    }

    private void ClearInvulnerability()
    {
        try
        {
            if (_shadowDashInvulnOn && _shadowDashingField != null && _hero != null)
            {
                var f = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                _shadowDashingField.SetValue(f?.GetValue(_hero), false);
            }
        }
        catch { }
        _shadowDashInvulnOn = false;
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
            if (cs != null)
            {
                var t = cs.GetType();
                string[] flags = { "recoiling", "recoilFrozen", "hazardDeath" };
                for (int i = 0; i < flags.Length; i++)
                {
                    var ff = t.GetField(flags[i],
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (ff != null && ff.FieldType == typeof(bool)) ff.SetValue(cs, false);
                }
            }
            // 【2026-12-06 技能后无法移动根治】shadowDashing 解锁后宿主可能停在
            // hero_state="no_input"，输入被吞 = 玩家短时间无法移动。照搬 NovaStrike
            // ClearStuckDamageState：no_input 且非死亡/复活中 → 强制回 idle。
            var hs = typeof(HeroController).GetField("hero_state",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (hs != null)
            {
                object v = hs.GetValue(_hero);
                bool hazardRespawning = false;
                if (_hero.cState != null)
                {
                    var hf2 = _hero.cState.GetType().GetField("hazardRespawning",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (hf2 != null) hazardRespawning = (bool)hf2.GetValue(_hero.cState);
                }
                if (v != null && v.ToString() == "no_input" && !hazardRespawning && !_hero.cState.dead)
                    hs.SetValue(_hero, System.Enum.Parse(v.GetType(), "idle"));
            }
        }
        catch { }
    }
}
