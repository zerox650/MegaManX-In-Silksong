using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 移植伤害规则 + 中央伤害落地解析器。
///
/// 【架构】照搬 TerraKnight 的 MeleeHits.Deal：
/// 洛克人的攻击不再借用宿主的 DamageEnemies/NailSlash 判定，而是由我们自己的
/// 投射物系统 / 近战判定框算出伤害，直接构造宿主的 HitInstance，
/// 经 HitTaker.Hit() 落到宿主的 HealthManager 上。
/// 这样 X 的 buster 是真投射物、Zero 三段斩有独立判定框，而不是贴图映射。
///
/// 【数值规则（2026-12-10 v34 用户定案）】
///   X 普通弹    = 18（所有盔甲统一，读 tuning.xBusterNormalDamage）
///   X 蓄力 Lv1  = 25（所有盔甲统一，读 tuning.xCharge1Damage）
///   X 蓄力 Lv2  = 54（裸X/猎鹰，读 tuning.xCharge2Damage）；终极甲 = 70（tuning.xUltimateCharge2Damage）
///   影甲蓄力挥剑 = Lv1 口径 25；满蓄力月牙独立判定 = 54（tuning.shadowMoonDamage）
///   Zero 三段斩/升龙斩 = 34（tuning.zeroSaberDamage）；下劈仍按骨钉 × 2（原逻辑不变）
///   Zero 手炮   = 单发丝弹（SilkBoltDamage × 1）
///   Zero 特殊攻击 = 每发50，逐球结算（不再同敌一次必杀只算一次）
///   X 特武暂不做（等盔甲系统）。
/// </summary>
public static class DamageService
{
    private static ManualLogSource _log;
    public static ManualLogSource Log => _log;

