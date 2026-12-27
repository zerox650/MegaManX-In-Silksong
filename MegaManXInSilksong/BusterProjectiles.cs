using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// X 的 buster 真投射物系统（照搬 TerraKnight TerraProjectiles 架构）。
///
/// 关键区别：子弹是纯 C# 对象 Proj，不是 GameObject、不挂 Collider2D、
/// 不用宿主的 DamageEnemies。每帧 60Hz 固定 tick 推进，自己做 OverlapBox 命中，
/// 自己维护"每个敌人已被这颗子弹打过"的免疫表，命中统一走 DamageService.Hit。
/// 渲染用 SpriteRenderer 对象池（从中心 Sprite 克隆），不依赖宿主。
/// </summary>
public sealed class BusterProjectiles : MonoBehaviour
{
    private ManualLogSource _log;

    /// <summary>
    /// 命中层：不硬编码空洞骑士的攻击层号 17（丝之歌层布局不同，会打不到敌人）。
    /// 扫描所有层，靠 HealthManager 组件过滤目标；玩家自身没有 HealthManager，不会误伤。
    /// </summary>
    private static int HitMask => ~0;

    // ---------- 子弹数据（纯 C# 对象）----------
    private sealed class Proj
    {
        public Vector2 Pos;
        public Vector2 PrevPos;   // 上一 tick 位置，用于扫掠检测（防高速穿过敌人）
        public Vector2 Vel;
        public int Damage;
        public float Direction;      // 击退角度
        public float TimeLeft;       // 剩余存活秒数
        public bool Dead;
        public readonly HashSet<int> Immune = new HashSet<int>();  // 已命中的敌人 instance id
        public SpriteRenderer Renderer;
        public Sprite[] Frames;   // 原版弹体动画帧（按等级选 L1/L2/L3）
        public float FrameFps;    // >0 时覆盖默认弹体帧率（手里剑用 24fps）
        public int IntroFrames;   // 【v200】只播一次的前导过渡帧数（0=全帧循环）
        public int LoopStart;     // 【v200】前导播完后循环的起始帧下标
        public float IntroSpeedMul = 1f; // 【v200】前导期速度倍率（0=炮口原地展开）
        public float Age;
        public int Ticks;        // 诊断：子弹存活了多少个 tick
        public string DeathCause; // 诊断：判死原因
        // 【2026-12-04 终极甲专属蓄力炮】原版 Plasma Shot / 残留球机制
        public Vector2 HitSize = new Vector2(0.22f, 0.22f);  // 世界单位判定盒
        public bool Pierce;             // 命中敌人不销毁（穿怪）
        public bool SpawnBallOnHit;     // 每次命中生成一颗静止残留球
        public bool IsBall;             // 残留球：2s 静止，5 物理帧一次伤害
        public int HitCooldown;         // 残留球 linger_frames 计数
        // 【v8 影甲円光輪】跟随外部每帧改写 Pos 的静止判定盒，伤害机制照搬残留球
        public bool IsEnkourin;
        public int HitCooldownTicks;    // >0 时覆盖 plasmaBallLingerTicks
        // 【v58 能量系统】true=该弹命中不回能（等离子球/千兆针雨/円光輪月牙）。
        // 普通弹/蓄力弹/手里剑/月牙斩/Zero 手炮默认 false → 命中按规则回能。
        public bool NoEnergy;
        // 【2026-12-21 幻梦零剑气】投射物绕 Z 轴旋转角度（度）；0=不旋转。
        public float RotationDeg;
        // 【2026-12-21】标记幻梦零小剑气：空圆斩连击会堆积大量 Pierce 弹导致掉帧，
        // 每次新一批生成前用 ClearGenmuWaves() 只清这一类，不影响大剑气/其它弹。
        public bool IsGenmuWave;
        // 【v183】猎鹰甲千兆针雨：高速竖直 Pierce 弹，走与幻梦零剑气同款轻量扫掠路径
        // （30Hz 命中检查 + 单沿运动轴扩展的扫掠盒 + collider Immune 快速跳过），
        // 避免每发每 tick 15 次全层 OverlapBox 导致堆积后掉帧。
        public bool IsGigaSpear;
        // 【v160】幻梦零上加特效攻击的独立大剑气（用于命中日志与调试器判定框绘制）。
        public bool IsGenmuBigWave;
        // 【2026-12-21】参考落凤破：这段时间内照常飞行但不显示、不做命中判定。
        public float HideUntilAge;
    }

    /// <summary>
    /// 【v87】普通炮弹碰实体地形即消失（不穿墙）。旧版第一帧在角色盒内误杀的问题，
    /// 已由"Ticks>=3 飞出枪口 + IsSolidTerrain 精确过滤"解决；Pierce 穿透弹不受此限。
    /// </summary>
    private static readonly bool KillOnTerrain = true;

    private readonly List<Proj> _live = new List<Proj>();
    // 命中回调里不能改 _live（foreach 中），残留球先入队，Tick 末尾统一加入。
    private readonly List<Proj> _pendingBalls = new List<Proj>();
    // 【v160】16→128：大剑气判定盒贯穿全屏高，密集场景一次 OverlapBox 常返回 15+ 个
    // collider（日志铁证 overlaps=15），数组只有 16 时敌人/小怪排在后面直接被截断漏判。
    private readonly Collider2D[] _overlaps = new Collider2D[128];
    // 【v159】terrain kill 诊断：每种碰撞体名只打一次父链组件，定位漏网交互物
    private static readonly HashSet<string> _terrainDiagSeen = new HashSet<string>();
    private float _tickAccumulator;
    // 【修正】用 Code Red 原版子弹素材，不再用 x_charge_fx 绿光球冒充子弹。
    // 三级子弹来自 proj_x_buster_level_{1,2,3}.tscn 的真实 region 定义。
    private Sprite[] _l1;   // 16x8 橙黄能量弹（5 帧）
    private Sprite[] _l2;   // 32x18
    private Sprite[] _l3;   // 64x32
    private Sprite[] _zFrames;  // Zero 手炮真弹
    private Sprite[] _plasma;       // 终极甲 Plasma Shot 飞行弹 4 帧@20fps
    private Sprite[] _plasmaBall;   // 命中残留球 4 帧@30fps
    private Sprite[] _spear;        // 【2026-12-05 X5 猎鹰甲】Spear Charge Shot 4 帧针状弹
    private Sprite[] _shuriken;     // 【2026-12-08 X6 影子甲】手里剑 12 帧旋转序列
    private Sprite[] _genmuWave;    // 【2026-12-21 幻梦零】普通攻击小月牙剑气（4 帧快速循环）
    private Sprite[] _genmuBigWave; // 【2026-12-21】上加特效攻击的大剑气（64x144 大月牙）
    private Sprite[] _genmuBullet;  // 【v199】幻梦零 buster 炮弹：064.png「渦弾」9 帧（飞行=f06..f08）

