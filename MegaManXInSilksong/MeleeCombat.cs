using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// Zero 近战判定 —— X6 基准 1:1 转译（数据来自 EntityPlayer_Zero.tscn）。
///
/// 与上一版的本质区别：不再用 TerraKnight 的固定扇形。
/// Code Red 里每段攻击是 AnimationPlayer 上的三条轨道：
///   Saber_Content/Hitbox/CollisionShape2D:position        （逐关键帧）
///   Saber_Content/Hitbox/CollisionShape2D:shape:extents   （逐关键帧，半宽半高）
///   Saber_Content/Hitbox/CollisionShape2D:disabled        （判定开窗/关窗）
/// 例如 Saber_1：disabled 在 0s=true、0.0667s=false、0.2s=true，
/// 即判定只在 0.0667~0.2s 有效；position 从 (20.1,3.4) 走到 (17,-10.6)。
/// 这些值全部由 tools/tscn_export.py + gen_x6_data.py 机械导出到 X6Data，
/// 本文件只做「按时间采样 + 坐标换算 + 伤害落地」，不含任何手抄数值。
///
/// 坐标换算：Godot Y 向下、CollisionShape2D 用 extents(半尺寸)；
///           Unity Y 向上、OverlapBox 用 size(全尺寸)。
/// </summary>
public sealed class MeleeCombat : MonoBehaviour
{
    private ManualLogSource _log;

    private static int HitMask => ~0;
    private readonly Collider2D[] _overlaps = new Collider2D[32];
    private readonly HashSet<int> _hitThisCut = new HashSet<int>();

    private bool _active;
    private X6Data.AttackClip _clip;
    private float _clipStart;
    private Vector2 _charCenter;
    private float _facing;
    private float _worldPerPx;
    private int _damage;

    public static MeleeCombat Instance { get; private set; }
    public string ActiveClipName => _active && _clip != null ? _clip.name : null;
    public float ActiveClipTime => _active ? Time.unscaledTime - _clipStart : 0f;