    // 【v86】器物命中的合法伤害源：宿主 TinkEffect/BreakablePole 等器物的 Hit() 第一句
    // 就要求 damageInstance.Source.GetComponent<DamageEnemies>() 非空，否则直接 return None。
    // 大黄蜂本体没有 DamageEnemies，导致"子弹打中器物消失但器物没反应"。
    // 这里建一个隐藏的临时对象，挂 DamageEnemies、tag=Nail Attack、layer=16(HERO_ATTACK)，
    // 每次器物命中把它移到英雄位置复用。与英雄完全隔离，绝不污染宿主受击链。
    private static GameObject _propSource;
    private static DamageEnemies _propSourceDe;
    // 【v145/v146】X 与 Zero 命中带 RecoilHero 的器物时，原生 TinkEffect 会直接调
    // HeroController.RecoilLeft/Right/Down 把玩家弹开。X 远处连射每发弹一次 → 持续后退；
    // Zero 光剑砍器物也被弹退，手感很怪。本标志只在同一 Hit() 同步栈内生效，
    // 由 Patch_TinkEffect_PropExactPosition 读取并临时关闭 TinkEffect.RecoilHero，
    // 不影响火花/音效/FSM/器物破坏/pogo，也不影响拼刀与受击击退。
    public static bool SuppressPropRecoil;
    private static void EnsurePropSource(Vector2 at)
    {
        if (_propSource == null)
        {
            var deType = typeof(DamageEnemies);
            _propSource = new GameObject("MMX_PropDamageSource");
            _propSource.tag = "Nail Attack";                 // TinkEffect 读 tag 判 nail
            _propSource.layer = 16;                           // PhysLayers.HERO_ATTACK
            _propSourceDe = (DamageEnemies)_propSource.AddComponent(deType);
            // 关键字段：doesNotTink=false 允许 tink；attackType=Nail；direction 每次重置。
            SetField(_propSourceDe, "doesNotTink", false);
            SetField(_propSourceDe, "doesNotTinkThroughWalls", false);
            SetField(_propSourceDe, "attackType", AttackTypes.Nail);
            // 【2026-12-22 丝母地刺打不到根治】反编译 DamageEnemies.OnTinkEffectTink()：
            //   FSMUtility.SendEventUpwards(gameObject, "DAMAGER TINKED");
            //   Tinked.Invoke();
            // 宿主预制体上的 DamageEnemies.Tinked 等 UnityEvent 由序列化初始化；
            // 我们运行时 AddComponent 出来的临时源这些字段全是 null。TinkEffect
            // 命中可破坏地刺(Spike Collider)时会走到 TryDoTinkReactionNoDamager 的
            // component2.OnTinkEffectTink() → Tinked.Invoke() 抛 NRE，直接中断
            // HitTaker.Hit，导致后续 FSMEvent / OnTinked / TryTinkHit 全部不执行，
            // 表现为"丝母从地面拉起来的地刺洛克人打不到、打不下去"。
            // 正解：给临时源上所有未初始化的 UnityEvent 字段补空实例（不挂载任何
            // 监听，只是让原生 Invoke() 安全空转），让原生 tink 链完整跑完。
            try
            {
                var evtFields = _propSourceDe.GetType().GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int ei = 0; ei < evtFields.Length; ei++)
                {
                    var ef = evtFields[ei];
                    if (ef.FieldType == null ||
                        !typeof(UnityEngine.Events.UnityEventBase).IsAssignableFrom(ef.FieldType)) continue;
                    if (ef.GetValue(_propSourceDe) != null) continue;
                    object emptyEvt = Activator.CreateInstance(ef.FieldType);
                    ef.SetValue(_propSourceDe, emptyEvt);
                }
            }
            catch (System.Exception e)
            {
                _log?.LogDebug($"[PROPdiag] init DamageEnemies UnityEvents failed: {e.Message}");
            }
            // 【v98 白色命中火花位置根治】原生 TinkEffect.TryDoTinkReactionNoDamager 里：
            //   bool flag4 = obj.GetComponentInParent<NailSlashTravel>();
            //   Vector3 vector = (isNailAttack && !flag4) ? HeroController.instance.transform.position : obj.transform.position;
            //   火花 spawn 在 vector 附近。我们的临时源带 "Nail Attack" tag（isNailAttack=true）
            //   但没有 NailSlashTravel → flag4=false → 火花被放到玩家位置（炮口），
            //   这正是"X 打牌子白色火花出现在炮口而非牌子上"的根因。
            // 原生骨钉 NailSlash 就带这个组件，故火花在刀刃（伤害源）处。给临时源补挂一个即可让
            // flag4=true → vector=obj.transform.position=命中目标位置 → 火花正确出现在牌子上。
            // 用反射按名字查找、AddComponent(Type)，只挂一次；任何异常都吞掉并回退原行为。
            try
            {
                System.Type travelType = null;
                var assemblies = System.AppDomain.CurrentDomain.GetAssemblies();
                for (int ai = 0; ai < assemblies.Length && travelType == null; ai++)
                {
                    try { travelType = assemblies[ai].GetType("NailSlashTravel"); }
                    catch { }
                }
                if (travelType != null && typeof(UnityEngine.Component).IsAssignableFrom(travelType))
                {
                    _propSource.AddComponent(travelType);
                    _log?.LogDebug("[PROPdiag] NailSlashTravel attached to prop source (tink fx at hit point)");
                }
                else
                    _log?.LogWarning("[PROPdiag] NailSlashTravel type not found; tink fx stays at hero");
            }
            catch (System.Exception e)
            {
                _log?.LogDebug($"[PROPdiag] attach NailSlashTravel failed: {e.Message}");
            }
            UnityEngine.Object.DontDestroyOnLoad(_propSource);
        }
        _propSource.transform.position = new Vector3(at.x, at.y, 0f);
        SetField(_propSourceDe, "direction", 0f);
        SetField(_propSourceDe, "alwaysTink", false);
    }
    private static void SetField(object obj, string name, object val)
    {
        var f = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(obj, val);
    }

    /// <summary>【v100】读取宿主私有字段（带默认值），只用于只读判定，不改宿主状态。</summary>
    private static T ReadField<T>(object obj, string name, T fallback)
    {
        if (obj == null) return fallback;
        try
        {
            var f = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null || f.FieldType != typeof(T)) return fallback;
            return (T)f.GetValue(obj);
        }
        catch { return fallback; }
    }

    /// <summary>
    /// 【v100】TinkEffect 精确火花补偿：禁用其 collider bounds 边缘算法后，
    /// 原生 nail 分支还会按方向给 vector3 加/减 2 单位。这里把伤害源位置预先反向
    /// 偏移同样 2 单位，使最终 spawn 点 == 调用方传入的真实命中点。
    /// </summary>
    private static Vector2 TinkFxSourcePosition(Vector2 hitPoint, float direction)
    {
        if (TuningConfig.Values.tinkFxExactHitPoint == 0) return hitPoint;
        float a = ((direction % 360f) + 360f) % 360f;
        // DirectionUtils cardinal: 0=右 1=上 2=左 3=下；对应 TinkEffect case 0/1/2/default。
        if (a < 45f || a >= 315f) return hitPoint + new Vector2(-2f, 0f);   // case 0: +2x
        if (a < 135f) return hitPoint + new Vector2(0f, -2f);                // case 1: +2y
        if (a < 225f) return hitPoint + new Vector2(2f, 0f);                 // case 2: -2x
        return hitPoint + new Vector2(0f, 2f);                                // case 3: -2y
    }

    /// <summary>单发丝弹的基准伤害。默认 6，可用配置项调。</summary>
    public static int SilkBoltDamage = 6;

    /// <summary>当前角色。</summary>
    public static CharacterId Character = CharacterId.X;

    /// <summary>X 蓄力等级：0=普通，1=一段，2=二段。</summary>
    public static int ChargeLevel = 0;

    public static void Initialize(ManualLogSource log, int silkBoltDamage)
    {
        _log = log;
        SilkBoltDamage = Mathf.Max(1, silkBoltDamage);
        _log.LogInfo($"DamageService initialized (standalone resolver). SilkBolt={SilkBoltDamage}");
    }

    // ---------- 数值规则 ----------

    /// <summary>
    /// X buster / 蓄力伤害（v34 绝对数值口径）。
    /// 不再用 ArmorProfile 倍率堆叠，避免改成 18/25/54/70 后被旧倍率污染。
    /// </summary>
    public static int XBusterDamage() => CalcXBuster(ChargeLevel);

    /// <summary>以指定蓄力等级取 X 伤害，不改全局 ChargeLevel（影甲挥剑固定用 Lv1=25）。</summary>
    public static int XBusterDamage(int level) => CalcXBuster(level);

    private static int CalcXBuster(int level)
    {
        var cfg = TuningConfig.Values;
        int lv = Mathf.Clamp(level, 0, 2);
        // 与 CombatManager 终极甲判定同源：只读 tuning 外观键，不依赖按数字键同步 ArmorRegistry.Current。
        bool ultimate = TuningConfig.Values.xArmorVisual == 3
                        || TuningConfig.Values.ultimateArmorVisual != 0;
        int dmg = lv == 0 ? cfg.xBusterNormalDamage
                : lv == 1 ? cfg.xCharge1Damage
                : (ultimate ? cfg.xUltimateCharge2Damage : cfg.xCharge2Damage);
        return Mathf.Max(1, dmg);
    }

    /// <summary>Zero 手炮伤害 = 单发丝弹。</summary>
    public static int ZeroBusterDamage() => Mathf.Max(1, SilkBoltDamage);

    /// <summary>
    /// Zero 三段斩 / 升龙斩统一伤害（v34 用户定案 34）。
    /// 注意：下劈禁止调用本方法，下劈仍走 ZeroSaberDamage()=骨钉×2 的原逻辑。
    /// </summary>
    public static int ZeroComboSaberDamage() => Mathf.Max(1, TuningConfig.Values.zeroSaberDamage);

    /// <summary>Zero 下劈伤害 = 骨钉伤害 × 2（v34 明确保持现有逻辑，不随三段斩改动）。</summary>
    public static int ZeroSaberDamage()
    {
        int nail = ReadNailDamage();
        return Mathf.Max(1, Mathf.RoundToInt(nail * 2f));
    }

    /// <summary>Zero 特殊攻击（波升剑/雷神掌）= 骨钉 × 3（保留接口，当前必杀走 gigaDamage）。</summary>
    public static int ZeroSpecialDamage()
    {
        int nail = ReadNailDamage();
        return Mathf.Max(1, Mathf.RoundToInt(nail * 3f));
    }

    /// <summary>读宿主骨钉伤害。PlayerData.nailDamage 是计算属性（5/9/13/17/21）。</summary>
    private static int ReadNailDamage()
    {
        try
        {
            var pd = PlayerData.instance;
            if (pd != null) return Mathf.Max(1, pd.nailDamage);
        }
        catch (Exception e)
        {
            _log?.LogDebug($"ReadNailDamage failed: {e.Message}");
        }
        return 5;
    }

    // ---------- 伤害落地（自研判定 → 宿主 HealthManager）----------

    /// <summary>
    /// 对指定 GameObject 造成一次伤害。所有攻击（X buster / Zero 斩击 / 必杀）
    /// 统一走这里，最终经宿主 HitTaker.Hit 落地。
    /// </summary>
    /// <param name="target">被击中的敌人 GameObject（含 HealthManager）</param>
    /// <param name="damage">洛克人侧算好的伤害</param>
    /// <param name="direction">击退方向角度（0=右，180=左）</param>
    /// <param name="melee">true=近战(用 Nail 类型)，false=投射物(用 Generic)</param>
    /// <param name="stun">硬直强度</param>
    /// <param name="ignoreInvulnerable">多弹逐发结算时忽略目标的命中无敌帧（Zero 必杀每发50用）</param>
    /// <param name="noEnergy">【v58】true=该次命中不回能（特殊攻击/千兆/盾/等离子球）。默认 false=普通攻击按规则回能</param>
    /// <param name="hitPoint">【v100】真实命中点（子弹扫掠采样点 / 近战 collider.ClosestPoint）。用于 tink 火花精确落点；不传则回退目标根节点位置</param>
    public static bool Hit(GameObject target, int damage, float direction, bool melee,
        float stun = 0.5f, bool ignoreInvulnerable = false, bool noEnergy = false,
        Vector2? hitPoint = null)
    {
        if (target == null) return false;
        var hero = HeroController.instance;
        if (hero == null) return false;

        // 【v156】保留原始命中对象：v92 本体重定向可能把目标换成附近 Breakable/TinkEffect，
        // 堵门感染藤蔓（BreakableInfectedVine）必须按原始命中链来判定补调。
        var origTarget = target;
        SuppressPropRecoil = TuningConfig.Values.propHitRecoilEnabled == 0;
        try
        {
            // 关键：清掉宿主的"命中后闪避无敌"，否则连射/连斩会被吞刀。
            // TerraKnight MeleeHits.Deal 里的 evasion(hm)=0f 就是干这个的。
            var hm = target.GetComponent<HealthManager>();
            bool isEnemy = hm != null;
            if (hm != null)
            {
                var evField = typeof(HealthManager).GetField("evasionByHitRemaining",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                evField?.SetValue(hm, 0f);
            }

            // 【2026-12-03 器件交互根治】照抄宿主 DamageEnemies.DoDamage 的 HitInstance
            // 标准配方（dncil 反汇编 Assembly-CSharp.dll method[6508] IL_0654..08D7）。
            // 之前只填了 8 个字段，缺 IsFirstHit/Direction 语义，导致：
            //   * Lever.Hit 第一句 `if (!hit.IsFirstHit) return false` → 拉杆全部无反应；
            //   * ActivatorPlatform.Hit 用 GetActualHitDirection + 方向位掩码，
            //     我们写死水平 0/180 → 下劈方向错、平台误触发；
            //   * 铃铛类不实现 IHitResponder，只靠 FSM 事件响应，完全收不到。
            // 枚举实测：AttackTypes.Nail=0 / Generic=1 / Spell=2；方向 0=右 90=上 180=左 270=下。
            bool nailLike = !isEnemy;             // 场景器件补 nail tag（破茧/草丛/机关需要）
            if (nailLike)
            {
                DumpPropTreeNear(target);   // 【v92】诊断：命中点附近器物层级（节流）
                // 【v92 根治】命中外层感知盒（Attack Force/active）时，布条本体
                // （Breakable/TinkEffect）往往不在父链，而在兄弟/邻近对象——v90/v91
                // 的"兄弟子树 3.5f"两版实测都没定位到（用户三测零 TINK）。改为：若
                // 命中目标父链既无 Breakable 也无 TinkEffect，则把命中目标重定向到
                // 空间最近的本体对象，使后续 HitTaker.Hit 直接推进本体 hitsLeft、
                // TryTinkHit 直接给本体 FSM 发 TINK，修复 X/Zero 打外盒只晃不破坏。
                bool hasHost = false;
                var hc = target.GetComponentsInParent<MonoBehaviour>(true);
                for (int i = 0; i < hc.Length; i++)
                {
                    if (hc[i] == null) continue;
                    string cn = hc[i].GetType().Name;
                    // 【v158 根治】原版 HitTaker.Hit 会沿 collider 自身/父链收集全部
                    // IHitResponder。Moss Vine Cluster 堵门藤蔓自带 ReceivedDamageProxy
                    // （实现 IHitResponder）+ PlayMakerTriggerEnter2D，本就是合法受击宿主；
                    // v92 过去只认 Breakable/TinkEffect，把它错误重定向到 5.9 单位外
                    // 无关的 moss_ball_break (12) 苔藓球，导致藤蔓永远收不到命中。
                    // 凡自身/父链已有合法 responder（或 v94/v113/v156 补调目标）一律
                    // 禁止空间重定向，与原版骨钉行为对齐。
                    if (cn == "Breakable" || cn == "TinkEffect" ||
                        cn == "BreakableInfectedVine" || cn == "ChainInteraction" ||
                        hc[i] is IHitResponder)
                    { hasHost = true; break; }
                }
                // 【v105 捕鱼小游戏打不到鱼根治】鱼本身自带 IHitResponder + 受击 FSM，
                // 是完整可命中目标（日志 [PROPdiag] responder + FSM fired 已证实）。
                // v92 的"外层感知盒找真本体"兜底把鱼错误重定向到船上最近的船灯
                // barnacle_lamp_break (TinkEffect) d=0.3~6.0 → 命中落到船灯、鱼不掉落。
                // 这解释了"船外的鱼能打、飞到船上空就打不到"：船上密集船灯触发了重定向。
                // 精确排除 Catching Game Fish，不动布条/铃铛的本体重定向逻辑。
                string tname = target.name != null ? target.name : "";
                bool catchingGameFish = tname.IndexOf("Catching Game Fish", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || tname.IndexOf("Splash Surface", System.StringComparison.OrdinalIgnoreCase) >= 0
                    || tname.IndexOf("Waterfall", System.StringComparison.OrdinalIgnoreCase) >= 0;
                // 【v164】草/树莓等植被采集物一律禁止 v92 空间重定向！
                // 日志铁证 `[PROPredir] green_grass_mid (6) -> moss_ball_break (4) (Breakable) d=3.7`、
                // `green_grass_tri (7) -> moss_stalac (Breakable) d=4.9`：草本身无 Breakable/IHitResponder，
                // 被挪到 3~5 单位外无关苔藓球并打碎，造成「草/果不交互，却破坏了轨迹外目标」。
                // 【v156】命中链含堵门感染藤蔓时同样禁止重定向。
                if (!hasHost && !catchingGameFish && !HasInfectedVine(origTarget) && !IsFoliageOrBerry(origTarget))
                {
                    float bd = float.MaxValue, td = float.MaxValue;
                    var nearBr = FindNearestPropHostByType(target.transform.position, "Breakable", 6f, out bd);
                    var nearTink = FindNearestPropHostByType(target.transform.position, "TinkEffect", 6f, out td);
                    MonoBehaviour pick = null;
                    float pickDist = float.MaxValue;
                    if (nearBr != null && bd <= td) { pick = nearBr; pickDist = bd; }
                    else if (nearTink != null) { pick = nearTink; pickDist = td; }
                    else if (nearBr != null) { pick = nearBr; pickDist = bd; }
                    if (pick != null)
                    {
                        _log?.LogInfo($"[PROPredir] {target.name} -> {pick.gameObject.name} " +
                                      $"({pick.GetType().Name}) d={pickDist:0.0}");
                        target = pick.gameObject;
                    }
                }
            }

            // 【v56 + v100 + v101】法术免疫怪 / 方向性格挡根治：
            // 反编译 HealthManager.Hit() 有两道独立闸门：
            //   ① IsImmuneTo()：immuneToNailAttacks 的怪完全免疫 Nail；
            //   ② !IgnoreBlock && IsBlockingByDirection()：invincible + 方向掩码（或
            //      Spell Vulnerable tag）会把命中走 Invincible()，表现和打牌子一样
            //      "只 tink 不掉血"。
            // v100 漏判点：只对 invincibleFromDirection != 0 才写 IgnoreBlock，但
            // "Spell Vulnerable / immuneToNailAttacks" 敌人常是 invincibleFromDirection=0
            // 的整只无敌，Generic 子弹仍被吞；而且 v100 只把【近战】切成 Spell，
            // X 的投射物仍是 Generic，所以 X 照样打不动。v101 修正：
            //   · 投射物也随 Spell Vulnerable / nail-immune 切成 Spell；
            //   · 对这类"法术可破"目标直接 IgnoreBlock=true，不受 dirMask=0 限制；
            //   · 普通敌人仍保留原版方向性无敌/受击无敌语义，不无脑穿透 Boss 阶段。
            AttackTypes atkType = melee ? AttackTypes.Nail : AttackTypes.Generic;
            bool isNailTag = nailLike;
            bool ignoreBlock = false;
            var tune = TuningConfig.Values;
            if (isEnemy && hm != null)
            {
                bool spellVulnerable = false;
                try { spellVulnerable = target.CompareTag("Spell Vulnerable"); } catch { }
                bool nailImmune = ReadField(hm, "immuneToNailAttacks", false);
                bool invincible = ReadField(hm, "invincible", false);
                int invincibleFromDirection = ReadField(hm, "invincibleFromDirection", 0);
                int spellMode = tune.attackTypeVsNailImmune;
                // 【v102】v101 漏判点的实测证据：
                //   [DMG][v101] target=Bay Jelly Giant (2) inv=True dirMask=0
                //               spellVuln=False nailImmune=False spellMode=0 atk=Nail ignoreBlock=False
                // 这类敌人既没有 Spell Vulnerable 标签，也不是 immuneToNailAttacks，
                // 而是 invincible=True + invincibleFromDirection=0 的「整只无敌」。
                // HealthManager.IsBlockingByDirection 在 dirMask=0 时无条件 return true，
                // 所以 v101 的 spellBypass/dirMask!=0 两个分支全都没命中，X/Zero 都打不动。
                bool fullyInvincible = invincible && invincibleFromDirection == 0;
                bool spellBypass = spellVulnerable || nailImmune || spellMode == 1 || fullyInvincible;
                if (spellBypass && spellMode != 2)
                {
                    atkType = AttackTypes.Spell;
                    isNailTag = false;
                }
                if (tune.ignoreHostDirectionalBlock != 0)
                {
                    // 法术可破目标 + 整只无敌目标：都要绕过 blocked 分支。
                    if ((spellBypass && spellMode != 2) || fullyInvincible) ignoreBlock = true;
                    // 普通敌人：只处理真正的方向性无敌，不碰通用受击无敌帧。
                    else if (invincible && invincibleFromDirection != 0) ignoreBlock = true;
                }
                _log?.LogDebug($"[DMG][v102] target={target.name} inv={invincible} dirMask={invincibleFromDirection} " +
                               $"spellVuln={spellVulnerable} nailImmune={nailImmune} fullInv={fullyInvincible} " +
                               $"spellMode={spellMode} atk={atkType} ignoreBlock={ignoreBlock}");
            }

            // 【v86】器物命中：用带 DamageEnemies 的合法临时源，让 TinkEffect/BreakablePole
            // 等器物的 Hit() 通过 Source 检查（它们第一句就要求 Source 有 DamageEnemies）。
            // 敌人命中仍用 hero（回能/击退语义不变），绝不把临时源用于敌人。
            GameObject hitSource = hero.gameObject;
            if (nailLike)
            {
                // 器物期望的击打方向：让临时源的 DamageEnemies.direction 与本击方向一致，
                // BreakablePoleSimple.GetOverriddenDirection 会读它决定断向。
                // 【v100】火花落点：用真实命中点而非目标根节点中心；补偿值由 TinkFxSourcePosition
                // 抵消 TinkEffect 原生 nail ±2 偏移，补丁再把 collider bounds 计算短路。
                Vector2 sourceAt = hitPoint.HasValue ? hitPoint.Value : (Vector2)target.transform.position;
                EnsurePropSource(TinkFxSourcePosition(sourceAt, direction));
                SetField(_propSourceDe, "direction", direction);
                hitSource = _propSource;
            }

            var inst = new HitInstance
            {
                Source = hitSource,
                IsFirstHit = true,                // 一次挥击对同一目标仅结算一次（_hitThisCut 已去重）
                AttackType = atkType,             // 【v56】智能 Nail→Spell（免疫骨钉的怪）
                DamageDealt = Mathf.Max(1, damage),
                Direction = direction,            // 调用方给：横斩 0/180，下劈 270
                Multiplier = 1f,
                MagnitudeMultiplier = stun,
                IsHeroDamage = true,
                IgnoreInvulnerable = ignoreInvulnerable,
                IsNailTag = isNailTag,
            };
            // 【v100】IgnoreBlock 在 Release 使用的 GameLibs 1.2.0 编译引用里不存在，
            // 但当前实机 Assembly-CSharp 有该字段（反编译 current_HitInstance.cs 已确认）。
            // 用反射按名字写，老版本缺字段时安全忽略，保证 DLL 跨版本可编译/可运行。
            // 【v103 根治】HitInstance 是 struct（值类型）：旧代码 SetField(inst, ...) 把 inst
            // 作为 object 传入会装箱成【副本】，FieldInfo.SetValue 改的是副本，inst 本身纹丝不动，
            // 于是日志里 ignoreBlock=True 只是局部变量假象，真正传给 HitTaker.Hit 的
            // HitInstance.IgnoreBlock 一直是 false → invincible + dirMask=0 的敌人
            // 在 HealthManager.IsBlockingByDirection 恒返回 true，走 Invincible() 只 tink 不掉血，
            // 这就是 v101/v102 反复修 IgnoreBlock 都无效的根因。
            // 正解：先装箱到 object，改完再【拆箱写回】inst。
            if (ignoreBlock)
            {
                object instBox = inst;
                SetField(instBox, "IgnoreBlock", true);
                inst = (HitInstance)instBox;
            }
            // 验证：从最终 inst 反射读回 IgnoreBlock 真值，确认已真正写入（否则日志仍是假象）。
            bool actualIgnoreBlock = ReadField(inst, "IgnoreBlock", false);

            // 【v89 布条/任务板 X 连发无法破坏根治】Breakable.Hit 开头有 0.1s 命中冷却
            // （hitCooldownEndTime），冷却期内直接 return GenericHit（只晃动、hitsLeft 不减）。
            // Zero 三段斩每刀间隔 >0.1s，冷却早已过 → 三次命中打光 hitsLeft → 破坏。
            // X 普通炮弹连发间隔 <0.1s，后续弹全落在冷却窗口 → 只晃动永不破坏。
            // 正解：器物命中前把目标父链上 Breakable 的冷却清掉，让每发都推进 hitsLeft，
            // 与近战"每刀都算"的语义对齐。只清 Breakable（可破坏布条/板/柱子），
            // 不碰铃铛/机关/尖刺等非破坏器物的事件规则，避免 v86 一次性坑。
            if (nailLike)
            {
                try
                {
                    var cdField = typeof(Breakable).GetField("hitCooldownEndTime",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (cdField == null) { /* 字段缺失则跳过 */ }
                    else
                    {
                        // 【v91 根因】布条本体 Breakable 与命中盒（Attack Force 外盒）可能是兄弟关系，
                        // 不在父链上 → 旧实现 GetComponentsInParent<Breakable> 找不到 → 冷却没清 →
                        // X 连发(<0.1s)全落在 Breakable.Hit 的 0.1s 冷却窗口只晃动；Zero 斩间隔>0.1s
                        // 自然过冷却故能破坏（v90 只修了 TinkEffect 兄弟兜底，漏了 Breakable 这块）。
                        // 正解：父链 → 兄弟子树(3.5f 距离上限) → 自身子链，三层都找 Breakable 清冷却。
                        var brs = target.GetComponentsInParent<Breakable>(true);
                        bool any = brs != null && brs.Length > 0;
                        if (brs != null)
                            for (int bi = 0; bi < brs.Length; bi++)
                                if (!brs[bi].IsBroken) cdField.SetValue(brs[bi], 0d);

                        if (!any)
                        {
                            var parent = target.transform.parent;
                            if (parent != null)
                            {
                                var sibs = parent.GetComponentsInChildren<Breakable>(true);
                                for (int bi = 0; bi < sibs.Length; bi++)
                                {
                                    var b = sibs[bi];
                                    if (b == null || b.IsBroken) continue;
                                    if (Vector3.Distance(b.transform.position, target.transform.position) > 3.5f) continue;
                                    cdField.SetValue(b, 0d);
                                }
                            }
                            var kids = target.GetComponentsInChildren<Breakable>(true);
                            for (int bi = 0; bi < kids.Length; bi++)
                                if (kids[bi] != null && !kids[bi].IsBroken) cdField.SetValue(kids[bi], 0d);
                        }
                    }
                }
                catch { }
            }

            // 【v157】诊断：命中链含藤蔓/布条/链器物时打印宿主真实类型，区分哪些能被
            // IHitResponder 直接打中、哪些只靠 OnTriggerEnter2D（需 v156 补调）。
            if (nailLike) DumpVineHitDiag(origTarget, target);

            HitTaker.Hit(target, inst);

            // 【v94 建立 / v113 扩展 链式器物破坏】反编译 ChainAttackForce/ChainInteraction/HitTaker：
            // break_drape_* 布条靠外层 ChainAttackForce(HitRecurseUpwards=false) 挡住上行，
            // 父节点 ChainInteraction.Hit 收不到命中 → 只晃；正解是主动补调。
            // v113 实测沼泽下落藤条 wide/double 是 ChainInteraction 本体、无外层 ChainAttackForce，
            // v94 的"必须有 ChainAttackForce"前提不满足(日志 CHAINdiag=0) → 放宽为直接认
            // 父链 ChainInteraction。详见 TryChainBreak。
            if (nailLike) TryChainBreak(target, direction, damage, stun, atkType, ignoreInvulnerable);

            // 【v156】堵门感染藤蔓 BreakableInfectedVine：X 子弹 / Zero 光剑无真实攻击 collider，
            // 无法触发其 OnTriggerEnter2D("Nail Attack"/"Hero Spell")，按原版效果主动补调。
            if (nailLike) TryBreakInfectedVine(origTarget);

            // 【v58 能量系统】命中敌人回能：只对有 HealthManager 的真敌人，且该攻击未被标记为 noEnergy。
            // 普通攻击 +5（终甲下 +1，等离子球除外）；特殊/千兆/盾等攻击由调用方传 noEnergy=true 排除。
            if (isEnemy && !noEnergy)
            {
                EnergySystem.OnHitEnemy(0);
            }

            // 【2026-12-05 公告栏打击反馈】命中链上有 TinkEffect（公告栏/硬物）时，
            // 按原版 TinkEffect.TryDoTinkReactionNoDamager 补发 TINK <DIR> 到它的
            // Hit Animate FSM；只发给监听该事件的 FSM，不打 HIT/DAMAGE，不打开面板。
            if (nailLike) TryTinkHit(target, direction);

            // 【v164】植被/果实补调必须传 origTarget：即使 future 有其他重定向，也绝不把
            // 采集交互作用到错误对象上（v163 的 target 正是被 v92 挪走的 moss_ball_break）。
            if (nailLike) SimulateFoliageBerryTouch(origTarget);

            // 【2026-12-05 第九轮·铃铛/尖刺只能交互一次根治】
            // 反编译 Assembly-CSharp.dll 证据：
            //   · DamageEnemies.DoDamage 只在 flag2（有 HealthManager）分支
            //     FSMUtility.SendEventToGameObject(target, "TAKE DAMAGE")；
            //   · HeroDownAttack.ContinueBounceTrigger 打尖刺时走
            //     DamageHero.SetCooldown(0.5f)，不发 FSM 事件；
            //   · 原生没有任何"给所有 FSM 群发 HIT/DAMAGE"的路径。
            // 旧实现无差别给所有 nail-like 目标的全部 FSM 补发 HIT/DAMAGE，会把铃铛/
            // 机关/尖刺父链上的 FSM 推到一次性状态 → 用户实测"只能交互一次，再下劈
            // 没反应"。正解：只保留 TAKE DAMAGE（尖刺跳过），HIT/DAMAGE 仅限茧。
            bool isSpike = false;
            bool cocoonFound = false;
            {
                var comps = target.GetComponentsInParent<MonoBehaviour>(true);
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (c == null) continue;
                    string cn = c.GetType().Name;
                    if (cn == "DamageHero") isSpike = true;
                    if (cn == "SilkGrubCocoon" || cn == "HealthCocoon" ||
                        cn.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        cocoonFound = true;
                }
            }

            // 铃铛/琴弦/长椅等 FSM-only 器物靠 TAKE DAMAGE 驱动；敌人已由
            // HitTaker.Hit → HealthManager 扣血；尖刺完全不发 FSM 事件。
            if (nailLike && !isSpike)
            {
                try
                {
                    var fsms = AllFsms(target);
                    for (int i = 0; i < fsms.Count; i++)
                        fsms[i].SendEvent("TAKE DAMAGE");

                    // 【2026-12-05 跳蚤耍耍不交互】日志实证：Zero 剑命中
                    // `wide` / `double`（跳蚤游戏靶子）后 responder+FSM 都发了，
                    // 但靶子毫无反应。它们是游戏专用物件，FSM 监听的是
                    // `HIT`/`DAMAGE` 而非通用的 `TAKE DAMAGE`（铃铛/拉杆那套）。
                    // 只对这类对象精确补发，绝不群发给其它器物（群发会让铃铛/
                    // 机关/尖刺被推到一次性状态，之前已踩过坑）。
                    if (IsFleaGameTarget(target))
                    {
                        for (int i = 0; i < fsms.Count; i++)
                        {
                            fsms[i].SendEvent("HIT");
                            fsms[i].SendEvent("DAMAGE");
                        }
                        var comps = target.GetComponentsInParent<MonoBehaviour>(true);
                        string names = "";
                        for (int c = 0; c < comps.Length; c++)
                            if (comps[c] != null) names += comps[c].GetType().Name + ",";
                        _log?.LogInfo($"[FLEAdiag] flea game target {target.name}: " +
                                      $"TAKE DAMAGE + HIT/DAMAGE sent; comps=[{names}]");
                    }
                }
                catch (System.Exception e)
                {
                    _log?.LogDebug($"FSM 'TAKE DAMAGE' to {target.name} failed: {e.Message}");
                }
            }

            // 尖刺：按 HeroDownAttack.ContinueBounceTrigger 补 0.5s 冷却，避免弹起瞬间
            // 被同一尖刺反伤；冷却只影响宿主 DamageHero.CanCauseDamage，不影响再次下劈。
            if (nailLike && isSpike)
            {
                try
                {
                    var comps = target.GetComponentsInParent<MonoBehaviour>(true);
                    for (int i = 0; i < comps.Length; i++)
                    {
                        var c = comps[i];
                        if (c == null || c.GetType().Name != "DamageHero") continue;
                        var mi = c.GetType().GetMethod("SetCooldown",
                            System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                            null, new[] { typeof(float) }, null);
                        mi?.Invoke(c, new object[] { 0.5f });
                    }
                }
                catch (System.Exception e)
                {
                    _log?.LogDebug($"DamageHero.SetCooldown failed: {e.Message}");
                }
            }

            // 【2026-12-05 十轮·X 无法打阵亡留下的茧】宿主茧有两类原生入口：
            //   HealthCocoon.Hit(ref HitInstance,...) = IHitResponder，已被 HitTaker.Hit 覆盖；
            //   SilkGrubCocoon.WasHit() = 无参 public，不走 IHitResponder/FSM。
            // 只有确认目标是茧时才补 WasHit() + HIT/DAMAGE，绝不再对普通器物群发。
            if (nailLike && cocoonFound)
            {
                try
                {
                    var comps = target.GetComponentsInParent<MonoBehaviour>(true);
                    for (int i = 0; i < comps.Length; i++)
                    {
                        var c = comps[i];
                        if (c == null) continue;
                        string cn = c.GetType().Name;
                        if (cn != "SilkGrubCocoon" && cn != "HealthCocoon" && cn.IndexOf("Cocoon", System.StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        var mi = c.GetType().GetMethod("WasHit",
                            System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                            null, System.Type.EmptyTypes, null);
                        if (mi != null) mi.Invoke(c, null);
                    }
                }
                catch (System.Exception e)
                {
                    _log?.LogDebug($"Cocoon WasHit failed: {e.Message}");
                }
                try
                {
                    var fsms = AllFsms(target);
                    for (int i = 0; i < fsms.Count; i++)
                    {
                        fsms[i].SendEvent("HIT");
                        fsms[i].SendEvent("DAMAGE");
                    }
                }
                catch { }
            }

            _log?.LogDebug($"Hit: target={target.name} dmg={damage} melee={melee} dir={direction} " +
                           $"nailLike={nailLike} atk={atkType} ignoreBlock={ignoreBlock} actualIB={actualIgnoreBlock} " +
                           $"spike={isSpike} cocoon={cocoonFound}");
            if (nailLike)
                _log?.LogInfo($"[PROPdiag] hit prop={target.name} IsNailTag=1 first=1 dir={direction:0} -> responder + FSM fired");
            return true;
        }
        catch (Exception e)
        {
            // 【2026-12-22】打印堆栈前几帧，定位丝母 Spike Collider 的 NRE 精确来源
            string trace = e.StackTrace ?? "";
            string shortTrace = trace.Length > 700 ? trace.Substring(0, 700) : trace;
            _log?.LogWarning($"DamageService.Hit failed: {e.Message} target={target?.name}\n{shortTrace}");
            return false;
        }
        finally
        {
            SuppressPropRecoil = false;
        }
    }

    /// <summary>
    /// 【v125】属性升龙 DoT 的单 tick 扣血（燧石灼烧 / 伏特丝电击的持续伤害）。
    /// 与 Hit() 的区别：DoT tick 必须"无声无击退"——不触发 FSM/器物交互/回能/击退，
    /// 且 IgnoreInvulnerable=true 防止被受击无敌帧吞掉，MagnitudeMultiplier=0 不击退。
    /// 只用两代都有的通用接口（HitTaker.Hit + HitInstance + HealthManager），
    /// 不碰丝之歌特有的 PoisonDamageTicks/ZapDamageTicks/NailImbuement 字段，
    /// 因此移植到空洞骑士（同样有 HealthManager/HitTaker）可直接复用。
    /// </summary>
    /// <param name="target">带 HealthManager 的敌人</param>
    /// <param name="tickDamage">本 tick 伤害</param>
    /// <param name="direction">击退方向（DoT 用 0，无实际击退）</param>
    /// <returns>是否成功落地</returns>
    public static bool DotTick(GameObject target, int tickDamage, float direction = 0f)
    {
        if (target == null || tickDamage <= 0) return false;
        var hero = HeroController.instance;
        if (hero == null) return false;
        var hm = target.GetComponent<HealthManager>();
        if (hm == null) return false;   // DoT 只打真敌人，绝不碰器物/机关
        try
        {
            // 清受击无敌（与 Hit 一致），确保每个 tick 都结算。
            var evField = typeof(HealthManager).GetField("evasionByHitRemaining",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            evField?.SetValue(hm, 0f);

            var inst = new HitInstance
            {
                Source = hero.gameObject,
                IsFirstHit = true,
                AttackType = AttackTypes.Spell,   // DoT 按法术口径，避开 nail-immune 怪的骨钉免疫
                DamageDealt = Mathf.Max(1, tickDamage),
                Direction = direction,
                Multiplier = 1f,
                MagnitudeMultiplier = 0f,         // 无击退/无硬直
                IsHeroDamage = true,
                IgnoreInvulnerable = true,        // 不被受击无敌吞 tick
                IsNailTag = false,
            };
            // 整只无敌 / 法术可破目标：IgnoreBlock 装箱写回（v103 铁证，struct 必须拆箱写回）。
            bool spellVulnerable = false;
            try { spellVulnerable = target.CompareTag("Spell Vulnerable"); } catch { }
            bool nailImmune = ReadField(hm, "immuneToNailAttacks", false);
            bool invincible = ReadField(hm, "invincible", false);
            int dirMask = ReadField(hm, "invincibleFromDirection", 0);
            bool fullyInvincible = invincible && dirMask == 0;
            if (spellVulnerable || nailImmune || fullyInvincible)
            {
                object box = inst;
                SetField(box, "IgnoreBlock", true);
                inst = (HitInstance)box;
            }
            HitTaker.Hit(target, inst);
            return true;
        }
        catch (System.Exception e)
        {
            _log?.LogDebug($"[DOT] tick failed on {target.name}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// 【v125】按织针等级返回火升龙灼烧每 tick 伤害（燧石板 1/2/3/3/4）。
    /// nailDamage 5/9/13/17/21 → 1/2/3/3/4；与织针升级等级挂钩，不受制作匣影响。
    /// </summary>
    public static int FireDotTickDamageByNail()
    {
        int nail = ReadNailDamage();
        if (nail >= 21) return 4;
        if (nail >= 13) return 3;
        if (nail >= 9) return 2;
        return 1;
    }

    /// <summary>
    /// 【v71】换终极甲外放特效专用：对当前主相机视口内的全部存活敌人造成固定伤害。
    /// 与 NovaStrike 的近战判定不同，这里是无差别全屏 AoE（换甲演出），只打真敌人
    /// （有 HealthManager 且 !isDead），排除玩家自身；不回能（noEnergy=true），
    /// 击退方向按目标相对人偶中心左右决定。伤害值走 tuning.ultimateEntryBurstDamage。
    /// 返回实际命中敌人数，供日志/诊断。
    /// </summary>
    public static int HitAllOnScreen(int damage)
    {
        if (damage <= 0) return 0;
        var hero = HeroController.instance;
        if (hero == null) return 0;
        int hits = 0;
        try
        {
            var hms = UnityEngine.Object.FindObjectsOfType<HealthManager>();
            if (hms == null) return 0;
            // 屏幕判定：优先用主相机视口，失败则退化为"全场所有敌人"（保证受伤不落空）。
            Camera cam = Camera.main;
            if (cam == null) cam = Camera.current;
            if (cam == null) cam = UnityEngine.Object.FindFirstObjectByType<Camera>();
            Vector2 center = Vector2.zero;
            var hv = HeroVisualController.Instance;
            if (hv != null) center = hv.DollCenterWorld;

            for (int i = 0; i < hms.Length; i++)
            {
                var hm = hms[i];
                if (hm == null || hm.isDead) continue;
                var go = hm.gameObject;
                if (go == null || go == hero.gameObject) continue;
                if (go.GetComponentInParent<HeroController>() != null) continue;

                Vector3 pos = hm.transform.position;
                if (cam != null)
                {
                    Vector3 vp = cam.WorldToViewportPoint(pos);
                    // z>0 必须在相机前方；x/y 带一点余量覆盖边缘刚露头的敌人。
                    if (vp.z <= 0f || vp.x < -0.05f || vp.x > 1.05f
                        || vp.y < -0.05f || vp.y > 1.05f) continue;
                }
                float dir = pos.x >= center.x ? 0f : 180f;
                if (Hit(go, damage, dir, melee: false, noEnergy: true)) hits++;
            }
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"HitAllOnScreen failed: {e.Message}");
        }
        return hits;
    }

    /// <summary>跳蚤耍耍游戏靶子：对象名 wide/double，或父链有 Flea/Jubilee 组件。</summary>
    private static bool IsFleaGameTarget(GameObject target)
    {
        if (target == null) return false;
        string n = target.name ?? "";
        if (n == "wide" || n == "double" ||
            n.IndexOf("Flea", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            n.IndexOf("Jubilee", System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
        var comps = target.GetComponentsInParent<MonoBehaviour>(true);
        for (int i = 0; i < comps.Length; i++)
        {
            if (comps[i] == null) continue;
            string cn = comps[i].GetType().Name;
            if (cn.IndexOf("Flea", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                cn.IndexOf("Jubilee", System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    /// <summary>
    /// 【2026-12-05 公告栏打击反馈根治】
    /// 证据：日志 [BOARDdiag] 打出公告栏 Quest Board Pivot 挂 TinkEffect +
    /// PlayMakerFSM「Hit Animate」，事件只有 HIT_*/TINK_*；反编译 Assembly-CSharp.dll
    /// 全局搜索确认 HIT_LEFT/RIGHT/UP/DOWN 在整个程序集里没有任何发送方（是 FSM 内部
    /// 占位事件），真正由 C# 发出的是 TinkEffect.TryDoTinkReactionNoDamager 的
    /// TINK LEFT/RIGHT/UP/DOWN。所以命中硬物（有 TinkEffect）时按原版语义补发
    /// TINK &lt;DIR&gt;，只发给真正监听该事件的 FSM —— 不打开面板、不发 HIT/DAMAGE、
    /// 不碰铃铛/机关/尖刺的事件规则。
    /// 方向映射（反编译 IL_043F..071B）：RecoilLeft→TINK RIGHT、RecoilRight→TINK LEFT、
    /// RecoilDown→TINK UP、RecoilUp→TINK DOWN。我们的 direction 是击退方向角度
    /// （0=右 90=上 180=左 270=下），击退向左即攻击来自右侧 → TINK RIGHT。
    /// </summary>
    /// <summary>
    /// 【v92】命中外层感知盒（Attack Force/active）而本体（TinkEffect/Breakable）
    /// 不在父链时的通用兜底：以命中点为中心，扫描半径内所有 Collider2D，沿各自
    /// 父链找指定类型组件，取空间最近的一个。避开 v90/v91 兄弟子树层级假设失效
    /// 的坑。返回的组件所属对象即为真正的器物本体。
    /// </summary>
    /// <summary>【v92】供 BusterProjectiles/MeleeCombat 在命中外层感知盒时定位真正器物本体。</summary>
    public static GameObject FindNearestPropBody(Vector3 point, float radius = 6f)
    {
        float d1, d2;
        var br = FindNearestPropHostByType(point, "Breakable", radius, out d1);
        var tk = FindNearestPropHostByType(point, "TinkEffect", radius, out d2);
        if (br != null && (tk == null || d1 <= d2)) return br.gameObject;
        if (tk != null) return tk.gameObject;
        return null;
    }

    private static MonoBehaviour FindNearestPropHostByType(Vector3 point, string typeName,
        float radius, out float bestDist)
    {
        bestDist = float.MaxValue;
        MonoBehaviour best = null;
        try
        {
            // 物理范围查询：只返回命中点半径内的碰撞体，避免全场景 O(n) 扫描开销。
            var cols = Physics2D.OverlapCircleAll(point, radius);
            for (int i = 0; i < cols.Length; i++)
            {
                var col = cols[i];
                if (col == null || !col.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(col.transform.position, point);
                if (d > radius || d >= bestDist) continue;
                var comps = col.GetComponentsInParent<MonoBehaviour>(true);
                for (int j = 0; j < comps.Length; j++)
                {
                    if (comps[j] == null || comps[j].GetType().Name != typeName) continue;
                    best = comps[j];
                    bestDist = d;
                    break;
                }
            }
        }
        catch (Exception e)
        {
            _log?.LogDebug($"FindNearestPropHostByType({typeName}) failed: {e.Message}");
        }
        return best;
    }

    private static float _propTreeDiagNext;
    /// <summary>【v92】命中器物时节流打印命中点附近的器物层级，供一次性定位本体结构。</summary>
    private static void DumpPropTreeNear(GameObject target)
    {
        if (target == null) return;
        float now = Time.unscaledTime;
        if (now < _propTreeDiagNext) return;
        _propTreeDiagNext = now + 3f;
        try
        {
            var sb = new System.Text.StringBuilder();
            // 【v93 关键诊断】先打印命中目标自身完整父链：每层 GameObject 名 +
            // 该层所有组件类型名，重点标出 IHitResponder 具体实现（判定"晃动不破坏"
            // 元凶——若 responder 不是 Breakable，hitsLeft 永不减）。
            sb.Append($"[PROPtree] hit={target.name} pos={target.transform.position} SELFchain:");
            var chainComps = target.GetComponentsInParent<MonoBehaviour>(true);
            string lastGo = "";
            for (int j = 0; j < chainComps.Length; j++)
            {
                var m = chainComps[j];
                if (m == null) continue;
                string go = m.gameObject != null ? m.gameObject.name : "?";
                string tn = m.GetType().Name;
                bool responder = m is IHitResponder;
                if (go != lastGo) { sb.Append($" <{go}>"); lastGo = go; }
                sb.Append(responder ? $" [{tn}:RESPONDER]" : $" {tn}");
            }
            // 再打印命中点附近 collider（带器物/FSM 标签的）
            sb.Append(" nearby:");
            var cols = Physics2D.OverlapCircleAll(target.transform.position, 6f);
            for (int i = 0; i < cols.Length; i++)
            {
                var col = cols[i];
                if (col == null) continue;
                float d = Vector3.Distance(col.transform.position, target.transform.position);
                if (d > 6f) continue;
                var comps = col.GetComponentsInParent<MonoBehaviour>(true);
                string tags = "";
                for (int j = 0; j < comps.Length; j++)
                {
                    if (comps[j] == null) continue;
                    string cn = comps[j].GetType().Name;
                    if (cn == "TinkEffect" || cn == "Breakable" || cn == "PlayMakerFSM" ||
                        comps[j] is IHitResponder)
                        tags += " " + cn + (comps[j] is IHitResponder ? ":RESP" : "") + "(" + comps[j].gameObject.name + ")";
                }
                if (tags.Length > 0)
                    sb.Append($" [{col.name}@{d:0.0}{tags}]");
            }
            _log?.LogWarning(sb.ToString());
        }
        catch { }
    }

    /// <summary>【v156】命中目标自身/父链/子链/兄弟子树中是否有堵门感染藤蔓 BreakableInfectedVine。</summary>
    private static MonoBehaviour FindInfectedVine(GameObject target)
    {
        if (target == null) return null;
        try
        {
            var t = System.Type.GetType("BreakableInfectedVine, Assembly-CSharp");
            if (t == null) return null;
            var comps = target.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
                if (comps[i] != null && t.IsInstanceOfType(comps[i])) return comps[i];
            var kids = target.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < kids.Length; i++)
                if (kids[i] != null && t.IsInstanceOfType(kids[i])) return kids[i];
            var parent = target.transform.parent;
            if (parent != null)
            {
                var sibs = parent.GetComponentsInChildren<MonoBehaviour>(true);
                Vector3 pos = target.transform.position;
                for (int i = 0; i < sibs.Length; i++)
                    if (sibs[i] != null && t.IsInstanceOfType(sibs[i]) &&
                        Vector3.Distance(sibs[i].transform.position, pos) <= 3.5f)
                        return sibs[i];
            }
        }
        catch { }
        return null;
    }

    private static bool HasInfectedVine(GameObject target) => FindInfectedVine(target) != null;

    private static float _lastVineDiagAt = -10f;
    private static string _lastVineDiagKey = "";

    /// <summary>【v157】节流打印藤蔓/布条/链器物命中的宿主真实类型（只读，不改行为）。</summary>
    private static void DumpVineHitDiag(GameObject origTarget, GameObject finalTarget)
    {
        if (origTarget == null) return;
        try
        {
            string oname = origTarget.name ?? "";
            var comps = origTarget.GetComponentsInParent<MonoBehaviour>(true);
            string types = "";
            bool interesting = oname.IndexOf("vine", StringComparison.OrdinalIgnoreCase) >= 0
                || oname.IndexOf("drape", StringComparison.OrdinalIgnoreCase) >= 0
                || oname.IndexOf("infected", StringComparison.OrdinalIgnoreCase) >= 0
                || oname.IndexOf("pustule", StringComparison.OrdinalIgnoreCase) >= 0;
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                string cn = c.GetType().Name;
                if (cn == "ReceivedDamageProxy")
                {
                    var hf = c.GetType().GetField("handlers",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var hs = hf?.GetValue(c) as System.Collections.ICollection;
                    types += cn + "(handlers=" + (hs != null ? hs.Count : -1) + "),";
                }
                else types += cn + ",";
                if (cn.IndexOf("Vine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cn.IndexOf("Drape", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cn.IndexOf("Chain", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cn.IndexOf("Infect", StringComparison.OrdinalIgnoreCase) >= 0)
                    interesting = true;
            }
            if (!interesting) return;
            string key = oname + "|" + types;
            if (Time.realtimeSinceStartup - _lastVineDiagAt < 0.75f && key == _lastVineDiagKey) return;
            _lastVineDiagAt = Time.realtimeSinceStartup;
            _lastVineDiagKey = key;
            _log?.LogInfo($"[VINEdiag] hit orig={oname} final={finalTarget?.name} " +
                          $"redirected={origTarget != finalTarget} infectedVine={HasInfectedVine(origTarget)} " +
                          $"comps=[{types}]");
        }
        catch { }
    }

    /// <summary>
    /// 【v159】判定对象是否为「场景植被/梅果采集物」而非实体墙。
    /// 日志铁证 X 子弹 `[BULLETdiag] terrain kill col=moss_berry_fruit`：
    /// 它的 collider 非 trigger、无 IHitResponder/HealthManager/受击 FSM，
    /// 被 IsSolidTerrain 判成实心墙，子弹在进命中链前就被吞掉。
    /// 这类对象名字含 berry/fruit/grass/clump/vine/plant/moss_ 且带 SpriteRenderer
    /// 或 PlayMakerFSM 或 MossClump/IBreakerBreakable 等可交互组件；
    /// 名字含 Terrain/Roof/Ground/Wall/Cliff/Rock/Platform/Floor 的真地形一律排除。
    /// </summary>
    internal static bool IsFoliageOrBerry(GameObject go)
    {
        if (go == null) return false;
        try
        {
            // 【v164 增补】先看自身/下层是否已具备植被特征，再向上遍历：
            // 旧版沿父链逐级先判地形名，若草/果挂在名字含 Terrain/Ground/Wall 的父节点下，
            // 会在到达草自身之前就 return false → 既漏拦 v92 重定向也漏交互。
            for (GameObject cur = go; cur != null;
                 cur = cur.transform.parent != null ? cur.transform.parent.gameObject : null)
            {
                string n = cur.name ?? "";
                bool vegName =
                    n.IndexOf("berry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("fruit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("clump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("vine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("plant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("flower", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("leaf", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("moss_", StringComparison.OrdinalIgnoreCase) >= 0;
                if (vegName)
                {
                    var cps = cur.GetComponents<MonoBehaviour>();
                    for (int i = 0; i < cps.Length; i++)
                    {
                        var c = cps[i];
                        if (c == null) continue;
                        string tn = c.GetType().Name;
                        if (c is PlayMakerFSM || c is SpriteRenderer || c is IHitResponder ||
                            c is IBreakerBreakable || tn == "MossClump" || tn == "Grass" ||
                            tn == "GrassCut" || tn == "GrassBehaviour")
                            return true;
                    }
                }
                if (n.IndexOf("Terrain", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Roof", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Ground", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Cliff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Wall", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 【v166】X 子弹命中"软植被/采集物"（草、树莓、苔藓丛、花等）后应照常触发割草/采集，
    /// 但子弹本身不能消失（要像原版打水花一样穿过去继续飞）。
    /// 有 Breakable / TinkEffect / IHitResponder 的硬物（苔藓球、钟乳石等）不算软植被，
    /// 仍按原规则消耗子弹并推进破坏计数。
    /// </summary>
    internal static bool IsSoftVegetation(GameObject go)
    {
        if (!IsFoliageOrBerry(go)) return false;
        try
        {
            var all = go.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                if (c == null) continue;
                if (c is Breakable || c is IHitResponder || c.GetType().Name == "TinkEffect")
                    return false;
            }
        }
        catch { }
        return true;
    }

    private static readonly Dictionary<int, float> _foliageTouchedAt = new Dictionary<int, float>();
    private static readonly HashSet<string> _foliageEventsDumped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 【v165】已割掉的草残留碰撞盒判定。原生 GrassCut.Cut() 最后 Destroy(this)，但会把
    /// enableColliders 重新 enabled，草根 GrassBehaviour 仍在 → collider 永久留在场景里。
    /// 大黄蜂靠物理 OnTriggerEnter2D 触发，组件已销毁自然无反应；X 子弹/Zero 光剑是
    /// OverlapBox 主动扫描，仍会撞上这个看不见的残留盒并被吞掉（日志铁证：割草后
    /// 连续 `[BULLETdiag] hit col=green_grass_mid` + `comps=[GrassBehaviour,]` 共 80 次
    /// `Buster removed: cause=target:green_grass_mid`）→ 表现为"子弹打到空气中消失"。
    /// 判定：向上找到 GrassBehaviour 后，若整棵草（含子物体）已无任何 GrassCut 组件，
    /// 即为割后残留 → 子弹/光剑直接跳过、不消耗。
    /// </summary>
    internal static bool IsCutGrassRemainder(GameObject go)
    {
        if (go == null) return false;
        try
        {
            GameObject grassRoot = null;
            for (Transform t = go.transform; t != null; t = t.parent)
            {
                var ms = t.GetComponents<MonoBehaviour>();
                for (int i = 0; i < ms.Length; i++)
                {
                    var c = ms[i];
                    if (c != null && c.GetType().Name == "GrassBehaviour")
                    { grassRoot = t.gameObject; break; }
                }
                if (grassRoot != null) break;
            }
            if (grassRoot == null) return false;
            // 只要还残留任意未触发的 GrassCut（包括 callOnChildren 的子草），就不是割后状态。
            var all = grassRoot.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && all[i].GetType().Name == "GrassCut") return false;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 【v164 收窄根治】模拟大黄蜂原生攻击触碰草/树莓等采集物（仅命中目标自身，绝不碰父链/邻近对象）。
    /// v163 实际日志暴露两类问题：
    ///   1. v92 空间重定向把草的命中挪到 3.7~5.1 单位外 Breakable（`[PROPredir]` 铁证），
    ///      导致草/果不交互却打碎远处苔藓球 → v164 已在 Hit 内禁止植被重定向并传 origTarget。
    ///   2. GetComponentsInParent 反射调用整条父链 OnTriggerEnter2D + 过宽 FSM 事件关键词
    ///      （HIT/DAMAGE/BREAK/TRIGGER）会误触发同簇/父容器破坏器。
    /// 现只处理 target 自身组件：GrassCut→BreakSelf()；MossClump / PlayMakerUnity2DProxy
    /// →传 layer9 玩家本体 collider 调 OnTriggerEnter2D；自身 FSM 仅发采集/触碰类事件。
    /// </summary>
    internal static void SimulateFoliageBerryTouch(GameObject target)
    {
        if (!IsFoliageOrBerry(target)) return;
        try
        {
            int tid = target.GetInstanceID();
            float now = Time.realtimeSinceStartup;
            if (_foliageTouchedAt.TryGetValue(tid, out float last) && now - last < 0.25f) return;
            _foliageTouchedAt[tid] = now;

            Collider2D playerCol = null;
            var hero = HeroController.instance;
            if (hero != null)
            {
                var all = hero.GetComponentsInChildren<Collider2D>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    var c = all[i];
                    if (c != null && c.gameObject.layer == 9 &&
                        c.gameObject.GetComponent<HeroController>() != null) { playerCol = c; break; }
                }
                if (playerCol == null)
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] != null && all[i].gameObject.layer == 9) { playerCol = all[i]; break; }
            }

            string compsStr = "", fired = "";
            bool proxyForwarded = false;
            // 只扫命中目标自身组件，不遍历父链（防误触发父容器/同簇其他对象）。
            var comps = target.GetComponents<MonoBehaviour>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                var t = c.GetType();
                string tn = t.Name;
                compsStr += tn + ",";

                if (tn == "GrassCut")
                {
                    // 原生 ShouldCut 要求真攻击 collider；BreakSelf()=DoCut(null)，内部已调 CutReact
                    try
                    {
                        var bs = t.GetMethod("BreakSelf", BindingFlags.Public | BindingFlags.Instance);
                        if (bs != null) { bs.Invoke(c, null); fired += "GrassCut.BreakSelf,"; }
                    }
                    catch { }
                }
                else if (tn == "MossClump" || tn == "PlayMakerUnity2DProxy")
                {
                    if (playerCol == null) continue;
                    var mi = t.GetMethod("OnTriggerEnter2D",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, new[] { typeof(Collider2D) }, null);
                    if (mi != null && mi.DeclaringType != typeof(MonoBehaviour))
                    {
                        try
                        {
                            mi.Invoke(c, new object[] { playerCol });
                            fired += tn + ".OnTrigger,";
                            if (tn == "PlayMakerUnity2DProxy") proxyForwarded = true;
                        }
                        catch { }
                    }
                }
            }

            // 只对命中对象自身 FSM 发事件，关键词限采集/触碰，去掉 HIT/DAMAGE/BREAK/TRIGGER 等宽泛词。
            string[] keys = { "COLLECT", "PICKUP", "INTERACT", "CONTACT", "TOUCH",
                              "SHAKE", "GRAB", "ONTRIGGERENTER" };
            var allFsmEvents = new List<string>();
            var fsms = target.GetComponents<PlayMakerFSM>();
            for (int i = 0; i < fsms.Length; i++)
            {
                var eventsProp = fsms[i].Fsm?.GetType().GetProperty("Events");
                var list = eventsProp != null ? eventsProp.GetValue(fsms[i].Fsm, null) as System.Collections.IEnumerable : null;
                if (list == null) continue;
                var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in list)
                {
                    if (e == null) continue;
                    string en = null;
                    try { en = e.GetType().GetProperty("Name")?.GetValue(e, null) as string; } catch { }
                    if (string.IsNullOrEmpty(en)) en = e.ToString();
                    if (string.IsNullOrEmpty(en)) continue;
                    exists.Add(en);
                    if (!allFsmEvents.Contains(en)) allFsmEvents.Add(en);
                }
                foreach (string en in exists)
                {
                    if (proxyForwarded && en.Equals("OnTriggerEnter2D", StringComparison.OrdinalIgnoreCase)) continue;
                    bool match = false;
                    for (int k = 0; k < keys.Length; k++)
                        if (en.IndexOf(keys[k], StringComparison.OrdinalIgnoreCase) >= 0) { match = true; break; }
                    if (!match) continue;
                    try { fsms[i].SendEvent(en); fired += en + ","; } catch { }
                }
            }
            if (fired.Length == 0 && _foliageEventsDumped.Add(target.name ?? ""))
                _log?.LogInfo($"[FOLIAGEdiag] no-action {target.name} fsmEvents=[{string.Join("|", allFsmEvents.ToArray())}]");
            _log?.LogInfo($"[FOLIAGEdiag] touch {target.name} playerCol={(playerCol != null ? playerCol.name + ":L" + playerCol.gameObject.layer : "null")} " +
                          $"events=[{fired}] comps=[{compsStr}]");
        }
        catch (Exception e)
        {
            _log?.LogDebug($"SimulateFoliageBerryTouch failed on {target.name}: {e.Message}");
        }
    }

    /// <summary>
    /// 【v156】堵住门的感染藤蔓 BreakableInfectedVine 破坏补调。
    /// 反编译 Assembly-CSharp.decompiled.cs:173422：该类不实现 IHitResponder，完全靠
    /// OnTriggerEnter2D 判断 collision.tag == "Nail Attack" / "Hero Spell" 或
    /// ("HeroBox" && cState.superDashing) 才执行破坏；X 子弹是纯 C# OverlapBox、
    /// Zero 光剑是 OverlapBoxAll，都没有真实攻击 Collider2D，因此永远不会触发
    /// OnTriggerEnter2D（大黄蜂原生骨钉才会）。这里按原版 OnTriggerEnter2D 完全等价的
    /// 效果直接驱动：隐藏全部 blobs + 溅血、激活 effects、随机音高播音效、震动、置 activated。
    /// </summary>
    private static void TryBreakInfectedVine(GameObject target)
    {
        var vine = FindInfectedVine(target);
        if (vine == null) return;
        try
        {
            // 与 BreakableInfectedVine.Start() 一致：z 远离游戏平面的背景装饰不响应
            if (Mathf.Abs(vine.transform.position.z - 0.004f) > 1f) return;
            if (ReadField(vine, "activated", false)) return;
            SetField(vine, "activated", true);

            var vt = vine.GetType();
            var blobs = vt.GetField("blobs")?.GetValue(vine) as GameObject[];
            var effects = vt.GetField("effects")?.GetValue(vine) as GameObject[];
            float pitchMin = ReadField(vine, "audioPitchMin", 0.8f);
            float pitchMax = ReadField(vine, "audioPitchMax", 1.1f);
            var source = ReadField(vine, "source", (AudioSource)null);
            var vibration = vt.GetField("vibration",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(vine);
            var spawnSpatters = vt.GetMethod("SpawnSpatters",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (blobs != null)
            {
                for (int i = 0; i < blobs.Length; i++)
                {
                    var b = blobs[i];
                    if (b == null) continue;
                    Vector3 bp = b.transform.position;
                    b.SetActive(false);
                    if (spawnSpatters != null)
                    {
                        try { spawnSpatters.Invoke(vine, new object[] { bp }); } catch { }
                    }
                }
            }
            if (effects != null)
                for (int i = 0; i < effects.Length; i++)
                    if (effects[i] != null) effects[i].SetActive(true);
            if (source != null)
            {
                source.pitch = UnityEngine.Random.Range(pitchMin, pitchMax);
                source.Play();
            }
            if (vibration != null)
            {
                var playMi = vibration.GetType().GetMethod("Play",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                try { playMi?.Invoke(vibration, null); } catch { }
            }
            _log?.LogInfo($"[VINEdiag] {vine.gameObject.name} broken by {target.name} (activated)");
        }
        catch (Exception e)
        {
            _log?.LogDebug($"TryBreakInfectedVine failed on {target.name}: {e.Message}");
        }
    }

    /// <summary>
    /// 【v94 建立 / v113 扩展】链式器物（break_drape_* 布条 + wide/double 下落藤条）破坏补丁。
    /// 反编译证据：
    ///   · ChainAttackForce.HitRecurseUpwards=false → HitTaker 收集响应器在此 break，
    ///     不会上行到父节点 active 上的 ChainInteraction（真正执行断裂的响应器）；
    ///   · ChainInteraction.Hit 在 canBreak 分支 SetActive(brokenObject) + SetActive(false,self)，
    ///     即器物真正断开；它有内部 nextCutTime 冷却，重复调用安全。
    /// 命中含 ChainInteraction 的器物时主动补一次 Hit，让 X/Zero 也能像大黄蜂原生骨钉
    /// 一样打断。v94 只认外层 ChainAttackForce；v113 实测沼泽 wide/double 藤条无外层
    /// ChainAttackForce（日志 CHAINdiag=0 只晃），放宽为直接认父链 ChainInteraction。
    /// 只在 nailLike(非敌人) 命中时调用，ChainInteraction 自带 canBreak 保护，不误伤其它器物。
    /// </summary>
    private static void TryChainBreak(GameObject target, float direction, int damage,
        float stun, AttackTypes atkType, bool ignoreInvulnerable)
    {
        if (target == null) return;
        try
        {
            // 【v113】精确匹配：命中目标自身/父链含 ChainInteraction 即处理。
            // v94 旧前提"必须有外层 ChainAttackForce"只对 break_drape 布条成立；
            // 沼泽下落藤条 wide/double 本身就是 ChainInteraction 本体、无 ChainAttackForce
            // → v94 前提不满足、补丁整个跳过（日志 CHAINdiag=0，实测只晃不破）。
            // 放宽为直接认 ChainInteraction：其 Hit 自带 canBreak + nextCutTime 冷却，
            // 不可破坏的链式物走 else 分支只晃、不会误断；调用点仅 nailLike(非敌人) 触发，
            // 不碰敌人/鱼类器物。
            var chainInterType = System.Type.GetType("ChainInteraction, Assembly-CSharp");
            if (chainInterType == null) return;
            var allComps = target.GetComponentsInParent<MonoBehaviour>(true);
            bool hasChainInteraction = false;
            for (int i = 0; i < allComps.Length; i++)
                if (allComps[i] != null && chainInterType.IsInstanceOfType(allComps[i]))
                { hasChainInteraction = true; break; }
            if (!hasChainInteraction) return;

            var hitMi = chainInterType.GetMethod("Hit",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null, new System.Type[] { typeof(HitInstance) }, null);
            if (hitMi == null) return;

            var hero = HeroController.instance;
            if (hero == null) return;

            // 构造与本次命中等价的 HitInstance：ChainInteraction.Hit 需要
            // IsNailDamage/DamageDealt/Source/GetHitDirectionAsVector。
            var chainInst = new HitInstance
            {
                Source = hero.gameObject,
                IsFirstHit = true,
                AttackType = atkType,
                DamageDealt = Mathf.Max(1, damage),
                Direction = direction,
                Multiplier = 1f,
                MagnitudeMultiplier = stun,
                IsHeroDamage = true,
                IgnoreInvulnerable = ignoreInvulnerable,
                IsNailTag = true,   // 必须 nail-like，否则 ChainInteraction 走 flag=true 不破坏只晃
            };

            int broken = 0;
            for (int i = 0; i < allComps.Length; i++)
            {
                var c = allComps[i];
                if (c == null || !chainInterType.IsInstanceOfType(c)) continue;
                // 跳过已破坏/失效的对象
                if (!c.gameObject.activeInHierarchy) continue;
                hitMi.Invoke(c, new object[] { chainInst });
                broken++;
            }
            if (broken > 0)
                _log?.LogInfo($"[CHAINdiag] {target.name} -> ChainInteraction.Hit x{broken} (break chain)");
        }
        catch (Exception e)
        {
            _log?.LogDebug($"TryChainBreak failed on {target.name}: {e.Message}");
        }
    }

    private static void TryTinkHit(GameObject target, float direction)
    {
        if (target == null) return;
        try
        {
            // 只处理真正挂了 TinkEffect 的硬物；普通敌人/铃铛/尖刺一律跳过。
            // 【v90 根因】同一个布条/硬物有多个碰撞体：本体 terrain collider 挂
            // TinkEffect + Hit Animate FSM；外层还有 Attack Force / active 这类感知
            // 子盒。离远了打，X 子弹 / Zero 剑只能蹭到外层子盒 → 父链搜不到
            // TinkEffect → 静默 return → 不发 TINK → 只晃动不破坏（日志实测：
            // 打 terrain collider 有 [BOARDdiag] TINK 能破坏，打 Attack Force 无）。
            // 正解：父链找不到时，补搜同一父对象下的兄弟子树 + 自身子链里的
            // TinkEffect；并用 TinkEffect 宿主（本体）而非命中的外层盒解析 FSM。
            MonoBehaviour tink = null;
            var comps = target.GetComponentsInParent<MonoBehaviour>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && comps[i].GetType().Name == "TinkEffect")
                {
                    tink = comps[i];
                    break;
                }
            }

            // 【v92】兜底：空间邻近扫描。v90/v91 用"同一父对象兄弟子树 + 3.5f"
            // 实测仍失效（用户三次测试打 Attack Force 全是零 TINK）——本体的层级
            // 可能隔着多祖先后代，或中心距 >3.5f。正解不依赖层级，改为在命中点
            // 半径内覆盖的所有 collider 父链里找 TinkEffect，取空间最近者；半径
            // 上限防误伤相邻器物。同一逻辑在 DamageService/BusterProjectiles/MeleeCombat
            // 三处共用（FindNearestPropHostByType）。
            if (tink == null)
                tink = FindNearestPropHostByType(target.transform.position, "TinkEffect", 6f, out _);
            if (tink == null) return;

            string ev;
            float a = ((direction % 360f) + 360f) % 360f;
            if (a < 45f || a >= 315f) ev = "TINK LEFT";    // 向右打
            else if (a < 135f) ev = "TINK UP";             // 向上打
            else if (a < 225f) ev = "TINK RIGHT";          // 向左打（日志实测 dir=180）
            else ev = "TINK DOWN";                         // 向下打

            // 【v90】FSM 用 TinkEffect 宿主（本体）解析：监听 TINK_* 的 Hit Animate
            // FSM 挂在本体 terrain collider 上，用命中的外层盒 target 解析会找不到。
            var fsms = AllFsms(tink.gameObject);
            int sent = 0;
            for (int i = 0; i < fsms.Count; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || !FsmHasEvent(fsm, ev)) continue;
                fsm.SendEvent(ev);
                sent++;
            }
            if (sent > 0)
                _log?.LogInfo($"[BOARDdiag] TINK hit {target.name} dir={direction:0} " +
                              $"-> {ev} sent to {sent} FSM(s) (tink={tink.gameObject.name})");
        }
        catch (Exception e)
        {
            _log?.LogDebug($"TryTinkHit failed on {target.name}: {e.Message}");
        }
    }

    private static bool FsmHasEvent(PlayMakerFSM fsm, string eventName)
    {
        try
        {
            var fsmObj = fsm.Fsm;
            var ep = fsmObj.GetType().GetProperty("Events");
            var arr = ep?.GetValue(fsmObj) as System.Collections.IEnumerable;
            if (arr == null) return false;
            foreach (var ev in arr)
            {
                string n = ev?.GetType().GetProperty("Name")?.GetValue(ev)?.ToString();
                if (string.Equals(n, eventName, StringComparison.Ordinal)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 【2026-12-05 第七轮】器物 FSM 可能挂在命中 collider 的父对象上（旧实现只扫
    /// GetComponentsInChildren，事件发不出去），这里同时收集子/父链并按实例去重，
    /// 保证下劈对铃铛/机关/茧等所有可攻击交互都真正生效。
    /// </summary>
    private static List<PlayMakerFSM> AllFsms(GameObject target)
    {
        var list = new List<PlayMakerFSM>();
        if (target == null) return list;
        var kids = target.GetComponentsInChildren<PlayMakerFSM>(true);
        var parents = target.GetComponentsInParent<PlayMakerFSM>(true);
        AddUnique(list, kids);
        AddUnique(list, parents);
        return list;
    }

    private static void AddUnique(List<PlayMakerFSM> list, PlayMakerFSM[] src)
    {
        if (src == null) return;
        for (int i = 0; i < src.Length; i++)
        {
            if (src[i] == null) continue;
            bool exists = false;
            for (int k = 0; k < list.Count; k++)
                if (list[k] == src[i]) { exists = true; break; }
            if (!exists) list.Add(src[i]);
        }
    }
}