    public static BusterProjectiles Instance { get; private set; }

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _l1 = BakedSpriteSheet.GetProjectileFrames("x_buster_l1.png");
        _l2 = BakedSpriteSheet.GetProjectileFrames("x_buster_l2.png");
        _l3 = BakedSpriteSheet.GetProjectileFrames("x_buster_l3.png");
        _zFrames = BakedSpriteSheet.GetProjectileFrames("z_buster.png");
        _plasma = BakedSpriteSheet.GetProjectileFrames("x_buster_plasma.png");
        _plasmaBall = BakedSpriteSheet.GetProjectileFrames("x_buster_plasma_ball.png");
        _spear = BakedSpriteSheet.GetProjectileFrames("x_buster_spear.png");
        _shuriken = BakedSpriteSheet.GetEffectFrames("shadow_shuriken.png");
        _genmuWave = BakedSpriteSheet.GetGenmuWave();
        _genmuBigWave = BakedSpriteSheet.GetGenmuBigWave();
        // 【v201】064.png「渦弾」71x32 tile：f00 发射环起点在 x≈6/71=0.085，
        // pivot 放在发射起点，前导过渡帧才从炮口向外展开，而不是缩在炮口后方。
        _genmuBullet = BakedSpriteSheet.GetGenmuFrames("buster_bullet", "buster_bullet", 0.5f, 0.085f);
        _log.LogInfo($"BusterProjectiles initialized. GenmuWave={(_genmuWave?.Length ?? 0)} GenmuBigWave={(_genmuBigWave?.Length ?? 0)} " +
                     $"GenmuBullet={(_genmuBullet?.Length ?? 0)} " +
                     $"L1={(_l1?.Length ?? 0)} L2={(_l2?.Length ?? 0)} L3={(_l3?.Length ?? 0)} " +
                     $"Z={(_zFrames?.Length ?? 0)} Plasma={(_plasma?.Length ?? 0)} " +
                     $"Ball={(_plasmaBall?.Length ?? 0)} Shuriken={(_shuriken?.Length ?? 0)} frames (original Code Red sprites).");
    }

    private Sprite[] FramesForLevel(int level)
    {
        if (level >= 2 && _l3 != null && _l3.Length > 0) return _l3;
        if (level == 1 && _l2 != null && _l2.Length > 0) return _l2;
        if (_l1 != null && _l1.Length > 0) return _l1;
        return _l1;
    }

    /// <summary>发射一颗 buster 子弹。</summary>
    /// <param name="from">起点（世界坐标，角色手部）</param>
    /// <param name="facingRight">朝向</param>
    /// <param name="damage">伤害</param>
    /// <param name="speed">速度（单位/秒）</param>
    /// <param name="life">存活秒数</param>
    public void Shoot(Vector2 from, bool facingRight, int damage, int level = 0,
                      float speed = 36f, float life = 1.2f)
    {
        // 【实时调参】tuning.json 覆盖（默认值相同，不改文件行为不变）
        var tune = TuningConfig.Values;
        speed = tune.busterSpeed * (level > 0 ? tune.chargedSpeedMul : 1f);
        life = tune.busterLife;
        float dir = facingRight ? 1f : -1f;
        var go = new GameObject("X Buster Shot Lv" + level);
        var renderer = go.AddComponent<SpriteRenderer>();

        // 【原版素材】按蓄力等级选真弹体帧（不再是绿光球）。
        var frames = FramesForLevel(level);
        if (frames != null && frames.Length > 0)
            renderer.sprite = frames[0];

        // 渲染层继承宿主 MeshRenderer，sortingOrder 抬高确保盖在角色之上。
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        if (mesh != null)
        {
            renderer.sortingLayerID = mesh.sortingLayerID;
            renderer.sortingOrder = mesh.sortingOrder + 5;
        }
        else
        {
            renderer.sortingLayerID = 0;
            renderer.sortingOrder = 50;
        }
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        // 【比例修正】原版弹体与角色是同一套像素图集：L1=16px、L2=32px、L3=64px，
        // 角色身高 46px。弹体必须复用角色的世界 scale，才能保持原版视觉比例。
        // 旧代码硬编码 1.8/2.0/2.2，与角色实际大小完全脱节（用户实机截图：子弹贴手且过小）。
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随放大后的人偶（VisualScale≈4.52），判定仍用 CharacterScale(≈3.26)。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);

        var p = new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(speed * dir, 0f),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = life,
            Renderer = renderer,
            Ticks = 0,
            Frames = frames,
        };
        _live.Add(p);
        _log?.LogDebug($"Buster shot Lv{level}: from={from} dmg={damage} dir={dir} " +
                       $"sprite={(renderer.sprite != null ? renderer.sprite.name : "NULL")} " +
                       $"layerID={renderer.sortingLayerID} order={renderer.sortingOrder} layers={_live.Count}");
    }

    /// <summary>
    /// 【v199 / v200 幻梦零 buster 炮弹】MMIF 064.png「渦弾」(animation 242 / object 320)：
    /// 完整还原原版帧序——motion1「発射」[f00,f01,f02,f03,f04,f05,f05] 7 帧在炮口原地展开
    /// （ACT1 エフェクト，30fps，约 0.233s），随后 motion2「渦弾」[f06,f07,f08] 3 帧全速飞行循环。
    /// v199 只取了飞行 3 帧导致发射过渡帧全部丢失；v200 补齐前导过渡并按 IntroSpeedMul 减速。
    /// 命中敌人/器物走统一 DamageService.Hit；左右用 localScale.x 镜像。
    /// </summary>
    public void ShootGenmuBuster(Vector2 from, bool facingRight, int damage, float speed = 36f, float life = 1.2f)
    {
        float dir = facingRight ? 1f : -1f;
        var go = new GameObject("Genmu Zero Buster Bullet");
        var renderer = go.AddComponent<SpriteRenderer>();

        Sprite[] frames;
        if (_genmuBullet != null && _genmuBullet.Length >= 9)
        {
            frames = new Sprite[]
            {
                _genmuBullet[0], _genmuBullet[1], _genmuBullet[2],
                _genmuBullet[3], _genmuBullet[4], _genmuBullet[5],
                _genmuBullet[5], // 原版 motion1 末帧 f05 重复一次（frameCount300=10+10）
                _genmuBullet[6], _genmuBullet[7], _genmuBullet[8]
            };
        }
        else
        {
            frames = _genmuBullet;
        }
        if (frames != null && frames.Length > 0) renderer.sprite = frames[0];

        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        if (mesh != null)
        {
            renderer.sortingLayerID = mesh.sortingLayerID;
            renderer.sortingOrder = mesh.sortingOrder + 5;
        }
        else
        {
            renderer.sortingLayerID = 0;
            renderer.sortingOrder = 50;
        }
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float fxScale = visual != null ? visual.VisualScale : 1f;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);

        var p = new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(Mathf.Max(1f, speed) * dir, 0f),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = life,
            Renderer = renderer,
            Ticks = 0,
            Frames = frames,
            FrameFps = 30f,
            IntroFrames = frames != null && frames.Length >= 10 ? 7 : 0,
            LoopStart = 7,
            // 【v202 行走打不出去/炮弹往人物方向偏移根治】v201 的 0.05 让前导 7 帧
            // 只有 1.8 单位/秒，而行走速度可达 ~15 单位/秒：角色 9~11 tick 就追上
            // 炮弹，自身 Hero Physics Pusher 把弹当地形吞掉（日志 126 次铁证）。
            // 0.85 使前导期即 30.6 单位/秒，始终飞在角色前方，保留发射展开帧。
            IntroSpeedMul = 0.85f,
            HitSize = new Vector2(0.35f, 0.22f),
        };
        _live.Add(p);
        _log?.LogDebug($"[GENMU-BUSTER] bullet spawn from={from} dmg={p.Damage} dir={dir} " +
                       $"frames={frames?.Length ?? 0} sprite={(renderer.sprite != null ? renderer.sprite.name : "NULL")}");
    }

    /// <summary>
    /// 【2026-12-04 终极甲专属蓄力炮】满蓄力 + 终极甲 → Plasma Shot（换弹种，不是加强版三级弹）。
    /// 原版 tscn：主弹 stay=true（穿怪）、collision_mask 不含地形（穿墙）、
    /// 判定盒 69x53px、每次命中在前方 20px 生成 2 秒静止残留球。
    /// </summary>
    public void ShootPlasma(Vector2 from, bool facingRight, int damage)
    {
        var tune = TuningConfig.Values;
        float dir = facingRight ? 1f : -1f;
        var go = new GameObject("X Buster Plasma Shot");
        var renderer = go.AddComponent<SpriteRenderer>();
        if (_plasma != null && _plasma.Length > 0) renderer.sprite = _plasma[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 5 : 50;
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随放大后的人偶（VisualScale≈4.52），判定仍用 CharacterScale(≈3.26)。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);

        float speed = tune.busterSpeed * tune.chargedSpeedMul;
        _live.Add(new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(speed * dir, 0f),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = tune.busterLife,
            Renderer = renderer,
            Frames = _plasma,
            Ticks = 0,
            // 原版 extents=(34.5,26.5) → 69x53px，按角色同比例换算世界单位
            HitSize = new Vector2(69f / BakedSpriteSheet.PixelsPerUnit * charScale,
                                  53f / BakedSpriteSheet.PixelsPerUnit * charScale),
            Pierce = true,
            SpawnBallOnHit = true,
        });
        _log?.LogDebug($"[MMX] Plasma shot spawned dmg={damage} dir={dir}");
    }

    /// <summary>
    /// 【2026-12-05 X5 猎鹰甲专属炮】Spear Charge Shot：
    /// 满蓄力 → 青白针状弹，穿透敌人/地形/护盾（原版 X5 特性），比三级弹更快更强。
    /// 与 Plasma Shot 区别：不生成残留球，弹体细长。
    /// </summary>
    public void ShootSpear(Vector2 from, bool facingRight, int damage)
    {
        var tune = TuningConfig.Values;
        float dir = facingRight ? 1f : -1f;
        var go = new GameObject("X Buster Spear Shot");
        var renderer = go.AddComponent<SpriteRenderer>();
        if (_spear != null && _spear.Length > 0) renderer.sprite = _spear[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 5 : 50;
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随放大后的人偶（VisualScale≈4.52），判定仍用 CharacterScale(≈3.26)。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);

        // 【2026-12-06 镜像修正】spear 图集 4 帧白色高亮端在左、细尖端在右。
        // 前面(localScale.x=dir)已按朝向镜像：朝右 dir=+1 不翻→白色端在左(后)=反了；
        // 朝左 dir=-1 翻→白色端在右(后)=也反。恒定再翻一次 flipX 使白色端落在飞行前方。
        renderer.flipX = true;

        // 原版 Spear Charge Shot 蓄力更快、飞行更快。速度改专用旋钮（默认比普通蓄力弹快）。
        float speed = tune.busterSpeed * tune.spearSpeedMul;
        _live.Add(new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(speed * dir, 0f),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = tune.busterLife,
            Renderer = renderer,
            Frames = _spear,
            Ticks = 0,
            // 细长针状弹：判定盒窄而扁，但穿透一切
            HitSize = new Vector2(52f / BakedSpriteSheet.PixelsPerUnit * charScale,
                                  18f / BakedSpriteSheet.PixelsPerUnit * charScale),
            Pierce = true,
            SpawnBallOnHit = false,
        });
        _log?.LogDebug($"[FALCON] Spear shot spawned dmg={damage} dir={dir}");
    }

    /// <summary>
    /// 【X5 Spear Storm】猎鹰甲千兆攻击针雨：从屏幕上下边缘随机位置生成竖直飞行的针弹。
    /// 原版全屏随机上下飞出、多段高伤、穿透一切。这里只做「触发即针雨」——
    /// 能量槽积累（受伤蓄能）用户定案后续统一处理。
    /// </summary>
    public void SpawnGigaSpear(Vector2 at, bool fromTop, float speed, int damage, float scale = 1f)
    {
        if (_spear == null || _spear.Length == 0) return;
        var go = new GameObject("Falcon Giga Spear Storm");
        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = _spear[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 5 : 50;
        renderer.color = Color.white;
        go.transform.position = new Vector3(at.x, at.y, 0f);
        var visual = HeroVisualController.Instance;
        // 【v60】scale 参数(falconGigaSpearScale≈0.7)本是为密度/判定定的系数，
        // 只应作用于判定 HitSize；v53 误把它也乘到视觉上 → 针雨比人偶小 30%。
        // 现在视觉直接跟随人偶 VisualScale，不再乘 0.7；判定口径保持不变。
        float charScale = (visual != null ? visual.CharacterScale : 1f) * Mathf.Max(0.1f, scale);
        float fxScale = visual != null ? visual.VisualScale : charScale;
        // 针弹素材横向；针雨竖直飞：旋转 90°，尖端朝飞行方向（下飞尖朝下）。
        go.transform.rotation = Quaternion.Euler(0f, 0f, -90f);
        go.transform.localScale = new Vector3(fxScale, fxScale, 1f);
        renderer.flipX = fromTop;   // 素材尖端在右→旋转后需翻转使下方来弹尖朝下

        float vy = fromTop ? -Mathf.Abs(speed) : Mathf.Abs(speed);
        _live.Add(new Proj
        {
            Pos = at,
            PrevPos = at,
            Vel = new Vector2(0f, vy),
            Damage = Mathf.Max(1, damage),
            Direction = fromTop ? -90f : 90f,
            TimeLeft = TuningConfig.Values.falconGigaSpearLife,
            Renderer = renderer,
            Frames = _spear,
            Ticks = 0,
            HitSize = new Vector2(18f / BakedSpriteSheet.PixelsPerUnit * charScale,
                                  52f / BakedSpriteSheet.PixelsPerUnit * charScale),
            Pierce = true,
            SpawnBallOnHit = false,
            NoEnergy = true,   // 【v58】猎鹰千兆针雨：命中不回能
            IsGigaSpear = true,
        });
    }

    /// <summary>
    /// 【2026-12-08 X6 影子甲(忍者甲)】手里剑 Shadow Shot：三向随机角度单发。
    /// 源码铁证 src__rock_00__shuriken_buster.c：
    ///   temp_v1 = random_byte()&amp;0xF; &lt;5→angle1 / &lt;0xB→angle0 / else→angle0x1F；
    ///   x_vel,y_vel *= D_801F4E28(8或12)；朝左时 x_vel 取反。
    /// 即每次射击在「正前 / 斜上 / 斜下」三向里随机选一个角度，只发一颗。
    /// 这里用 tuning 的 spreadDeg 近似原版 0x1F 的斜度，随机权重按源码 5/6/5。
    /// </summary>
    public void ShootShuriken(Vector2 from, bool facingRight, int damage)
    {
        var tune = TuningConfig.Values;
        float dir = facingRight ? 1f : -1f;
        int r = Random.Range(0, 16);
        float angDeg = r < 5 ? tune.shadowShurikenSpreadDeg
                     : (r < 11 ? 0f : -tune.shadowShurikenSpreadDeg);
        float rad = angDeg * Mathf.Deg2Rad;
        float speed = tune.shadowShurikenSpeed;
        float vx = Mathf.Cos(rad) * speed * dir;
        float vy = Mathf.Sin(rad) * speed;   // y 向上为正：斜上角为正

        var go = new GameObject("X Shadow Shuriken");
        var renderer = go.AddComponent<SpriteRenderer>();
        if (_shuriken != null && _shuriken.Length > 0) renderer.sprite = _shuriken[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 5 : 50;
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随放大后的人偶（VisualScale≈4.52），判定仍用 CharacterScale(≈3.26)。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);
        // 手里剑是旋转飞镖，精灵整体朝速度方向倾斜约 45°（原版 sprite 自身含旋转帧，
        // 这里只给一个固定倾角让斜向弹看起来是斜着飞的，不做逐帧旋转叠加，避免双重旋转）。
        go.transform.rotation = Quaternion.Euler(0f, 0f, angDeg * 0.5f * dir);

        _live.Add(new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(vx, vy),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = tune.busterLife,
            Renderer = renderer,
            Frames = _shuriken,
            FrameFps = tune.shadowShurikenFps,
            Ticks = 0,
            // 手里剑本体约 14x14px，判定盒比普通 buster 略大一点
            HitSize = new Vector2(16f / BakedSpriteSheet.PixelsPerUnit * charScale,
                                  16f / BakedSpriteSheet.PixelsPerUnit * charScale),
        });
        _log?.LogDebug($"[SHADOW] shuriken spawned dmg={damage} dir={dir} angDeg={angDeg} r={r}");
    }

    /// <summary>
    /// 【2026-12-09 v7 X6 影甲円月輪】月牙独立伤害判定 —— 原地静止判定盒，不随人偶移动、
    /// 不生成可见弹体（视觉由 HeroVisualController 的 _moonFxObject 负责）。
    /// 与光剑 Saber_1 近身判定完全分开：光剑贴身、月牙在剑前方带间距的位置各自结算，
    /// 同一敌人可被两个判定分别命中（符合用户「月牙和光剑是不同的伤害判定」定案）。
    /// </summary>
    /// <param name="at">月牙视觉中心的世界坐标（由 HeroVisualController.SpawnMoon 计算）</param>
    /// <param name="facingRight">朝向，决定击退方向</param>
    /// <param name="damage">伤害值（取影甲蓄力炮同口径 XBusterDamage）</param>
    public void SpawnMoonCut(Vector2 at, bool facingRight, int damage)
    {
        var tune = TuningConfig.Values;
        if (tune.shadowMoonHitSizePx <= 0f || tune.shadowMoonHitLife <= 0f) return;
        float dir = facingRight ? 1f : -1f;
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v11】判定盒随月牙视觉放大同步增大，保持视觉/命中同源。
        float px = tune.shadowMoonHitSizePx / BakedSpriteSheet.PixelsPerUnit * charScale
                   * Mathf.Max(0.1f, tune.shadowMoonScale);
        // 命中盒中心落在月牙视觉中心；Vel=0 → 原地静止，扫掠段退化为单点 OverlapBox。
        _live.Add(new Proj
        {
            Pos = at,
            PrevPos = at,
            Vel = Vector2.zero,
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = tune.shadowMoonHitLife,
            Renderer = null,          // 不可见：视觉由月牙 FX renderer 独立渲染
            Frames = null,
            Ticks = 0,
            HitSize = new Vector2(px, px),
            Pierce = true,            // 月牙剑气穿怪：每个敌人只中一次，不因首消消失
        });
        _log?.LogDebug($"[SHADOW] moon cut spawned at={at} dmg={damage} size={px:0.000} life={tune.shadowMoonHitLife}");
    }

    /// <summary>
    /// 【2026-12-09 v8 影甲円光輪】生成两颗不可见的跟随判定盒。
    /// 伤害机制照搬等离子残留球：IsBall=true 走 HitCooldown 重复命中，但间隔由
    /// shadowEnkourinHitTicks 覆盖（默认 3 tick=20Hz 高频），且不使用 Immune 免疫表。
    /// 视觉由 ShadowEnkourinController 的两个 SpriteRenderer 独立渲染。
    /// </summary>
    public void SpawnEnkourinCuts(Vector2 a, Vector2 b, int damage, float life)
    {
        ClearEnkourin();
        var tune = TuningConfig.Values;
        float px = tune.shadowEnkourinHitSizePx / BakedSpriteSheet.PixelsPerUnit
                   * (HeroVisualController.Instance != null ? HeroVisualController.Instance.CharacterScale : 1f);
        Vector2[] spots = { a, b };
        for (int i = 0; i < spots.Length; i++)
        {
            _live.Add(new Proj
            {
                Pos = spots[i],
                PrevPos = spots[i],
                Vel = Vector2.zero,
                Damage = Mathf.Max(1, damage),
                Direction = 0f,
                TimeLeft = life,
                Renderer = null,
                Frames = null,
                Ticks = 0,
                HitSize = new Vector2(px, px),
                Pierce = true,
                IsBall = true,
                IsEnkourin = true,
                HitCooldownTicks = Mathf.Max(1, tune.shadowEnkourinHitTicks),
                NoEnergy = true,   // 【v58】忍者甲千兆円光輪：命中不回能
            });
        }
        _log?.LogDebug($"[SHADOW-ENKOURIN] 2 hitboxes spawned dmg={damage} size={px:0.000} life={life}");
    }

    /// <summary>由 controller 每物理帧把判定盒钉在两颗月牙视觉中心（判定与视觉同源）。</summary>
    public void SetEnkourinPositions(Vector2 a, Vector2 b)
    {
        int k = 0;
        for (int i = 0; i < _live.Count && k < 2; i++)
        {
            var p = _live[i];
            if (!p.IsEnkourin || p.Dead) continue;
            p.PrevPos = p.Pos;
            p.Pos = k == 0 ? a : b;
            k++;
        }
    }

    /// <summary>技能结束强制清除円光輪判定盒，避免残留伤害。</summary>
    public void ClearEnkourin()
    {
        for (int i = 0; i < _live.Count; i++)
            if (_live[i].IsEnkourin)
            {
                _live[i].Dead = true;
                _live[i].DeathCause = "enkourin-end";
            }
    }

    /// <summary>命中点前方 20px 生成静止残留球；2 秒寿命 / 5 物理帧伤害间隔。</summary>
    private void SpawnBall(Vector2 at, float dir)
    {
        var tune = TuningConfig.Values;
        var go = new GameObject("X Buster Plasma Ball");
        var renderer = go.AddComponent<SpriteRenderer>();
        if (_plasmaBall != null && _plasmaBall.Length > 0) renderer.sprite = _plasmaBall[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 4 : 49;
        renderer.color = Color.white;
        go.transform.position = new Vector3(at.x, at.y, 0f);
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随人偶；判定 HitSize 仍用 charScale。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(fxScale, fxScale, 1f);

        _pendingBalls.Add(new Proj
        {
            Pos = at,
            PrevPos = at,
            Vel = Vector2.zero,
            Damage = Mathf.Max(1, tune.plasmaBallDamage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = Mathf.Max(0.1f, tune.plasmaBallLife),
            Renderer = renderer,
            Frames = _plasmaBall,
            Ticks = 0,
            HitSize = new Vector2(34f / BakedSpriteSheet.PixelsPerUnit * charScale,
                                  34f / BakedSpriteSheet.PixelsPerUnit * charScale),
            IsBall = true,
            HitCooldown = 0,
            NoEnergy = true,   // 【v58】等离子球残留球：命中不回能（终甲规则「等离子球除外」）
        });
        _log?.LogDebug($"[MMX] Plasma ball spawned at={at} dmg={tune.plasmaBallDamage}");
    }

    /// <summary>Zero 手炮：用原版 Z Buster 素材（区别于 X 的三级弹）。</summary>
    /// <summary>
    /// 【2026-12-21 幻梦零】发射一道绿剑气。剑气图是竖直月牙(64x144)，按飞行方向旋转。
    /// directionDeg：0=向右 90=上 180=左 270=下（Unity 标准，角度逆时针）。
    /// 剑气穿怪(Pierce)，飞行中不会因撞墙消失（幻梦零剑气可穿墙）。
    /// </summary>
    public void SpawnGenmuWave(Vector2 from, float directionDeg, int damage,
                               float speed, float life, float scale = 1f,
                               bool pierce = true, float radius = 0f,
                               float hideAge = 0f)
    {
        if (_genmuWave == null || _genmuWave.Length == 0) return;
        float rad = directionDeg * Mathf.Deg2Rad;
        Vector2 dir = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
        // 【2026-12-21 用户反馈】空圆斩剑气别贴人物生成：起点沿飞行方向外推 radius
        // （=剑光半径），让剑气从剑光外圈出现，不是从人物中心挤出。
        Vector2 spawnPos = from + dir * Mathf.Max(0f, radius);
        var go = new GameObject("Genmu Wave");
        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = _genmuWave[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        if (mesh != null)
        {
            renderer.sortingLayerID = mesh.sortingLayerID;
            renderer.sortingOrder = mesh.sortingOrder + 6;
        }
        else
        {
            renderer.sortingLayerID = 0;
            renderer.sortingOrder = 51;
        }
        renderer.color = Color.white;
        go.transform.position = new Vector3(spawnPos.x, spawnPos.y, 0f);
        var visual = HeroVisualController.Instance;
        float fxScale = visual != null ? visual.VisualScale : 1f;
        go.transform.localScale = new Vector3(fxScale * scale, fxScale * scale, 1f);

        var p = new Proj
        {
            Pos = spawnPos,
            PrevPos = spawnPos,
            Vel = dir * Mathf.Max(1f, speed),
            Damage = Mathf.Max(1, damage),
            Direction = directionDeg,
            TimeLeft = Mathf.Max(0.1f, life),
            Renderer = renderer,
            Frames = _genmuWave,
            FrameFps = 30f,   // 4 帧快速循环（约 0.13s 一轮）
            Ticks = 0,
            Pierce = pierce,
            HitSize = new Vector2(0.45f, 0.45f) * scale,
            // 【2026-12-21 朝向修正】小月牙素材凸面朝左（向左飞的形状），向右飞必须转 180°。
            // directionDeg=0(向右)→180°凸面朝右；=180(向左)→360°=0 凸面朝左。
            RotationDeg = directionDeg + 180f,
            IsGenmuWave = true,
            HideUntilAge = Mathf.Max(0f, hideAge),   // 参考落凤破：先飞一小段再显示/判定
        };
        // 隐藏期：照常飞行但不显示、不判定（与落凤破 HideUntilAge 同口径）。
        if (hideAge > 0f && renderer != null) renderer.enabled = false;
        _live.Add(p);
        _log?.LogDebug($"[GENMU] wave spawned dir={directionDeg:0} dmg={damage} from={spawnPos} scale={scale:0.0} radius={radius:0.0}");
    }

    /// <summary>【2026-12-21】空圆斩连击掉帧根治：只清幻梦零小剑气，不动大剑气/其它弹。</summary>
    public void ClearGenmuWaves()
    {
        for (int i = 0; i < _live.Count; i++)
        {
            var p = _live[i];
            if (p.IsGenmuWave && !p.Dead)
            {
                p.Dead = true;
                p.DeathCause = "genmu-clear";
                if (p.Renderer != null) Destroy(p.Renderer.gameObject);
            }
        }
    }

    /// <summary>
    /// 【2026-12-21】上加特效攻击「大光剑剑气」：朝面向发射一道独立大剑气（64x144 大月牙）。
    /// 与人物 pose 分离，飞行距离只由 life/speed 决定，不受 460x240 画布限制。
    /// </summary>
    public void SpawnGenmuBigWave(Vector2 from, bool facingRight, int damage,
                                  float speed, float life, float scale = 1f)
    {
        if (_genmuBigWave == null || _genmuBigWave.Length == 0) return;
        float directionDeg = facingRight ? 0f : 180f;
        var go = new GameObject("Genmu Big Wave");
        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = _genmuBigWave[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        if (mesh != null)
        {
            renderer.sortingLayerID = mesh.sortingLayerID;
            renderer.sortingOrder = mesh.sortingOrder + 6;
        }
        else
        {
            renderer.sortingLayerID = 0;
            renderer.sortingOrder = 51;
        }
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float fxScale = visual != null ? visual.VisualScale : 1f;
        float s = fxScale * scale;
        go.transform.localScale = new Vector3(s, s, 1f);

        float rad = directionDeg * Mathf.Deg2Rad;
        // 【v160】按当前相机视野动态撑开判定盒：竖向穿屏 + 横向包住大月牙全宽
        float camH = GetCameraWorldHeight();
        float aspect = Screen.height > 0 ? (float)Screen.width / Screen.height : 16f / 9f;
        float camW = camH * aspect;
        var p = new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad)) * Mathf.Max(1f, speed),
            Damage = Mathf.Max(1, damage),
            Direction = directionDeg,
            TimeLeft = Mathf.Max(0.1f, life),
            Renderer = renderer,
            Frames = _genmuBigWave,
            FrameFps = 12f,
            Ticks = 0,
            Pierce = true,
            // 【v153 竖向穿屏 / v160 横向覆盖全月牙】
            // 高度取 max(配置下限, 当前相机视野高度 + 6)，宽取 max(配置下限, 相机视野宽度 * 0.45)，
            // 保证任何分辨率都上下贯穿全屏、横向完整包住大月牙视觉与边缘小怪；都不乘 scale。
            HitSize = new Vector2(
                Mathf.Max(Mathf.Max(0.5f, TuningConfig.Values.genmuGigaWaveHitWidth), camW * 0.45f),
                Mathf.Max(Mathf.Max(2f, TuningConfig.Values.genmuGigaWaveHitHeight), camH + 6f)),
            // 大月牙素材本身竖直（0°=向右、180°=向左），按飞行方向旋转即可。
            RotationDeg = directionDeg,
            IsGenmuBigWave = true,
        };
        _live.Add(p);
        _log?.LogInfo($"[GENMU] big wave spawned dir={directionDeg:0} dmg={damage} scale={scale:0.0} from={from} cam=({camW:0.0},{camH:0.0}) hitSize={p.HitSize}");
    }

    /// <summary>取当前相机纵向世界高度（正交直接 orthographicSize*2，透视按距离估算）。</summary>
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
    /// 【2026-12-21】幻梦零空圆斩：以角色为中心 360 度均匀释放 N 道剑气。
    /// 用户反馈：①剑气贴人物中心生成太近 → 起点外推 radius（剑光半径）；
    /// ②连击堆积大量 Pierce 弹卡帧 → 先清旧小剑气 + 缩短 life + 隐藏期先飞一段。
    /// </summary>
    public void SpawnGenmuCircleWaves(Vector2 center, int count, int damage,
                                      float speed, float life, float scale = 1f,
                                      float startAngleDeg = 0f,
                                      float radius = 0f, float hideAge = 0f)
    {
        // 【2026-12-21 用户反馈】去掉 ClearGenmuWaves：每次释放都清掉旧剑气，
        // 表现为"剑气位置被重置"。防卡帧改由缩短 life(0.6s) + 隐藏期承担，旧剑气自然飞完。
        int n = Mathf.Max(1, count);
        for (int i = 0; i < n; i++)
        {
            float ang = startAngleDeg + i * (360f / n);
            SpawnGenmuWave(center, ang, damage, speed, life, scale, true, radius, hideAge);
        }
        _log?.LogInfo($"[GENMU] circle waves x{n} dmg={damage} center={center} radius={radius:0.0}");
    }

    public void ShootZ(Vector2 from, bool facingRight, int damage)
    {
        float dir = facingRight ? 1f : -1f;
        var go = new GameObject("Z Buster Shot");
        var renderer = go.AddComponent<SpriteRenderer>();
        if (_zFrames != null && _zFrames.Length > 0)
            renderer.sprite = _zFrames[0];
        var hero = HeroController.instance;
        var mesh = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        renderer.sortingLayerID = mesh != null ? mesh.sortingLayerID : 0;
        renderer.sortingOrder = mesh != null ? mesh.sortingOrder + 5 : 50;
        renderer.color = Color.white;
        go.transform.position = new Vector3(from.x, from.y, 0f);
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;
        // 【v53】视觉跟随放大后的人偶（VisualScale≈4.52），判定仍用 CharacterScale(≈3.26)。
        float fxScale = visual != null ? visual.VisualScale : charScale;
        go.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);
        _live.Add(new Proj
        {
            Pos = from,
            PrevPos = from,
            Vel = new Vector2(30f * dir, 0f),
            Damage = Mathf.Max(1, damage),
            Direction = dir > 0 ? 0f : 180f,
            TimeLeft = 1.2f,
            Renderer = renderer,
            Frames = _zFrames,
            Ticks = 0,
        });
        _log?.LogDebug($"Z Buster shot: from={from} dmg={damage}");
    }

    private void Update()
    {
        // 【2026-12-22 菜单卡顿根治】主菜单/初始化页不跑投射物 60Hz tick，清掉残留弹。
        if (!HeroVisualController.ActiveTakeover || !MegaManXPlugin.InGameplay())
        {
            ClearAll();
            return;
        }

        // 60Hz 固定 tick，与帧率解耦
        float dt = Mathf.Min(Time.deltaTime, 0.1f);
        _tickAccumulator += dt * 60f;
        while (_tickAccumulator >= 1f)
        {
            _tickAccumulator -= 1f;
            Tick(1f / 60f);
        }
        Draw();
    }

    private void Tick(float dt)
    {
        // 【2026-12-01 实机日志铁证·X 攻击"点一下就中+子弹瞬消"根因】
        // 旧 filter 用 useTriggers=true + 全层 + GetComponentInParent<HealthManager>()：
        // 敌人的 "Alert Range"（警戒感知圈）/"Emerge Check"（出土检测圈）都是
        // trigger 且挂在 HealthManager 父节点下 → 子弹刚出膛就命中这些超大感知盒，
        // 表现为"敌人离很远也掉血、子弹在炮口瞬间消失"。
        // 正解：
        //   ① useTriggers=false —— 只认实体 hurtbox；感知/检查类 trigger 一律排除；
        //   ② 命中盒中心必须落在子弹扫掠段附近，防止大 box 边缘擦到；
        //   ③ 高速子弹做扫掠：从上一位置到当前位置分段检测，杜绝 0.6 单位/tick
        //      跳过 0.22 判定盒造成的"穿过敌人打不到"。
        // 【2026-12-03 X 子弹打物品根治】改 useTriggers=true：丝之歌大量可交互物
        // （Grass/Lever/SilkcatcherPlant/Breakable/机关等）碰撞盒是 trigger，
        // useTriggers=false 时它们根本不进 OverlapBox 结果 → 物品全部穿透。
        // 感知盒（Alert/Far Range/Emerge Check）改用下面的名字黑名单 + responder
        // 类型识别严格排除，不再靠 trigger 开关。
        var filter = new ContactFilter2D
        {
            useTriggers = true,
            useLayerMask = true,
            layerMask = HitMask,
        };
        var visual = HeroVisualController.Instance;
        float charScale = visual != null ? visual.CharacterScale : 1f;

        foreach (var p in _live)
        {
            if (p.Dead) continue;

            p.Age += dt;
            p.TimeLeft -= dt;
            p.Ticks++;
            if (p.HitCooldown > 0) p.HitCooldown--;
            if (p.TimeLeft <= 0f) { p.Dead = true; p.DeathCause = "lifetime"; continue; }

            // 移动（保留上一位置用于扫掠）
            // 【v200】前导发射过渡帧期间按 IntroSpeedMul 减速（原版 motion1「発射」停在炮口），
            // 播完后全速飞行，与 Draw() 的帧推进同一时间基准。
            p.PrevPos = p.Pos;
            float introEnd = p.IntroFrames > 0 && p.FrameFps > 0f
                ? p.IntroFrames / p.FrameFps : 0f;
            bool inIntro = introEnd > 0f && (p.Age - dt) < introEnd;
            p.Pos += p.Vel * (inIntro ? p.IntroSpeedMul : 1f) * dt;

            // 【2026-12-21 落凤破同款隐藏期】先飞一小段（照常移动）但不做命中判定，
            // 避免剑气刚从人物边缘生成就贴身判定/卡帧。到点由 Draw() 恢复显示。
            if (p.HideUntilAge > 0f && p.Age < p.HideUntilAge) continue;

            // 【v87 普通炮弹不穿墙】地形碰撞改为启用（KillOnTerrain 常量见头部）。
            // 旧版失败原因：生成点就在角色碰撞盒内，全层 OverlapBox 第一帧必误杀。
            // 修复：① 子弹飞出枪口后才检测（Ticks>=3，约 3 tick=0.05s，足够离开角色盒）；
            //       ② 用 IsSolidTerrain 精确过滤——只认非 trigger、无玩家/敌人/器物/
            //          掉落物/茧组件的实体碰撞体，行为盒与触发器一律不算墙。
            // 不影响 Pierce 穿透弹（终极蓄力炮）——它们本就该穿墙打一片。
            if (KillOnTerrain && !p.Pierce && p.Ticks >= 3)
            {
                var terrainFilter = new ContactFilter2D
                {
                    useTriggers = false,
                    useLayerMask = true,
                    layerMask = HitMask,
                };
                int terrain = Physics2D.OverlapBox(p.Pos, Vector2.one * 0.06f, 0f, terrainFilter, _overlaps);
                for (int i = 0; i < terrain; i++)
                {
                    var tc = _overlaps[i];
                    if (tc == null) continue;
                    if (!IsSolidTerrain(tc)) continue;
                    p.Dead = true; p.DeathCause = "terrain:" + tc.name;
                    _log?.LogDebug($"[BULLETdiag] terrain kill col={tc.name} at pos={p.Pos} ticks={p.Ticks}");
                    // 【v159】若某类采集物仍被当墙吞弹，打印其父链组件+FSM 事件，一轮钉死
                    if (_terrainDiagSeen.Add(tc.name ?? ""))
                    {
                        string tcomp = "";
                        var tcps = tc.GetComponentsInParent<MonoBehaviour>(true);
                        for (int k = 0; k < tcps.Length; k++)
                            if (tcps[k] != null) tcomp += tcps[k].GetType().Name + ",";
                        string tev = "";
                        var tfsms = tc.GetComponentsInParent<PlayMakerFSM>(true);
                        for (int k = 0; k < tfsms.Length; k++)
                        {
                            var evProp = tfsms[k].Fsm?.GetType().GetProperty("Events");
                            var evList = evProp != null ? evProp.GetValue(tfsms[k].Fsm, null) as System.Collections.IEnumerable : null;
                            if (evList == null) continue;
                            foreach (var e in evList)
                            {
                                if (e == null) continue;
                                string en = null;
                                try { en = e.GetType().GetProperty("Name")?.GetValue(e, null) as string; } catch { }
                                if (string.IsNullOrEmpty(en)) en = e.ToString();
                                if (!string.IsNullOrEmpty(en)) tev += en + ",";
                            }
                        }
                        _log?.LogInfo($"[TERRAINdiag] solid={tc.name} layer={tc.gameObject.layer} comps=[{tcomp}] fsmEvents=[{tev}]");
                    }
                    break;
                }
                if (p.Dead) continue;
            }

            // 自己判敌人命中（实时调参：判定盒缩放）
            // Plasma 主弹/残留球用各自原版 px 判定盒换算后的 HitSize，普通弹保持 0.22。
            var size = p.HitSize * TuningConfig.Values.projectileHitboxScale;

            // 【2026-12-22 空圆斩掉帧根治】幻梦零 12 向 Pierce 剑气每 tick 原本做 4 次
            // OverlapBox × 每盒 5~10 个 collider × 多次 GetComponentsInParent + FSM 反射，
            // 单 tick 数百次重型调用，卡到剑气消失。对 IsGenmuWave 走轻量路径：
            //   ① 30Hz 命中检查（隔 tick），视觉仍 60Hz 移动；
            //   ② 一次覆盖 PrevPos→Pos 整段扫掠的宽盒，替代 4 次分段采样；
            //   ③ 命中后立即把 collider instance id 记入 p.Immune，下轮 O(1) 跳过。
            bool genmu = p.IsGenmuWave;
            bool gigaSpear = p.IsGigaSpear;
            bool fastSweep = genmu || gigaSpear;
            if (fastSweep && (p.Ticks & 1) == 1) continue;

            // 【扫掠检测】子弹每 tick 走 0.6 世界单位 > 判定盒 0.22，单点 OverlapBox
            // 会在两帧之间"穿过"敌人。沿 PrevPos→Pos 分段采样，步长 ≤ 判定盒边长一半，
            // 保证路径上任意 hurtbox 都不会被跳过。
            // 【v183】千兆针雨与幻梦零剑气同走轻量扫掠：针弹 180/s 每 tick 走 3 单位、
            // 判定盒宽约 0.35 → 原细分成 15 次全层 OverlapBox/发/tick，6 发/波 × 5 波
            // 峰值 30 发同时在场 ≈ 450 次/tick（约 27000 次/秒），实测 dt 爬到 173.6ms。
            // 改为 30Hz 单次扫掠盒（仅沿运动 Y 轴扩展 travel，不横向扩大误伤邻列），
            // 配合 collider Immune 跳过，命中判定与伤害口径不变。
            float travel = Vector2.Distance(p.PrevPos, p.Pos);
            int steps = fastSweep ? 1 : Mathf.Max(1, Mathf.CeilToInt(travel / (size.x * 0.5f)));
            Vector2 querySize = genmu ? size + new Vector2(travel, travel)
                              : gigaSpear ? new Vector2(size.x, size.y + travel)
                              : size;
            Vector2 segDelta = p.Pos - p.PrevPos;
            float segLenSq = segDelta.x * segDelta.x + segDelta.y * segDelta.y;
            bool hitSomething = false;
            for (int s = 0; s <= steps && !hitSomething; s++)
            {
                Vector2 sample = fastSweep
                    ? (p.PrevPos + p.Pos) * 0.5f
                    : Vector2.Lerp(p.PrevPos, p.Pos, s / (float)steps);
                int n = Physics2D.OverlapBox(sample, querySize, 0f, filter, _overlaps);
                if (n > 0 && !fastSweep && (p.Ticks % 20 == 0))
                    _log?.LogDebug($"Buster tick={p.Ticks} sample={sample} overlaps={n}");

                for (int i = 0; i < n; i++)
                {
                    var col = _overlaps[i];
                    if (col == null) continue;
                    // 【v165】已割掉的草残留碰撞盒（只剩 GrassBehaviour、GrassCut 已 Destroy）
                    // 不再作为可命中目标：旧版会在这里命中它并消耗子弹，表现为"子弹打到空气中消失"。
                    if (DamageService.IsCutGrassRemainder(col.gameObject)) continue;
                    // 幻梦零剑气：同一碰撞体已被本道剑气命中过就 O(1) 跳过，
                    // 不再做父链组件扫描 / FSM 反射 / 重复 DamageService.Hit。
                    int colId = fastSweep ? col.GetInstanceID() : 0;
                    if (fastSweep && p.Immune.Contains(colId)) continue;
                    // 【useTriggers=true 后的名字黑名单】排除感知/检测/拾取/地形盒。
                    // 这些盒比实体大得多，会让"敌人离很远也掉血、子弹炮口瞬消"。
                    string cn = col.name;
                    if (cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cn.IndexOf("Alert", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cn.Contains("Terrain Box") || cn.Contains("Physics Pusher") ||
                        cn.Contains("Pickup") || cn.Contains("Detector") ||
                        cn.Contains("Check") ||
                        // 【v177】场景外观区域吞弹根治：实测日志铁证 100 次
                        // `[BULLETdiag] hit col=Scene Appearance Region target=City Travel Tube`，
                        // 72 发 X 普通炮弹 ticks=1 即 `cause=target:City Travel Tube`。
                        // 它是气动管道的场景表现体积（父链 PlayMakerNPC/PlayMakerFSM），
                        // 不是实体/可破坏器物，却横跨大半屏 → 排除，避免炮口瞬消。
                        cn.IndexOf("Appearance Region", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                        // 【v198】Bellway 区域炮弹炮口瞬消根治：实测日志铁证 111 发 ticks=1
                        // `[BULLETdiag] hit col=Start Region target=Bellway Toll Machine`，
                        // 它是 Bellway Toll Machine 的场景启动/演出体积盒（非实体、非器物），
                        // 却因父链 FSM 含受击事件被当成可命中器物 → 炮弹贴炮口即被消耗、
                        // 还会误触发 Bellway 机械的 FSM。与 v177 同口径按名字排除；
                        // 真墙/敌人/可破坏器物命名均不含 "Start Region"。
                        cn.IndexOf("Start Region", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                        // 【v105】水花飞溅粒子(Spatter White R(Clone))是特效，不是可命中目标，
                        // 直接跳过（它同时在地形链被排除）。水面 Splash Surface 走下方 softWater
                        // 穿透路径：保留水花交互但子弹继续飞，与 v104 瀑布一致。
                        cn.IndexOf("Spatter", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    // 排除货币/掉落物（Shell Shard 等实现 IHitResponder，但不该被子弹打）。
                    // 【十轮】茧类（阵亡留下的茧）单独放行，它不是掉落物。
                    bool cocoonOk = false;
                    {
                        var cps = col.GetComponentsInParent<MonoBehaviour>(true);
                        for (int k = 0; k < cps.Length; k++)
                            if (cps[k] != null && cps[k].GetType().Name.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                            { cocoonOk = true; break; }
                    }
                    if (!cocoonOk && col.GetComponentInParent<CurrencyObjectBase>() != null) continue;

                    var hm = col.GetComponentInParent<HealthManager>();
                    bool enemyOk = hm != null && !hm.isDead;
                    // 【v102】v101 过度拦截根治：
                    // 实测日志 `[BULLETdiag] skip enemy attack col=Bay Jelly Giant (2)` 表明
                    // 敌人【本体受击盒】的父链同样带 DamageHero（接触伤害），v101 只要
                    // GetComponentInParent<DamageHero>()!=null 就 continue，导致子弹穿过敌人。
                    // 真正的攻击盒是敌人根节点【以外】的子物体，且名字明确（Hero Damager 等）。
                    // 现在只跳过这类子物体攻击盒；敌人本体盒、器物、公告栏、真墙规则不变。
                    DamageHero attackDh = enemyOk ? GetEnemyAttackDamageHero(col, hm) : null;
                    if (attackDh != null)
                    {
                        if (p.Ticks % 20 == 0)
                            _log?.LogDebug($"[BULLETdiag] skip enemy attack col={col.name} dh={attackDh.gameObject.name} owner={hm.name}");
                        continue;
                    }
                    // 【2026-12-03 X 子弹打物品根治】与 Zero 近战统一：宿主所有可命中
                    // 对象都实现 IHitResponder（Breakable/Grass/Lever/SilkcatcherPlant/
                    // ActivatorPlatform 等 31 种）。旧实现只认 HealthManager → 物品全部
                    // 穿透。改为通用 responder 识别。
                    GameObject hitTarget = null;
                    if (enemyOk)
                    {
                        hitTarget = hm.gameObject;
                    }
                    else
                    {
                        // 【v89 布条/任务板破坏对齐近战】Zero 近战 MeleeCombat 专门找
                        // Breakable 本体（propOk ? breakable.gameObject）作为 hitTarget，
                        // 所以能推进 Breakable.Hit 的 hitsLeft 直到破坏。旧子弹只找
                        // 第一个 IHitResponder（如 Attack Force / TinkEffect），HitTaker
                        // 从它出发沿父链找 responder 时会因 HitRecurseUpwards/Rigidbody2D
                        // 截断而打不到真正的 Breakable → 布条只晃动不破坏。这里对齐近战：
                        // 有未破坏的 Breakable 就用它本体当命中目标。
                        var propBr = col.GetComponentInParent<Breakable>();
                        // 【v91】布条/硬物本体 Breakable 可能与外层命中盒（Attack Force）是兄弟，
                        // 不在父链上（v90 已实证 TinkEffect 是这种结构）。父链找不到时补搜
                        // 同一父对象兄弟子树（3.5f 距离上限防误伤），让 X 子弹与 Zero 近战
                        // 一样把 hitTarget 定位到本体，推进 hitsLeft 直到破坏。
                        if (propBr == null || propBr.IsBroken)
                        {
                            var brParent = col.transform.parent;
                            if (brParent != null)
                            {
                                var brSibs = brParent.GetComponentsInChildren<Breakable>(true);
                                for (int bi = 0; bi < brSibs.Length; bi++)
                                {
                                    var sibBr = brSibs[bi];
                                    if (sibBr == null || sibBr.IsBroken) continue;
                                    if (Vector3.Distance(sibBr.transform.position, col.transform.position) > 3.5f) continue;
                                    propBr = sibBr;
                                    break;
                                }
                            }
                        }
                        if (propBr != null && !propBr.IsBroken)
                            hitTarget = propBr.gameObject;

                        // 【v89】已命中 Breakable 本体时不再用其它 responder 覆盖，
                        // 否则又会退回 Attack Force 那层，破坏计数再次打不到 Breakable。
                        var all = hitTarget != null ? new MonoBehaviour[0] : col.GetComponentsInParent<MonoBehaviour>(true);
                        for (int r = 0; r < all.Length; r++)
                        {
                            if (all[r] is IHitResponder)
                            {
                                // 【2026-12-05 死亡残留盒吞子弹根治】GetComponentsInParent(true)
                                // 包含已禁用组件：怪死亡后尸体/残留碰撞盒仍挂着 IHitResponder，
                                // BOSS 沉地后碰撞盒也可能残留 → 子弹把它们当合法目标打中后消失。
                                // 正解：若该 responder 所属对象链上有 isDead 的 HealthManager，
                                // 或对象已 inactive，则视为残留，跳过（子弹继续飞）。
                                var respGo = all[r].gameObject;
                                if (respGo == null || !respGo.activeInHierarchy) continue;
                                var deadHm = respGo.GetComponentInParent<HealthManager>();
                                if (deadHm != null && deadHm.isDead) continue;
                                hitTarget = respGo;
                                break;
                            }
                        }
                        // 茧类无 IHitResponder 时按茧本体作为命中目标；
                        // DamageService.Hit 会反射调用 WasHit() 完成交互。
                        if (hitTarget == null && cocoonOk)
                        {
                            var cps2 = col.GetComponentsInParent<MonoBehaviour>(true);
                            for (int k = 0; k < cps2.Length; k++)
                                if (cps2[k] != null && cps2[k].GetType().Name.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                                { hitTarget = cps2[k].gameObject; break; }
                        }
                        // 【v87 布条/铃铛/机关无交互根治】与近战 MeleeCombat 对齐：
                        // 布条类器物（AutoGenerateHangingRope/SilkSnare/ReelbugHangingBoard/
                        // 铃铛/机关）既不实现 IHitResponder 也无 HealthManager，只靠 PlayMaker
                        // FSM 的 TAKE DAMAGE/HIT/DAMAGE 事件响应。旧子弹分支在这里直接
                        // continue → 布条 collider 从未进命中链（日志铁证：0 次布条命中），
                        // 表现为"打布条无交互、子弹穿过去"。FSM 含受击事件者视为可命中器物。
                        if (hitTarget == null)
                        {
                            var fsmAll = col.GetComponentsInParent<PlayMakerFSM>(true);
                            for (int fi = 0; fi < fsmAll.Length; fi++)
                            {
                                if (FsmHasHitEvent(fsmAll[fi]))
                                {
                                    hitTarget = fsmAll[fi].gameObject;
                                    break;
                                }
                            }
                        }
                        // 【v159】植被/梅果采集物：无 IHitResponder/受击 FSM 时以 collider 本体作
                        // 命中目标，DamageService.Hit 内 SimulateFoliageBerryTouch 补调原生交互。
                        if (hitTarget == null && DamageService.IsFoliageOrBerry(col.gameObject))
                            hitTarget = col.gameObject;
                        if (hitTarget == null) continue;
                    }
                    int id = hitTarget.GetInstanceID();
                    // 主弹：每个敌人只命中一次（stay=true 继续飞）。
                    // 残留球：不进免疫表，改用 linger_frames（5 tick）冷却，
                    // 这样同一敌人站在球里会每 5 tick 受一次伤，与原版一致。
                    if (!p.IsBall && p.Immune.Contains(id)) continue;
                    if (p.IsBall && p.HitCooldown > 0) continue;

                    // 命中点必须落在目标实际包围盒内（含判定盒半径容差）。
                    // 不用"中心距离"——大体型 Boss 的身体中心离命中点很远会被误排除。
                    // 这保证子弹确实飞到目标身上，而不是被大感知盒的边缘擦到。
                    // 【v183】宽扫掠盒的 sample 在中点，须取扫掠段上离目标最近的真实位置
                    // 做命中容差与伤害落点判定，否则长距离飞行会漏伤。
                    Vector2 hitSample = sample;
                    if ((gigaSpear || genmu || p.IsGenmuBigWave) && segLenSq > 0.0001f)
                    {
                        var cb = col.bounds.center;
                        float t = Mathf.Clamp01(((cb.x - p.PrevPos.x) * segDelta.x
                                               + (cb.y - p.PrevPos.y) * segDelta.y) / segLenSq);
                        hitSample = p.PrevPos + segDelta * t;
                    }
                    var b = col.bounds;
                    // 【v185】幻梦零超大剑气（IsGenmuBigWave）判定盒宽 12.84 / 高 24，
                    // 旧版把扫掠采样点 sample（剑气中心线）当命中点且用 size.x 当圆形
                    // 容差半径 → 打到远处物体时受击特效飘在离目标十几单位的空中。
                    // 改为：容差按扫掠盒 AABB 半尺寸判定，命中点取目标 collider 上
                    // 离扫掠段最近的点（clamp 到 bounds），保证特效贴在受击物体表面。
                    if (p.IsGenmuBigWave)
                    {
                        float gx = Mathf.Max(b.min.x - hitSample.x, 0f, hitSample.x - b.max.x);
                        float gy = Mathf.Max(b.min.y - hitSample.y, 0f, hitSample.y - b.max.y);
                        if (gx > querySize.x * 0.5f + 0.1f || gy > querySize.y * 0.5f + 0.1f)
                            continue;
                        hitSample = new Vector2(Mathf.Clamp(hitSample.x, b.min.x, b.max.x),
                                                Mathf.Clamp(hitSample.y, b.min.y, b.max.y));
                    }
                    else
                    {
                        float dx = Mathf.Max(b.min.x - hitSample.x, 0f, hitSample.x - b.max.x);
                        float dy = Mathf.Max(b.min.y - hitSample.y, 0f, hitSample.y - b.max.y);
                        if (dx * dx + dy * dy > size.x * size.x) continue;
                    }

                    // 【v104】软水体（Soft Waterfall Region / Rain Region (Waterfall) 等）不是实体：
                    // 仍然走 DamageService.Hit 触发原生水花 FSM/ReceivedDamageProxy 交互，
                    // 但子弹不能被消耗，否则洛克人原版"打水花、弹继续飞"变成"水吞弹"。
                    // 只按名字识别 Waterfall，且必须已经过上面的器物/FSM 命中判定，
                    // 真墙、敌人、公告栏、布条都不受影响。
                    bool softWater = IsSoftWaterVolume(hitTarget, col);
                    // 【v166】软植被（草/树莓/苔藓丛等）与软水体同样处理：照常走 DamageService.Hit
                    // 触发割草/采集交互，但子弹不被消耗、继续向前飞。带 Breakable/IHitResponder/
                    // TinkEffect 的硬物（苔藓球/钟乳石）不算软植被，仍照常消耗子弹。
                    bool softPass = softWater || (!p.IsBall && DamageService.IsSoftVegetation(col.gameObject));
                    if (fastSweep) p.Immune.Add(colId);
                    if (!fastSweep)
                    {
                        _log?.LogDebug($"[BULLETdiag] hit col={col.name} target={hitTarget.name} enemy={enemyOk} active={hitTarget.activeInHierarchy} softWater={softWater} softPass={softPass}");
                        if (p.IsGenmuBigWave)
                            _log?.LogInfo($"[GENMUbig] hit col={col.name} target={hitTarget.name} enemy={enemyOk} at={hitSample} dmg={p.Damage}");
                    }
                    // 统一伤害落地（v58：特殊弹命中不回能）
                    // 【v100】子弹扫掠采样点就是真实命中点，传给 DamageService 让 tink 火花落在牌子表面。
                    DamageService.Hit(hitTarget, p.Damage, p.Direction, melee: false, stun: 0.4f,
                                      noEnergy: p.NoEnergy, hitPoint: hitSample);
                    if (p.IsBall)
                    {
                        // 原版 Hitbox.linger_frames=5：命中后禁用 5 物理帧再启用。
                        // 【v8】円光輪用自己的高频间隔（默认 3 tick=20Hz）覆盖。
                        p.HitCooldown = p.IsEnkourin && p.HitCooldownTicks > 0
                            ? p.HitCooldownTicks
                            : Mathf.Max(1, TuningConfig.Values.plasmaBallLingerTicks);
                    }
                    else
                    {
                        p.Immune.Add(id);
                        if (!softPass && p.SpawnBallOnHit)
                        {
                            float ahead = 20f / BakedSpriteSheet.PixelsPerUnit * charScale;
                            float ballDir = p.Vel.x >= 0f ? 1f : -1f;
                            SpawnBall(hitSample + new Vector2(ballDir * ahead, 0f), ballDir);
                        }
                        if (!softPass && !p.Pierce)
                        {
                            p.Dead = true; p.DeathCause = "target:" + hitTarget.name;
                        }
                        else if (softPass && (p.Ticks % 20 == 0))
                        {
                            _log?.LogDebug($"[BULLETdiag] soft pass-through target={hitTarget.name} at={hitSample} ticks={p.Ticks} (interaction kept, projectile alive)");
                        }
                    }
                    hitSomething = true;
                    break;
                }
            }
        }

        // 命中回调期间入队的残留球，统一在这一帧加入（避免 foreach 中改集合）。
        if (_pendingBalls.Count > 0)
        {
            _live.AddRange(_pendingBalls);
            _pendingBalls.Clear();
        }

        // 清理死亡子弹
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            if (!_live[i].Dead) continue;
            _log?.LogDebug($"Buster removed: ticks={_live[i].Ticks} cause={_live[i].DeathCause}");
            if (_live[i].Renderer != null) Destroy(_live[i].Renderer.gameObject);
            _live.RemoveAt(i);
        }
    }

    /// <summary>
    /// 【v160】供 HitboxDebugMod 反射读取的大剑气虚拟判定盒快照：
    /// Vector4(cx, cy, w, h) = 扫掠包络的中心与宽高（按 8 开启判定框后以亮紫色绘制）。
    /// </summary>
    public IReadOnlyList<Vector4> DebugBigWaveBoxes
    {
        get
        {
            var list = new List<Vector4>();
            for (int i = 0; i < _live.Count; i++)
            {
                var p = _live[i];
                if (p.Dead || !p.IsGenmuBigWave) continue;
                var size = p.HitSize * TuningConfig.Values.projectileHitboxScale;
                float travel = Vector2.Distance(p.PrevPos, p.Pos);
                list.Add(new Vector4((p.PrevPos.x + p.Pos.x) * 0.5f,
                                     (p.PrevPos.y + p.Pos.y) * 0.5f,
                                     size.x + travel, size.y + travel));
            }
            return list;
        }
    }

    private void Draw()
    {
        foreach (var p in _live)
        {
            if (p.Dead || p.Renderer == null) continue;
            // 【2026-12-21 落凤破同款隐藏期】飞够距离才显示。
            if (p.HideUntilAge > 0f && p.Age < p.HideUntilAge)
            {
                p.Renderer.enabled = false;
                continue;
            }
            if (!p.Renderer.enabled) p.Renderer.enabled = true;
            p.Renderer.transform.position = new Vector3(p.Pos.x, p.Pos.y, 0f);
            // 【2026-12-21 幻梦零剑气】绕 Z 轴旋转到飞行方向（其它弹 RotationDeg=0 不受影响）。
            if (p.RotationDeg != 0f)
            {
                var e = p.Renderer.transform.eulerAngles;
                p.Renderer.transform.eulerAngles = new Vector3(e.x, e.y, p.RotationDeg);
            }

            // 原版弹体动画：普通弹 18fps；Plasma 飞行弹 20fps；残留球 30fps。
            if (p.Frames != null && p.Frames.Length > 0)
            {
                float fps = p.FrameFps > 0f ? p.FrameFps
                          : (p.IsBall ? 30f : (p.SpawnBallOnHit ? 20f : 18f));
                int frame;
                if (p.IntroFrames > 0)
                {
                    float introEnd = p.IntroFrames / fps;
                    if (p.Age < introEnd)
                    {
                        frame = Mathf.Clamp(Mathf.FloorToInt(p.Age * fps), 0, p.IntroFrames - 1);
                    }
                    else
                    {
                        int loopStart = Mathf.Clamp(p.LoopStart, 0, p.Frames.Length - 1);
                        int loopLen = Mathf.Max(1, p.Frames.Length - loopStart);
                        frame = loopStart + (Mathf.FloorToInt((p.Age - introEnd) * fps) % loopLen);
                    }
                }
                else
                {
                    frame = Mathf.FloorToInt(p.Age * fps) % p.Frames.Length;
                }
                p.Renderer.sprite = p.Frames[frame];
            }
            // 残留球原版 random_sprite_v_flip + flip_every_frame：每帧随机纵向翻转。
            if (p.IsBall && Random.value < 0.5f) p.Renderer.flipY = !p.Renderer.flipY;
            // 残留球消失不要淡出闪烁（原版 lifetime 到直接销毁）；普通弹尾段淡出。
            float alpha = p.IsBall ? 1f : Mathf.Clamp01(p.TimeLeft / 0.15f);
            p.Renderer.color = new Color(1f, 1f, 1f, alpha);
        }
    }

    public void ClearAll()
    {
        foreach (var p in _live)
            if (p.Renderer != null) Destroy(p.Renderer.gameObject);
        foreach (var p in _pendingBalls)
            if (p.Renderer != null) Destroy(p.Renderer.gameObject);
        _live.Clear();
        _pendingBalls.Clear();
    }

    /// <summary>
    /// 【v104】软水体识别：日志铁证 [PROPtree] <Soft Waterfall Region> 带
    /// ReceivedDamageProxy + FSM 受击事件，被当器物命中后原逻辑直接销毁子弹。
    /// 瀑布/雨域是体积不是实体，应保留水花交互但让弹继续飞。
    /// 认名字含 Waterfall / Splash Surface / Hard Water Surface 的目标
    /// （调用方已确认它是合法器物目标），避免把带这些字的真岩壁误判——
    /// 真墙走 IsSolidTerrain 独立链。
    /// 【v105】船边水面 Hard Water Surface→Splash Surface 带 IHitResponder，
    /// 日志铁证 Buster removed target=Splash Surface：水花交互要保留，子弹不能消失。
    /// </summary>
    private static bool IsSoftWaterVolume(GameObject target, Collider2D col)
    {
        if (TuningConfig.Values.projectileSoftWaterPassthrough <= 0) return false;
        string[] names = new string[] {
            target != null ? target.name : null,
            col != null ? col.name : null
        };
        string[] keys = new string[] { "waterfall", "splash surface", "hard water surface", "water surface" };
        for (int i = 0; i < names.Length; i++)
        {
            if (string.IsNullOrEmpty(names[i])) continue;
            for (int k = 0; k < keys.Length; k++)
                if (names[i].IndexOf(keys[k], System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    /// <summary>
    /// 【v87】器物只靠 PlayMaker FSM 事件响应（铃铛/布条/机关等不实现 IHitResponder，
    /// 也无 HealthManager）。与 MeleeCombat.FsmHasHitEvent 完全一致的只读反射判定：
    /// FSM 的 Events 里含 TAKE DAMAGE / HIT / DAMAGE 之一即视为可命中器物。
    /// </summary>
    private static bool FsmHasHitEvent(PlayMakerFSM fsm)
    {
        if (fsm == null) return false;
        try
        {
            var fsmObj = fsm.Fsm;
            if (fsmObj == null) return false;
            var eventsProp = fsmObj.GetType().GetProperty("Events");
            var events = eventsProp != null ? eventsProp.GetValue(fsmObj, null) : null;
            var list = events as System.Collections.IEnumerable;
            if (list == null) return false;
            foreach (var e in list)
            {
                if (e == null) continue;
                string name = null;
                try
                {
                    var np = e.GetType().GetProperty("Name");
                    if (np != null) name = np.GetValue(e, null) as string;
                }
                catch { }
                if (string.IsNullOrEmpty(name)) name = e.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                // 【v159】采集物/植被 FSM 常用 COLLECT/CUT/INTERACT/CONTACT 等事件，
                // 旧版只认 TAKE DAMAGE/HIT/DAMAGE → moss_berry_fruit 被当墙吞弹。
                if (name.IndexOf("TAKE DAMAGE", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || string.Equals(name, "HIT", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "DAMAGE", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "COLLECT", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "COLLECTED", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "PICKUP", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "INTERACT", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "CONTACT", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "CUT", System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "BREAK", System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 【v87】实体地形判定：只把"非 trigger、无玩家/敌人/器物/掉落物/茧组件"的
    /// collider 当作墙。感知盒（Range/Alert/Detector/Check/Emerge）与触发器一律不算，
    /// 避免子弹被行为盒吞掉。用于普通炮弹碰墙消失（不穿墙）。
    /// </summary>
    /// <summary>
    /// 【v93】提升为 internal 供贴墙检测复用：判定一个碰撞体是否"真地形墙"。
    /// 触发器/敌人/主角/器物(IHitResponder)/带受击 FSM 的一律排除——
    /// 蹭到布条、Attack Force 感知盒、铃铛等不该触发攀墙斩。
    /// </summary>
    internal static bool IsSolidTerrain(Collider2D col)
    {
        if (col == null) return false;
        // 【v159】梅果(moss_berry_fruit)/草丛等场景采集物非 trigger、无 responder/受击 FSM，
        // 旧版在这里被判成实心墙 → 日志铁证 `[BULLETdiag] terrain kill col=moss_berry_fruit`，
        // 子弹从未进入命中链。先排除植被/果实，再走下面的真墙判定。
        if (DamageService.IsFoliageOrBerry(col.gameObject)) return false;
        if (col.isTrigger) return false;              // 触发器/感知盒不是墙
        string cn = col.name != null ? col.name : "";
        // 行为盒（大范围感知/出场/检测）排除——名字黑名单与命中循环一致
        if (cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Alert", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Detector", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Check", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("GameObject", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v100】虚空挡弹根治：日志铁证 col=Activator。Activator/TestGameObjectActivator 是
            // FSM 机关触发器，不是实体墙；它们的 collider 可能非 trigger 且藏在无可见渲染处。
            || cn.IndexOf("Activator", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v104】瀑布/雨域是软体积，不是实心墙；避免地形链同样吞弹。
            || cn.IndexOf("Waterfall", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v105】船边水花粒子(Spatter White R(Clone))被当实体墙吞弹：
            // 日志铁证 terrain kill col=Spatter White R(Clone)。水花是特效不是墙。
            || cn.IndexOf("Spatter", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v109】船上小游戏区(Aqueduct_05)子弹发射 3~6 tick 即消失，日志铁证
            // terrain kill col=Attack Force / col=Hang Point。二者都不是实体墙：
            //   Attack Force = 器物外层攻击受力盒（v89/v91 已确认其父链带 Breakable/TinkEffect），
            //   Hang Point   = 船体/场景的悬挂挂点（走 FSM 事件，非实心地形）。
            // 它们非 trigger、无 IHitResponder/受击 FSM 命中本体的组件链上，旧 IsSolidTerrain
            // 才会误判为墙。加入地形黑名单后子弹继续飞，命中链仍可正常与器物交互。
            || cn.IndexOf("Attack Force", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Hang Point", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v165】空气中吞弹两类误判（v164 实测日志铁证）：
            //   Particle Stopper：粒子阻挡/场景过渡盒（comps=TransitionPoint,GateSnap），非实体墙；
            //   Corpse XXX(Clone)：敌人尸体（comps=ActiveCorpse,CorpseLandTint），无受击/无伤害，不该挡弹。
            || cn.IndexOf("Particle Stopper", System.StringComparison.OrdinalIgnoreCase) >= 0
            || cn.IndexOf("Corpse", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v177】场景外观区域（Scene Appearance Region）不是实体墙，地形链同样放行，
            // 与上方命中循环黑名单成对，避免子弹在管道区一进区域就消失。
            || cn.IndexOf("Appearance Region", System.StringComparison.OrdinalIgnoreCase) >= 0
            // 【v202】丝之歌宿主自带的玩家物理推挤器（非 trigger、父链无 HeroController）
            // 不是实体墙：慢速/贴身发射的炮弹会被它当墙吞掉（日志 126 次
            // `terrain kill col=Hero Physics Pusher`，全部集中在行走 Zero buster）。
            || cn.IndexOf("Hero Physics Pusher", System.StringComparison.OrdinalIgnoreCase) >= 0)
            return false;
        var comps = col.GetComponentsInParent<MonoBehaviour>(true);
        for (int i = 0; i < comps.Length; i++)
        {
            var c = comps[i];
            if (c == null) continue;
            if (c is HeroController || c is HealthManager || c is IHitResponder ||
                c is CurrencyObjectBase) return false;
            string tn = c.GetType().Name;
            if (tn == "DamageHero" || tn == "SilkSnare" || tn == "AutoGenerateHangingRope" ||
                tn.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                // 【v100】任何 Activator 类机关（FSM 激活器/平台激活器）都不是实心地形。
                tn.IndexOf("Activator", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                // 【v165】场景过渡点/门吸附点、尸体组件都不是实体墙（见上方名字黑名单同批修复）。
                tn == "TransitionPoint" || tn == "GateSnap" || tn == "ActiveCorpse" ||
                // 【v178】动态碎块/弹跳物不是实心墙：21:12 实测日志铁证 119 次
                // `[TERRAINdiag] solid=Top_chunk2 layer=18 comps=[ObjectBounce,DebrisPiece,FinishingRigidBody,]`，
                // X 普通炮弹 ticks=4 即 `terrain:Top_chunk2` 消失；反编译确认 DebrisPiece
                // 是打碎后 Launch 飞出的碎块、ObjectBounce 管弹跳回收、FinishingRigidBody 管收尾。
                // 这类动态碎块会横在角色前方大片区域吞弹，排除后子弹照常飞行。
                tn == "DebrisPiece" || tn == "ObjectBounce" || tn == "FinishingRigidBody")
                return false;
        }
        // 带受击 FSM 的是器物，不是墙
        var fsms = col.GetComponentsInParent<PlayMakerFSM>(true);
        for (int i = 0; i < fsms.Length; i++)
            if (FsmHasHitEvent(fsms[i])) return false;
        return true;
    }

    /// <summary>
    /// 【v102】只识别"敌人攻击盒"，不误伤敌人本体受击盒。
    /// 敌人本体（如 Bay Jelly Giant）常把 DamageHero 直接挂在 HealthManager 根节点上，
    /// 用于接触伤害；这类盒必须允许子弹命中。真正的攻击盒在根节点以外的子物体，
    /// 且名字含 Damager/Attack/Slash/Projectile/Hitbox/Claw/Tentacle 等语义。
    /// </summary>
    private static DamageHero GetEnemyAttackDamageHero(Collider2D col, HealthManager hm)
    {
        if (col == null || hm == null) return null;
        if (col.GetComponentInParent<Breakable>() != null) return null;
        if (col.GetComponentInParent<TinkEffect>() != null) return null;
        var dh = col.GetComponentInParent<DamageHero>();
        if (dh == null) return null;
        // 本体盒：DamageHero 与 HealthManager 同一个 GameObject → 不跳过。
        if (dh.gameObject == hm.gameObject) return null;
        string n = ((col.name ?? "") + " " + (dh.gameObject.name ?? "")).ToLowerInvariant();
        if (n.Contains("damager") || n.Contains("attack") || n.Contains("slash") ||
            n.Contains("projectile") || n.Contains("hitbox") || n.Contains("claw") ||
            n.Contains("tentacle"))
            return dh;
        return null;
    }

    private void OnDestroy() { ClearAll(); Instance = null; }
}
