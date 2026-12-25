using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// X5 猎鹰甲 Free Move 飞行（2026-12-05）。
///
/// 原版性能（Mega Man Wiki / Fandom / 百度百科交叉确认）：
///   · 空中再按跳 → 进入飞行，限定时间内 8 方向自由移动；
///   · 期间有小型空气护盾：对"碰撞伤害"无敌、可穿过敌人并造成接触伤害；
///   · 代价：不能普通空冲。
///
/// 实现口径（照 NovaStrikeController 的重力每帧重锁，宿主 FixedUpdate 会恢复重力）：
///   · 触发（2026-12-06 用户定案）：**代替二段跳**，不是空中单点按跳就飞。
///     Harmony Patch_CanDoubleJump 让猎鹰空中具备二段跳机会，Patch_DoDoubleJump
///     在玩家真正用掉二段跳那一下改触发飞行并短路宿主原生二段跳；
///   · FixedUpdate 每帧把 gravityScale 锁 0，速度由输入 8 方向直接给；
///   · 飞行中人物按原版做轻微上下起伏（falconFlightBob*）。
///   · 时间到 / 落地 /  switch 角色 → Cancel 还原重力与无敌；
///   · 动画：HeroVisualController.PickAnimation 优先返回 Anim.Flight（飞行帧 b17 f0-6）。
///   · 无敌：与天星冲刺共用暗影冲刺式 Prefix 短路（CanTakeDamage/TakeDamage）；
///     这里只置 cState.shadowDashing，由 CombatPatches 的 Prefix 读取。
///
/// 全部行为受 tuning 开关 falconFlightEnabled 控制；默认开，可随时关掉回退。
/// </summary>
[DefaultExecutionOrder(10001)]
public sealed class FalconFlightController : MonoBehaviour
{
    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private float _savedGravityScale = -1f;
    private float _timer;
    private bool _active;
    // 【2026-12-23】飞行中飞过场景：过场期不打断宿主吸附，但记下"曾过场"；
    // 过场一结束立刻 Cancel，避免带着 _active/重力锁0/无敌/护盾进入新场景继续往上飞、
    // 且按跳 toggle 又可能被过场期 cState 挡住（用户实测"无法停止飞行一直在往上飞"）。
    private bool _transitionedWhileActive;
    // 【2026-12-06】飞行无敌：SetTakeNoDamage 覆盖 hazard（与 NovaStrike 同口径）。
    private bool _takeNoDamageOn;
    // 【2026-12-07 蒸汽卡死根治】照抄小骑士暗影冲刺第一道防线：真正置宿主
    // cState.shadowDashing 位。此前只给 ShadowDashInvulnerabilityOn 供 Prefix 读，
    // 宿主原生 TakeDamage(ENEMY)/CheckParry 和 HeroBox 入口都不认 → 蒸汽 buffered hit
    // 延迟到 LateFixedUpdate 结算时无敌已失效 → 掉血/卡死。与 NovaStrike 同款：
    // 触发置 true、FixedUpdate 每帧重锁（宿主 CancelDash 会清）、Cancel 清 false。
    private System.Reflection.FieldInfo _shadowDashingField;
    private bool _shadowDashInvulnOn;
    // 【v54】护盾接触伤害：按敌人 instance id + 60Hz tick 节流，频率与终极甲离子球完全一致。
    // 旧版用 Time.unscaledTime 秒数节流（默认0.35s≈2.9Hz），离子球是 60Hz tick 每5tick≈12Hz。
    private readonly Dictionary<int, long> _contactNext = new Dictionary<int, long>();
    private float _shieldTickAccum;   // 60Hz 固定 tick 累加器（与 BusterProjectiles 同口径）
    private long _shieldTick;

