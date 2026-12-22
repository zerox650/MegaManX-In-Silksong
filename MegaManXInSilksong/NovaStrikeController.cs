using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-04】终极甲 X 特殊攻击「天星击」（旧称 Nova Strike）—— X6 行为复刻。
///
/// 原版源码（Entity_Player_X_Weapon_manager.gd）:
///   :128-130 触发：giga_attack 键 + Body_Part==ULTIMATE（无能量/冷却，空中可用）
///   :377-400 起手：GIGA 状态/关重力/velocity.y=-200(0.22s回零)/dir=0.8*朝向
///                 —— 用户查证：前摇是「起跳一点点 + 往前一点点」，空中也有轻微上升。
///   :402-427 飞行：伤害99、判定 96x60px、无敌、dir=3.4*朝向、y=0、持续 0.5s
///   EntityPlayer.gd:509-515 撞墙提前 end_giga()
///
/// 【2026-12-04 定案】
///   - 身体帧 PS1 b16 8格：前 4 格起手一次，后 4 格特效只播第 2/4 格（绝对格 5/7）。
///   - 前摇小跳+小前冲在 windup 内线性衰减到 0（幅度 tuning 可调，避免原版 200 过高）。
///   - 方向触发即锁，空中不换向；这与 MegaDash 的 AirDash 是两套独立逻辑，
///     收尾不再把 Flight 末速交给冲刺动量链路（弹弓突窜根因）。
/// </summary>
[DefaultExecutionOrder(10001)]
public sealed class NovaStrikeController : MonoBehaviour
{
    public static NovaStrikeController Instance { get; private set; }

    private enum Phase { None, Windup, Flight, Recover }
    private Phase _phase = Phase.None;
    private ManualLogSource _log;
    private Rigidbody2D _rb;
    private HeroController _hero;

    private float _timer;
    private int _dir;
    private int _windupTriggeredFp;   // 第 5 帧触发标记（防重复）
    private float _flightVx;          // 本帧飞行段末速，供 Recover 动量衔接
    // 【2026-12-04 天星击】原版起手前摇是「起跳一点点 + 往前一点点」，
    // 空中触发也有轻微上升。丝之歌关重力后恒定 vy 会一直上升，
    // 所以起跳/前冲速度都在 windup 内线性衰减到 0（novaStrikeHopDuration）。
    private float _hopVy;
    private float _hopVx;
    private float _hopElapsed;
    private float _windupVy;
    private float _windupVx;
    // 【2026-12-04 五次纠错·照抄 AirDash】宿主 HeroController.FixedUpdate 每物理帧
    // 无条件把 gravityScale 恢复成默认值 → Trigger 里设一次 0 会被下一帧覆盖，
    // 表现"缓慢下落"。必须在自己的 FixedUpdate（执行序 10001，晚于宿主）每帧重锁。
    private float _savedGravityScale = -1f;
    // 【2026-12-05】本轮天星击是否已开 SetTakeNoDamage（Cover hazard），收尾必须还原。
    private bool _takeNoDamageOn;
    // 【2026-12-05 十一轮·用户纠正】无敌不能再参考丝刃镖/十字绣的 parryInvulnTimer：
    // 原生 TakeDamage 第51673行对 hazard 特殊放行——parryInvulnTimer>0 时蒸汽/岩浆
    // 反而绕过 !CanTakeDamage() 继续扣血（用户实测）。
    // 正解参考「小骑士 mod 暗影冲刺」：置 cState.shadowDashing 状态位 + 在
    // CanTakeDamage / TakeDamage 的 Prefix 直接短路整个方法，所有 hazardType 一律挡住。
    // 丝之歌原生 CheckParry / TakeDamage(ENEMY) 也读 shadowDashing，双保险。
    // 注意：原生 HeroAnimationController 只在 cState.dashing 时才播 Shadow Dash 动画，
    // 天星冲不设 dashing，因此不会覆盖 X/Zero 外观。
    private System.Reflection.FieldInfo _shadowDashingField;
    private bool _shadowDashInvulnOn;

    // 【2026-12-05 撞墙立刻攀墙】宿主私有方法 BeginWallSlide(bool requireInput) /
    // ForceTouchingWall()：前者 requireInput=false 无条件进入墙滑，后者按当前朝向
    // 刷新 touchingWallL/R。反射缓存，撞墙时调用让宿主接管攀墙。
    private System.Reflection.MethodInfo _forceTouchingWallMethod;
    private System.Reflection.MethodInfo _beginWallSlideMethod;
    /// <summary>Harmony Prefix 用：本帧天星冲是否处于暗影冲刺式无敌。</summary>
    public bool ShadowDashInvulnerabilityOn => _shadowDashInvulnOn;

