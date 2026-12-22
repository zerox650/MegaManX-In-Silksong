using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 战斗管理器（对应 Code Red 的 Entity_Player_X_Weapon_manager / Zero_saber_manager）。
///
/// 架构（照源码）：
///   输入(CombatInput) → 本类决定招式 → 生成投射物/启用Hitbox + 伤害落地
///                     → 发事件让 HeroVisualController 切攻击帧/放特效。
/// 这是"发信号驱动动画"，不是渲染层每帧读状态模拟。
/// </summary>
public sealed class CombatManager : MonoBehaviour
{
    private ManualLogSource _log;
    public static CombatManager Instance { get; private set; }

    private int _comboStep;
    private float _lastAttackTime;
    // 普通射击最小间隔：原版 X buster 有硬直，连按时不会每帧刷弹。
    // 视频里行走连射子弹叠成一串正是缺这个冷却 + 速度偏慢。
    private float _nextShotTime;

    // 【源码 Can_Combo 门控】Entity_Player_Zero_saber_manager.gd:19/195-196：
    // _do_attack() 一开始 Can_Combo=false，直到动画播到取消帧才恢复 true。
    // 高速连点若每次都接受输入→RestartPose 从头播 → 鬼畜（用户实机反馈）。
    // 这里用 _comboLockUntil 模拟：出招后锁定输入，动画接近末尾才解锁。
    private float _comboLockUntil;
    private bool CanCombo => Time.unscaledTime >= _comboLockUntil;