    public static FalconFlightController Instance { get; private set; }
    public bool IsActive => _active;
    /// <summary>Harmony Prefix 读取：飞行期暗影冲刺式无敌位。</summary>
    public bool ShadowDashInvulnerabilityOn => _active
        && TuningConfig.Values.falconFlightHazardInvuln != 0;
    /// <summary>飞行状态查询（供攻击/冲刺屏蔽：飞行中只允许千兆攻击）。</summary>
    public bool BlocksCombat => _active;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[FALCON] FalconFlightController initialized");
    }

    // 【2026-12-07 过场景出界根治·最小修复】
    // 日志铁证（LogOutput.log 2280/2283/2287）：GameState=ENTERING/EXITING(3/6) 过场期间，
    // _active 仍为 true → FixedUpdate/LateUpdate 每帧把 ±14 速度写回，覆盖宿主过门的
    // SetVelocity.zero + 位置吸附 → 松开方向键时人物停在入口门 trigger 内，被反复遣返/
    // 落到场景外；同时 Update 判 onGround 触发 Cancel → 落地后 no_input 残留不能前进。
    // 修法只做一件事：**过场期间暂停写速度、暂停 onGround/超时 Cancel**，飞行 _active/
    // 无敌/护盾/音效/飞行帧全程保持，重力仍锁 0，速度完全交还宿主完成吸附。
    // 绝不碰 isHeroInPosition / TryDoTransition / 钳速 / downGuard（用户已多次否决）。
    /// <summary>读 GameManager.GameState（PLAYING=4）；读不到返回 4（按正常游玩处理）。</summary>
    internal static bool InLevelTransition()
    {
        try
        {
            const System.Reflection.BindingFlags SF = System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags IF = System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var gmType = typeof(HeroController).Assembly.GetType("GameManager");
            if (gmType == null) return false;
            // 【2026-12-22 根因】GameManager.instance / GameState 都是属性（反编译确认），
            // 旧版只 GetField("GameState") 恒 null → 本守卫一直返回 false（死代码），
            // 于是过场期 no_input 巡检照常强改 isHeroInPosition → 场景来回弹/穿地/镜头不跟。
            var sp = gmType.GetProperty("SilentInstance", SF)
                  ?? gmType.GetProperty("instance", SF);
            object gm = sp != null ? sp.GetValue(null, null) : null;
            if (gm == null) return false;
            var gp = gmType.GetProperty("GameState", IF);
            object gs = gp != null ? gp.GetValue(gm, null) : null;
            if (gs == null) return false;
            return System.Convert.ToInt32(gs) != 4;
        }
        catch { return false; }
    }

    private void Update()
    {
        // 【2026-12-07】运行期卡死自愈：无敌期低频清理 doingHazardRespawn 残留。
        NovaInvulnShared.TickStuckGuard();
        // 过场期间：飞行状态/无敌/护盾/音效保持，但不判落地/超时、不 Cancel；
        // 只记录"飞行中发生过场"，供过场结束后立即收尾。
        if (_active && InLevelTransition())
        {
            _transitionedWhileActive = true;
            return;
        }
        // 【2026-12-23】过场结束后的第一帧就停飞：还原重力/无敌/护盾/循环音，
        // 绝不把飞行状态带进新场景（不打断过场本身，速度在过场期已完全交还宿主）。
        if (_active && _transitionedWhileActive)
        {
            _transitionedWhileActive = false;
            Cancel();
            _log?.LogInfo("[FALCON] Free Move OFF (scene transition)");
            return;
        }
        if (!HeroVisualController.ActiveTakeover) { if (_active) Cancel(); return; }

        // 只在 X + 猎鹰外观时可飞
        bool falcon = HeroSwitchService.Instance.ActiveCharacter == CharacterId.X
                      && TuningConfig.Values.xArmorVisual == 1
                      && TuningConfig.Values.falconFlightEnabled != 0;
        if (!falcon) { if (_active) Cancel(); return; }

        _hero = HeroController.instance;
        if (_hero == null) { if (_active) Cancel(); return; }
        if (_rb == null) _rb = _hero.GetComponent<Rigidbody2D>();

        var input = CombatInput.Instance;
        bool onGround = _hero.cState != null && _hero.cState.onGround;

        if (!_active)
        {
            // 【2026-12-06 用户定案】不再在这里看 JumpPressed 单点触发。
            // 飞行 = 二段跳的替代品，只能由 Patch_DoDoubleJump 在玩家用掉二段跳那一下调用。
        }
        else
        {
            _timer += Time.deltaTime;
            float dur = Mathf.Max(0.1f, TuningConfig.Values.falconFlightDuration);
            // 时间到 / 落地 → 结束
            if (_timer >= dur || onGround)
            {
                // 落地当帧 onGround 可能仍 false 于起跳瞬间，已在触发处排除地面触发
                Cancel();
            }
        }
    }

    /// <summary>宿主 CanDoubleJump() Postfix 用：猎鹰空中是否应把二段跳机会开放给飞行。</summary>
    public bool CanReplaceDoubleJump()
    {
        if (!HeroVisualController.ActiveTakeover) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.X
            || TuningConfig.Values.xArmorVisual != 1
            || TuningConfig.Values.falconFlightEnabled == 0) return false;
        _hero = HeroController.instance;
        if (_hero == null || _hero.cState == null) return false;

        // 【2026-12-06 用户定案 v2】飞行中再按跳 = 停止飞行（toggle 关）；
        // 空中停飞后再按跳 = 重新开始飞行（toggle 开）。所以飞行中也要放行二段跳机会，
        // 由 TryTriggerFromDoubleJump 判断 _active 走 Cancel 还是 Trigger。
        // 【2026-12-23】提到 cState 前置之前：飞过场景后 cState 可能短暂处于
        // dashing/wallSliding/recoiling，若仍被前置挡住会导致按跳无法关闭飞行。
        if (_active) return true;   // 飞行中再按跳=toggle关，不受能量门槛/状态位限制

        // 【2026-12-06 用户定案】落地前可无限次触发：
        // 无限模式(且不看 doubleJumped) → 飞行中/时间到后仍在空中，
        // 每次按跳都能再次接管并刷新维持时间；单次模式保留旧的"一次机会"语义。
        if (_hero.cState.onGround || _hero.cState.wallSliding || _hero.cState.dashing
            || _hero.cState.recoiling) return false;

        // 【2026-12-21 用户定案】能量低于门槛(默认5)无法进入飞行状态。
        if (!EnergySystem.Infinite
            && EnergySystem.Current < Mathf.Max(0, TuningConfig.Values.falconFlightEnterMinEnergy))
        {
            _log?.LogInfo($"[FALCON] flight DENIED energy={EnergySystem.Current}/{EnergySystem.Max} need={TuningConfig.Values.falconFlightEnterMinEnergy}");
            return false;
        }

        bool unlimited = TuningConfig.Values.falconFlightUnlimited != 0;
        if (!unlimited && _hero.doubleJumped) return false;
        return true;
    }

    /// <summary>
    /// 【2026-12-06】由 Host 二段跳 Prefix 调用：飞行代替二段跳。
    /// 返回 true 表示已接管，宿主必须短路原生 DoDoubleJump。
    /// </summary>
    public bool TryTriggerFromDoubleJump()
    {
        if (!CanReplaceDoubleJump()) return false;

        // 【toggle】飞行中再按跳 → 停止飞行（短路宿主原生二段跳，不让它真的二段跳）。
        if (_active)
        {
            Cancel();
            _log?.LogInfo("[FALCON] Free Move OFF (jump toggle)");
            return true;
        }

        _rb = _hero.GetComponent<Rigidbody2D>();
        // 重新触发（飞行中或时间到后仍在空中）：只重置计时器刷新维持时间，
        // 不改 _savedGravityScale —— 飞行中 gravityScale 被锁 0，若此时覆盖会丢掉原始重力。
        if (!_active)
        {
            float g = _rb != null ? _rb.gravityScale : 0f;
            if (g > 0.0001f) _savedGravityScale = g;
        }
        _active = true;
        _timer = 0f;
        if (_rb != null) _rb.gravityScale = 0f;

        // 无限模式：不消耗二段跳标志，落地前每次按跳都能再次触发。
        // 单次模式：保留旧的"消耗二段跳"语义。清 cState.doubleJumping 避免常驻跳跃状态。
        if (TuningConfig.Values.falconFlightUnlimited == 0) _hero.doubleJumped = true;
        _hero.cState.doubleJumping = false;

        // 与冲刺/升龙斩/天星击互斥：飞行接管它们的速度争夺。
        MegaDashController.Instance?.CancelForNovaStrike();
        ZeroUppercutController.Instance?.Cancel();

        // 【2026-12-06】飞行全程无敌：SetTakeNoDamage 覆盖 hazard 通道，
        // 与 NovaInvulnShared 的 Prefix 短路双保险。Cancel 必须 EndTakeNoDamage 还原。
        if (!_takeNoDamageOn)
        {
            try { _hero.SetTakeNoDamage(); _takeNoDamageOn = true; }
            catch (System.Exception e) { _log?.LogWarning($"[FALCON] SetTakeNoDamage failed: {e.Message}"); }
        }
        // 【2026-12-07】小骑士暗影冲刺式：真正置 cState.shadowDashing 位。
        ApplyShadowDashInvulnerability();

        FalconShieldFxController.Instance?.SetVisible(true);
        // 【2026-12-07】飞行原版循环音：两条已确认素材，按 tuning 选；先停掉蓄力音避免共用 loop 通道串音。
        AudioManager.StopLoop();
        string flightClip = TuningConfig.Values.falconFlightSoundVariant == 1
            ? AudioManager.FalconFlightLoopNew : AudioManager.FalconFlightLoop;
        AudioManager.StartLoop(flightClip, 0.7f);
        _log?.LogInfo($"[FALCON] Free Move ON (replaced double jump) dur={TuningConfig.Values.falconFlightDuration:0.00} unlimited={TuningConfig.Values.falconFlightUnlimited} sound={flightClip}");
        return true;
    }

    /// <summary>千兆攻击在空中发动时调用：先让位，避免飞行帧/尾焰与必杀动作同屏。</summary>
    public void Cancel()
    {
        CancelInternal();
    }

    private void CancelInternal()
    {
        if (!_active) return;
        _active = false;
        _transitionedWhileActive = false;
        if (_rb != null)
        {
            // 【v144 防护】若触发飞行时宿主 gravityScale 已被别处压成 0（过场/冲刺/环境），
            // _savedGravityScale 会是 -1 → 过去 Cancel 不还原重力，人物此后一直飘着，
            // 体感就是"飞行停不下来"。兜底还原宿主默认重力 1.0。
            if (_savedGravityScale < 0f)
                _log?.LogInfo("[FALCON] Free Move OFF gravity fallback=1.0 (no saved scale)");
            _rb.gravityScale = _savedGravityScale >= 0f ? _savedGravityScale : 1f;
            _savedGravityScale = -1f;
        }
        if (_takeNoDamageOn)
        {
            try { _hero?.EndTakeNoDamage(); } catch { }
            _takeNoDamageOn = false;
        }
        ClearShadowDashInvulnerability();   // 【2026-12-07】还原 cState.shadowDashing，避免永久无伤残留
        _contactNext.Clear();
        FalconShieldFxController.Instance?.SetVisible(false);
        AudioManager.StopLoop();   // 飞行循环音随飞行结束
        // 【2026-12-07 撞刺黑屏卡死修复】飞行期若撞刺触发了宿主 hazard 重生，
        // Prefix 短路会留下 no_input/doingHazardRespawn 残留；结束时统一兜底清一次。
        NovaInvulnShared.ClearStuckHazardRespawn(_hero);
        _log?.LogInfo("[FALCON] Free Move OFF");
    }

    private void FixedUpdate()
    {
        if (!_active || _rb == null) return;
        // 宿主每物理帧恢复重力 → 每帧重锁 0（与 Nova/AirDash 同口径）
        _rb.gravityScale = 0f;
        // 【2026-12-07】宿主 CancelDash/FSM 每帧可能清 shadowDashing → 每物理帧重锁。
        if (_shadowDashInvulnOn) ApplyShadowDashInvulnerability();
        // 过场期间：速度完全交还宿主（SetVelocity.zero + 位置吸附），不再写 ±14。
        // 松开方向键出场景外的根因就是过场期还在写速度；暂停写速度即可根治。
        if (InLevelTransition()) { _transitionedWhileActive = true; return; }
        var input = CombatInput.Instance;
        float hx = input != null ? input.HorizontalInput : 0f;
        float vyIn = input != null ? -input.VerticalInput : 0f;  // VerticalInput=down-up，飞行上=+1
        float speed = Mathf.Max(1f, TuningConfig.Values.falconFlightSpeed);
        // 原版飞行的轻微上下起伏：叠加在垂直速度上的正弦（不是每帧改 position）。
        float bob = FlightBobVelocity();
        Vector2 v = new Vector2(hx * speed, vyIn * speed + bob);
        _rb.linearVelocity = v;

        ShieldContactDamage();
    }

    /// <summary>
    /// 【v54】飞行能量盾接触伤害：以人偶中心为圆心扫描敌人，只打"贴身实体受击盒"。
    /// 隔空根治（照 NovaStrike 同款）：①排除 isTrigger 感知盒（Alert/Range/Detector
    /// 几乎都是 trigger）；②真实 AABB 实质重叠校验（≥2px），杜绝大 collider 边缘擦碰；
    /// ③沿用名字黑名单。频率：60Hz 固定 tick，每 plasmaBallLingerTicks tick 结算一次
    /// ——与终极甲离子球残留球完全同频（默认 5 tick ≈ 0.083s / 12Hz）。
    /// </summary>
    private void ShieldContactDamage()
    {
        if (TuningConfig.Values.falconShieldContactDamageEnabled == 0) return;
        var hero = _hero;
        if (hero == null) return;

        // 60Hz 固定 tick 累加器（与 BusterProjectiles.Update 完全同口径，帧率解耦）。
        _shieldTickAccum += Mathf.Min(Time.deltaTime, 0.1f) * 60f;
        while (_shieldTickAccum >= 1f)
        {
            _shieldTickAccum -= 1f;
            _shieldTick++;
        }
        int contactTicks = Mathf.Max(1, TuningConfig.Values.plasmaBallLingerTicks);

        float radius = Mathf.Max(0.2f, TuningConfig.Values.falconShieldContactRadius);
        Vector2 center = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.DollCenterWorld
            : (Vector2)hero.transform.position;
        Collider2D[] found = Physics2D.OverlapCircleAll(center, radius);
        if (found == null || found.Length == 0) return;

        int dmg = Mathf.Max(1, TuningConfig.Values.falconShieldContactDamage);
        bool right = hero.cState != null && hero.cState.facingRight;
        float dirAngle = right ? 0f : 180f;
        // 判定圆等效 AABB（用于实质重叠校验）；unit ≈ CharacterScale/PPU ≈ 0.0326。
        float unit = (HeroVisualController.Instance != null
                        ? HeroVisualController.Instance.CharacterScale : 1f)
                     / BakedSpriteSheet.PixelsPerUnit;
        float minOv = 2f * unit;

        for (int i = 0; i < found.Length; i++)
        {
            var col = found[i];
            if (col == null) continue;
            // ①感知盒/触发器一律不参与接触伤害（贴身实体才算撞到护盾）。
            // 【v168】例外：带 HealthManager 的实体受击盒（如 Silk Training Dummy 练习假人）
            // 原版实现把唯一 BoxCollider2D 设为 isTrigger=true，旧版一刀切 skip 导致护盾
            // 完全打不到木桩。放行"挂 HealthManager 的 trigger 受击体"，名字黑名单 +
            // ≥2px AABB 实质重叠校验继续拦掉 Alert/Range/Detector 感知盒与擦边。
            var hm = col.GetComponentInParent<HealthManager>();
            bool combatTrigger = col.isTrigger && hm != null && !hm.isDead;
            if (col.isTrigger && !combatTrigger) continue;
            if (col.GetComponentInParent<HeroController>() != null) continue;
            var go = col.gameObject;
            if (go == hero.gameObject) continue;
            string cn = col.name;
            if (cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Alert", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Detector", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.Contains("Terrain Box") || cn.Contains("Physics Pusher") ||
                cn.Contains("Pickup") || cn.Contains("Check"))
                continue;
            if (col.GetComponentInParent<CurrencyObjectBase>() != null) continue;
            if (hm != null && hm.isDead) continue;

            // ②真实 AABB 实质重叠校验：判定圆包围盒与目标受击盒必须有 ≥2px 交集。
            var cb = col.bounds;
            float ovX = Mathf.Min(center.x + radius, cb.max.x) - Mathf.Max(center.x - radius, cb.min.x);
            float ovY = Mathf.Min(center.y + radius, cb.max.y) - Mathf.Max(center.y - radius, cb.min.y);
            if (ovX < minOv || ovY < minOv) continue;

            GameObject target = null;
            if (hm != null)
            {
                if (cn.IndexOf("Glow", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Shadow", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Effect", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || cn.IndexOf("Corpse", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                target = hm.gameObject;
            }
            else
            {
                var all = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int r = 0; r < all.Length; r++)
                {
                    if (all[r] is IHitResponder) { target = all[r].gameObject; break; }
                }
                if (target == null) continue;
            }

            int id = target.GetInstanceID();
            long next;
            if (_contactNext.TryGetValue(id, out next) && _shieldTick < next) continue;
            _contactNext[id] = _shieldTick + contactTicks;
            // 【v58】飞行能量盾：命中不回能，且每次命中额外消耗能量（仅真敌人）。
            bool shieldEnemy = target.GetComponentInParent<HealthManager>() != null;
            DamageService.Hit(target, dmg, dirAngle, melee: true, stun: 0f, noEnergy: true);
            if (shieldEnemy && TuningConfig.Values.falconShieldHitCost > 0f)
            {
                if (!EnergySystem.Spend(TuningConfig.Values.falconShieldHitCost, "falcon-shield-hit"))
                {
                    // 能量耗尽 → 停飞（Tick 里也会兜底，这里立即响应）
                    Cancel();
                    return;
                }
            }
        }

        // 清掉长时间不再接触的敌人，避免字典无限增长（>2 秒未接触）。
        if (_contactNext.Count > 32)
        {
            var dead = new List<int>();
            foreach (var kv in _contactNext) if (_shieldTick - kv.Value > 120L) dead.Add(kv.Key);
            for (int i = 0; i < dead.Count; i++) _contactNext.Remove(dead[i]);
        }
    }

    private float FlightBobVelocity()
    {
        float amp = Mathf.Max(0f, TuningConfig.Values.falconFlightBobAmplitude);
        if (amp <= 0f) return 0f;
        float hz = Mathf.Max(0.1f, TuningConfig.Values.falconFlightBobHz);
        return Mathf.Sin(_timer * Mathf.PI * 2f * hz) * amp;
    }

    private void LateUpdate()
    {
        if (!_active || _rb == null) return;
        // 宿主 Update 可能重新施加重力影响 Y，LateUpdate 兜底再锁一次
        _rb.gravityScale = 0f;
        // 【2026-12-07】LateFixedUpdate 的 buffered hit 在本帧稍后结算 → 这里最后一次重锁 shadowDashing。
        if (_shadowDashInvulnOn) ApplyShadowDashInvulnerability();
        // 过场期间与 FixedUpdate 同口径：不写速度，交还宿主过场吸附。
        if (InLevelTransition()) { _transitionedWhileActive = true; return; }
        var input = CombatInput.Instance;
        float hx = input != null ? input.HorizontalInput : 0f;
        float vyIn = input != null ? -input.VerticalInput : 0f;
        float speed = Mathf.Max(1f, TuningConfig.Values.falconFlightSpeed);
        _rb.linearVelocity = new Vector2(hx * speed, vyIn * speed + FlightBobVelocity());
    }

    /// <summary>【2026-12-07】小骑士暗影冲刺式：反射置 cState.shadowDashing=true。
    /// 取 cState 对象再写它的 shadowDashing 字段（与 NovaStrike/FalconGiga 同款）。</summary>
    private void ApplyShadowDashInvulnerability()
    {
        try
        {
            if (_hero == null) return;
            if (_shadowDashingField == null)
            {
                var cstateField = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object cstateObj = cstateField?.GetValue(_hero);
                if (cstateObj == null) return;
                _shadowDashingField = cstateObj.GetType().GetField("shadowDashing",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            if (_shadowDashingField == null) return;
            var hcs = typeof(HeroController).GetField("cState",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(_hero);
            if (hcs == null) return;
            _shadowDashingField.SetValue(hcs, true);
            _shadowDashInvulnOn = true;
        }
        catch (System.Exception e) { _log?.LogDebug($"[FALCON] shadowDashing set failed: {e.Message}"); }
    }

    private void ClearShadowDashInvulnerability()
    {
        try
        {
            if (_shadowDashInvulnOn && _shadowDashingField != null && _hero != null)
            {
                var hcs = typeof(HeroController).GetField("cState",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(_hero);
                if (hcs != null) _shadowDashingField.SetValue(hcs, false);
            }
        }
        catch { }
        _shadowDashInvulnOn = false;
    }

    private void OnDisable()
    {
        if (_active) Cancel();
        ClearShadowDashInvulnerability();   // 场景重载兜底：绝不让 shadowDashing 残留
    }
}