    // 【2026-12-05】去重改为 instance id：与 MeleeCombat 一致，同一敌人多个 collider
    // （本体 + Damager + 感知盒）只结算一次。
    private readonly HashSet<int> _hitThisStrike = new HashSet<int>();
    // 【v65】本次天星击是否裸X（用来分流伤害：裸X读 bareXNovaDamage，终甲沿用 novaStrikeDamage）
    private bool _isBareX;
    // 【2026-12-05 交互门挡住天星击】飞行期临时忽略的场景器物碰撞体；
    // 收尾时全部恢复，避免永久穿墙。
    private readonly List<Collider2D> _ignoredProps = new List<Collider2D>();

    /// <summary>状态机是否占用身体帧（PickAnimation 据此锁天星击动画）。</summary>
    public bool IsActive => _phase != Phase.None;

    /// <summary>
    /// 【2026-12-04 天星击与冲刺分流】天星击方向在触发瞬间锁定，
    /// 整个前摇/飞行/收尾都不随空中输入改变（原版 X6 / 丝刃镖式），
    /// 视觉朝向、判定盒、位移三者都读这个值，不走 MegaDash 的空中换向逻辑。
    /// </summary>
    public bool FacingRightLocked => _dir > 0;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[NOVA] NovaStrikeController initialized");
    }

    /// <summary>
    /// 尝试触发。调用方负责校验：X 角色 + 终极甲外观 + 开关。
    /// </summary>
    public bool Trigger(int facingRight)
    {
        if (_phase != Phase.None) return false;
        // 【v61】普通X(裸甲)天星击有独立开关 bareXNovaEnabled；终甲仍用 novaStrikeEnabled。
        // 只要任一路径开关开启就允许触发，避免关掉终甲开关连累普通X（或反之）。
        bool bareX = TuningConfig.Values.xArmorVisual == 0
                     && TuningConfig.Values.ultimateArmorVisual == 0;
        _isBareX = bareX;   // 【v65】伤害分流：裸X=70，终甲=99，互不连累
        bool enabled = bareX
            ? TuningConfig.Values.bareXNovaEnabled != 0
            : TuningConfig.Values.novaStrikeEnabled != 0;
        if (!enabled) return false;

        _hero = HeroController.instance;
        if (_hero == null) return false;
        _rb = _hero.GetComponent<Rigidbody2D>();

        _dir = facingRight >= 0 ? 1 : -1;
        _timer = 0f;
        _windupTriggeredFp = -1;
        _hitThisStrike.Clear();
        _phase = Phase.Windup;
        // 【2026-12-05 第七轮】天星击与冲刺共用原生冲刺音效（与 MegaDashController
        // 同 clip/同音量），触发瞬间播放一次，不另做专属音效。
        AudioManager.Play(AudioManager.Dash, 0.6f);

        // 【2026-12-04 天星击】原版起手 = 起跳一点点 + 往前一点点，
        // 空中触发同样有轻微上升（用户查证原版前摇）。两个分量都在 windup 内
        // 线性衰减到 0；方向从触发起锁定，绝不随空中输入改变。
        _hopVy = Mathf.Max(0f, TuningConfig.Values.novaStrikeGroundHopVy);
        _hopVx = Mathf.Max(0f, TuningConfig.Values.novaStrikeWindupForwardVx) * _dir;
        _hopElapsed = 0f;
        _windupVy = _hopVy;
        _windupVx = _hopVx;

        // 重力锁仍保留：宿主 FixedUpdate 每帧恢复 gravityScale，
        // 必须在自己的 FixedUpdate 重锁 0。固定 vy=-200 常驻会一直升高，
        // 改为在 Windup 内线性衰减到 0，Flight 段 Y 恒为 0。
        if (_rb != null)
        {
            float g = _rb.gravityScale;
            if (g > 0.0001f) _savedGravityScale = g;
            _rb.gravityScale = 0f;
            _rb.linearVelocity = new Vector2(_windupVx, _windupVy);
        }
        // 触发瞬间就把宿主朝向对齐锁定方向：视觉/枪口/判定盒不随空中输入翻转。
        SyncHostFacing();

        // 取消宿主/冲刺状态机的速度争夺，避免起手被冲刺覆盖。
        MegaDashController.Instance?.CancelForNovaStrike();
        // 【2026-12-05 蓄力释放瞬间天星击根治】蓄力松手那一帧 FireChargedShot 装了
        // _comboFrames(蓄力释放帧)+_attackPoseTimer；PickAnimation 虽因 nova.IsActive
        // 返回 NovaStrike，但 PosePlayer 的帧源选取 `_comboFramesTimer>0 → frames=_comboFrames`
        // 让释放帧盖掉 Nova 帧 → 实机"人物以蓄力释放动作平移过去"。与冲刺同理，这里
        // 清掉覆盖帧锁，让 Nova 帧正常显示。
        // 【2026-12-09 v12】升级为全瞬时表现清理：乱点可能已装载炮口火花/蓄力光球/
        // 剑光层/保护窗口，这些独立层不受 Nova 帧锁约束，不清就会在结束后重现。
        HeroVisualController.Instance?.ClearAllTransientFx();

        try { _hero.StartInvulnerable(TuningConfig.Values.novaStrikeWindup + TuningConfig.Values.novaStrikeDuration); }
        catch (System.Exception e) { _log?.LogWarning($"[NOVA] StartInvulnerable failed: {e.Message}"); }
        // 【2026-12-05 环境伤害无敌】原版 GIGA 状态 turn_off_hurtbox = 完全无伤，
        // StartInvulnerable 只挡敌人接触伤害，挡不住蒸汽/上升热气/下降岩浆等
        // HazardType 伤害（宿主走 hazardInvulnRoutine 独立通道）。宿主 SetTakeNoDamage()
        // 才是"全伤害免疫"开关，覆盖 hazard；Cancel 时务必 EndTakeNoDamage 还原。
        _takeNoDamageOn = false;
        try
        {
            _hero.SetTakeNoDamage();
            _takeNoDamageOn = true;
        }
        catch (System.Exception e) { _log?.LogWarning($"[NOVA] SetTakeNoDamage failed: {e.Message}"); }

        // 【2026-12-05 十一轮】暗影冲刺式无敌：置 cState.shadowDashing 状态位，
        // 并由 CombatPatches 的 CanTakeDamage/TakeDamage Prefix 短路所有伤害通道。
        // 宿主 CancelDash() 会清 shadowDashing → FixedUpdate 每物理帧重锁。
        ApplyShadowDashInvulnerability();

        int shownDmg = _isBareX && TuningConfig.Values.bareXNovaDamage > 0
            ? TuningConfig.Values.bareXNovaDamage : TuningConfig.Values.novaStrikeDamage;
        _log?.LogInfo($"[TENSEISEKI] trigger bareX={_isBareX} dir={_dir} dmg={shownDmg} dist={TuningConfig.Values.novaStrikeDashDistance} windupVy={_hopVy:0.0} windupVx={_hopVx:0.0}");
        return true;
    }

    /// <summary>
    /// 【2026-12-04 位移根治】Unity 帧序：FixedUpdate → 物理积分 → Update → LateUpdate。
    /// 重力锁照抄 AirDash 的「每物理帧重锁」，但**方向/输入逻辑完全独立**：
    /// 天星击方向触发即锁，不读空中输入，也不走 MegaDash 的 _isDashJumping 链路。
    /// </summary>
    private void FixedUpdate()
    {
        if (_phase == Phase.None || _rb == null) return;
        // 宿主 HeroController.FixedUpdate 每物理帧恢复重力，这里压回 0。
        _rb.gravityScale = 0f;
        // 宿主 CancelDash() 每帧可能清 shadowDashing → 每物理帧重锁暗影冲刺无敌位。
        if (_shadowDashInvulnOn) ApplyShadowDashInvulnerability();
        SyncHostFacing();
        if (_phase == Phase.Windup)
        {
            // 前摇：起跳一点点 + 往前一点点，两个分量同步衰减到 0。
            float hopDur = Mathf.Max(0.05f, TuningConfig.Values.novaStrikeHopDuration);
            _hopElapsed += Time.fixedDeltaTime;
            float t = Mathf.Clamp01(_hopElapsed / hopDur);
            _windupVy = _hopVy * (1f - t);
            _windupVx = _hopVx * (1f - t);
            _rb.linearVelocity = new Vector2(_windupVx, _windupVy);
        }
        else if (_phase == Phase.Flight)
        {
            // 【2026-12-05 十二轮】每物理帧重新扫描并忽略非地形碰撞体：
            // 大型精英怪死亡后的尸体盒、可破坏物残留盒可能在 BeginFlight 之后才
            // 启用/换层，只在起手扫一次会被它们挡住。真地形（TERRAIN/SOFT_TERRAIN）
            // 仍然保留碰撞，用于原版"撞 TileMap 提前 end_giga"。
            IgnoreNonTerrainColliders();
            // 高速直线冲刺，Y 锁 0；方向永远是触发时锁定的 _dir。
            _rb.linearVelocity = new Vector2(_flightVx, 0f);
        }
        else if (_phase == Phase.Recover)
        {
            // 【2026-12-04 本轮·弹弓根因】后摇不再被 FixedUpdate 沿用 Flight 末速，
            // 每物理帧把 X 清 0（Y 交还宿主），杜绝结束瞬间积攒动量突然释放。
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(0f, v.y);
        }
    }

    private void Update()
    {
        if (_phase == Phase.None) return;
        // 【2026-12-07】运行期卡死自愈：无敌期低频清理 doingHazardRespawn 残留。
        NovaInvulnShared.TickStuckGuard();
        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) { Cancel(); return; }
        if (_rb == null) _rb = _hero.GetComponent<Rigidbody2D>();

        float dt = Time.deltaTime;
        _timer += dt;

        switch (_phase)
        {
            case Phase.Windup:
                UpdateWindup(dt);
                break;
            case Phase.Flight:
                UpdateFlight(dt);
                break;
            case Phase.Recover:
                // 后摇：恢复重力，Y 交还宿主自然下落（照抄 AirDash 的 EndDash）。
                if (_savedGravityScale >= 0f && _rb != null)
                {
                    _rb.gravityScale = _savedGravityScale;
                    _savedGravityScale = -1f;
                }
                if (_timer >= 0.12f) Cancel();
                break;
        }
    }

    /// <summary>起手：4 帧@18fps≈0.222s；前摇是起跳一点点 + 往前一点点，结束切 Flight。</summary>
    private void UpdateWindup(float dt)
    {
        float windup = Mathf.Max(0.05f, TuningConfig.Values.novaStrikeWindup);
        // X/Y 都保留 FixedUpdate 衰减中的前摇位移；方向锁定不读输入。
        if (_rb != null) _rb.linearVelocity = new Vector2(_windupVx, _windupVy);

        int frame4 = Mathf.FloorToInt(Mathf.Clamp01(_timer / windup) * 4f);
        if (_windupTriggeredFp < 0) _windupTriggeredFp = frame4;

        if (_timer >= windup)
            BeginFlight();
    }

    private void BeginFlight()
    {
        _phase = Phase.Flight;
        _timer = 0f;
        _hitThisStrike.Clear();

        // 原版 turn_off_hurtbox(true) —— 用宿主 invulnerable 达到等效无敌。
        try { _hero.StartInvulnerable(TuningConfig.Values.novaStrikeDuration + 0.05f); }
        catch (System.Exception e) { _log?.LogDebug($"[NOVA] invuln refresh failed: {e.Message}"); }

        // 原版 dir=3.4*朝向、velocity.y=0；冲刺距离换算成恒定水平速度。
        // 【2026-12-05 第七轮】用户要求「往前的速度变快」：保留距离/时长原口径，
        // 只乘 novaStrikeSpeedMul（默认1.5 → 36单位/秒），可用 tuning 实时回调。
        float dur = Mathf.Max(0.05f, TuningConfig.Values.novaStrikeDuration);
        float speedMul = Mathf.Max(0.1f, TuningConfig.Values.novaStrikeSpeedMul);
        _flightVx = (TuningConfig.Values.novaStrikeDashDistance / dur) * speedMul * _dir;
        if (_rb != null) _rb.linearVelocity = new Vector2(_flightVx, 0f);

        // 【2026-12-05 十二轮】飞行期忽略所有非地形碰撞体（敌人尸体/破坏物残留/
        // 交互器物/粒子等），否则 Rigidbody2D 会被这些"看不见的墙"挡住。
        IgnoreNonTerrainColliders();

        _log?.LogInfo($"[NOVA] flight vx={_flightVx:0.0} dmg={TuningConfig.Values.novaStrikeDamage}");
    }

    /// <summary>TERRAIN(8)/SOFT_TERRAIN(25) 才是原版 X6 意义上的墙；其余层天星击都穿过。</summary>
    private static bool IsTerrainCollider(Collider2D c)
    {
        if (c == null) return false;
        int layer = c.gameObject.layer;
        return layer == 8 || layer == 25;
    }

    /// <summary>
    /// 【2026-12-05 十二轮】天星击贯穿一切非地形：每物理帧扫描飞行路径附近的
    /// 非地形 collider 并 IgnoreCollision。覆盖敌人尸体、破坏物残留、交互器物、
    /// 粒子/草等；这些盒可能在飞行途中才启用，故不能只在 BeginFlight 扫一次。
    /// </summary>
    private void IgnoreNonTerrainColliders()
    {
        var hero = _hero;
        if (hero == null) return;
        Collider2D[] bodies = hero.GetComponents<Collider2D>();
        if (bodies == null || bodies.Length == 0) return;
        try
        {
            float reach = Mathf.Max(2f, TuningConfig.Values.novaStrikeDashDistance + 1f);
            Vector2 origin = bodies[0].bounds.center;
            var scan = Physics2D.OverlapBoxAll(
                origin + new Vector2(_dir * reach * 0.5f, 0f),
                new Vector2(reach, Mathf.Max(1f, bodies[0].bounds.size.y + 1f)), 0f);
            for (int i = 0; i < scan.Length; i++)
            {
                var c = scan[i];
                if (c == null || c.isTrigger) continue;
                if (c.GetComponentInParent<HeroController>() != null) continue;
                if (IsTerrainCollider(c)) continue;
                if (_ignoredProps.Contains(c)) continue;
                for (int b = 0; b < bodies.Length; b++)
                    Physics2D.IgnoreCollision(bodies[b], c, true);
                _ignoredProps.Add(c);
            }
        }
        catch { }
    }

    private void RestoreIgnoredProps()
    {
        if (_ignoredProps.Count == 0) return;
        var hero = _hero != null ? _hero : HeroController.instance;
        Collider2D[] bodies = hero != null ? hero.GetComponents<Collider2D>() : null;
        try
        {
            if (bodies != null)
                for (int i = 0; i < _ignoredProps.Count; i++)
                    if (_ignoredProps[i] != null)
                        for (int b = 0; b < bodies.Length; b++)
                            Physics2D.IgnoreCollision(bodies[b], _ignoredProps[i], false);
        }
        catch { }
        _ignoredProps.Clear();
    }

    private void UpdateFlight(float dt)
    {
        // 原版 velocity.y=0（GIGA 关重力），LateUpdate 兜底防宿主覆盖。
        // 水平速度统一用 BeginFlight 算好的 _flightVx，不再重算（避免两帧漂移）。
        if (_rb != null) _rb.linearVelocity = new Vector2(_flightVx, 0f);

        DoHitbox();

        // 【2026-12-05 撞墙立刻攀墙】原版 EntityPlayer.gd:509-515 撞墙 end_giga()；
        // 用户定案：撞墙后立刻进入攀墙状态（不是顶着墙面下滑）。旧代码走 BeginRecover
        // 只清水平速度、恢复重力 → 角色贴墙往下掉 = "顶着墙下滑"。正解：结束天星击后
        // 反射调宿主 BeginWallSlide(false) 无条件进入墙滑（关重力/置 cState.wallSliding）。
        if (IsTouchingWall())
        {
            EndOnWallImpact();
            return;
        }

        if (_timer >= Mathf.Max(0.05f, TuningConfig.Values.novaStrikeDuration))
            BeginRecover();
    }

    private void BeginRecover()
    {
        _phase = Phase.Recover;
        _timer = 0f;
        // 【2026-12-04 本轮·弹弓根因】上一版把 Flight 末速×1.15 交给冲刺动量链路，
        // 且 Recover 0.12s 内 FixedUpdate 仍在沿用 Flight 末速 → 视觉上像
        // "结束瞬间把之前攒的动量一次释放，又往前窜"。本作 flight 已是位移主体，
        // 后摇只做重力/无敌交还，不继承任何水平动量。
        if (_rb != null)
        {
            Vector2 v = _rb.linearVelocity;
            _rb.linearVelocity = new Vector2(0f, v.y);
        }
        try { _hero.StartInvulnerable(0.02f); } catch { }
        _log?.LogDebug($"[NOVA] recover vx=0 (flight={_flightVx:0.0})");
    }

    private void LateUpdate()
    {
        if (_rb == null || _phase == Phase.None) return;
        // 本帧最后一次写入并重锁朝向：宿主 Update 可能塞进输入速度/翻转朝向，
        // 天星击方向不变（与 MegaDash 的空中换向彻底分开）。
        SyncHostFacing();
        if (_phase == Phase.Windup)
        {
            _rb.gravityScale = 0f;
            _rb.linearVelocity = new Vector2(_windupVx, _windupVy);
        }
        else if (_phase == Phase.Flight)
        {
            _rb.gravityScale = 0f;
            _rb.linearVelocity = new Vector2(_flightVx, 0f);
        }
    }

    /// <summary>把宿主朝向钉在触发时锁定的方向上（视觉/判定/位移统一）。</summary>
    private void SyncHostFacing()
    {
        var cs = _hero != null ? _hero.cState : null;
        if (cs != null && cs.facingRight != FacingRightLocked)
            cs.facingRight = FacingRightLocked;
    }

    /// <summary>96x60px 判定盒（原版 extents=48,30），按宿主的 px→世界比例换算。</summary>
    private void DoHitbox()
    {
        var hero = _hero;
        if (hero == null) return;

        // 【2026-12-05 判定盒误伤根治】旧口径 unit = HostRunSpeed/100 ≈ 6/100 = 0.06，
        // 96px×0.06 = 5.76 世界单位宽、60px×0.06 = 3.6 高 —— 角色身高只有约 1.5 单位，
        // 判定盒比人大 3~4 倍，所以会打到"不在攻击范围内"的敌人（含上下层）。
        // 正确口径必须与 sprite 渲染一致：sprite 的 px→世界 = scale / PixelsPerUnit。
        // 人偶 scale = 宿主碰撞盒高度(px) / CharacterHeightPx，与 HeroVisualController 同源。
        float scale = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.CharacterScale
            : 1f;
        float unit = scale / BakedSpriteSheet.PixelsPerUnit;   // ≈ 3.26/100 = 0.0326
        Vector2 size = new Vector2(
            TuningConfig.Values.novaStrikeHitboxWidthPx * unit,
            TuningConfig.Values.novaStrikeHitboxHeightPx * unit);
        // 【2026-12-05 误伤特效外敌人根治】基准改人偶实际渲染中心（与特效/枪口同源），
        // 旧实现用 hero.transform.position（贴墙/下落时与人偶错位，判定盒跟着飘）。
        Vector2 baseCenter = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.DollCenterWorld
            : (Vector2)hero.transform.position;
        Vector2 center = baseCenter + new Vector2(_dir * size.x * 0.5f, 0f);

        Collider2D[] found = Physics2D.OverlapBoxAll(center, size, 0f);
        // 【v65】裸X天星击伤害独立可调（默认70）；终甲仍用 novaStrikeDamage（原版99）。
        int dmg = _isBareX && TuningConfig.Values.bareXNovaDamage > 0
            ? TuningConfig.Values.bareXNovaDamage
            : TuningConfig.Values.novaStrikeDamage;
        float dirAngle = _dir > 0 ? 0f : 180f;
        for (int i = 0; i < found.Length; i++)
        {
            var col = found[i];
            if (col == null) continue;
            if (col.GetComponentInParent<HeroController>() != null) continue;
            var go = col.gameObject;
            if (go == hero.gameObject) continue;

            // 【2026-12-05 误伤根治】和 MeleeCombat 同一套过滤：
            // 敌人的 Alert/Wake/Close/ADash Range 感知盒比身体大数倍，会填满整个判定盒，
            // 旧实现直接 DamageService.Hit → 屏幕外/特效外敌人被打到（用户实机铁证）。
            // 掉落物（CurrencyObjectBase）同理，不能被引擎的宽判定顺带打飞。
            string cn = col.name;
            if (cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Alert", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Detector", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.Contains("Terrain Box") || cn.Contains("Physics Pusher") ||
                cn.Contains("Pickup") || cn.Contains("Check"))
                continue;
            if (col.GetComponentInParent<CurrencyObjectBase>() != null) continue;
            var hm = col.GetComponentInParent<HealthManager>();
            if (hm != null && hm.isDead) continue;
            // 非敌人物件（无 HealthManager）必须是可被命中的场景器物，否则不参与判定。
            // 这样纯装饰 collider / 触发器不会被天星击误触发。
            GameObject hitTarget = null;
            if (hm != null)
            {
                hitTarget = hm.gameObject;
                // 辅助盒（Glow/Shadow/Effect/Corpse）不是受击本体，擦到不结算。
                if (cn.IndexOf("Glow", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Shadow", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Effect", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Corpse", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
            }
            else
            {
                var all = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int r = 0; r < all.Length; r++)
                {
                    if (all[r] is IHitResponder) { hitTarget = all[r].gameObject; break; }
                }
                if (hitTarget == null) continue;
            }

            // 真实 AABB 重叠校验：判定盒与目标受击盒需有实质交集（≥2px），
            // 杜绝仅被感知盒边缘擦到的擦边命中。
            var cb = col.bounds;
            float ovX = Mathf.Min(center.x + size.x * 0.5f, cb.max.x)
                      - Mathf.Max(center.x - size.x * 0.5f, cb.min.x);
            float ovY = Mathf.Min(center.y + size.y * 0.5f, cb.max.y)
                      - Mathf.Max(center.y - size.y * 0.5f, cb.min.y);
            float minOv = 2f * unit;
            if (ovX < minOv || ovY < minOv) continue;

            int id = hitTarget.GetInstanceID();
            if (_hitThisStrike.Contains(id)) continue;
            _hitThisStrike.Add(id);
            // 【v61 回能口径】终甲天星击=终甲攻击，命中 +1（v58 定案）；
            // 普通X天星击是消耗 50 的特殊攻击，命中不回能（特殊攻击不参与回能规则）。
            bool bareXNova = TuningConfig.Values.xArmorVisual == 0
                             && TuningConfig.Values.ultimateArmorVisual == 0;
            DamageService.Hit(hitTarget, dmg, dirAngle, melee: true,
                              stun: TuningConfig.Values.novaStrikeStun, noEnergy: bareXNova);
        }
    }

    /// <summary>
    /// 【2026-12-05 交互门挡住天星击根治】朝向侧撞墙检测（等同 CombatManager.IsReallyTouchingWall）。
    /// 旧实现把朝向侧任何非 trigger 碰撞体都当墙：丝之歌"有交互的向下的门"、
    /// 拉杆、铃铛、可破坏物这些都是实体 collider + PlayMakerFSM/IHitResponder，
    /// 天星击冲过去立刻 BeginRecover（速度清 0）→ 用户实机"被看不见的东西挡住"。
    /// 原版 X6 只认真地形墙（EntityPlayer.gd:509-515 撞 TileMap 才 end_giga），
    /// 场景器件不在其中。正解：命中物带交互组件（FSM/responder/Breakable/敌人）
    /// 一律不算墙，天星击应穿透并继续飞。
    /// </summary>
    private bool IsTouchingWall()
    {
        var hero = _hero;
        if (hero == null || _rb == null) return false;
        try
        {
            Collider2D body = hero.GetComponent<Collider2D>();
            if (body == null) return false;
            Vector2 origin = body.bounds.center;
            float reach = body.bounds.extents.x + 0.15f;
            RaycastHit2D[] hits = Physics2D.RaycastAll(
                origin, new Vector2(_dir, 0f), reach);
            for (int i = 0; i < hits.Length; i++)
            {
                var c = hits[i].collider;
                if (c == null || c == body) continue;
                if (c.GetComponentInParent<HeroController>() != null) continue;
                if (c.isTrigger) continue;
                // 【2026-12-05 十二轮】只剩真地形才算墙。已忽略的尸体/破坏物残留盒
                // 和其他非地形层一律不算墙（RaycastAll 不理 IgnoreCollision，必须显式跳）。
                if (_ignoredProps.Contains(c)) continue;
                if (!IsTerrainCollider(c)) continue;
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 【2026-12-05 十一轮】小骑士 mod 暗影冲刺式无敌：置 HeroController.cState.shadowDashing。
    /// 丝之歌原生 CheckParry / TakeDamage(ENEMY|EXPLOSION) 也会读该位早退；
    /// 蒸汽/岩浆/SINK 等 hazard 由 CombatPatches 的 Prefix 短路兜底。
    /// 反射取 cState 对象（字段类型 HeroControllerStates），再写它的 shadowDashing。
    /// </summary>
    private void ApplyShadowDashInvulnerability()
    {
        try
        {
            if (_hero == null) return;
            var ht = typeof(HeroController);
            if (_shadowDashingField == null)
            {
                var cstateField = ht.GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object cstateObj = cstateField?.GetValue(_hero);
                if (cstateObj == null) return;
                _shadowDashingField = cstateObj.GetType().GetField("shadowDashing",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            if (_shadowDashingField == null) return;
            object cstate = GetHeroCState();
            if (cstate == null) return;
            _shadowDashingField.SetValue(cstate, true);
            _shadowDashInvulnOn = true;
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[NOVA] shadowDashing set failed: {e.Message}");
        }
    }

    private object GetHeroCState()
    {
        var f = typeof(HeroController).GetField("cState",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        return f?.GetValue(_hero);
    }

    private void ClearShadowDashInvulnerability()
    {
        try
        {
            if (_shadowDashInvulnOn && _shadowDashingField != null && _hero != null)
                _shadowDashingField.SetValue(GetHeroCState(), false);
        }
        catch { }
        _shadowDashInvulnOn = false;
    }

    private void OnDisable()
    {
        // 场景重载/组件禁用兜底：绝不让"全伤害免疫"残留到下一局。
        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearShadowDashInvulnerability();
        ClearStuckDamageState();
        RestoreIgnoredProps();
    }

    /// <summary>
    /// 【2026-12-05 十二轮】伤害兜底失败时的收尾保险：蒸汽若仍触发了宿主受击/
    /// hazard 重生，可能残留 recoiling / recoilFrozen / no_input，让角色"受伤后固定"。
    /// 天星冲结束时统一清掉这些临时状态（不动死亡/过场/正在进行的 hazard 重生）。
    /// </summary>
    private void ClearStuckDamageState()
    {
        if (_hero == null || _hero.cState == null) return;
        try
        {
            object cstate = GetHeroCState();
            if (cstate != null)
            {
                var t = cstate.GetType();
                string[] flags = { "recoiling", "recoilFrozen", "hazardDeath" };
                for (int i = 0; i < flags.Length; i++)
                {
                    var f = t.GetField(flags[i],
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (f != null && f.FieldType == typeof(bool)) f.SetValue(cstate, false);
                }
            }
            var hs = typeof(HeroController).GetField("hero_state",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (hs != null)
            {
                object v = hs.GetValue(_hero);
                bool hazardRespawning = false;
                if (cstate != null)
                {
                    var hf = cstate.GetType().GetField("hazardRespawning",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    hazardRespawning = hf != null && (bool)hf.GetValue(cstate);
                }
                if (v != null && v.ToString() == "no_input" && !hazardRespawning && !_hero.cState.dead)
                    hs.SetValue(_hero, System.Enum.Parse(v.GetType(), "idle"));
            }
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[NOVA] clear stuck damage state failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【2026-12-05 撞墙立刻攀墙】天星击撞到地形墙时走这里：
    /// ① 结束天星击状态与无敌（但不恢复重力——攀墙要关重力）；
    /// ② 反射调宿主 ForceTouchingWall() + BeginWallSlide(false) 无条件进入墙滑，
    ///    宿主会置 cState.wallSliding=true、Face墙、AffectedByGravity(false)，
    ///    表现成"撞墙瞬间挂住墙"而不是顶着墙下滑。
    /// </summary>
    private void EndOnWallImpact()
    {
        // 先把朝向对齐锁定方向（撞的是 _dir 那侧的墙），保证 ForceTouchingWall 挂对边。
        SyncHostFacing();
        // 结束天星击自身状态（不经过 Cancel 的重力恢复，攀墙需要重力继续锁住）。
        _phase = Phase.None;
        _timer = 0f;
        _hitThisStrike.Clear();
        RestoreIgnoredProps();
        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearShadowDashInvulnerability();
        ClearStuckDamageState();
        // 【2026-12-09 v12】撞墙收尾也清一次瞬时表现，杜绝乱点特效在攀墙时重现。
        HeroVisualController.Instance?.ClearAllTransientFx();
        MegaDashController.Instance?.CancelForNovaStrike();
        // 重力已交给宿主墙滑状态（BeginWallSlide 内部 AffectedByGravity(false)），
        // 清掉天星击的重力恢复标记，避免下次触发误恢复、也避免 Cancel 重复恢复。
        _savedGravityScale = -1f;

        // 反射进入宿主墙滑状态。
        try
        {
            if (_hero == null) return;
            var t = _hero.GetType();
            if (_forceTouchingWallMethod == null)
                _forceTouchingWallMethod = t.GetMethod("ForceTouchingWall",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (_beginWallSlideMethod == null)
                _beginWallSlideMethod = t.GetMethod("BeginWallSlide",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            _forceTouchingWallMethod?.Invoke(_hero, null);
            _beginWallSlideMethod?.Invoke(_hero, new object[] { false });
            _log?.LogInfo("[NOVA] wall impact -> BeginWallSlide (clinging)");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[NOVA] BeginWallSlide reflect failed: {e.Message}");
        }
    }

    private void Cancel()
    {
        _phase = Phase.None;
        _timer = 0f;
        _hitThisStrike.Clear();
        // 【2026-12-05】恢复飞行期忽略的场景器物碰撞，避免永久穿过门/墙。
        RestoreIgnoredProps();
        // 【2026-12-05 环境无敌还原】必须清掉 SetTakeNoDamage，否则收尾后永久无伤。
        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearShadowDashInvulnerability();
        ClearStuckDamageState();
        // 【2026-12-09 v12】天星击期间外部输入已被 CombatInput 屏蔽，乱点不会装载新特效；
        // 这里再兜底清一次瞬时表现（含触发当帧之前就已排队的炮口/蓄力特效），保证收尾干净。
        HeroVisualController.Instance?.ClearAllTransientFx();
        // 【五次纠错·照抄 AirDash】保险恢复重力（正常路径在 Recover 已恢复，
        // 撞墙/中途取消时走这里兜底），避免相位结束后永久浮空。
        if (_savedGravityScale >= 0f && _rb != null)
        {
            _rb.gravityScale = _savedGravityScale;
            _savedGravityScale = -1f;
        }
        // 【2026-12-04 天星击/冲刺分流】收尾只清冲刺状态，绝不把飞行末速
        // 交给 MegaDash 动量链路（那是弹弓突窜 + 空中换向的根因）。
        MegaDashController.Instance?.CancelForNovaStrike();
    }
}