    // 【数字 8 可视化只读快照】Give HitboxDebugDraw 每帧读出当前判定盒，不影响判定本身。
    public bool DebugActive => _active && _clip != null;
    public bool DebugWindowOpen => DebugActive && !X6Data.Sample(_clip.hitDisabled, ActiveClipTime, true);
    public Vector2 DebugCenter { get; private set; }
    public Vector2 DebugSize { get; private set; }

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("MeleeCombat initialized (X6 tscn hitbox tracks, data-driven).");
    }

    /// <summary>源码 method 轨道 _can_combo 的精确时刻；没有该轨道时退化为动画全长。</summary>
    public static float ComboUnlockDelay(string clipName)
    {
        var c = X6Data.FindAttack(clipName);
        if (c == null) return 0.26f;                 // 数据表未加载时的保守回退
        return c.canComboAt > 0f ? c.canComboAt : Mathf.Max(0.05f, c.length);
    }

    /// <summary>源码动画全长，供渲染层保持姿势用。</summary>
    public static float ClipLength(string clipName)
    {
        var c = X6Data.FindAttack(clipName);
        return c != null ? Mathf.Max(0.05f, c.length) : 0.3f;
    }

    /// <summary>
    /// 播放一段源码攻击轨道。
    /// </summary>
    /// <param name="clipName">.tscn 里的 AnimationPlayer 动画名，如 Saber_1 / Air_slash / Dash_slash</param>
    /// <param name="charCenter">角色渲染中心（世界坐标），对应 Saber_Content 的原点</param>
    /// <param name="facing">1=右 -1=左；源码用 Saber_Content.scale.x = -1 镜像</param>
    /// <param name="worldPerPx">Godot px → Unity 世界单位（角色身高/46）</param>
    public bool BeginClip(string clipName, Vector2 charCenter, float facing,
                          float worldPerPx, int damage)
    {
        var clip = X6Data.FindAttack(clipName);
        if (clip == null)
        {
            _log?.LogWarning($"[MMX] no X6 attack clip '{clipName}'");
            return false;
        }
        _clip = clip;
        _active = true;
        _clipStart = Time.unscaledTime;
        _charCenter = charCenter;
        _facing = facing >= 0 ? 1f : -1f;
        _worldPerPx = worldPerPx;
        _damage = Mathf.Max(1, damage);
        _hitThisCut.Clear();
        ZeroParryController.Instance?.ResetCut();   // 【v86】每次新招式重置拼刀去重表
        _isDownSlash = false;   // 每次新招式重置（MarkDownSlash 按需重设）
        _log?.LogDebug($"[MMX] saber clip {clipName} len={clip.length:0.000} " +
                       $"canComboAt={clip.canComboAt:0.000} keys={clip.hitPositions.Length}");
        return true;
    }

    /// <summary>
    /// 【2026-12-06 Zero 升龙斩上升段判定】只把当前 clip 的判定窗计时起点刷新到"现在"，
    /// 不清 _hitThisCut（同一目标整段升龙斩只受击一次）。用于 BeginClip("Uppercut_Loop")
    /// 之后每个物理帧维持判定窗常开——原版升龙斩四段 clip 各有判定，我们只在起手开了
    /// 一次 Uppercut（0.1667s），升空后剑光全程挥舞却没有判定 → "剑光碰到怪却打不到"。
    /// 只有 clip 名匹配才刷新，避免误延长其它招式判定。
    /// </summary>
    public void KeepClipWindowAlive(string expectedClipName)
    {
        if (!_active || _clip == null || expectedClipName == null) return;
        if (!string.Equals(_clip.name, expectedClipName, System.StringComparison.Ordinal)) return;
        _clipStart = Time.unscaledTime;
    }

    /// <summary>升龙斩结束/被冲刺中断时关掉上升段判定盒（只关 Uppercut_Loop，不误伤别的招式）。</summary>
    public void EndClipIfUppercutLoop()
    {
        if (_clip != null && string.Equals(_clip.name, "Uppercut_Loop", System.StringComparison.Ordinal))
            _active = false;
    }

    /// <summary>
    /// 【2026-12-03 下劈 Pogo】标记本次判定为下劈：命中后回调 DownSlashController.OnHit()
    /// 执行 pogo 反弹（HK/SS 双模式）。由 CombatManager 在 BeginClip 之后调用。
    /// </summary>
    private bool _isDownSlash;
    public void MarkDownSlash()
    {
        _isDownSlash = true;
        _log?.LogDebug("[POGOdiag] MeleeCombat marked DownSlash");
    }

    private void Update()
    {
        if (!HeroVisualController.ActiveTakeover || !_active || _clip == null) return;
        float t = Time.unscaledTime - _clipStart;
        if (t > _clip.length)
        {
            _active = false;
            _hitThisCut.Clear();
            return;
        }

        // 源码 disabled 轨道：默认 true（关），只有开窗区间才判定。
        if (X6Data.Sample(_clip.hitDisabled, t, true)) return;

        Vector2 posPx = X6Data.Sample(_clip.hitPositions, t, Vector2.zero);
        Vector2 extPx = X6Data.Sample(_clip.hitExtents, t, Vector2.zero);
        if (extPx.x <= 0f || extPx.y <= 0f) return;

        // 【2026-12-02 换向攻击失效根治】判定盒方向每帧跟随宿主当前朝向，与
        // 人偶/剑光视觉同步。旧实现只在 BeginClip 时锁定 _facing：快速换向时
        // 光剑特效跟着宿主 cs.facingRight 翻到了新方向，判定盒却留在出招方向
        // → 用户"看到挥剑朝这边却打不到"。攀墙斩期间宿主朝向稳定，不受影响。
        var heroNow = HeroController.instance;
        var csNow = heroNow != null ? heroNow.cState : null;
        if (csNow != null)
            _facing = csNow.facingRight ? 1f : -1f;

        // 【第9次纠错·隔空打到怪】判定中心必须跟随角色当前位置。旧实现把出招
        // 瞬间的中心固定到招式结束，挥剑中若角色仍在移动，判定盒就留在原地，
        // 于是"剑还没到、怪已经掉血"。
        Vector2 liveCenter = HeroVisualController.Instance != null
            ? HeroVisualController.Instance.CharacterCenterWorld : _charCenter;
        // 【实时调参】判定盒缩放/偏移（默认 1.0/0，行为不变）
        var tune = TuningConfig.Values;
        Vector2 adjustPx = new Vector2(tune.meleeHitboxOffsetXPx, tune.meleeHitboxOffsetYPx);
        // 冲刺斩专用判定缩放：只放大 Dash_slash，不动全局 meleeHitboxScale。
        // X6 源码 Dash_slash 判定最远 x=65px、剑光视觉最远约 60px，原版已覆盖；
        // 这里保留单独旋钮便于按 Code Red 剑光实测范围微调（默认 1.0 = 原版）。
        float clipScale = tune.meleeHitboxScale;
        if (_clip != null && _clip.name == "Dash_slash")
            clipScale *= tune.dashSlashHitboxScale;
        // 【2026-12-06 升龙斩上升段判定盒】剑光（上举光束约 56px）明显大于原版
        // Uppercut_Loop 判定 ext(20,24)px，实机"剑光碰到怪却打不到"。放大 + 竖直偏移
        // 走专用旋钮，不影响其它 clip。
        bool isUppercutRise = _clip != null && _clip.name == "Uppercut_Loop";
        if (isUppercutRise) clipScale *= tune.uppercutHitboxScale;
        Vector2 uppercutAdjust = isUppercutRise
            ? new Vector2(0f, tune.uppercutHitboxOffsetYPx) : Vector2.zero;
        // 【v100】Zero 横向三段斩范围偏短：只放大 Saber_1/2/3 与 Air_slash_land 的 X 向 extents，
        // 并把判定中心沿朝向额外前移，覆盖剑光前端；不影响 Dash_slash / Air_slash /
        // Down_Thrust_Loop / Uppercut_Loop，避免历史修好的招式回归。
        bool isZeroHorizontalSaber = _clip != null &&
            (_clip.name == "Saber_1" || _clip.name == "Saber_2" || _clip.name == "Saber_3" ||
             _clip.name == "Air_slash_land");
        float zeroSaberWidthScale = isZeroHorizontalSaber ? tune.zeroHorizontalSaberHitboxScale : 1f;
        float zeroSaberShiftX = isZeroHorizontalSaber ? tune.zeroHorizontalSaberOffsetXPx : 0f;
        // 【v101】跳跃攻击 Air_slash 单独旋钮：用户实测 v100 的地面旋钮没有覆盖它，
        // 剑光视觉前端超出 X6 原判定。只改 Air_slash，避免地面三段斩被再次拉长。
        bool isZeroAirSaber = _clip != null && _clip.name == "Air_slash";
        float zeroAirWidthScale = isZeroAirSaber ? tune.zeroAirSaberHitboxScale : 1f;
        float zeroAirShiftX = isZeroAirSaber ? tune.zeroAirSaberOffsetXPx : 0f;
        // 【2026-12-03 下劈判定框覆盖剑光】源码 Down_Thrust_Loop ext=(5,24.875)
        // 半宽仅 5px→0.45 单位，而剑影横向远宽于此 → "剑光扫到却打不到"。
        // 只放大 X（宽度），Y 高度 2.25 单位已经够长，等比放大会打到半屏高。
        // 【2026-12-05 判定框未包住全部剑光根治】旧实现只放大宽度、中心仍固定在
        // pos.x=18.5px；但下劈剑影逐帧 tune 偏移取负后中心在 +7..+35px，素材内
        // 相对中心还有 -50..+35px（frame_04 最左、frame_03 最右）——判定盒只覆盖
        // 前方 0.5..36.5px，剑影前端（约 +70px）完全在盒外，用户实机"剑光扫到
        // 却打不到"。正解：加下劈专用中心前移 + 高度缩放，两者都可在 tuning.json
        // 实时微调，不改通用近战判定（其它 clip 行为完全不变）。
        bool isDownSlash = _clip != null && _clip.name == "Down_Thrust_Loop";
        float downSlashWidthScale = isDownSlash ? tune.downSlashHitboxScale : 1f;
        float downSlashHeightScale = isDownSlash ? tune.downSlashHitboxHeightScale : 1f;
        float downSlashShiftX = isDownSlash ? tune.downSlashHitboxOffsetXPx : 0f;
        Vector2 center = liveCenter
            + new Vector2(_facing * (posPx.x + adjustPx.x + downSlashShiftX + uppercutAdjust.x + zeroSaberShiftX + zeroAirShiftX),
                          -(posPx.y + adjustPx.y + uppercutAdjust.y)) * _worldPerPx;
        Vector2 size = new Vector2(extPx.x * 2f * downSlashWidthScale * zeroSaberWidthScale * zeroAirWidthScale,
                                   extPx.y * 2f * downSlashHeightScale) * _worldPerPx * clipScale;
        DebugCenter = center; DebugSize = size;   // F8 可视化快照

        // 【2026-12-02 命中漏判根治】旧实现用固定 32 个的 _overlaps + HitMask=~0 +
        // useTriggers=true，把判定盒内所有碰撞体（地形/吊灯/链条/触发器/自己）全塞进
        // 缓冲。这个吊灯场景碰撞体密集，32 个名额被前排地形占满，敌人 collider 根本
        // 进不了数组 → 视频里"剑光明显扫到怪却零伤害"。改用 OverlapBoxAll，返回数量
        // 不限，彻底消除截断。
        Collider2D[] found = Physics2D.OverlapBoxAll(center, size, 0f);

        // 【v86】Zero 光剑拼刀：复刻丝之歌 clash——攻击盒开窗期间检测重叠的敌人攻击盒
        // (DamageHero)，按原生字段判定免伤/击退/敌停手/远程弹反弹-消除。
        // 只做 Zero + 排查，不改变下面常规对敌/器物命中结算（拼刀同时剑仍在挥）。
        if (HeroSwitchService.Instance != null &&
            HeroSwitchService.Instance.ActiveCharacter == CharacterId.Zero)
            ZeroParryController.Instance?.TryClash(center, size);

        // 【2026-12-02 根治"空中斩必须贴脸"】删除旧的 maxReach=60px 硬性距离上限。
        // 判定盒中心/尺寸已 1:1 来自 X6 源码 posPx/extPx（Air_slash position 最远 41.5px、
        // Crouch_Slash 55px、Dash_slash 45px）；OverlapBoxAll + 下方 ov>=minOv 已保证
        // 判定盒与碰撞体真实相交，不需要额外人工距离限制。旧 maxReach 以"角色中心→
        // 敌人盒中心"计，敌人中心稍远（尤其大 hurtbox / 头顶飞虫）就 far=True 误杀
        // 空中斩/蹲斩/冲刺斩 —— 日志铁证：ov=2.2≫min=0.18 却 far=True 被否决。

        // 【一次性命中诊断】只在挥剑判定窗内、每 6 帧打一条。
        bool diag = _log != null && (Time.frameCount % 6 == 0);
        if (diag)
            _log.LogWarning($"[HITdiag] clip={_clip.name} t={t:0.000} face={_facing:0} " +
                            $"center=({center.x:0.00},{center.y:0.00}) size=({size.x:0.00},{size.y:0.00}) " +
                            $"n={found.Length}");

        for (int i = 0; i < found.Length; i++)
        {
            var col = found[i];
            if (col == null) continue;

            // 【v165】已割掉的草残留碰撞盒跳过（同 BusterProjectiles 修复）：割草后
            // GrassCut 已 Destroy、enableColliders 仍 enabled，光剑再扫到会重复命中消耗判定。
            if (DamageService.IsCutGrassRemainder(col.gameObject)) continue;

            // 跳过玩家自己与自己的投射物，避免自伤/打飞自己的子弹。
            if (col.GetComponentInParent<HeroController>() != null) continue;

            // 【2026-12-03 打不到陷阱/物品根治】宿主所有可命中对象都实现 IHitResponder
            // 接口（dnfile 实锤 31 种：Grass/BreakableHolder/ActivatorPlatform/Lever/
            // SilkcatcherPlant/RosaryCache/SuspendedPlatformCut/HealthCocoon/...）。
            // 旧实现只认 HealthManager + Breakable 两种，其余 29 种（草丛、机关、吊灯链、
            // 突然出现的陷阱等）全被 continue 掉 → "面前的物体打不到"。改为统一用
            // IHitResponder 识别，与宿主 HitTaker.Hit 的响应者集合完全一致。
            var hm = col.GetComponentInParent<HealthManager>();
            bool enemyOk = hm != null && !hm.isDead;
            Breakable breakable = col.GetComponentInParent<Breakable>();
            bool propOk = breakable != null && !breakable.IsBroken;
            // 【2026-12-03 冲刺斩误打掉落物根治】货币/回复类掉落物也实现了 IHitResponder
            // （CurrencyObjectBase → Shell Shard/Gold/Silk 等，满地成串散落）。若按接口
            // 一律命中，冲刺斩会沿路把所有掉落物打飞——用户看到"打到画面连线的所有生物"。
            // 这些是可拾取物，不是场景可破坏物，近战不该主动命中，统一排除。
            // 【2026-12-05 十轮·阵亡留下的茧】茧类（HealthCocoon/SilkGrubCocoon 及
            // 死亡掉落茧）在货币排除之前单独放行：它们是场景可交互物，不是掉落物。
            bool cocoonOk = false;
            {
                var cps = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int k = 0; k < cps.Length; k++)
                {
                    if (cps[k] == null) continue;
                    if (cps[k].GetType().Name.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    { cocoonOk = true; break; }
                }
            }
            if (!cocoonOk && col.GetComponentInParent<CurrencyObjectBase>() != null) continue;

            // 【2026-12-05 第八轮】丝之歌原生 HeroDownAttack 把尖刺/危险物放在
            // HERO_ATTACK 层（DamageHero），它们既无 HealthManager 也无 IHitResponder。
            // 旧实现在这类目标上直接 continue → 下劈尖刺既不弹也不触发交互。
            Component spikeComponent = null;
            bool spikeOk = false;
            {
                var dhs = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int k = 0; k < dhs.Length; k++)
                {
                    if (dhs[k] != null && dhs[k].GetType().Name == "DamageHero")
                    { spikeComponent = dhs[k]; spikeOk = true; break; }
                }
            }

            // 通用 responder：任一父级对象实现 IHitResponder 即可命中。
            Component responder = null;
            GameObject responderGo = null;
            // 【2026-12-05】仅靠 FSM 事件响应的器物（铃铛/机关）
            if (!enemyOk && !propOk && !spikeOk)
            {
                var all = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int r = 0; r < all.Length; r++)
                {
                    if (all[r] is IHitResponder)
                    {
                        responder = all[r];
                        responderGo = all[r].gameObject;
                        break;
                    }
                }
                // 【2026-12-05 下劈无法交互铃铛根治】部分器物（悬挂铃铛、钟、
                // 特殊机关）不实现 IHitResponder，只靠 PlayMakerFSM 的
                // "TAKE DAMAGE"/"HIT" 事件驱动交互。旧实现在 responderGo==null
                // 时直接 continue，DamageService.Hit 里的 FSM 事件发送成了死代码
                // → X 下劈与 Zero 光剑都打不到（两者共用本判定层，用户截图铁证）。
                // 正解：FSM 含这些受击事件者同样视为可命中器物。
                if (responderGo == null)
                {
                    var fsms = col.GetComponentsInParent<PlayMakerFSM>(true);
                    for (int fi = 0; fi < fsms.Length; fi++)
                    {
                        if (FsmHasHitEvent(fsms[fi]))
                        {
                            responder = fsms[fi];
                            responderGo = fsms[fi].gameObject;
                            break;
                        }
                    }
                }
                // 【十轮】茧类无 IHitResponder 也无受击 FSM 时仍必须放行：
                // DamageService.Hit 会反射调用 SilkGrubCocoon.WasHit() 完成交互。
                if (responderGo == null && cocoonOk)
                {
                    var cps2 = col.GetComponentsInParent<MonoBehaviour>(true);
                    for (int k = 0; k < cps2.Length; k++)
                    {
                        if (cps2[k] != null && cps2[k].GetType().Name.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        { responder = cps2[k]; responderGo = cps2[k].gameObject; break; }
                    }
                }
                // 【v159】梅果/草丛采集物无 IHitResponder/受击 FSM（靠原生攻击 collider
                // OnTriggerEnter2D 或 FSM 采集事件），放行到 DamageService.Hit 补调交互。
                if (responderGo == null && DamageService.IsFoliageOrBerry(col.gameObject))
                    responderGo = col.gameObject;
                if (responderGo == null) continue;
            }
            // 【2026-12-22 地刺打不到根治】spikeOk 时上面整块被跳过（条件含 !spikeOk），
            // responderGo 仍为 null，下方 hitTarget=responderGo → GetInstanceID() 抛
            // NullReferenceException（日志实锤 MeleeCombat.cs:415），整条攻击判定中断，
            // 表现为"丝母地刺砍不到"。正解：把尖刺兜底移到块外——凡有 DamageHero 的
            // 场景目标，一律用该组件本体作命中目标，交给 DamageService.Hit 按 isSpike
            // 走原生 SetCooldown/火花流程（可被 3 下打掉的地刺照常结算）。
            if (responderGo == null && spikeOk)
                responderGo = spikeComponent != null ? spikeComponent.gameObject : col.gameObject;

            // 【2026-12-03 隔空打怪根治 v2】敌人的所有 "XXX Range" 感知/攻击范围盒
            // （Alert/Far/Attack/Close/Wake/ADash Range...）比身体大得多，会覆盖整个
            // 判定盒 → 远处的 Bone Hunter Child 也被算命中（用户"同时打到多个目标"）。
            // 日志铁证：col=Wake Range/Close Range/ADash Range hm=Bone Hunter，
            // ov=(1.853,2.147) 已超过判定盒本身 —— 这些是行为范围盒，不是 hurtbox。
            // 正解：排除所有含 "Range" 的盒 + 纯 Damager 盒；只认本体盒（与 hm 同名
            // 或 Attack Circle / Body / Hurtbox 等真实受击盒）。
            string cn = col.name;
            // 【2026-12-06 隔空打怪根治 v3】用户实测"Zero 普通攻击打到光剑外的敌人"。
            // 日志铁证：Pond Skater 的出场检测盒 "Emerge Check" 中心 x=82.72，而
            // 判定盒右缘仅 x=74.16，相隔 8.5 单位却因该行为盒横跨半屏而重叠命中。
            // 这类出场/感知盒（Emerge Check / Xxx Check）和 Range 盒同类，是行为触发区，
            // 不是本体受击盒——它挂在敌人身上所以 hm 非空、会误过 enemyOk。
            // 只对敌人盒排除 Check/Emerge，器物/茧/尖刺走各自合法识别路径，不受影响。
            // 本体受击盒通常叫敌人名 / Body / Hurtbox，不会叫 Check，故不会误伤正常命中。
            bool enemyBehaviorBox = enemyOk && (cn.IndexOf("Check", System.StringComparison.OrdinalIgnoreCase) >= 0
                                             || cn.IndexOf("Emerge", System.StringComparison.OrdinalIgnoreCase) >= 0);
            // 【2026-12-03 撞怪受伤后攻击漏判根治】敌人的本体受击盒也可能叫
            // "Damager"（宿主用它伤害玩家），旧实现无脑拉黑 → 撞怪后敌人切到
            // 攻击状态、只剩 Damager 盒时可命中目标被过滤，表现为"剑扫过去没伤害"。
            // 有 HealthManager 的敌人保留 Damager 盒；场景物件仍排除，避免误打机关。
            bool nameBlocked = enemyBehaviorBox ||
                cn.IndexOf("Range", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.Contains("Terrain Box") || cn.Contains("Physics Pusher") ||
                cn.Contains("Pickup") ||
                // 【2026-12-05 第七轮纠正】下劈必须对「所有可攻击交互」生效：
                // 器物 collider 常叫 Damager，以前只要不是 FSM-only 就拉黑，导致
                // 带 IHitResponder / Breakable / Cocoon 的正常可攻击器物被误杀。
                // 现在只要已识别出合法的受击目标就放行 Damager；仅对未识别的
                // 纯装饰盒仍保留黑名单。弹跳/重置另由 pogoTarget 单独判定。
                (!enemyOk && propOk == false && responder == null && !cocoonOk && !spikeOk && cn.Contains("Damager"));
            // 【2026-12-05】FSM-only 器物（铃铛/钟/机关）的 collider 常叫 Damager，
            // 已通过 FsmHasHitEvent 精确识别，不能被名字黑名单误杀。
            if (nameBlocked) continue;
            // 辅助盒黑名单：这些盒依附在敌人身上但不是受击本体（含同名本体盒的
            // 衍生盒），命中它们只会重复触发同一敌人或造成擦边误判。
            // 本体盒（与 hm 同名 / 无特殊后缀）一律保留，避免误伤正常敌人。
            if (enemyOk && hm != null)
            {
                bool isAux = cn.IndexOf("Glow", System.StringComparison.OrdinalIgnoreCase) >= 0
                          || cn.IndexOf("Shadow", System.StringComparison.OrdinalIgnoreCase) >= 0
                          || cn.IndexOf("Effect", System.StringComparison.OrdinalIgnoreCase) >= 0
                          || cn.IndexOf("Corpse", System.StringComparison.OrdinalIgnoreCase) >= 0;
                if (isAux) continue;
            }

            // 【真实 AABB 重叠】OverlapBoxAll 保证判定盒与 collider 真实相交，
            // 这里再要求 ovX/ovY 都超过 minOv（约 4px），杜绝仅擦边一角的误判。
            var cb = col.bounds;
            float ovX = Mathf.Min(center.x + size.x * 0.5f, cb.max.x)
                      - Mathf.Max(center.x - size.x * 0.5f, cb.min.x);
            float ovY = Mathf.Min(center.y + size.y * 0.5f, cb.max.y)
                      - Mathf.Max(center.y - size.y * 0.5f, cb.min.y);
            // 敌人贴身时判定盒与受击盒往往只有 2~3px 重叠；旧版统一 4px 会把
            // "撞上敌人扣血后立刻反击"这种贴身命中全部否掉（日志：ovX=0.10<0.18）。
            // 敌人放宽到 2px，场景物件仍保持 4px，避免误触机关。
            float minOv = (enemyOk ? 2f : 4f) * _worldPerPx;
            Vector2 target = cb.center;
            if (diag)
                _log.LogWarning($"[HITdiag]   col={col.name} hm={(hm != null ? hm.name : "-")} " +
                                $"cb=({cb.center.x:0.00},{cb.center.y:0.00}) " +
                                $"ov=({ovX:0.000},{ovY:0.000}) min={minOv:0.000}");
            if (ovX < minOv || ovY < minOv) continue;

            // 去重按 collider 所属对象：敌人用 HealthManager，物品用 Breakable，
            // 其余通用 IHitResponder 用 responder 所在 GameObject。
            GameObject hitTarget = enemyOk ? hm.gameObject
                                 : propOk ? breakable.gameObject
                                 : responderGo;
            int id = hitTarget.GetInstanceID();
            if (_hitThisCut.Contains(id)) continue;

            HeroVisualController.Instance?.SaberHitEffect((center + target) * 0.5f);
            // DamageService.Hit 内部走 HitTaker.Hit → 敌人扣血 / 物品 Breakable.Hit 破碎。
            // 【2026-12-03 器件交互根治】Direction 照宿主原版语义：0=右 90=上 180=左 270=下。
            // 旧实现横斩固定 0/180、下劈也用水平方向 → 平台方向掩码误判、下劈器件交互错乱。
            // 下劈必须给 270，否则 ActivatorPlatform.GetHitDirBitmask 不认、铃铛方向判定错。
            float hitDir = _isDownSlash ? 270f : (_facing > 0 ? 0f : 180f);
            // 【v100】白色 tink 火花用「目标 collider 上离判定盒中心最近的点」作为真实命中点，
            // 不再用目标根节点中心 → TinkEffect 边缘算法把火花推到右下角。
            Vector2 exactHitPoint = col.ClosestPoint(center);
            // 【v126】属性升龙：只在升龙上升段(Uppercut_Loop)判定盒挂元素 DoT。
            // Zero 不加伤害倍率（v125 的 ×1.5/×1.25 已停用）——命中伤害恒为原值 _damage，
            // 属性效果全部由 DoT 承担（伤害更高、间隔更短、带视觉特效）。
            // fxMode 权威源=视觉层本次生效属性（0=绿剑光/1=火/2=电），与特效/对齐同一来源。
            int hitDamage = _damage;
            bool isUppercutHit = _clip != null && _clip.name == "Uppercut_Loop";
            int fxMode = 0;
            if (isUppercutHit)
            {
                var vis = HeroVisualController.Instance;
                fxMode = vis != null ? vis.ActiveUppercutFxMode : 0;
                if (fxMode != 0)
                    _log?.LogInfo($"[ELEMhit] uppercut fxMode={fxMode} dmg={hitDamage} (no mul, DoT only) dir={hitDir:0}");
            }
            DamageService.Hit(hitTarget, hitDamage, hitDir,
                              melee: true, stun: 0.6f, hitPoint: exactHitPoint);
            // 只对真敌人挂 DoT（Hit 内部器物重定向后 hitTarget 已是本体；这里再确认有 HealthManager）。
            if (isUppercutHit && fxMode != 0 && hitTarget.GetComponent<HealthManager>() != null)
                ElementalDotController.Instance?.Apply(hitTarget, fxMode);
            _hitThisCut.Add(id);
            // 【2026-12-03 下劈 Pogo】命中后触发反弹（HK/SS 双模式，由 DownSlashController 管）。
            // OnHit 内部有 _bounced 闸门，一次下劈只反弹一次。
            // 【2026-12-05 第八轮·按丝之歌原生 HeroDownAttack 重做】
            // 反编译 Assembly-CSharp.dll → HeroDownAttack.OnTriggerEnter2D /
            // OnHitResponded：下劈命中 ENEMIES / INTERACTIVE_OBJECT / HERO_ATTACK
            // 层的目标都会 QueueBounce（铃铛/机关/茧/尖刺都在这三层）；
            // 只有 TERRAIN / SOFT_TERRAIN、NonBouncer.active、BounceBalloon、
            // TinkEffect、ToolBoomerang 不弹。命中与弹跳仍解耦：合法目标先结算交互。
            // 尖刺（DamageHero）在部分场景 collider 可能挂在 TERRAIN 层；
            // 原生 HERO_ATTACK 路径会弹，为避免层号差异漏弹，对 spikeOk 跳过
            // TERRAIN/SOFT_TERRAIN 层过滤，但保留 NonBouncer 等组件级排除。
            bool nonBounce = spikeOk
                ? (IsNonBounceTarget(hitTarget, false) || IsNonBounceTarget(col.gameObject, false))
                : (IsNonBounceTarget(hitTarget) || IsNonBounceTarget(col.gameObject));
            bool pogoTarget = _isDownSlash && !nonBounce;
            if (pogoTarget) DownSlashController.Instance?.OnHit();
            if (diag) _log.LogWarning($"[HITdiag]   >>> HIT {hitTarget.name} dmg={_damage} pogo={pogoTarget}");
        }
    }

    /// <summary>
    /// 【2026-12-05 第八轮】丝之歌原生下劈"不弹"白名单。
    /// 证据：Assembly-CSharp.dll → HeroDownAttack.IsNonBounce() /
    /// OnHitResponded()：NonBouncer.active、BounceBalloon、TERRAIN(8)、
    /// SOFT_TERRAIN(25) 不触发弹跳；OnTriggerEnter2D 还排除 TinkEffect、
    /// ToolBoomerang。轻草等装饰物靠 NonBouncer/SOFT_TERRAIN 被排除。
    /// </summary>
    private static bool IsNonBounceTarget(GameObject go, bool checkLayer = true)
    {
        if (go == null) return true;
        if (checkLayer)
        {
            int layer = go.layer;
            if (layer == 8 || layer == 25) return true;
        }
        var cps = go.GetComponentsInParent<MonoBehaviour>(true);
        for (int i = 0; i < cps.Length; i++)
        {
            var c = cps[i];
            if (c == null) continue;
            string n = c.GetType().Name;
            if (n == "NonBouncer")
            {
                var f = c.GetType().GetField("active");
                if (f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(c)) return true;
            }
            else if (n == "BounceBalloon" || n == "TinkEffect" || n == "ToolBoomerang")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 【2026-12-05】FSM 是否含"受击"事件（铃铛/钟/机关靠这些事件驱动交互）。
    /// 只读反射，不依赖 PlayMaker 编辑器 API；无该事件时不误判普通装饰物。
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
                // 先读 FsmEvent.Name 属性（最可靠），ToString 兜底
                string name = null;
                try
                {
                    var np = e.GetType().GetProperty("Name");
                    if (np != null) name = np.GetValue(e, null) as string;
                }
                catch { }
                if (string.IsNullOrEmpty(name)) name = e.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                // 【v159】采集物/植被 FSM 常用 COLLECT/CUT/INTERACT/CONTACT 等事件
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

    public void Cancel()
    {
        _active = false;
        _hitThisCut.Clear();
        _clip = null;
    }
}
