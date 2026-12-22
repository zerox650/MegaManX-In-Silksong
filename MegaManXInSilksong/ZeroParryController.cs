using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using GlobalEnums;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v86】Zero 光剑拼刀 / 远程弹反弹-消除（复刻丝之歌原生 clash 语义）。
///
/// 原生机制（反编译 DamageHero.TryClashTinkCollider / NailClash 铁证）：
///   敌人攻击盒(DamageHero.canClashTink) 与 玩家 Nail Attack 盒(layer16/带DamageEnemies)
///   物理重叠 → FreezeMoment(NailClashEffect) + NailClash 协程：
///     · hc.NailParry() → parryInvulnTimer=INVUL_TIME_PARRY（免伤窗口）
///     · 方向性 recoil + 火花特效 + 拼刀音效
///     · 给敌人与父节点发 PARRIED；damageEnemies.SendParried() 停止本次攻击伤害
///
/// Zero 是自绘攻击（MeleeCombat.OverlapBoxAll，无真实 collider/tag/DamageEnemies），
/// 原生 clash 永不触发。本模块在自研命中层复刻：每次挥剑判定窗内由 MeleeCombat
/// 调 TryClash(center,size)，扫描重叠的 DamageHero 攻击盒并按原生字段判定。
///
/// 远程"部分消除/部分反弹"由弹自身组件决定（不搞一刀切，尊重 Boss 设计）：
///   · DamageEnemies.forceParry=true                → 强制反弹
///   · canClashTink && !doesNotParry                → 近战攻击盒：拼刀（免伤+敌停手）
///   · tag=Enemy Projectile 且带 IBreakableProjectile / ITinkResponder(Projectile)
///     或 DamageEnemies.doesNotTink=false           → 可消除/反弹的弹
///   · 纯 DamageHero 伤害盒（如丝母飞针，无上述响应器）→ 跳过，保持原样（用户定案）
/// </summary>
public sealed class ZeroParryController : MonoBehaviour
{
    private ManualLogSource _log;
    public static ZeroParryController Instance { get; private set; }

    // 本次挥剑已拼过的攻击盒（一次挥击对同一攻击只拼一次）
    private readonly HashSet<int> _clashedThisCut = new HashSet<int>();

    // 【2026-12-22 连斩卡肉根治】对齐原生 DamageHero.TryClashTinkCollider 的防重入语义：
    // 原生靠 nailClashRoutine 防同一攻击盒重复 NailClash、靠 parryInvulnTimer<Epsilon
    // 防 FreezeMoment 叠加；我们是 OverlapBoxAll 每帧扫描，且每次 BeginClip 都 ResetCut，
    // 连续挥剑会对同一还在场的 Finger Blade 反复拼刀+反复顿帧。这里补一层跨挥剑去重
    // 与顿帧最小间隔。
    private readonly Dictionary<int, float> _lastClashAt = new Dictionary<int, float>();
    private static float _lastClashFreezeAt = -10f;
    private const float ClashRecheckCooldown = 0.40f;
    private const float ClashFreezeMinInterval = 0.20f;

    // tuning（缺省安全值）
    private bool Enabled => TuningConfig.Values.zeroParryEnabled > 0;
    private bool ReflectRanged => TuningConfig.Values.zeroParryReflectRanged > 0;