    // 【2026-12-02 原版角色音】跳跃/落地用 onGround 边沿检测（pl01 ID01/ID03）。
    private bool _prevOnGround;
    // 【蓄力持续音】ID07_LOOP：蓄力期间循环，松开/切人停；重复蓄力接着播。
    private bool _prevCharging;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("CombatManager initialized (input -> attack -> event -> animation).");
    }

    /// <summary>
    /// 【2026-12-01 攀墙斩误触发根治】不用宿主 cState.touchingWall（PlayMaker 脏读，
    /// 离墙一截仍为 true），改用 Rigidbody2D 接触点 / 短射线做真实贴墙判定。
    /// 优先用刚体接触点（最可靠），回退 Physics2D.Raycast。
    /// </summary>
    private static bool IsReallyTouchingWall(HeroController hero, BoxCollider2D col, bool facingRight)
    {
        if (hero == null || col == null) return false;
        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb != null)
        {
            int n = rb.GetContacts(_contacts);
            for (int i = 0; i < n; i++)
            {
                var c = _contacts[i];
                if (c.collider == null || c.collider == col) continue;
                if (!IsClimbableWall(c.collider)) continue;   // 【v93】布条/器物/感知盒不算墙
                // 接触法线必须大致水平（墙面），且墙在面朝一侧
                float nx = c.normal.x;
                if (Mathf.Abs(nx) < 0.6f) continue;
                if ((facingRight && nx > 0f) || (!facingRight && nx < 0f)) return true;
            }
        }
        // 回退：从碰撞盒侧边向外打极短射线
        float sideX = col.bounds.center.x + (facingRight ? col.bounds.extents.x : -col.bounds.extents.x);
        Vector2 origin = new Vector2(sideX + (facingRight ? 0.01f : -0.01f), col.bounds.center.y);
        RaycastHit2D[] hits = Physics2D.RaycastAll(origin, facingRight ? Vector2.right : Vector2.left, 0.12f);
        foreach (var h in hits)
        {
            if (h.collider == null || h.collider == col) continue;
            if (!IsClimbableWall(h.collider)) continue;       // 【v93】布条/器物/感知盒不算墙
            return true;
        }
        return false;
    }
    private static readonly ContactPoint2D[] _contacts = new ContactPoint2D[16];

    /// <summary>
    /// 【v93 攀墙误判根治】判断一个碰撞体是否是"真能攀的墙"。
    /// 用户截图铁证：角色在半空、四周只有黑布条，却触发了 Wall_slash——
    /// 根因是 IsReallyTouchingWall/IsOnWallNow 的接触点与射线只排除了敌人和主角，
    /// 布条本体（TinkEffect/Breakable）、Attack Force 感知盒、铃铛器物全被当成墙。
    /// 复用 BusterProjectiles.IsSolidTerrain 的完整排除规则（trigger/敌人/主角/
    /// IHitResponder 器物/DamageHero/带受击 FSM），并按类型名兜底排除 TinkEffect/
    /// Breakable，确保蹭到可交互布条绝不触发攀墙斩。
    /// </summary>
    private static bool IsClimbableWall(Collider2D c)
    {
        if (c == null) return false;
        if (!BusterProjectiles.IsSolidTerrain(c)) return false;
        // 按类型名兜底：布条/任务板本体即使没被上面的接口规则命中也不算墙
        var comps = c.GetComponentsInParent<MonoBehaviour>(true);
        for (int i = 0; i < comps.Length; i++)
        {
            var m = comps[i];
            if (m == null) continue;
            string tn = m.GetType().Name;
            if (tn == "TinkEffect" || tn == "Breakable" || tn == "BreakablePole" ||
                tn == "BreakablePoleSimple" || tn == "BreakablePoleBase")
                return false;
        }
        return true;
    }

    /// <summary>供渲染层贴墙对齐使用：确认面朝侧真的贴着地形。</summary>
    public static bool IsOnWallNow(BoxCollider2D col, bool facingRight)
    {
        var hero = HeroController.instance;
        if (hero == null || col == null) return false;
        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb != null)
        {
            int n = rb.GetContacts(_contacts);
            for (int i = 0; i < n; i++)
            {
                var c = _contacts[i];
                if (c.collider == null || c.collider == col) continue;
                if (!IsClimbableWall(c.collider)) continue;       // 【v93】v93 同上过滤
                float nx = c.normal.x;
                if (Mathf.Abs(nx) < 0.6f) continue;
                if ((facingRight && nx > 0f) || (!facingRight && nx < 0f)) return true;
            }
        }
        float sideX = col.bounds.center.x + (facingRight ? col.bounds.extents.x : -col.bounds.extents.x);
        Vector2 origin = new Vector2(sideX + (facingRight ? 0.01f : -0.01f), col.bounds.center.y);
        var hits = Physics2D.RaycastAll(origin, facingRight ? Vector2.right : Vector2.left, 0.12f);
        foreach (var h in hits)
        {
            if (h.collider == null || h.collider == col) continue;
            if (!IsClimbableWall(h.collider)) continue;           // 【v93】v93 同上过滤
            return true;
        }
        return false;
    }

    private void Update()
    {
        // 【2026-12-22 菜单卡顿根治】主菜单/初始化页不跑战斗输入与状态机。
        if (!MegaManXPlugin.InGameplay()) return;
        // 原生下劈结算窗口每帧收敛，避免影响后续普通攻击伤害数值。
        NativeDownSlashBridge.Tick();
        if (!HeroVisualController.ActiveTakeover) return;
        var input = CombatInput.Instance;
        var hero = HeroController.instance;
        if (input == null || hero == null) return;

        var cs = hero.cState;
        var col = hero.GetComponent<BoxCollider2D>();
        bool facingRight = cs != null ? cs.facingRight : true;
        float facing = facingRight ? 1f : -1f;

        // 【2026-12-02 原版角色音】跳跃 = 起跳输入且当前在地面；落地 = onGround 上升沿。
        // 只对 Zero 播（跳跃/落地是 pl01 专属；X 的音在 pl00，待单独映射）。
        bool onGroundNow = cs != null && cs.onGround;
        CharacterId activeChar = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.Character : CharacterId.X;
        if (activeChar == CharacterId.Zero && input.JumpPressed && onGroundNow)
        {
            AudioManager.Play(AudioManager.ZeroJump, 0.75f);
            // X6 原版 try_start_air_jump: play_sound(1,1)[ID01跳跃] + if(random_byte()&4) voice。
            // voice 7 -> vo_pl01 slot6 = zero_02_01，约 1/8 概率、低血量不播（同挥剑机制）。
            if (UnityEngine.Random.value < 0.125f && !IsLowHealthForVoice())
                AudioManager.Play(AudioManager.ZeroVoiceJump, 0.5f);
        }
        if (activeChar == CharacterId.Zero && onGroundNow && !_prevOnGround)
            AudioManager.Play(AudioManager.ZeroLand, 0.7f);
        _prevOnGround = onGroundNow;

        // 【原版坐标换算】Code Red 的角色碰撞盒 34x46 px（X extents=17,23）。
        // 枪口 Projectile_Spawn_Point=(22,-7) px 相对角色中心 → 身前 22/34、上方 7/46。
        // Zero 光剑 Saber_hitbox CollisionShape2D=(38,1.25) px → 身前 38/34、下方 1.25/46。
        // 旧代码把两者都放在碰撞盒正中，所以子弹从身体里冒出、剑光贴在身上。
        float bodyW = col != null ? col.bounds.size.x : 1f;
        float bodyH = col != null ? col.bounds.size.y : 1.5f;
        // 【基准统一】用人偶实际渲染中心，而不是 col.bounds.center。
        // 丝之歌 transform.position ≠ 碰撞盒中心，且人偶脚底已按真实偏移贴地；
        // 若子弹仍用 col.bounds.center，就会与人偶错位（视频里子弹从身体里冒出）。
        var visual = HeroVisualController.Instance;
        Vector2 center = visual != null ? visual.CharacterCenterWorld
            : (col != null ? new Vector2(col.bounds.center.x, col.bounds.center.y)
                           : (Vector2)hero.transform.position);
        // 炮口：用渲染层的 MuzzleWorld（精灵像素基准），与人偶渲染完全同一坐标系。
        // 旧代码用碰撞盒宽度比例 bodyW，但丝之歌碰撞盒与 Godot 34px 不是一套单位，
        // 导致子弹相对手的位置随角色/朝向漂移（用户多轮反馈"位置错"根因）。
        Vector2 hand = visual != null ? visual.MuzzleWorld(facingRight)
            : center + new Vector2(facing * (16f / 34f) * bodyW, (7f / 46f) * bodyH);
        CharacterId character = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.Character : CharacterId.X;

        // ===== 攻击按下沿 =====
        // 【2026-12-06 用户定案】飞行中不能普通攻击（千兆攻击走下面的 SpecialPressed 分支，不受影响）。
        bool falconFlightBlocksAttack = FalconFlightController.Instance != null
                                        && FalconFlightController.Instance.BlocksCombat;
        // 【v74·升龙斩不可取消】升龙斩四段状态机活跃期间（Windup/Rise/Loop/End），
        // 吞掉一切新的攻击按下沿。X6 原版 Uppercut 期间 current_state=IDLE、
        // canAttackMoveInAir=false、Can_Combo 只在 Loop 下落段后面才置位 —— 招式不可取消。
        // 旧实现在升空中按攻击会走 downSlashCombo(空中+下)触发原生下劈，
        // FireDownSlash 又 Cancel() 升龙 → 升龙被打断但按着攻击下一帧又重新分派，
        // 与 Air_slash 交替出现 = 用户所见「同时触发下劈+空中攻击/帧错乱」。
        // 升龙结束后（IsActive=false）下一次按下才正常分派下劈，实现「升龙后接下劈」。
        var upcut = ZeroUppercutController.Instance;
        bool uppercutBlocksAttack = character == CharacterId.Zero && upcut != null
                                    && upcut.IsActive && !upcut.CanComboCancel;
        if (uppercutBlocksAttack && input.AttackPressed)
            _log?.LogDebug("[MMX] attack swallowed during Uppercut (non-cancellable)");

        if (input.AttackPressed && !falconFlightBlocksAttack && !uppercutBlocksAttack)
        {
            float now = Time.unscaledTime;

            // 【2026-12-03 下劈 Pogo】空中 + 下 + 攻击 → 下劈（X/Zero 通用）。
            // 触发优先于普通招式分派（Zero 原本 下+攻击 = Down_Thrust，现改为统一 Pogo）。
            // 逻辑（HK/SS 双模式）由 DownSlashController 管；判定盒走 MeleeCombat 的
            // Down_Thrust_Loop（朝下）；表现走 HeroVisualController.FireDownSlash。
            bool downSlashCombo = TuningConfig.Values.downSlashEnabled != 0
                                  && !onGroundNow && input.VerticalInput > 0f
                                  && DownSlashController.Instance != null;
            // 【2026-12-05 第十轮】优先完全交给宿主原生下劈：命中判定、器物交互、
            // 弹起与二段跳重置全部由 NailSlash + HeroDownAttack 处理，避免自研链路
            // 反复出现"铃铛只一次/尖刺不交互/红锅无反应/二段跳不重置"。
            // 只保留 X/Zero 下劈外观与伤害数值；downSlashUseNative=0 可随时回退自研链路。
            if (downSlashCombo && NativeDownSlashBridge.UseNative)
            {
                if (NativeDownSlashBridge.Trigger(character))
                {
                    visual?.FireDownSlash(character);
                    AudioManager.Play(AudioManager.ZeroSlash, 0.8f);
                    _log?.LogDebug("[MMX] Native downSlash triggered (host NailSlash/HeroDownAttack)");
                    return;
                }
            }
            if (downSlashCombo && DownSlashController.Instance.Trigger(character))
            {
                // 【2026-12-03 朝向修正】Trigger 内会取消冲刺相位，冲刺期每帧同步朝向的逻辑也停了；
                // 若宿主 cState.facingRight 还停在旧方向，人偶与判定盒都会朝反。
                // 优先按当前方向键，其次按水平速度，重新锁定宿主朝向后再算判定盒。
                float dirX = input.HorizontalInput;
                if (Mathf.Abs(dirX) < 0.05f)
                {
                    var dsRb = hero.GetComponent<Rigidbody2D>();
                    if (dsRb != null) dirX = dsRb.linearVelocity.x;
                }
                if (Mathf.Abs(dirX) > 0.05f && cs != null)
                {
                    cs.facingRight = dirX > 0f;
                    facingRight = cs.facingRight;
                    facing = facingRight ? 1f : -1f;
                    _log?.LogDebug($"[POGOdiag] facing locked right={facingRight} dirX={dirX:0.00}");
                }

                _comboStep = 0;
                _comboLockUntil = now + 0.20f;
                float wppDs = visual != null ? visual.CharacterBodyHeight / 46f : 0.045f;
                // 朝下判定盒：复用源码 Down_Thrust_Loop（pos=(18.5,31) ext=(5,24.875)），
                // Godot Y 向下 → Unity 角色下方。标记 isDownSlash 让命中回调触发 pogo。
                MeleeCombat.Instance?.BeginClip("Down_Thrust_Loop", center, facing, wppDs,
                    character == CharacterId.Zero ? DamageService.ZeroSaberDamage() : DamageService.XBusterDamage());
                MeleeCombat.Instance?.MarkDownSlash();
                visual?.FireDownSlash(character);
                AudioManager.Play(AudioManager.ZeroSlash, 0.8f);
                _log?.LogDebug($"[MMX] DownSlash triggered char={character} mode={TuningConfig.Values.downSlashMode}");
                return;   // 本次攻击消耗掉，不再走普通招式分派
            }

            if (character == CharacterId.Zero)
            {
                // 【2026-12-21 幻梦零状态】按 2 进入后：普通攻击→MMIF三连斩、空中→空圆斩（免上键）、
                // 全部光剑攻击放剑气（升龙除外）、空圆斩360度12向剑气。判定盒沿用 X6 原 clip。
                bool genmuActive = GenmuStateController.Active;
                // 【X6 1:1 转译】招式分派照 Entity_Player_Zero_saber_manager.gd:68-102，
                // 判定盒与连击取消时刻照 EntityPlayer_Zero.tscn 的 AnimationPlayer 轨道（X6Data）。
                // 不再用自拍的 0.26s 计时锁，也不再用 TerraKnight 的固定扇形。
                if (CanCombo)
                {
                    bool inAir = cs != null && !cs.onGround;
                    // 冲刺判定只认自研 X6 状态机。宿主 HeroDash 已被短路，
                    // cState.dashing/shadowDashing 会被 PlayMaker 脏读写，混进来会把
                    // 地面普通攻击误分派成 Dash_slash（身体帧+剑光位置全错）。
                    // 【2026-12-05 高速移动攻击纠错】用户实测：Zero 高速移动（冲刺跳
                    // 后的 IsDashJumping 高速飞行，Phase 已回 None）时攻击应该是
                    // Air_slash（空中攻击），不是 Dash_slash。日志铁证：
                    //   phase=None dashJump=True vx=18.2 onGround=False -> clip=Dash_slash（错）
                    //   同一场景 dashJump 被清后 -> clip=Air_slash（对）
                    // 12-03 把 IsDashJumping 也算"冲刺中"是本 bug 的根因。正解：
                    // 冲刺斩只认真正处于冲刺相位 IsDashing（含 Phase=AirDash 空中冲刺），
                    // 高速飞行残留 IsDashJumping 不算冲刺 → 按 onGround 落到 inAir 分支走空中斩。
                    bool dashing = MegaDashController.Instance != null
                                   && MegaDashController.Instance.IsDashing;
                    float vInput = input.VerticalInput;   // 正=下，负=上（源码 dirY）
                    // 【X6 PLAYER_ZERO_WALL_SLASH】贴墙（攀墙/下滑）时攻击键 → 专用攀墙斩，
                    // 不是 Air_slash。X6 handle_slide_down(0x80036EB0) 的 Zero 分支
                    // 就是先调 func_801EA560（攀墙斩判定）再决定普通空中攻击。
                    // 【2026-12-01 截图铁证】宿主 cState.touchingWall 是 PlayMaker 脏读：
                    // 截图里角色离墙老远却触发了 Wall_slash（人偶还保持壁斩贴图）。
                    // 改用真实物理射线：从碰撞盒朝面朝方向打 0.12 世界单位，命中地形才算贴墙。
                    bool onWall = !cs.onGround && IsReallyTouchingWall(hero, col, facingRight);
                    // 【2026-12-01 回退自造的行走斩】边走边攻击是 Zero 系列（Z/ZX）
                    // 才有的动作，X6 的 Zero 没有；Code Red/X6 动画表里也不存在
                    // Run_slash。之前把 X6_Zero.png row29 误当行走斩加进来（那实际是
                    // 别的招式：横躺翻滚+大扇形），实机就是用户录像里的错乱贴图。
                    // 正解：行走中攻击与静止攻击共用 X6 原版 Saber_1/2/3 三段斩。
                    string clip;
                    if (onWall)
                    {
                        clip = "Wall_slash";
                        _comboStep = 0;
                    }
                    // 【2026-12-03 空中冲刺斩】Dash_slash 必须在 inAir 之前判断。
                    // 旧顺序 inAir 在前 → 空中冲刺时 inAir=true 永远走 Air_slash，
                    // IsDashing 分支成为死代码，实机"空中冲刺攻击触发不了冲刺斩"。
                    // IsDashing 含 AirDash 相位，地面/空中冲刺统一走 Dash_slash。
                    else if (dashing) { clip = "Dash_slash"; _comboStep = 0; }
                    else if (inAir)
                    {
                        // 【幻梦零】空中攻击直接=空圆斩，不需要按住上键（vInput 不再区分方向）。
                        if (genmuActive) clip = "Aerial_Spin";
                        else if (vInput > 0f) clip = "Down_Thrust_Loop";  // 源码 Down_Thrust，判定在 Loop 段
                        else if (vInput < 0f) clip = "Aerial_Spin";
                        else clip = "Air_slash";
                        _comboStep = 0;
                    }
                    else if (vInput < 0f) { clip = "Uppercut"; _comboStep = 0; }
                    // 【2026-12-03】蹲斩只在"真下蹲状态"触发（单按下键静止）。
                    // 按住下键+移动/冲刺/跳跃 → 落到下面的 Run_slash / 行走逻辑（下蹲让位）。
                    else if (vInput > 0f && HeroVisualController.IsCrouchIdleNow())
                    { clip = "Crouch_Slash"; _comboStep = 0; }
                    else if (Mathf.Abs(input.HorizontalInput) > 0.1f)
                    {
                        // 【2026-12-01 用户手绘行走斩】地面移动中按攻击 = Run_slash
                        // （14 帧自带剑光）；原地不动仍走 X6 原版三段斩 Saber_1/2/3。
                        clip = "Run_slash";
                        _comboStep = 0;
                    }
                    else
                    {
                        // 【源码 saber_manager.gd:89-102 + animation_finished:455-467】
                        // 链：Saber_1→Saber_2→Saber_3→Air_slash_land，
                        // 收招播完后 current_attack=No_Attack → 下次攻击回 Saber_1。
                        // 【第12次纠错·停顿根因】旧实现 _comboStep 停在 3 再也不回 0：
                        // 判断 `_comboStep>=0 && <=2` 恒假 → 每次都强回 Saber_1，
                        // 且此时若仍在 Air_slash_land 锁定期（canComboAt=0.1538）
                        // 输入被吞，实机就是"第三段后停顿很久"。
                        // 现在按源码把收招也算一步，播完（_comboStep==3）后回 0，
                        // 与动画结束的 No_Attack 语义一致。
                        if (_comboStep == 3)
                        {
                            _comboStep = 0;
                            clip = "Saber_1";
                        }
                        else if (_comboStep >= 0 && _comboStep <= 2 &&
                                 now - _lastAttackTime < 1.0f)
                        {
                            _comboStep++;
                            clip = _comboStep == 3 ? "Air_slash_land"
                                                   : "Saber_" + (_comboStep + 1);
                        }
                        else
                        {
                            _comboStep = 0;
                            clip = "Saber_1";
                        }
                    }
                    _lastAttackTime = now;
                    float unlock = MeleeCombat.ComboUnlockDelay(clip);
                    _comboLockUntil = now + unlock;
                    float wpp = visual != null ? visual.CharacterBodyHeight / 46f : 0.045f;
                    // 【v34】三段斩统一34；下劈分支在上方仍走 ZeroSaberDamage()=骨钉×2。
                    MeleeCombat.Instance?.BeginClip(clip, center, facing, wpp,
                        DamageService.ZeroComboSaberDamage());
                    HeroVisualController.Instance?.FireSaber(_comboStep, clip);

                    // ===== 【2026-12-21】幻梦零状态光剑攻击释放剑气 =====
                    // 用户 19:51 原话：全部光剑攻击放剑气；空圆斩以自身为中心 360° 放 12 道；升龙不放。
                    // 【朝向】攀墙斩时宿主 facingRight 指向墙，但攻击是背离墙挥砍（视觉也翻转），
                    // 故剑气方向取 visualRight = onWall ? !facingRight : facingRight。
                    // 【空圆斩】clip=Aerial_Spin 时走 12 方向，不单发。
                    if (genmuActive && clip != "Uppercut")
                    {
                        var proj = BusterProjectiles.Instance;
                        if (proj != null)
                        {
                            var gc = TuningConfig.Values;
                            bool visualRight = onWall ? !facingRight : facingRight;
                            Vector2 genmuHand = new Vector2(
                                center.x + (visualRight ? 1f : -1f) * 0.45f,
                                center.y + 0.15f);
                            if (clip == "Aerial_Spin")
                            {
                                // 【2026-12-21 用户反馈】空圆斩剑气从剑光外圈生成（radius），
                                // 先飞一小段再判定（hideAge），存活缩短防连击堆积卡帧。
                                float auraRadius = gc.genmuCircleWaveRadiusPx
                                    / BakedSpriteSheet.PixelsPerUnit * (visual != null ? visual.VisualScale : 1f);
                                proj.SpawnGenmuCircleWaves(center, gc.genmuCircleWaveCount,
                                    gc.genmuCircleWaveDamage, gc.genmuWaveSpeed,
                                    gc.genmuCircleWaveLife, 1f, 0f,
                                    auraRadius, gc.genmuCircleWaveHideAge);
                                _log?.LogDebug($"[GENMU] 空圆斩12向剑气 n={gc.genmuCircleWaveCount} radius={auraRadius:0.00}");
                            }
                            else
                            {
                                proj.SpawnGenmuWave(genmuHand, visualRight ? 0f : 180f,
                                    gc.genmuWaveDamage, gc.genmuWaveSpeed, gc.genmuWaveLife, 1f, true);
                                _log?.LogDebug($"[GENMU] atk剑气 clip={clip} step={_comboStep} right={visualRight}");
                            }
                        }
                    }

                    // 【2026-12-06 X6 原版升龙斩位移】地面按上+攻击 → 四段状态机：
                    // 起手站定0.1667s → 上冲(JUMP_SPEED×0.56875) → intro/Loop → 下落收招。
                    // 必须在 FireSaber 之后调用（视觉帧覆盖依赖其装好的 Uppercut 覆盖帧）。
                    if (clip == "Uppercut")
                        ZeroUppercutController.Instance?.Trigger(facingRight ? 1 : -1);
                    // 【2026-12-02 音效】按招式映射：攀墙斩/行走斩用专属音，其余挥剑共用。
                    string sfx = clip == "Wall_slash" ? AudioManager.ZeroWallSlash
                               : clip == "Run_slash" ? AudioManager.ZeroRunSlash
                               : AudioManager.ZeroSlash;
                    AudioManager.Play(sfx);
                    // X6 原版：Zero 挥剑时以 random_byte() & 4（约 1/8）概率叠加喊招人声 zero_01_01，
                    // 且低血量时不播（play_sound_unless_low_health 语义）。不是计时器，是纯随机。
                    if (UnityEngine.Random.value < 0.125f && !IsLowHealthForVoice())
                        AudioManager.Play(AudioManager.ZeroVoice01, 0.5f);
                    _log?.LogDebug($"[MMX] Zero clip={clip} step={_comboStep} unlock={unlock:0.000}");
                }
            }
            else
            {
                // X buster：普通射击（发信号切专属射击帧 + 炮口特效 + 真投射物）
                // 加最小射击间隔，避免连按时子弹密集堆叠成一串（视频反馈）。
                _comboStep = 0;
                _lastAttackTime = now;
                if (now >= _nextShotTime)
                {
                    // 【2026-12-03 攻击提速】连射间隔改 tuning 可调，默认 0.12s（原 0.18）。
                    _nextShotTime = now + Mathf.Max(0.05f, TuningConfig.Values.busterShotInterval);
                    DamageService.ChargeLevel = 0;
                    int dmg = DamageService.XBusterDamage();
                    // 【X6 源码 1:1】Weapon_manager.gd:275-278 攀墙时 BulletDire = PlayerDirection * -1
                    // （人偶面朝墙、子弹背墙飞）。用渲染层同源判定，避免子弹朝墙飞。
                    bool shotRight = visual != null ? visual.ShotFacingRight(facingRight) : facingRight;
                    // 【2026-12-08 X6 影子甲(忍者甲)】普通射击改手里剑三向随机（源码随机单发）。
                    bool shadowVisual = TuningConfig.Values.xArmorVisual == 2;
                    if (shadowVisual && TuningConfig.Values.shadowShurikenEnabled != 0)
                        BusterProjectiles.Instance?.ShootShuriken(hand, shotRight, dmg);
                    else
                        BusterProjectiles.Instance?.Shoot(hand, shotRight, dmg, level: 0, speed: 36f);
                    HeroVisualController.Instance?.FireShot();
                    AudioManager.Play(AudioManager.XBuster);   // 【2026-12-02 音效】
                    _log?.LogDebug($"[MMX] X fire shot dmg={dmg} from={hand} facingRight={facingRight} " +
                                   $"center={center} bodyW={bodyW:0.000} bodyH={bodyH:0.000}");
                }
            }
        }

        // ===== 蓄力中：只有 X 有 Buster 环绕光球 =====
        // 【用户明确要求】Zero 没有蓄力攻击（Code Red 里 Z-Buster 需要 meter 和
        // 3s 阈值，本阶段基础动作不引入）；旧代码给 Zero 也推 SetCharging，
        // 松开又同时装身体帧+剑光层+蓄力特效 → 截图里多个贴图叠加。
        // 【2026-12-09 v7】下蹲长按彻底禁蓄力（用户实测 v6 只禁了音效，松开仍有蓄力动作/特效）：
        // 只让 charging=false 不够，CombatInput 的 ChargeSeconds/LastChargeSeconds 仍在累积，
        // 松开沿仍会按 held>=阈值 进入 FireChargedShot。这里在下蹲期间直接取消本次按住的
        // 蓄力计时并打上"本次按住作废"标记，直到松开都不恢复（中途站起也不补蓄力）。
        bool crouchNow = HeroVisualController.Instance != null && HeroVisualController.IsCrouchIdleNow();
        // 【v69】下蹲禁蓄力只对忍者甲(影甲 xArmorVisual==2)生效；其它状态蹲下仍可正常蓄力。
        bool crouchBlocksCharge = crouchNow && TuningConfig.Values.xArmorVisual == 2;
        if (crouchBlocksCharge && input.AttackHeld)
            input.CancelCharge();
        bool chargeCanceled = input.ChargeCanceledThisPress;
        bool charging = character == CharacterId.X && input.AttackHeld
                        && input.ChargeSeconds >= 0.12f
                        && !crouchBlocksCharge
                        && !chargeCanceled;
        int chargeLv = CombatInput.LevelFromSeconds(input.ChargeSeconds);
        HeroVisualController.Instance?.SetCharging(charging, chargeLv);
        if (charging)
            DamageService.ChargeLevel = chargeLv;

        // 【2026-12-02 X 蓄力音 pl00 PG00_ID07_LOOP】
        // 官方 smpl chunk 的 loop 点 = 1.941~2.606s：首次从头播（爬升段），
        // 之后 Tick() 把播放头拨回 1.941s，只循环"蓄力完成"的后半段。
        // 用单音源单 clip，音量/pitch 全程一致，无双段切换的接缝与突变。
        // 音量 0.5：原音峰值较高，避免盖过游戏其它声音。
        if (charging && !_prevCharging)
            AudioManager.StartLoop(AudioManager.XChargeFull, 0.5f, 1f, 1.941f, 2.606f);
        else if (charging && _prevCharging)
            AudioManager.StartLoop(AudioManager.XChargeFull, 0.5f, 1f, 1.941f, 2.606f); // 续播/维持
        else if (!charging && _prevCharging)
            AudioManager.StopLoop();
        AudioManager.Tick();   // 每帧检查区间循环，把播放头拨回 loop 起点
        _prevCharging = charging;

        // ===== 松开沿：只有 X 的蓄力炮 =====
        if (input.AttackReleased)
        {
            HeroVisualController.Instance?.SetCharging(false);
            if (character == CharacterId.X && input.ChargeCanceledThisPress)
            {
                // 下蹲长按/蹲下后蓄力中途转入下蹲：本次按住整段作废，不生成任何蓄力动作/特效/音效。
                _log?.LogDebug("[MMX] charged shot suppressed: charge canceled by crouch");
            }
            else if (character == CharacterId.X)
            {
                float held = input.LastChargeSeconds;
                int level = CombatInput.LevelFromSeconds(held);
                if (level > 0)
                {
                    DamageService.ChargeLevel = level;
                    int dmg = DamageService.XBusterDamage();
                    // 原版：Lv1=0.5~1.7s→PROJ_X_BUSTER_2（绿色小弹）；
                    //       Lv2=>1.7s→PROJ_X_BUSTER_3（绿色大弹）。
                    // 普通弹用 L1 橙黄，三级弹绝不能共用炮口/颜色（用户参考图铁证）。
                    // 攀墙蓄力炮同样背墙飞（源码同上）。
                    bool shotRight = visual != null ? visual.ShotFacingRight(facingRight) : facingRight;
                    // 【2026-12-04 终极甲专属蓄力炮】满蓄力 + 终极甲 = 换弹种 Plasma Shot：
                    // 原版 STANDARD_CHARGE_3 + Arm_Part==ULTIMATE → PROJ_X_BUSTER_ULTIMATE。
                    // 主弹穿怪/穿墙，命中生成 2 秒残留球（见 BusterProjectiles.ShootPlasma）。
                    bool ultVisual = TuningConfig.Values.xArmorVisual == 3
                                  || TuningConfig.Values.ultimateArmorVisual != 0;
                    bool falconVisual = TuningConfig.Values.xArmorVisual == 1;
                    // 【2026-12-09 v4 X6 影甲】蓄力释放 = 円月輪挥剑（身体帧+月牙），
                    // 原版影甲蓄力不是蓄力炮。用户实测「不应该有蓄力炮出现」：
                    // shadowChargeSaber 开启时不发射任何实体炮弹，只播挥剑帧。
                    bool shadowSaber = TuningConfig.Values.xArmorVisual == 2
                                       && TuningConfig.Values.shadowChargeSaber != 0;
                    if (shadowSaber)
                    {
                        // 挥剑判定走一次性近身 clip（复用 Saber_1 判定盒，X6Data 实有此 clip），
                        // 月牙剑气自带在身体帧里，不发射任何实体炮弹。
                        float wpp = visual != null ? visual.CharacterBodyHeight / 46f : 0.045f;
                        // 【v34】影甲挥剑与一段蓄力同口径 25（满蓄力 Lv2 也不变）；
                        // 月牙独立判定另按 shadowMoonDamage=54 结算。
                        MeleeCombat.Instance?.BeginClip("Saber_1", center, shotRight ? 1f : -1f, wpp,
                            DamageService.XBusterDamage(1));
                    }
                    else if (level >= 2 && ultVisual)
                        BusterProjectiles.Instance?.ShootPlasma(hand, shotRight, dmg);
                    // 【2026-12-05 X5 猎鹰甲】满蓄力 → Spear Charge Shot（针状穿透弹）。
                    // 原版 X5：三级蓄力升级为 Spear，穿敌/穿墙/穿盾；不能蓄力特武（本 mod 无特武系统）。
                    else if (level >= 2 && falconVisual && TuningConfig.Values.falconSpearEnabled != 0)
                        BusterProjectiles.Instance?.ShootSpear(hand, shotRight, dmg);
                    else
                        BusterProjectiles.Instance?.Shoot(hand, shotRight, dmg, level, 46f, 1.6f);
                    HeroVisualController.Instance?.FireChargedShot(level);
                    // 【2026-12-09 v5 影甲蓄力挥剑音效】shadowSaber 释放的是近身挥剑（円月輪），
                    // 不是蓄力炮：旧代码仍播 XChargeShot/XChargeShot2 炮音 = 用户实测「音效不对」。
                    // 改用 Zero 挥剑音 ZeroSlash（X6 原版影甲蓄力=円月輪斩击）。
                    // 【2026-12-09 v9】移除旧的 1/8 概率 ZeroVoice01 叠加：用户实测
                    // 「挥剑音效混进 Zero 挥剑语音」。ZeroVoice01 仅保留给 Zero 本人普通挥剑，
                    // 影甲(CharacterId.X)蓄力/挥剑一律只播纯斩击音。蓄力期间 XChargeFull 保持。
                    if (shadowSaber)
                    {
                        AudioManager.Play(AudioManager.ZeroSlash, 0.85f);
                        _log?.LogDebug($"[MMX] shadow charged saber sfx=ZeroSlash");
                    }
                    else
                    {
                        // 【2026-12-02 音效】二段(Lv1)=PG00_ID09，三段(Lv2)=X6 STD-33（用户实听确认）。
                        // 之前写反了（Lv1→STD-33、Lv2→ID09），已按反馈纠正。
                        // 音量随等级略增，pitch 略降显得更厚重。
                        string shotSfx = level >= 2 ? AudioManager.XChargeShot : AudioManager.XChargeShot2;
                        AudioManager.Play(shotSfx, 0.9f + 0.1f * level, 1f - 0.08f * level);
                        _log?.LogDebug($"[MMX] X charged shot Lv{level} dmg={dmg} sfx={shotSfx}");
                    }
                }
            }
        }

        // ===== C 特殊键分流 =====
                // 【2026-12-06 按键重排】Zero 三种必杀：
                //   ↑+C = 天照霸(X8 光柱) / 单按C = 真灭闪光(X6 地面垂直弹) /
                //   ↓+C(以及左右) = 落凤破(X4 贴地扇形弹)。
                // X 终极甲：C → 天星击（原行为不变）。
        if (input.SpecialPressed)
        {
            bool ultVisual = TuningConfig.Values.xArmorVisual == 3
                          || TuningConfig.Values.ultimateArmorVisual != 0;
            bool gigaTriggered = false;
            // 【2026-12-06】猎鹰甲 C = 千兆攻击（本版只装动作/站定/无敌）。
            bool falconGigaOwnsC = character == CharacterId.X
                                   && TuningConfig.Values.xArmorVisual == 1
                                   && TuningConfig.Values.falconGigaEnabled != 0;
            if (falconGigaOwnsC)
                gigaTriggered = FalconGigaController.Instance?.Trigger(facingRight ? 1 : -1) ?? false;
            // 【2026-12-09 v8】影甲(忍者甲) C = 円光輪：双月牙环绕 + 空中悬停 + 高频伤害。
            bool shadowEnkourinOwnsC = character == CharacterId.X
                                       && TuningConfig.Values.xArmorVisual == 2
                                       && TuningConfig.Values.shadowEnkourin != 0;
            if (shadowEnkourinOwnsC)
                gigaTriggered = ShadowEnkourinController.Instance?.Trigger(facingRight ? 1 : -1) ?? false;
            // 【2026-12-21 回退】幻梦零对 C 键的接管已撤销：单按C / ↑+C / 空中+C 全部恢复
            // X6 原版 ZeroGigaController（↑=天照霸 / 单按C=真灭闪光 / ↓及左右=落凤破）。
            // 幻梦零状态只保留状态效果（回血/耗能/免伤），不再改任何招式表现。
            if (character == CharacterId.Zero && TuningConfig.Values.zeroGigaEnabled != 0)
            {
                var giga = ZeroGigaController.Instance;
                int dir = facingRight ? 1 : -1;
                float vy = input.VerticalInput;
                float vx = input.HorizontalInput;
                ZeroGigaController.GigaKind kind = ZeroGigaController.GigaKind.None;
                // VerticalInput：下=+1、上=-1（见 CombatInput.cs）。
                // 【2026-12-06 用户重排】↑=天照霸(X8) / 无方向=真灭闪光(X6) / ↓及左右=落凤破(X4)。
                if (vy < -0.5f) kind = ZeroGigaController.GigaKind.Tenshouha;        // ↑ = 天照霸
                else if (vy > 0.5f) kind = ZeroGigaController.GigaKind.Rakuhouha;    // ↓ = 落凤破
                else if (Mathf.Abs(vx) > 0.5f) kind = ZeroGigaController.GigaKind.Rakuhouha; // ←/→ = 落凤破
                else kind = ZeroGigaController.GigaKind.Messenkou;                   // 单按C = 真灭闪光
                if (kind != ZeroGigaController.GigaKind.None && giga != null)
                    gigaTriggered = giga.Trigger(kind, vx != 0f ? (vx > 0f ? 1 : -1) : dir);
            }
            // 【2026-12-06 单按C旧素材旧逻辑根治】Zero + giga 开启时，C 键
            // 完全由 ZeroGigaController 接管：无论 Trigger 成功与否都绝不再回退到
            // HeroVisualController.FireSpecial()（Anim.Special 雷神掌身体帧 +
            // raijinshou 剑光 + zero_buster_charge 特效 = 用户说的"旧素材旧逻辑"）。
            // 旧逻辑只对 X 保留。
            if (!gigaTriggered && !falconGigaOwnsC && !shadowEnkourinOwnsC
                && !(character == CharacterId.Zero && TuningConfig.Values.zeroGigaEnabled != 0))
            {
                // 【v61 普通X天星击】裸甲X按C=天星击（专属蓝色特效帧），消耗 bareXNovaCost(50)。
                // 终甲天星击不消耗（原行为）。无限能量时普通X也不扣。
                bool bareXNova = character == CharacterId.X && !ultVisual
                                 && TuningConfig.Values.xArmorVisual == 0
                                 && TuningConfig.Values.bareXNovaEnabled != 0;
                if (character == CharacterId.X && (ultVisual || bareXNova))
                {
                    bool affordable = true;
                    if (bareXNova)
                    {
                        float cost = Mathf.Max(0f, TuningConfig.Values.bareXNovaCost);
                        if (!EnergySystem.Infinite)
                        {
                            affordable = EnergySystem.CanSpend(cost);
                            if (!affordable)
                                _log?.LogInfo($"[ENERGY] bare-X nova DENIED energy={EnergySystem.Current}/{EnergySystem.Max} cost={cost:0.#}");
                            else if (cost > 0f)
                                EnergySystem.Spend(cost, "bare-x-nova");
                        }
                    }
                    if (affordable)
                        NovaStrikeController.Instance?.Trigger(facingRight ? 1 : -1);
                }
                else
                    HeroVisualController.Instance?.FireSpecial();
            }
        }
    }

    /// <summary>
    /// 低血量判定（原版 play_sound_unless_low_health 的触发条件）：
    /// 反射读 PlayerData.health / maxHealth，血量 ≤ 一半时不播喊招人声。
    /// 读不到时保守返回 false（正常播），不误压制音效。
    /// </summary>
    private static bool IsLowHealthForVoice()
    {
        try
        {
            var pdType = System.Type.GetType("PlayerData, Assembly-CSharp");
            if (pdType == null) return false;
            var inst = pdType.GetProperty("instance",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var pd = inst?.GetValue(null);
            if (pd == null) return false;
            var hp = pdType.GetProperty("health",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var maxHp = pdType.GetProperty("maxHealth",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (hp == null || maxHp == null) return false;
            int cur = (int)hp.GetValue(pd);
            int max = (int)maxHp.GetValue(pd);
            return max > 0 && cur > 0 && cur <= max / 2;
        }
        catch
        {
            return false;
        }
    }
}