    private static readonly BindingFlags BF =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("ZeroParryController initialized (clash/parry, ranged reflect-or-clear).");
    }

    /// <summary>每次 BeginClip 调：清空本次挥击的拼刀去重表。</summary>
    public void ResetCut()
    {
        _clashedThisCut.Clear();
    }

    /// <summary>
    /// 挥剑判定窗内每帧调用。center/size 是本次攻击盒（世界坐标）。
    /// 返回 true=本帧发生过拼刀（MeleeCombat 可据此跳过常规命中结算避免双重结算）。
    /// </summary>
    public bool TryClash(Vector2 center, Vector2 size)
    {
        if (!Enabled) return false;
        if (!HeroVisualController.ActiveTakeover) return false;
        // 只对 Zero 生效：X 无近战光剑拼刀
        if (HeroSwitchService.Instance == null ||
            HeroSwitchService.Instance.ActiveCharacter != CharacterId.Zero) return false;

        var hero = HeroController.instance;
        if (hero == null) return false;

        // 【v88】原生 NailClash 的 clasherPos = 玩家攻击盒中心；方向按宿主原生语义：
        // 下劈(Down_Thrust)=270，面右=0，面左=180（与 MeleeCombat第410行 hitDir 一致）。
        hitCenterX = center.x;
        hitCenterY = center.y;
        float attackDir = 0f;
        var cs = hero.cState;
        // 用 MeleeCombat 暴露的当前 clip 名判断是否下劈；读不到就按水平处理。
        string clipName = MeleeCombat.Instance != null ? MeleeCombat.Instance.ActiveClipName : null;
        if (!string.IsNullOrEmpty(clipName) && clipName == "Down_Thrust_Loop")
            attackDir = 270f;
        else
            attackDir = (cs != null && cs.facingRight) ? 0f : 180f;

        bool any = false;
        Collider2D[] found = Physics2D.OverlapBoxAll(center, size, 0f);
        for (int i = 0; i < found.Length; i++)
        {
            var col = found[i];
            if (col == null) continue;
            // 玩家自身/其投射物跳过
            if (col.GetComponentInParent<HeroController>() != null) continue;

            var dh = col.GetComponentInParent<DamageHero>();
            if (dh == null) continue;
            int id = dh.GetInstanceID();
            if (_clashedThisCut.Contains(id) || IsRecentClash(id)) continue;

            // 判断该攻击盒是否应被拼/弹
            ParryKind kind = Classify(dh, col);
            if (kind == ParryKind.None) continue;

            // 真正拼刀
            DoParry(hero, dh, col, kind, center, attackDir);
            _clashedThisCut.Add(id);
            any = true;
        }
        return any;
    }

    /// <summary>
    /// 【v97 拼刀时序根治】伤害入口原子拼刀：由 TakeDamage Prefix 在扣血之前调用。
    /// 根因（日志 9592-9609 铁证）：敌人伤害走物理帧的 TakeDamage 先结算扣血，
    /// 而拼刀判定在稍后的 MeleeCombat.Update 帧才触发 → 拼刀无敌刷晚了，
    /// "拼刀那一下照样掉血"。这里在扣血前就地做一次拼刀判定并短路本次伤害。
    /// 条件严格：Zero 前台 + 挥剑判定窗开启 + 伤害源可按原生字段拼 + 非即死地形。
    /// 命中则当场 DoParry（刷无敌+原生协程+音效+敌停手）并返回 true。
    /// X / 大黄蜂 / 站着不挥剑 / 不可拼攻击（如丝母飞针）一律返回 false 不介入。
    /// </summary>
    public bool TryParryIncoming(GameObject srcGo, HeroController hero)
    {
        if (!Enabled || hero == null || srcGo == null) return false;
        if (!HeroVisualController.ActiveTakeover) return false;
        if (HeroSwitchService.Instance == null ||
            HeroSwitchService.Instance.ActiveCharacter != CharacterId.Zero) return false;

        // 必须在挥剑判定窗内：站着不动被打不算拼刀，照常扣血
        var melee = MeleeCombat.Instance;
        if (melee == null || !melee.DebugWindowOpen) return false;

        // 伤害源上找 DamageHero（近战攻击盒本体/父链，或子物体兜底）
        DamageHero dh = srcGo.GetComponentInParent<DamageHero>();
        if (dh == null)
        {
            var kids = srcGo.GetComponentsInChildren<DamageHero>(true);
            if (kids != null && kids.Length > 0) dh = kids[0];
        }
        if (dh == null) return false;

        // 攻击盒 collider：伤害源自身优先，次选子物体
        Collider2D col = srcGo.GetComponent<Collider2D>();
        if (col == null) col = srcGo.GetComponentInChildren<Collider2D>();
        if (col == null) return false;

        // 复用原生字段分类（canClashTink / doesNotParry / 响应器 ...）
        ParryKind kind = Classify(dh, col);
        if (kind == ParryKind.None) return false;

        // 同一次挥击 / 0.4s 内已拼过该 Dh：仍短路残留伤害（无敌窗口语义），但不重复放特效与顿帧
        int id = dh.GetInstanceID();
        if (_clashedThisCut.Contains(id) || IsRecentClash(id)) return true;

        // 方向与 clasherPos 与 TryClash 完全同源
        float attackDir = 0f;
        string clipName = melee.ActiveClipName;
        if (!string.IsNullOrEmpty(clipName) && clipName == "Down_Thrust_Loop")
            attackDir = 270f;
        else
            attackDir = (hero.cState != null && hero.cState.facingRight) ? 0f : 180f;

        Vector2 center = melee.DebugCenter;
        hitCenterX = center.x;
        hitCenterY = center.y;

        DoParry(hero, dh, col, kind, center, attackDir);
        _clashedThisCut.Add(id);
        _log?.LogInfo($"[PARRYdiag] INCOMING parry {kind} vs {col.name} (dh={dh.name}) " +
                      $"dir={attackDir:0} -> damage SHORT-CIRCUITED (no HP loss)");
        return true;
    }

    private enum ParryKind { None, MeleeClash, RangedReflect, RangedClear }

    /// <summary>按原生字段判定一个 DamageHero 攻击盒能否被拼/弹。</summary>
    private ParryKind Classify(DamageHero dh, Collider2D col)
    {
        try
        {
            Type dhType = typeof(DamageHero);
            bool forceParry = ReadBool(dh, dhType, "forceParry");
            bool canClashTink = ReadBool(dh, dhType, "canClashTink");

            // 尖刺/地形不拼（原生 TryClashTinkCollider 第一句就排除 SPIKES/softSpikes）
            HazardType hz = ReadHazard(dh);
            if (hz == HazardType.SPIKES || hz == HazardType.ACID || hz == HazardType.LAVA ||
                hz == HazardType.COAL_SPIKES) return ParryKind.None;

            // 【2026-12-22 对齐原生 TryClashTinkCollider】原生硬门槛：
            //   preventClashTink=true → 直接 return；nailClashRoutine!=null → 同一次攻击不重入；
            //   noClashDirectionFlag!=0 → 方向限定（简化实现直接不拼，保守避免误拼卡肉）；
            //   DamageEnemies.alwaysTink=false 且 HasBeenDamaged(dh.healthManager)=true → 已挨过打不再拼。
            if (ReadBool(dh, dhType, "preventClashTink") ||
                ReadObject(dh, dhType, "nailClashRoutine") != null ||
                ReadInt(dh, dhType, "noClashDirectionFlag") != 0) return ParryKind.None;

            var de = col.GetComponentInParent<DamageEnemies>();
            bool doesNotParry = false, doesNotTink = false;
            if (de != null)
            {
                doesNotParry = ReadBool(de, typeof(DamageEnemies), "doesNotParry");
                doesNotTink = ReadBool(de, typeof(DamageEnemies), "doesNotTink");
            }

            bool isProjectile = string.Equals(col.gameObject.tag, "Enemy Projectile", StringComparison.Ordinal);
            bool hasBreakableProjectile = HasInterfaceInHierarchy(col, "IBreakableProjectile");
            bool hasTinkResponder = HasInterfaceInHierarchy(col, "ITinkResponder");
            bool hasTinkEffect = HasComponentInHierarchy(col, "TinkEffect");

            // 【2026-12-22 可破坏目标不拼刀根治】
            // 原版拼刀硬门槛（反编译 TryClashTinkCollider 第一句）只有 canClashTink/forceParry；
            // TinkEffect 只是"打硬物出火花"的通用反馈，不是可拼标志。
            // 丝母地刺这类"可被 nail 几下打掉"的目标 canClashTink=false、只是带 TinkEffect，
            // 旧版把 TinkEffect 计入 anyResponder → 误判成可消除弹 → DoParry 触发
            // NailClash 的 cancelAttack + PARRIED，把正常伤害吞掉，3 下打不掉刺。
            // 修正：移除 TinkEffect 作为独立拼刀依据；远程弹反弹必须确实是敌方弹
            // (tag=Enemy Projectile)且带可破坏/可 tink 响应器。
            if (de != null && !ReadBool(de, typeof(DamageEnemies), "alwaysTink"))
            {
                object hmObj = ReadObject(dh, dhType, "healthManager");
                if (hmObj is IHitResponder)
                {
                    var hbd = typeof(DamageEnemies).GetMethod("HasBeenDamaged", BF,
                        null, new[] { typeof(IHitResponder) }, null);
                    if (hbd != null && hbd.Invoke(de, new object[] { hmObj }) is bool damaged && damaged)
                        return ParryKind.None;
                }
            }

            if (forceParry)
                return isProjectile && ReflectRanged ? ParryKind.RangedReflect : ParryKind.MeleeClash;

            if (doesNotParry && !forceParry) return ParryKind.None;

            // 真正的远程弹：Enemy Projectile tag + 可破坏/可tink响应器。
            // 仅带 TinkEffect 的场景物（地刺/硬物/铃铛）不满足 isProjectile，不会走这里。
            if (isProjectile && (hasBreakableProjectile || hasTinkResponder || hasTinkEffect))
            {
                if (doesNotTink && !hasBreakableProjectile && !forceParry) return ParryKind.None;
                return ReflectRanged ? ParryKind.RangedReflect : ParryKind.RangedClear;
            }

            // 近战攻击盒：只有明确 canClashTink 才拼（对齐原版硬门槛）。
            if (canClashTink) return ParryKind.MeleeClash;

            // 其余（带 TinkEffect 的可破坏目标、纯伤害盒、丝母飞针等）一律不拼，
            // 走正常伤害流程，让地刺能按原版 3 下被砍掉。
            LogClassifySkip(dh, col, hz, canClashTink, isProjectile, hasTinkEffect);
            return ParryKind.None;
        }
        catch (Exception e)
        {
            // 读字段失败保守放行（不拼），避免误伤 Boss 机制
            _log?.LogDebug($"[PARRYdiag] Classify failed on {col?.name}: {e.Message}");
            return ParryKind.None;
        }
    }

    // 限频诊断：确认哪些 DamageHero 被正确排除出拼刀（1 秒最多一条，避免刷屏）
    private static float _lastSkipLog;
    private void LogClassifySkip(DamageHero dh, Collider2D col, HazardType hz,
        bool canClashTink, bool isProjectile, bool hasTinkEffect)
    {
        if (_log == null) return;
        float now = Time.unscaledTime;
        if (now - _lastSkipLog < 1f) return;
        _lastSkipLog = now;
        _log.LogInfo($"[PARRYdiag] SKIP col={col?.name} dh={dh?.name} hz={hz} " +
                     $"canClashTink={canClashTink} proj={isProjectile} tinkFx={hasTinkEffect} -> 走正常伤害");
    }

    /// <summary>执行一次拼刀：直接复用宿主原生 DamageHero.NailClash 协程，手感 1:1 对齐。</summary>
    private void DoParry(HeroController hero, DamageHero dh, Collider2D col, ParryKind kind, Vector2 hitCenter, float attackDir)
    {
        try
        {
            // 原生 TryClashTinkCollider 在 FreezeMoment 之前读 parryInvulnTimer；
            // 这里先取进入拼刀前的真值，避免下面主动刷无敌把自己误判成"已在拼刀无敌"。
            float priorParryInv = ReadFloat(hero, typeof(HeroController), "parryInvulnTimer");

            // 1) 免伤窗口：设原生 parryInvulnTimer（原生 NailClash→hc.NailParry() 也会设），
            //    同时通知 NovaInvulnShared + 洛克人独立受击链三保险。
            //    【v96】根因修复：接管期伤害走 HeroSwitchService.ApplyXDamage 独立链，
            //    只看 _xHurtInvulnUntil，原生 parryInvulnTimer/NovaInvulnShared 都吞不掉它
            //    → 用户实测"拼刀没有无敌"。这里显式把独立受击窗口一并刷上。
            float invuln = Mathf.Max(0.05f, TuningConfig.Values.zeroParryInvulnSeconds);
            SetFloat(hero, typeof(HeroController), "parryInvulnTimer", invuln);
            NovaInvulnShared.MarkParry(invuln);
            HeroSwitchService.Instance?.RefreshHurtInvuln(invuln);

            // 2) 可破坏/可消除的远程弹：先触发其 Break/QueueBreak（部分弹由弹自身反弹）
            if (kind == ParryKind.RangedClear || kind == ParryKind.RangedReflect)
                BreakProjectile(col);

            // 3) 【v88 手感根治】直接启动原生 NailClash 协程——KIS 小骑士 mod 同款做法。
            //    原生协程内部一气呵成：Effects.NailClashTinkShake 震屏 + NailClashParrySound
            //    拼刀音 + 按 direction 选 RecoilLeft/Down/Right/DownspikeBounce + 对应方向火花
            //    + hc.NailParry() + PARRIED 事件 + 0.1s 后 NailParryRecover() 恢复。
            //    自造的"音效名写错→fx=False→换人音效"和假 Recoil 全部废弃。
            bool nativeOk = StartNativeNailClash(dh, col, attackDir);

            // 4) 【v96】补强拼刀音效：原生 NailClashParrySound 由协程在 FreezeMoment
            //    时停中 spawn，实测听不清。在顿帧之前的正常时间流里用我们自己的 2D
            //    通道补播一发，确保有一声清脆的拼刀反馈。可由 tuning 关闭。
            PlayParrySfx();

            // 5) 原生顿帧（拼刀脆响的定格感）。严格照抄原生 TryClashTinkCollider 的
            //    IL_0258..0293 门槛：!noClashFreeze && tag=Nail Attack &&
            //    parryInvulnTimer < Mathf.Epsilon，再加跨挥剑最小间隔，杜绝连斩卡肉。
            bool noFreeze = ReadBool(dh, typeof(DamageHero), "noClashFreeze");
            bool freezeAllowed = nativeOk && !noFreeze && priorParryInv <= Mathf.Epsilon
                && Time.unscaledTime - _lastClashFreezeAt >= ClashFreezeMinInterval;
            if (freezeAllowed)
            {
                _lastClashFreezeAt = Time.unscaledTime;
                TriggerNativeFreeze();
            }

            // 6) 原生协程失败时的最小兜底：仍给免伤+敌停手，避免完全无反馈。
            if (!nativeOk)
            {
                var de = col.GetComponentInParent<DamageEnemies>();
                if (de != null)
                {
                    var sp = typeof(DamageEnemies).GetMethod("SendParried", BF, null,
                        new[] { typeof(bool) }, null);
                    sp?.Invoke(de, new object[] { ReflectRanged });
                }
                SendFsmEventUpwards(col.gameObject, "PARRIED");
                AudioManager.PlayArriveSfx();
            }

            _lastClashAt[dh.GetInstanceID()] = Time.unscaledTime;
            Vector2 dhPos = col.bounds.center;
            bool fromRight = dhPos.x > hero.transform.position.x;
            string parentName = col.transform.parent != null ? col.transform.parent.name : "-";
            _log?.LogInfo($"[PARRYdiag] parry {kind} vs {col.name} (dh={dh.name} parent={parentName}) " +
                          $"fromRight={fromRight} dir={attackDir:0} native={nativeOk} freeze={freezeAllowed}");
        }
        catch (Exception e)
        {
            _log?.LogWarning($"[PARRYdiag] DoParry failed on {col?.name}: {e.Message}");
        }
    }

    /// <summary>
    /// 【v96】显式补播拼刀音效。原生 NailClash 协程在 FreezeMoment 时停里 spawn
    /// NailClashParrySound，实测听不清；这里在顿帧前的正常时间流用 2D 通道补一发。
    /// 走 AudioManager 已嵌入的音源，不依赖外部文件/原生 effect 类型反射。
    /// </summary>
    private void PlayParrySfx()
    {
        try
        {
            var v = TuningConfig.Values;
            if (v == null || v.zeroParrySfxEnabled <= 0) return;
            string clip;
            switch (v.zeroParrySfxVariant)
            {
                case 1: clip = AudioManager.ZeroWallSlash; break;
                case 2: clip = AudioManager.DashStop; break;
                default: clip = AudioManager.ZeroSlash; break;
            }
            AudioManager.Play(clip, Mathf.Max(0.1f, v.zeroParrySfxVolume));
        }
        catch (Exception e) { _log?.LogDebug($"[PARRYdiag] PlayParrySfx: {e.Message}"); }
    }

    /// <summary>
    /// 【v88】反射启动原生 DamageHero.NailClash(float direction, string colliderTag,
    /// Vector3 clasherPos) 协程。direction 用宿主原生语义（0=右 90=上 180=左 270=下），
    /// colliderTag 传 "Nail Attack" 走原生 NailParry 分支，clasherPos 用玩家攻击盒中心。
    /// 同时置 dh.nailClashRoutine 防原生重复触发。成功返回 true。
    /// </summary>
    private bool StartNativeNailClash(DamageHero dh, Collider2D col, float attackDir)
    {
        try
        {
            var dhType = typeof(DamageHero);
            // 原生 TryClashTinkCollider IL_03CB 的防重入闸门：已有 NailClash 协程就不再启动
            if (ReadObject(dh, dhType, "nailClashRoutine") != null) return false;
            var method = dhType.GetMethod("NailClash", BF, null,
                new[] { typeof(float), typeof(string), typeof(Vector3) }, null);
            if (method == null) return false;
            Vector3 clasherPos = new Vector3(hitCenterX, hitCenterY, 0f);
            var routine = method.Invoke(dh, new object[] { attackDir, "Nail Attack", clasherPos }) as IEnumerator;
            if (routine == null) return false;
            // 置 nailClashRoutine 字段（原生 TryClashTinkCollider 用它防重入），
            // StartCoroutine 返回真正的 Coroutine 才能填入。
            var started = dh.StartCoroutine(routine);
            var rf = dhType.GetField("nailClashRoutine", BF);
            if (rf != null) rf.SetValue(dh, started);
            return true;
        }
        catch (Exception e)
        {
            _log?.LogDebug($"[PARRYdiag] StartNativeNailClash failed: {e.Message}");
            return false;
        }
    }

    // NailClash 协程的 clasherPos（玩家攻击盒中心），由 TryClash 传入后存到实例字段，
    // 供 StartNativeNailClash 读取（避免在签名里层层传参）。
    private float hitCenterX, hitCenterY;

    // ---------- 反射辅助 ----------

    private static bool ReadBool(object obj, Type t, string name)
    {
        try { var f = t.GetField(name, BF); return f != null && (bool)f.GetValue(obj); }
        catch { return false; }
    }
    private static object ReadObject(object obj, Type t, string name)
    {
        try { var f = t.GetField(name, BF); return f != null ? f.GetValue(obj) : null; }
        catch { return null; }
    }
    private static int ReadInt(object obj, Type t, string name)
    {
        try
        {
            var f = t.GetField(name, BF);
            if (f == null) return 0;
            object v = f.GetValue(obj);
            return v == null ? 0 : Convert.ToInt32(v);
        }
        catch { return 0; }
    }
    private static float ReadFloat(object obj, Type t, string name)
    {
        try
        {
            var f = t.GetField(name, BF);
            return f != null && f.FieldType == typeof(float) ? (float)f.GetValue(obj) : 0f;
        }
        catch { return 0f; }
    }
    private bool IsRecentClash(int dhId)
    {
        if (!_lastClashAt.TryGetValue(dhId, out float at)) return false;
        return Time.unscaledTime - at < ClashRecheckCooldown;
    }
    private static void SetFloat(object obj, Type t, string name, float val)
    {
        try { var f = t.GetField(name, BF); if (f != null) f.SetValue(obj, val); } catch { }
    }
    private static HazardType ReadHazard(DamageHero dh)
    {
        try { return dh.hazardType; } catch { return HazardType.ENEMY; }
    }
    private static void InvokeNoArg(object obj, Type t, string name)
    {
        try { t.GetMethod(name, BF, null, Type.EmptyTypes, null)?.Invoke(obj, null); } catch { }
    }
    private static bool HasInterfaceInHierarchy(Collider2D col, string ifaceName)
    {
        try
        {
            var comps = col.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] == null) continue;
                var ts = comps[i].GetType().GetInterfaces();
                for (int j = 0; j < ts.Length; j++)
                    if (string.Equals(ts[j].Name, ifaceName, StringComparison.Ordinal)) return true;
            }
        }
        catch { }
        return false;
    }
    private static bool HasComponentInHierarchy(Collider2D col, string compName)
    {
        try
        {
            var comps = col.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
                if (comps[i] != null && string.Equals(comps[i].GetType().Name, compName, StringComparison.Ordinal)) return true;
        }
        catch { }
        return false;
    }
    private void SendFsmEventUpwards(GameObject go, string ev)
    {
        try
        {
            var fsms = go.GetComponentsInParent<PlayMakerFSM>(true);
            for (int i = 0; i < fsms.Length; i++)
                if (fsms[i] != null) fsms[i].SendEvent(ev);
        }
        catch { }
    }
    private void BreakProjectile(Collider2D col)
    {
        try
        {
            var comps = col.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] == null) continue;
                var ts = comps[i].GetType().GetInterfaces();
                for (int j = 0; j < ts.Length; j++)
                {
                    if (string.Equals(ts[j].Name, "IBreakableProjectile", StringComparison.Ordinal))
                    {
                        var qb = comps[i].GetType().GetMethod("QueueBreak", BF);
                        if (qb != null && qb.GetParameters().Length > 0)
                        {
                            var pt = qb.GetParameters()[0].ParameterType;
                            object info = Activator.CreateInstance(pt);
                            qb.Invoke(comps[i], new[] { info });
                            return;
                        }
                    }
                }
            }
        }
        catch (Exception e) { _log?.LogDebug($"[PARRYdiag] BreakProjectile: {e.Message}"); }
    }
    /// <summary>
    /// 【v88】原生顿帧：GameManager.FreezeMoment(FreezeMomentTypes.NailClashEffect)，
    /// 与宿主 TryClashTinkCollider 完全一致。用 tuning 的 zeroParryFreezeWait 无法
    /// 直接改原生时长，故优先用原生枚举重载（手感最准）；找不到再退化为浮点重载。
    /// </summary>
    private void TriggerNativeFreeze()
    {
        try
        {
            var gm = GameManager.instance;
            if (gm == null) return;
            // 首选：原生枚举重载 FreezeMoment(FreezeMomentTypes, Action=null)
            var et = AccessTools.TypeByName("FreezeMomentTypes");
            if (et != null)
            {
                var fm2 = typeof(GameManager).GetMethod("FreezeMoment", BF, null,
                    new[] { et, typeof(Action) }, null);
                if (fm2 == null)
                    fm2 = typeof(GameManager).GetMethod("FreezeMoment", BF, null,
                        new Type[] { et }, null);
                if (fm2 != null)
                {
                    var v = Enum.Parse(et, "NailClashEffect");
                    int pcount = fm2.GetParameters().Length;
                    fm2.Invoke(gm, pcount >= 2 ? new object[] { v, null } : new object[] { v });
                    return;
                }
            }
            // 退化：浮点重载（旧实现），保留可调时长
            var fm = typeof(GameManager).GetMethod("FreezeMoment",
                BF, null, new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(bool) }, null);
            if (fm != null)
            {
                float wait = Mathf.Max(0.02f, TuningConfig.Values.zeroParryFreezeWait);
                fm.Invoke(gm, new object[] { 0.01f, wait, 1f, 0f, false });
            }
        }
        catch (Exception e) { _log?.LogDebug($"[PARRYdiag] TriggerNativeFreeze: {e.Message}"); }
    }
}
