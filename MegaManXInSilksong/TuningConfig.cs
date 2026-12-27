using System;
using System.IO;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong
{
    /// <summary>
    /// 【实时调参表】把高频迭代的数值外置到插件目录 tuning.json，
    /// 游戏运行中改文件即生效（每 0.5s 检测 mtime），无需重编译/重启。
    ///
    /// 设计原则：所有字段默认值 = 当前硬编码值，文件不存在或解析失败时
    /// 行为与没这个系统完全一致（零风险）。只有显式写了某项才覆盖。
    ///
    /// 路径：&lt;游戏&gt;/BepInEx/plugins/megamanx-insilksong/tuning.json
    /// </summary>
    [Serializable]
    public class TuningValues
    {
        // ===== 投射物 =====
        [Tooltip("X 普通子弹速度（世界单位/秒）")]
        public float busterSpeed = 36f;
        [Tooltip("子弹存活秒数")]
        public float busterLife = 1.2f;
        [Tooltip("蓄力弹相对普通弹的速度倍率")]
        public float chargedSpeedMul = 1.0f;
        [Tooltip("猎鹰甲 Spear Charge Shot 飞行速度 = busterSpeed × 本倍率（原版比普通蓄力弹更快；默认1.8）")]
        public float spearSpeedMul = 1.8f;
        [Tooltip("X 普通射击最小间隔秒数（原硬编码0.18，默认0.12更快；调小=连射更快）")]
        public float busterShotInterval = 0.12f;

        // ===== 2026-12-10 v34 用户定案：伤害平衡统一口径 =====
        [Tooltip("【v34】X 普通弹统一伤害（所有盔甲）。默认18")]
        public int xBusterNormalDamage = 18;
        [Tooltip("【v34】X 一段蓄力统一伤害（所有盔甲，含影甲挥剑）。默认25")]
        public int xCharge1Damage = 25;
        [Tooltip("【v34】X 二段蓄力统一伤害（裸X/猎鹰）。默认54")]
        public int xCharge2Damage = 54;
        [Tooltip("【v34】终极甲二段蓄力伤害。默认70")]
        public int xUltimateCharge2Damage = 70;
        [Tooltip("【v34】影甲满蓄力月牙独立判定伤害。默认54")]
        public int shadowMoonDamage = 54;
        [Tooltip("【v34】Zero 三段光剑统一伤害（下劈仍走骨钉×2，不变）。默认34")]
        public int zeroSaberDamage = 34;

        // ===== 2026-12-08 X6 影子甲(忍者甲)：手里剑三向随机 + 蓄力月轮外圈 =====
        [Tooltip("影子甲普通射击改为手里剑三向随机。0=关闭用普通buster 1=开启(默认)")]
        public int shadowShurikenEnabled = 1;
        [Tooltip("手里剑弹丸速度(世界单位/秒)。默认34=略慢于普通buster，原版是旋转飞镖")]
        public float shadowShurikenSpeed = 34f;
        [Tooltip("手里剑斜向角度(度)：三向=正前0/正前+角/正前-角。原版set_velocity_from_angle(0/1/0x1F)。默认22")]
        public float shadowShurikenSpreadDeg = 3f;    // 【2026-12-09 v6】用户实测三向散布仍太大，12→3
        [Tooltip("手里剑每发帧率。默认24fps（12帧旋转序列）")]
        public float shadowShurikenFps = 24f;
        [Tooltip("影子甲蓄力释放叠円月輪外圈特效(9帧)。0=关 1=开(默认)")]
        public int shadowMoonEnabled = 1;
        [Tooltip("影甲月轮相对角色中心的水平偏移(身前bodyW倍数)。v7默认2.4=光剑前方且留出间距；0.75=贴身体(v6)")]
        public float shadowMoonOffsetBodyW = 2.4f;
        [Tooltip("【v18】影甲蓄力月牙中心到角色中心的水平像素距离(Godot px，按角色比例换算)。>0 覆盖 shadowMoonOffsetBodyW。按 X6 截图把月牙近端移到人物身前：62+半宽52.5≈近端9.5px；旧95 离身过远")]
        public float shadowMoonOffsetPx = 62f;
        [Tooltip("【v18】月牙中心相对角色中心的竖直偏移(Godot px，正=下、负=上)。X6 截图月牙中心略高于角色中心，默认-8")]
        public float shadowMoonOffsetYPx = -8f;
        [Tooltip("【v11】影甲蓄力月牙专用缩放倍率(独立于全局 fxScaleMul)。默认1.5=放大；1.0=原始70px宽")]
        public float shadowMoonScale = 1.5f;
        [Tooltip("影甲月轮独立判定盒尺寸(像素，按角色比例换算)。0=月牙不造成伤害。默认46=约一身宽")]
        public float shadowMoonHitSizePx = 46f;
        [Tooltip("影甲月轮独立判定持续秒数。默认0.3=覆盖挥剑主要窗口；0=与视觉同寿命")]
        public float shadowMoonHitLife = 0.3f;
        [Tooltip("影甲(忍者甲)攀墙不下滑：1=攀墙时vy锁0停在墙上(忍者甲原版机制) 0=保持原版缓慢下滑。默认1")]
        public int shadowWallClingNoSlide = 1;
        // ===== 2026-12-10 v32 影甲尖刺免疫 / 空冲禁用 =====
        [Tooltip("【v32】影甲(忍者甲)免疫尖刺/危险地形伤害并可站在刺上：1=开启(默认) 0=关闭")]
        public int shadowSpikeImmunity = 1;
        [Tooltip("【v32】影甲禁用空中冲刺：1=关闭影甲空冲(只留地面冲刺) 0=允许空冲(默认，开关默认关闭禁用)")]
        public int shadowDisableAirDash = 1;
        [Tooltip("【v32】换人/换甲时停开关：1=开启(默认) 0=关闭")]
        public int switchFreezeEnabled = 1;
        [Tooltip("【v32】换人/换甲原生短冻结 wait 秒(默认0.10；targetSpeed不降0，只短卡顿)")]
        public float switchFreezeWait = 0.10f;
        // ===== 2026-12-09 X6 影甲：蓄力=挥剑三姿态 + C键円光輪 =====
        [Tooltip("影子甲蓄力释放改为挥剑(含月牙)：站立Zero Saber/跳跃Jump Zero Saber/攀墙Wall Zero Saber。0=关 1=开(默认)")]
        public int shadowChargeSaber = 1;
        [Tooltip("影子甲C键必杀=円光輪：身体动作用PS1 Special Attack 1(空中)/2(站立)+双月牙环绕。0=关 1=开(默认)")]
        public int shadowEnkourin = 1;
        // ===== 2026-12-09 v8 影甲 C 键円光輪（双月牙环绕 + 悬空 + 高频伤害）=====
        [Tooltip("【v19】円光輪整套持续时间(秒)。默认2.0（用户要求更久）")]
        public float shadowEnkourinDuration = 2.0f;
        [Tooltip("円光輪身体动作帧率。默认18fps")]
        public float shadowEnkourinFps = 18f;
        [Tooltip("【v19】双月牙绕人物的公转角速度(度/秒)。默认720=2圈/秒（比v18的540更快）")]
        public float shadowEnkourinOrbitDegPerSec = 720f;
        [Tooltip("【v19】双月牙自身自转速度(度/秒)。默认-1080=反向3圈/秒（用户要求换自转方向）")]
        public float shadowEnkourinSpinDegPerSec = -1080f;
        [Tooltip("【v18】双月牙公转半径(像素，按角色比例换算)。用户实测75仍偏远，默认55=贴近人物环绕")]
        public float shadowEnkourinOrbitRadiusPx = 55f;
        [Tooltip("【v18】円光輪拔剑蓄力时间(秒)。期间锁空中斩首帧，之后才释放千兆")]
        public float shadowEnkourinChargeSeconds = 0.55f;
        [Tooltip("【v18】月牙渐变出现时长(秒)。依次播 f0→f3，之后在第四/第五帧(f3/f4)循环")]
        public float shadowEnkourinMoonIntroSeconds = 0.28f;
        [Tooltip("【v18】月牙第四/第五帧循环帧率。默认14fps")]
        public float shadowEnkourinMoonLoopFps = 14f;
        [Tooltip("双月牙自身缩放倍率。默认1.2")]
        public float shadowEnkourinMoonScale = 1.2f;
        [Tooltip("円光輪每颗月牙判定盒尺寸(像素)。默认56")]
        public float shadowEnkourinHitSizePx = 56f;
        [Tooltip("円光輪同一敌人的重复命中间隔(物理帧，60Hz)。默认3=20Hz高频；照搬等离子球 linger 机制")]
        public int shadowEnkourinHitTicks = 3;
        [Tooltip("【v17】円光輪单次固定伤害(点)。用户实测旧倍率(3×)太高，改为固定10点。>0 时优先用本值")]
        public int shadowEnkourinDamage = 10;
        [Tooltip("円光輪单次伤害倍率(旧口径，仅当 shadowEnkourinDamage<=0 时回退用)。默认3")]
        public float shadowEnkourinDamageMul = 3f;
        [Tooltip("円光輪期间是否无敌。默认1(与猎鹰千兆同款)")]
        public int shadowEnkourinInvuln = 1;

        // ===== 冲刺 =====
        [Tooltip("冲刺速度整体倍率（1.0=源码基准）")]
        public float dashSpeedMul = 1.0f;
        [Tooltip("空中冲刺速度倍率")]
        public float airDashSpeedMul = 1.0f;
        [Tooltip("空冲期间保留上升动能(默认1)：冲刺瞬间若vy>0则沿用，冲刺中重力锁0且vy负值钳0，保证不掉高度。0=纯水平(y=0)")]
        public int airDashKeepRiseY = 1;
        [Tooltip("残影生存秒数")]
        public float ghostLifetime = 0.15f;
        [Tooltip("【v101】高速移动/冲刺残影总开关。1=开启（默认）；0=完全关闭并清除已有残影，可用于遮挡严重时的临时回避")]
        public int dashAfterimageEnabled = 1;
        [Tooltip("【v191】残影模式：0=原地拖尾+停止后快速收拢到人物再淡出(v189效果，默认)；1=作为角色子节点跟随平移+0.15s淡出(v190/原版Godot效果)")]
        public int dashGhostMode = 0;
        [Tooltip("冲刺跳空中换向模式：0=X6原版(换向后保持高速直到落地)；1=丝之歌(换向后速度降下来交还宿主)。默认0")]
        public int dashJumpSteerMode = 0;
        [Tooltip("【v187】二段跳后退出冲刺高速：1=触发二段跳时立刻清高速动量、交还宿主水平控制；0=X6原版(保持高速直到落地，默认)")]
        public int dashExitOnDoubleJump = 0;
        [Tooltip("【v187】松开方向键后退出冲刺高速：1=无水平输入时立刻清高速动量、交还宿主水平控制；0=X6原版(保持高速直到落地，默认)")]
        public int dashExitOnDirectionRelease = 0;
        [Tooltip("冲刺输入缓冲秒数：pogo命中时按冲刺，若刷新晚到N帧，锁存保留这段时间等刷新兑现。默认0.15s")]
        public float dashInputBufferSec = 0.15f;

        // ===== 诊断（2026-12-06 按键读取日志）=====
        [Tooltip("按键读取日志：每次按键连同当时的角色/地面/空冲/速度打一行 [KEY]。Release 默认关闭；排障时可在游戏中实时改")]
        public int keyReadLog = 0;

        // ===== 高速压制开关（浮空减速）=====
        // 两套浮空判据相互独立、互不冲突：
        //   brolly 浮空 = FSM "Float"/"Inflate"/"Cooldown"（按住跳缓降）
        //   风场浮空   = FSM "Updraft"（EnterUpdraft 发 UPDRAFT ENTER，走 brollyControl）
        [Tooltip("brolly浮空(按住跳缓降, FSM Float/Inflate)时压制冲刺高速。1=开启(默认) 0=关闭")]
        public int floatSlowEnabled = 1;
        [Tooltip("风场浮空(FSM Updraft)时压制冲刺高速。1=开启(默认) 0=关闭。与brolly浮空互不冲突")]
        public int windFloatSlowEnabled = 1;
        [Tooltip("下坠终端速度上限(世界单位/秒)。丝之歌原生约-20；空冲反复进出会叠到-39。0=不限制(默认22，略高于原生)")]
        public float maxFallSpeed = 22f;
        [Tooltip("下坠限速总开关。1=开启(默认) 0=关闭")]
        public int fallSpeedLimitEnabled = 1;

        // ===== 过门（2026-12-03 透明墙修复）=====
        [Tooltip("过门 velocity.y<0 门槛自动放行。1=开启(默认)：pogo反弹/攀墙后vy>=0被门静默挡住时，给微小下落速度放行；0=关闭(恢复原版行为)")]
        public int doorVelocityGateFix = 1;
        [Tooltip("放行允许的 vy 上限(世界单位/秒)。默认2.0：只在vy≈0(pogo/攀墙卡门)时放行；玩家主动跳跃/冲刺上升(vy>2)时绝不砍速度，避免高度被抹掉+误触发场景切换。调大=更容易触发放行(风险：误伤上升)")]
        public float doorVelocityGateMaxUp = 2.0f;
        [Tooltip("过门 HeroController.isHeroInPosition 门槛修复。1=开启(默认)：站在门口 trigger 内却因该标志为 false 被静默挡住时强制置位；0=关闭")]
        public int doorHeroInPositionFix = 1;
        [Tooltip("过门朝向修正。1=开启(默认)：面朝门方向进门(下劈pogo接背向冲刺跳 vx=-26)时宿主 ClearVelocity+吸附后静默 return，永久卡死；临门一帧把朝向翻到宿主放行方向；0=关闭")]
        public int doorFacingFix = 1;

        // ===== 击中特效 =====
        [Tooltip("Zero 光剑命中物体/敌人时的橙黄十字星火花(zero_saber_slash.png)。0=关闭(默认,太突兀) 1=开启")]
        public int zeroHitFxEnabled = 0;

        // ===== 换人/阵亡特效（Code Red 1:1）=====
        [Tooltip("换人入场特效(Switch_In: Code Red 抽样Spawn帧 0.25s)。1=开启(默认) 0=关闭")]
        public int switchInFxEnabled = 1;
        [Tooltip("换人入场特效时长倍率(1.0=Code Red 0.25s)")]
        public float switchInDurationMul = 1.0f;
        [Tooltip("阵亡接力自动切换(X死→Zero/Zero死→X,双死→大黄蜂)。1=开启(默认) 0=关闭(关闭则走原生大黄蜂死亡)")]
        public int deathRelayEnabled = 1;
        [Tooltip("阵亡接力时的无敌时长秒(Code Red: i_frame_timer)。默认1.0")]
        public float deathRelayInvulnSeconds = 1.0f;

        // ===== 【2026-12-07】洛克人独立受击（缩放/无敌帧/视觉/音）=====
        [Tooltip("洛克人独立血上限(对应X8血条30格)。不再跟宿主playerData.maxHealth(=7)→消除7次攻击清空。默认30")]
        public int xMaxHp = 30;
        [Tooltip("洛克人受击伤害缩放：宿主damage×本值=实际扣血。0.5=一次伤害扣1格。仅当 xHurtDamageSyncNative=0 时生效")]
        public float xHurtDamageScale = 0.5f;
        [Tooltip("受击伤害是否与丝之歌同步：1=原生damage扣几就扣几(默认，大黄蜂扣2的地方也扣2) 0=沿用缩放逻辑(一律约1格，高科技护甲设定)")]
        public int xHurtDamageSyncNative = 1;
        [Tooltip("洛克人受击无敌帧秒数：窗口内同一次攻击的重复结算全吞。默认1.2（v96用户反馈0.6太短， elongated）")]
        public float xHurtInvulnSeconds = 1.2f;
        [Tooltip("【2026-12-22 可选设置】蒸汽只扣血不传送：1=开启(接管期蒸汽全程只扣X血、不触发黑屏传送) 0=关闭(默认，每次有效蒸汽命中都传送)。仅作用于洛克人接管期，大黄蜂永远走原生即死链，不会卡死。默认0")]
        public int steamDamageOnlyNoTeleport = 0;
        [Tooltip("洛克人受击视觉反馈：1=播 damage 受击帧+闪烁(默认) 0=关闭")]
        public int xHurtVisualEnabled = 1;
        [Tooltip("洛克人受击帧保持秒数(Anim.Damage)。默认0.28")]
        public float xHurtVisualSeconds = 0.28f;
        [Tooltip("洛克人受击音音量倍率(叠加全局AudioManager.Volume)。默认2.0=满音量")]
        public float xHurtVolume = 2.0f;
        // 【参考丝之歌/小骑士 StartRecoil】受击体感：斜向上击退 + 顿帧
        [Tooltip("受击击退总开关。1=开启(默认,参考小骑士StartRecoil斜向上击退) 0=关闭")]
        public int xHurtKnockbackEnabled = 1;
        [Tooltip("受击击退水平速度(世界单位/秒)。默认10.0=明显击飞但略收敛；调小更轻")]
        public float xHurtKnockbackVelocity = 10.0f;
        [Tooltip("受击击退上抛比例(相对水平速度)。默认0.5=宿主原生(斜向上抛)")]
        public float xHurtKnockbackUpRatio = 0.5f;
        [Tooltip("受击击退持续时间秒：期间每物理帧写回击退速度。窗口走游戏时间，顿帧不消耗。默认0.26")]
        public float xHurtKnockbackSeconds = 0.26f;
        [Tooltip("受击顿帧开关。1=开启(默认,调GameManager.FreezeMoment HeroDamage) 0=关闭")]
        public int xHurtFreezeEnabled = 1;
        [Tooltip("受击顿帧强度倍率。1.0=宿主原生HeroDamage(0.01+0.28+0.1)；0.5=减半")]
        public float xHurtFreezeScale = 1.0f;
        [Tooltip("受击顿帧目标时间流速(小骑士原生0.0001≈静止；有击退配合才有卡顿+击飞感)。默认0.0001")]
        public float xHurtFreezeTargetSpeed = 0.0001f;
        [Tooltip("受击顿帧保持秒数(unscaled)。默认0.18=原生HeroDamage量级(0.28)的2/3，明显但不长时间锁死")]
        public float xHurtFreezeWait = 0.18f;
        // 【2026-12-07 用户定稿】移除自绘红闪；受击光环走宿主原生粒子。
        [Tooltip("受击原生粒子特效(takeHitSingleEffectPrefab.Spawn)。1=开启(默认) 0=关闭")]
        public int xHurtParticleEnabled = 1;
        [Tooltip("受击原生闪光FSM(damageEffectFSM.SendEvent DAMAGE)。1=开启(默认) 0=关闭")]
        public int xHurtEffectFsmEnabled = 1;
        [Tooltip("叠加宿主原生震撼受击音 HeroSounds.TAKE_HIT(playVibration=true)。1=开启(默认) 0=关闭")]
        public int xHurtNativeTakeHit = 1;
        [Tooltip("受击镜头震动(宿主 cameraShakeFSM SmallShake)。1=开启(默认) 0=关闭")]
        public int xHurtCameraShake = 1;
        [Tooltip("【v19】Zero 升龙斩释放瞬间镜头震动（非命中/砸地）。复用受击同款 SmallShake。1=开启(默认) 0=关闭")]
        public int zeroUppercutLandingShake = 1;
        [Tooltip("【v154】洛克人接管态自带二段跳/蹬墙跳/攀墙，无视丝之歌技能解锁：1=开启(默认) 0=关闭(回原版技能门控)")]
        public int mmxNativeMovementEnabled = 1;
        [Tooltip("Zero 升龙斩属性特效层：0=原版光剑升龙(默认) 1=火焰 2=电柱。人物帧不变，仅替换叠加的特效层")]
        public int uppercutElementFx = 0;
        [Tooltip("升龙属性轮换开关（测试用）：0=固定用 uppercutElementFx(默认)；1=每次升龙按 火→电→绿剑光 轮换")]
        public int uppercutElementFxCycle = 0;
        [Tooltip("【v119】火/电升龙特效上升段循环帧停留秒数：fx3→fx4→fx5 每帧停留本值；默认0.06(约16fps)")]
        public float uppercutElementFxLoopStep = 0.06f;
        // ===== 【v125/v126】属性升龙效果：燧石(火)/伏特丝(电) 自实现 DoT + 视觉特效，移植 HK 可复用 =====
        // 【v128】升龙相关的三套伤害完全独立、均为固定值，不再有任何"伤害倍率"字段：
        //   升龙命中 = 独立光剑伤害(zeroSaberDamage，见上方字段)
        //   火灼烧每tick = uppercutFireDotTickDamage（独立固定值）
        //   电击每tick   = uppercutElectricDotTickDamage（独立固定值）
        // 想调伤害直接改对应固定值即可。旧 json 里的倍率键会被忽略。
        [Tooltip("【v185】火升龙灼烧DoT开关：1=命中点燃(默认)，0=关闭")]
        public int uppercutFireDotEnabled = 1;
        [Tooltip("【v126】火升龙灼烧tick次数。v125=3 → v126=4（伤害更高但间隔更短）。默认4")]
        public int uppercutFireDotTicks = 4;
        [Tooltip("【v128】火升龙灼烧每tick伤害：独立固定值，与光剑伤害/骨钉/倍率无关。默认12")]
        public int uppercutFireDotTickDamage = 12;
        [Tooltip("【v126】火升龙灼烧每tick间隔秒数。v125=0.5 → v126=0.25。默认0.25")]
        public float uppercutFireDotInterval = 0.25f;
        [Tooltip("【v185】电升龙电击DoT开关：1=命中附加电击(默认)，0=关闭")]
        public int uppercutElectricDotEnabled = 1;
        [Tooltip("【v126】电升龙电击tick次数。v125=2 → v126=3。默认3")]
        public int uppercutElectricDotTicks = 3;
        [Tooltip("【v126】电升龙电击每tick伤害。v125=5 → v126=12。默认12")]
        public int uppercutElectricDotTickDamage = 12;
        [Tooltip("【v126】电升龙电击每tick间隔秒数。v125=0.4 → v126=0.2。默认0.2")]
        public float uppercutElectricDotInterval = 0.2f;
        // 【v126】DoT 视觉特效（灼烧/电击期间挂在敌人身上，每 tick 脉冲闪烁）
        [Tooltip("【v126】DoT视觉特效开关：1=灼烧/电击期间敌人身上显示发光特效，0=关闭。默认1")]
        public int uppercutDotVisualEnabled = 1;
        [Tooltip("【v126】DoT视觉特效大小（世界单位）。默认1.0")]
        public float uppercutDotVisualScale = 1.0f;
        [Tooltip("【v126】DoT视觉特效相对敌人碰撞盒中心的高度偏移（世界单位）。默认0.15")]
        public float uppercutDotVisualOffsetY = 0.15f;
        [Tooltip("【v31】Zero 必杀震动时长（秒）。原生 BigShake=1.0s 太长，第4帧触发后压到此值；默认0.2")]
        public float zeroGigaShakeSeconds = 0.2f;
        [Tooltip("受击人偶挤压放大脉冲。1=开启(默认) 0=关闭")]
        public int xHurtScalePunch = 1;
        [Tooltip("受击放大脉冲倍率。默认1.18(18%)")]
        public float xHurtScalePunchFactor = 1.18f;
        [Tooltip("受击放大脉冲衰减秒数(unscaled)。默认0.14")]
        public float xHurtScalePunchSeconds = 0.14f;
        [Tooltip("X和Zero都阵亡时切回大黄蜂并恢复接管前血量。1=开启(默认) 0=关闭(播放X/Zero阵亡动画后走原生死亡回存档点)")]
        public int deathReturnHornetOnBothDown = 1;
        [Tooltip("【v185】触发对话时自动换回大黄蜂（带换人特效），对话结束后换回洛克人。1=开启(默认) 0=关闭")]
        public int dialogueAutoRevertHornet = 1;

        // ===== 【v86】Zero 光剑拼刀 / 远程弹反弹-消除（复刻丝之歌 clash）=====
        [Tooltip("【v86】Zero 光剑拼刀(怪物攻击与剑判定碰一起触发,对齐丝之歌clash)。1=开启(默认) 0=关闭")]
        public int zeroParryEnabled = 1;
        [Tooltip("【v86】拼刀成功后远程弹是反弹回去(1)还是仅消除(0)。只对带可破坏/可tink响应器的弹生效，纯伤害盒(如丝母飞针)不受影响。默认1")]
        public int zeroParryReflectRanged = 1;
        [Tooltip("【v86】拼刀成功后的免伤窗口秒数(unscaled)。默认0.7（v96用户反馈0.25太短，与原版拼刀无敌对齐）")]
        public float zeroParryInvulnSeconds = 0.7f;
        [Tooltip("【v86】拼刀成功后的短顿帧秒数。默认0.04")]
        public float zeroParryFreezeWait = 0.04f;
        [Tooltip("【v96】拼刀音效：0=仅原生协程音效(时停下可能听不清) 1=额外显式播放零斩音补强(默认)。原生NailClashParrySound在时停中播放不稳，补一发2D音效确保听到")]
        public int zeroParrySfxEnabled = 1;
        [Tooltip("【v96】拼刀补强音效音量倍率(叠加全局AudioManager.Volume)。默认2.5=明显清脆的拼刀反馈")]
        public float zeroParrySfxVolume = 2.5f;
        [Tooltip("【v96】拼刀补强音效选择：0=zero_slash(零斩) 1=zero_wall_slash(攀墙斩) 2=dash_stop(金属急停)。默认0")]
        public int zeroParrySfxVariant = 0;

        // ===== 蓄力 =====
        [Tooltip("X 蓄力二段所需秒数（原版0.5）")]
        public float chargeThreshold1 = 0.5f;
        [Tooltip("X 蓄力三段所需秒数（原版1.7太久，默认1.0；间隔=本值-二段）")]
        public float chargeThreshold2 = 1.0f;
        [Tooltip("终极盔甲·无限蓄力：按住攻击瞬间达到最高级(Lv2)，无需等阈值。0=关闭(默认) 1=开启")]
        public int ultimateInfiniteCharge = 0;

        // ===== X 外观盔甲（数字键 1~4）=====
        // 【2026-12-03】用户要求把外观切换改回 1~4：1=裸X 2=猎鹰 3=影子 4=终极。
        // 这是显式单一真值；ultimateArmorVisual 仅保留给旧 tuning.json / 旧入口兼容。
        [Tooltip("X 外观盔甲：0=裸X 1=猎鹰 2=影子 3=终极。数字键 1~4 切换（自动写回 tuning.json）")]
        public int xArmorVisual = 0;
        [Tooltip("[旧入口兼容] X 终极甲外观开关。由 xArmorVisual=3 自动同步，不建议手动改")]
        public int ultimateArmorVisual = 0;

        // ===== X5 猎鹰甲能力（2026-12-05）=====
        [Tooltip("猎鹰甲 Free Move 飞行总开关。1=开启 0=关闭（2026-12-06 用户要求做X5飞行）")]
        public int falconFlightEnabled = 1;
        [Tooltip("猎鹰甲飞行所需最低能量（默认5，能量低于5无法进入飞行；飞行中toggle关不受此限）")]
        public int falconFlightEnterMinEnergy = 5;
        [Tooltip("猎鹰甲落地前无限次触发开关。1=空中每次按跳都重新触发飞行并刷新时长(默认) 0=每次落地只能触发一次")]
        public int falconFlightUnlimited = 1;
        [Tooltip("猎鹰甲飞行维持时间秒（每次触发/重新触发都重置为此值）。用户定案：默认5秒，可调。")]
        public float falconFlightDuration = 5.0f;
        // 飞行循环音版本：0=XC_COM_31_LOOP（默认） 1=XC_NEW_COM_1031_LOOP；两者都已嵌入 DLL。
        public int falconFlightSoundVariant = 0;
        [Tooltip("猎鹰甲飞行移动速度（世界单位/秒）。默认14")]
        public float falconFlightSpeed = 14f;
        [Tooltip("飞行时上下起伏的正弦速度幅度（世界单位/秒）。0=关闭，默认0.8")]
        public float falconFlightBobAmplitude = 0.8f;
        [Tooltip("飞行时上下起伏频率 Hz。默认1.6")]
        public float falconFlightBobHz = 1.6f;
        [Tooltip("尾焰喷口相对身体中心的后移量（按身体宽度比例，随朝向镜像）。默认0.36")]
        public float falconThrusterOffsetX = 0.36f;
        [Tooltip("尾焰喷口相对身体中心的下移量（按身体高度比例）。默认0.10")]
        public float falconThrusterOffsetY = 0.10f;
        [Tooltip("尾焰相对角色的整体缩放。默认0.9")]
        public float falconThrusterScale = 0.9f;
        [Tooltip("飞行尾焰是否被人物身体盖住（放人物身后）。1=身后被盖住(默认) 0=身前盖住人物")]
        public int falconThrusterBehindBody = 1;
        [Tooltip("【2026-12-06 用户定案】尾焰直接合成进飞行帧（flight_composited.png）。1=合成(默认，消除偏移/被建筑挡) 0=回退独立分层渲染")]
        public int falconThrusterComposite = 1;
        [Tooltip("猎鹰甲千兆攻击开关（只做动作/站定/无敌，效果后续接）。1=开启")]
        public int falconGigaEnabled = 1;
        [Tooltip("【v18】猎鹰甲千兆攻击整套时长秒=蓄力+释放。用户定案蓄力约0.8s，释放约0.8s，默认1.6")]
        public float falconGigaDuration = 1.6f;
        [Tooltip("【v18】猎鹰甲千兆起步两帧循环蓄力时间秒。默认0.8")]
        public float falconGigaChargeSeconds = 0.8f;
        [Tooltip("猎鹰甲千兆攻击动作帧率（蓄力/释放两帧循环）。默认20")]
        public float falconGigaFps = 20f;
        [Tooltip("【v201】千兆音效波峰对齐释放后再额外微调的帧数（默认0；对齐由 AudioManager.ClipPeakOffsetSeconds 自动算）")]
        public int falconGigaSfxDelayFrames = 0;
        [Tooltip("猎鹰甲千兆攻击第N物理帧解锁移动（无敌不缩短）。默认7")]
        public int falconGigaUnlockFrame = 7;
        [Tooltip("【X5 Spear Storm】千兆攻击针雨开关：发动时全屏上下随机飞出针状弹、多段命中。1=开启")]
        public int falconGigaSpearStorm = 1;
        [Tooltip("【v32】针雨每波间隔秒。原0.12→降到0.16，降低密度（旧JSON已写死，需同步迁移）")]
        public float falconGigaSpearInterval = 0.16f;
        [Tooltip("【v175 用户定案】针雨每波列数。v32 为4发/波(间距偏大)→提高到6发/波，炮弹更密；列交替上下不变")]
        public int falconGigaSpearPerWave = 6;
        [Tooltip("【v32】针雨针弹速度(px/s)。原320→180，放慢")]
        public float falconGigaSpearSpeed = 180f;
        [Tooltip("针雨单发伤害倍率（保留兼容：当 falconGigaSpearDamage<=0 时用 XBusterDamage×该倍率）")]
        public float falconGigaSpearDamageMul = 1.5f;
        [Tooltip("【v175 用户定案】针雨单发固定伤害=20点（v32 为10）。>0 时优先用它，不再随骨钉伤害浮动")]
        public int falconGigaSpearDamage = 20;
        [Tooltip("针雨单发存活秒数（默认2.2s，足够穿过全屏）")]
        public float falconGigaSpearLife = 2.2f;
        [Tooltip("【v32】针雨生成X分布。0=按分道均匀(默认,列交替上下)；1=旧版随机抖满屏")]
        public int falconGigaSpearPattern = 0;
        [Tooltip("【v32】针弹视觉缩放。原1.25(偏大)→0.70，针更细；判定盒同步缩小")]
        public float falconGigaSpearScale = 0.70f;
        [Tooltip("针雨相对人物中心的最大水平生成半径(px)，无相机时回退用；默认260")]
        public float falconGigaSpearSpreadPx = 260f;
        [Tooltip("针雨是否按主相机视口全屏生成（1=开启默认；0=按 spreadPx 围绕人物）")]
        public int falconGigaSpearFullScreen = 1;
        [Tooltip("【v175 用户定案】针雨横向分道数。v32 为8(列间距=全屏宽/4，偏疏)→改12(列间距=全屏宽/6，炮弹更密)")]
        public int falconGigaSpearLanes = 12;
        [Tooltip("【v18】每道随机抖动(px)。默认24，保留一点不规则感")]
        public float falconGigaSpearJitterPx = 24f;
        [Tooltip("【v18】单发视觉/判定缩放随机幅度。默认0.18=±18%")]
        public float falconGigaSpearScaleVariance = 0.18f;
        [Tooltip("【v18】单发速度随机幅度。默认0.12=±12%")]
        public float falconGigaSpearSpeedVariance = 0.12f;
        [Tooltip("猎鹰甲飞行期 hazard 无敌（暗影冲刺式）。1=开启(默认) 0=关闭")]
        public int falconFlightHazardInvuln = 1;
        [Tooltip("【2026-12-07 撞刺黑屏卡死修复】短路 hazard respawn 时同步复位 no_input/doingHazardRespawn。1=开启(默认) 0=关闭回退")]
        public int falconHazardStuckFix = 1;
        [Tooltip("飞行能量盾接触敌人伤害开关。1=开启(默认) 0=关闭")]
        public int falconShieldContactDamageEnabled = 1;
        [Tooltip("飞行能量盾单次接触伤害（低伤，默认1）。每个敌人按间隔重复结算")]
        public int falconShieldContactDamage = 1;
        [Tooltip("【v54 已废弃】飞行能量盾伤害间隔秒。现改为 60Hz tick、每 plasmaBallLingerTicks tick 结算一次（与终极甲离子球同频，默认5tick≈0.083s/12Hz）。此字段保留仅为兼容旧 tuning.json，代码不再读取；要调频率请改 plasmaBallLingerTicks。")]
        public float falconShieldContactInterval = 0.35f;
        [Tooltip("飞行能量盾接触判定半径（世界单位，相对角色中心）。默认1.1")]
        public float falconShieldContactRadius = 1.1f;
        [Tooltip("猎鹰甲满蓄力 Spear Charge Shot（针状穿透弹）。1=开启(默认) 0=关闭回退三级弹")]
        public int falconSpearEnabled = 1;

        // ===== 猎鹰甲飞行能量护盾（2026-12-06 程序化还原）=====
        // 【2026-12-06 用户反馈"程序化效果感觉不怎么样"】默认关闭，
        // 飞行改用源图 b17 重切的三向真尾焰。代码保留，需要时把此值设 1 即可再开。
        [Tooltip("飞行环绕能量护盾开关。1=开启 0=关闭(默认；改用真尾焰)")]
        public int falconShieldEnabled = 0;
        [Tooltip("护盾相对角色的世界缩放。默认1.5（100px纹理@PPU100=1.0世界单位，×1.5≈人物1.5倍）")]
        public float falconShieldScale = 1.5f;
        [Tooltip("护盾4帧流动帧率。默认12fps")]
        public float falconShieldFps = 12f;
        [Tooltip("护盾身后层不透明度(0~1)。默认1.0")]
        public float falconShieldBackAlpha = 1.0f;
        [Tooltip("护盾身前半透明层不透明度(0~1)。默认0.35（营造环绕包裹）")]
        public float falconShieldFrontAlpha = 0.35f;
        [Tooltip("护盾平飞X偏移(工作台单位=碰撞盒宽倍数，随朝向镜像)。默认0.05")]
        public float falconShieldOffsetX = 0.05f;
        [Tooltip("护盾平飞Y偏移(工作台单位=碰撞盒高倍数)。默认0")]
        public float falconShieldOffsetY = 0f;
        [Tooltip("护盾上飞X偏移(工作台单位=碰撞盒宽倍数，随朝向镜像)。默认0.05")]
        public float falconShieldOffsetUpX = 0.05f;
        [Tooltip("护盾上飞Y偏移(工作台单位=碰撞盒高倍数)。默认0")]
        public float falconShieldOffsetUpY = 0f;
        [Tooltip("护盾下飞X偏移(工作台单位=碰撞盒宽倍数，随朝向镜像)。默认0.05")]
        public float falconShieldOffsetDownX = 0.05f;
        [Tooltip("护盾下飞Y偏移(工作台单位=碰撞盒高倍数)。默认0")]
        public float falconShieldOffsetDownY = 0f;
        [Tooltip("护盾平飞倾角(度)。默认0")]
        public float falconShieldRotFlat = 0f;
        [Tooltip("护盾上飞倾角(度)。默认-30")]
        public float falconShieldRotUp = -30f;
        [Tooltip("护盾下飞倾角(度)。默认22")]
        public float falconShieldRotDown = 22f;
        // 【2026-12-06 所见即所得严格等价】工作台是 Canvas(y向下,正角顺时针)，游戏是 Unity(y向上,正角逆时针)。
        // 要让游戏视觉 == 工作台视觉，Unity z 角必须取 -tilt*dir（不是 tilt*dir）。
        // 此旋钮=旋转符号：-1=严格等价工作台(默认)；1=旧行为(实测若方向反可切回)。
        public float falconShieldRotSign = -1f;
        // 【2026-12-07 用户实测】上飞显示的是下飞素材、下飞显示的是上飞素材，
        // 整组对调即可（逐帧 off + XY + 倾角一起换）。1=对调(默认) 0=旧映射。
        public int falconShieldSwapUpDown = 1;
        [Tooltip("护盾闪烁频率(Hz)。默认1.5")]
        public float falconShieldPulseHz = 1.5f;

        // ===== 像素偏移微调（Godot px，加在源码值上）=====
        [Tooltip("枪口 X 偏移微调 px（右为正，作用于所有朝向）")]
        public float muzzleOffsetXPx = 0f;
        [Tooltip("枪口 Y 偏移微调 px（源码 Y 向下，正=下）")]
        public float muzzleOffsetYPx = 0f;
        [Tooltip("炮口特效 X 偏移微调 px")]
        public float muzzleFxOffsetXPx = 0f;
        [Tooltip("炮口特效 Y 偏移微调 px")]
        public float muzzleFxOffsetYPx = 0f;
        [Tooltip("Zero 剑光层 X 偏移微调 px")]
        public float saberOffsetXPx = 0f;
        [Tooltip("Zero 剑光层 Y 偏移微调 px")]
        public float saberOffsetYPx = 0f;
        [Tooltip("【v98】Air_slash(跳跃攻击)专用剑光 X 偏移 px。工作台 airslash_saber_tune.json 导出：右移 7px。只作用于 Air_slash，不污染三段斩/下劈/升龙斩/旋斩。")]
        public float airSlashSaberOffsetXPx = 7f;
        [Tooltip("【v98】Air_slash(跳跃攻击)专用剑光 Y 偏移 px。工作台导出：上移 14px(游戏 px.y 向下为正，故 -14)。")]
        public float airSlashSaberOffsetYPx = -14f;

        // ===== 判定盒 =====
        [Tooltip("【v50 DLC 兼容】判定口径身高基准（世界单位）。DLC 1.1.33339 把大黄蜂 BoxCollider 高度从约1.5改成2.079，导致所有 px→世界换算(worldPerPx=身高/46)等比放大1.39倍→近战隔空打怪。默认1.5=DLC前正确值；设 -1 则关闭覆盖、跟随真实碰撞盒高度。")]
        public float hostBodyHeightOverride = 1.5f;
        [Tooltip("【v51】人偶视觉口径身高基准（世界单位）。<=0=跟随真实碰撞盒高度（DLC后约2.079，与宿主大黄蜂同款大小）；>0=手动钉住。与判定口径 hostBodyHeightOverride 分离：视觉恢复原大小，判定不回退隔空打怪。若觉得人偶过大/过小，填具体数值即可，无需重编译。")]
        public float visualBodyHeightOverride = -1f;
        [Tooltip("【v205/v1.0.4】整体人物视觉放大倍率（1.0=原大小；实测约1.2合适，默认先保持1.0）。只乘在人偶本体/炮口/视觉特效/残影的视觉口径，碰撞盒与近战判定仍走 CharacterScale 不变，实时生效。")]
        public float heroVisualScaleMul = 1.0f;
        [Tooltip("近战判定盒整体缩放（1.0=源码逐帧 extents）")]
        public float meleeHitboxScale = 1.0f;
        [Tooltip("【v100】Zero 地面横向三段斩判定盒专用缩放（只作用 Saber_1/2/3 与 Air_slash_land；不动 Dash_slash/下劈/升龙斩/Air_slash）。默认1.30=比X6原判定略长，修复用户实测横向范围偏短")]
        public float zeroHorizontalSaberHitboxScale = 1.30f;
        [Tooltip("【v100】Zero 地面横向三段斩判定中心额外前移 px（只作用 Saber_1/2/3 与 Air_slash_land）。默认8px，和专用缩放叠加让剑光前端也有判定")]
        public float zeroHorizontalSaberOffsetXPx = 8f;
        [Tooltip("【v101】Zero 跳跃斩 Air_slash 判定盒专用 X 缩放（只作用 Air_slash，不改地面三段斩/冲刺斩/下劈）。默认1.45=覆盖 X6 剑光视觉前端")]
        public float zeroAirSaberHitboxScale = 1.45f;
        [Tooltip("【v101】Zero 跳跃斩 Air_slash 判定中心额外前移 px。默认14px，使判定盒右端追上剑光尖端")]
        public float zeroAirSaberOffsetXPx = 14f;
        [Tooltip("【v100】白色 tink 火花精确落在命中点：1=用调用方传入的真实命中点并绕开 TinkEffect 的 collider bounds 边缘计算（默认）；0=回退旧行为")]
        public int tinkFxExactHitPoint = 1;
        [Tooltip("【v146】X/Zero 命中带 RecoilHero 的器物时是否触发器物对人物的击退：0=关闭（默认，避免光剑砍物后退/X 远程连射持续后退）；1=恢复原版 recoil")]
        public int propHitRecoilEnabled = 0;
        [Tooltip("【v100】对方向性无敌/法术可破敌人：1=mod 攻击设置 HitInstance.IgnoreBlock 绕过宿主方向性格挡（默认）；0=不绕过，保留原版格挡语义")]
        public int ignoreHostDirectionalBlock = 1;
        [Tooltip("【v104】X 子弹打瀑布水体：1=照常触发水花交互但子弹继续飞（默认，对齐洛克人原版）；0=命中水体后子弹消失（旧行为）")]
        public int projectileSoftWaterPassthrough = 1;
        [Tooltip("冲刺斩判定盒专用缩放（1.0=X6 源码逐帧 extents；只作用于 Dash_slash，不动全局 meleeHitboxScale）")]
        public float dashSlashHitboxScale = 1.0f;
        [Tooltip("下劈判定盒专用缩放（1.0=X6 源码 Down_Thrust_Loop ext=(5,24.875)，宽仅0.45单位；剑影140px约2.2单位，默认3.6覆盖剑光）")]
        public float downSlashHitboxScale = 3.6f;
        [Tooltip("下劈判定盒中心 X 额外偏移 px（朝角色前方为正）。剑影逐帧 tune 取负后中心在 +7..+35px、素材内再 ±50px，旧判定盒中心固定 pos.x=18.5px 只覆盖 0.5..36.5px，包不住剑影前端 → 默认 +25px 把盒推到剑影中心")]
        public float downSlashHitboxOffsetXPx = 25f;
        [Tooltip("下劈判定盒 Y 高度缩放（1.0=X6 源码 ext.y=24.875）。剑影 frame_04 向下延伸到素材 y=122（中心70下方52px），默认 1.35 覆盖到脚底下方约 75px")]
        public float downSlashHitboxHeightScale = 1.35f;
        [Tooltip("【v56】对免疫骨钉的怪（HealthManager.immuneToNailAttacks，噬灵怪/幽灵等只有法术能打）如何处理近战攻击类型。0=智能(默认：只对这类怪把近战 Nail 改 Spell，普通怪仍 Nail 保住丝掉落/命中反馈)；1=强制所有敌人近战都用 Spell；2=始终 Nail(旧行为，这类怪打不动)。投射物本就是 Generic 不受影响。")]
        public int attackTypeVsNailImmune = 0;
        [Tooltip("【原生下劈】宿主 NailSlash transform.localScale.y 缩放（1.0=原版）。判定盒 poly 挂在该 transform 上，调小可缩短竖向攻击范围；只在本 mod 原生下劈窗口内生效，结束自动还原")]
        public float nativeDownSlashHeightScale = 1.0f;
        [Tooltip("近战判定盒 X 额外偏移 px")]
        public float meleeHitboxOffsetXPx = 0f;
        [Tooltip("近战判定盒 Y 额外偏移 px")]
        public float meleeHitboxOffsetYPx = 0f;
        [Tooltip("子弹判定半径缩放")]
        public float projectileHitboxScale = 1.0f;

        // ===== 下蹲（2026-12-03）=====
        [Tooltip("下蹲逻辑总开关。1=开启(默认)：单按下键下蹲、下蹲中攻击=下蹲攻击；0=关闭：下键不触发下蹲，一律按站立/行走处理")]
        public int crouchEnabled = 1;
        [Tooltip("下蹲让位优先级。1=开启(默认)：按下键同时按方向/有水平速度时立刻站起来用行走逻辑，冲刺/跳跃同理；0=关闭：下键优先(旧行为)")]
        public int crouchYieldToMove = 1;
        [Tooltip("下蹲让位移动的水平速度阈值(世界单位/秒)。超过此值即使松开方向键也视为在移动。默认0.6；调小=更容易站起")]
        public float crouchMoveSpeedThreshold = 0.6f;
        [Tooltip("下蹲时宿主物理盒(青色玩家盒)高度比例(0=禁用不改, 默认0.45)。脚底位置不变")]
        public float crouchHitboxHeightScale = 0.45f;
        [Tooltip("下蹲时宿主受击盒(HeroBox.box, 敌人攻击/飞行物检测用)高度比例(0=禁用不改, 默认0.45)。丝之歌物理盒与受击盒是两套，必须都缩；飞行物从蹲下人物头顶飞过仍被打中就是没缩这个盒")]
        public float crouchHurtboxHeightScale = 0.45f;
        [Tooltip("【v75】下蹲躲避头顶攻击(1=开启默认/0=关闭)。真下蹲时若来袭伤害物底部高于蹲下人物头顶，判定为蹲在攻击物下方并短路伤害，弥补碰撞盒缩小后仍被头顶飞行物命中的问题")]
        public int crouchDodgeOverhead = 1;
        [Tooltip("下蹲系列动画帧率倍率（用户实测每帧停留过长，默认3=蹲下动画节奏加快）")]
        public float crouchFpsMul = 3.0f;
        [Tooltip("下蹲攻击/蹲射整体帧偏移像素(正=右移)。素材实测 crouch vs crouch_shoot f0 整体bbox中心差1px；默认0=不改，实测有跳动的微调此值")]
        public float crouchFrameOffsetXPx = 0f;

        // ===== 动画 =====
        [Tooltip("全局动画帧率倍率（1.0=源码）")]
        public float animFpsMul = 1.0f;
        [Tooltip("一次性招式姿势保持时长倍率")]
        public float poseTimeMul = 1.0f;
        [Tooltip("Zero 行走斩相位推进帧率（14帧一轮。与行走 Run=24 相同最自然；调高则挥剑更快但攻击期间腿也跟着加速。默认24）")]
        public float runSlashBodyFps = 24f;

        // ===== 下劈 Pogo（下+攻击，空中）=====
        [Tooltip("下劈总开关。1=开启(默认) 0=关闭(下+攻击走原招式)")]
        public int downSlashEnabled = 1;
        [Tooltip("【2026-12-05】1=下劈完全走丝之歌原生 NailSlash/HeroDownAttack（命中/弹跳/交互/二段跳重置全交给宿主，默认）；0=回退到 mod 自研判定链路")]
        public int downSlashUseNative = 1;
        [Tooltip("下劈 pogo 逻辑：0=空洞骑士式(固定反弹+刷新空中动作,默认) 1=丝之歌式(反弹略高+刷新全部动作+连续pogo)")]
        public int downSlashMode = 0;
        [Tooltip("空洞骑士式下劈反弹向上速度(世界单位/秒)。默认18")]
        public float downSlashBounceHollowKnight = 18f;
        [Tooltip("丝之歌式下劈反弹向上速度(世界单位/秒)。默认20")]
        public float downSlashBounceSilksong = 20f;
        [Tooltip("下劈状态窗口秒(命中后允许反弹的时间)。默认0.35")]
        public float downSlashWindow = 0.35f;
        [Tooltip("下劈剑影层帧率(6帧剑影播放fps)。默认30")]
        public float downSlashSaberFps = 30f;
        [Tooltip("下劈剑影层 X 额外偏移 px（加在原有 (18,-4) 基准上）。默认0")]
        public float downSlashSaberOffsetXPx = 0f;
        [Tooltip("下劈剑影层 Y 额外偏移 px（加在原有 (18,-4) 基准上）。默认0")]
        public float downSlashSaberOffsetYPx = 0f;

        // ===== 下劈·逐帧剑影对齐（工作台 down_slash_tune.json 导出，热重载）=====
        // Unity JsonUtility 不支持嵌套数组 [[x,y],...]，故拆成平行数组。
        // 这 4 个数组长度应一致(=8)。任一为空/缺失时，回退到上面的全局单一偏移（行为不变）。
        [Tooltip("下劈剑影逐帧 X 偏移 px（8 帧，加在 (18,-4) 基准上；非空时覆盖全局偏移）")]
        public float[] downSlashFrameOffsetX = new float[0];
        [Tooltip("下劈剑影逐帧 Y 偏移 px（8 帧）")]
        public float[] downSlashFrameOffsetY = new float[0];
        [Tooltip("下劈剑影逐帧旋转角(度，顺时针为正；8 帧；随朝向自动镜像)")]
        public float[] downSlashFrameRotation = new float[0];
        [Tooltip("下劈剑影逐帧前后层级（8 帧，1=画在身体后；0/缺=身前）")]
        public int[] downSlashFrameBehind = new int[0];

        // ===== 升龙斩·属性特效逐帧对齐（v117，工作台 uppercut_align_tune.json 导出，热重载）=====
        // 用户实测：电升龙对齐参数直接用火升龙的 8 帧数据（火电共用一套），故电图集也凑齐 8 帧。
        // 这些 x/y 是叠加在源码基准 px（_overlayUppercutShift 分支的 (0,2)/(15,-7)/(7,-6)/(7,-7)）
        // 上的增量，同号不取负；工作台 fx 索引=人物帧-2=游戏 idx。rot 顺时针为正，behind=1 画在身体后。
        // 仅在属性特效模式（uppercutElementFx!=0）生效；原版绿剑光继续走源码铁证、不受影响。
        [Tooltip("升龙属性特效逐帧 X 偏移 px（8 帧，叠加在源码基准上；非空时生效）")]
        public float[] uppercutFxOffsetX = new float[] { -16f, 17f, 19f, 18f, 20f, 18f, -5f, -16f };
        [Tooltip("升龙属性特效逐帧 Y 偏移 px（8 帧）")]
        public float[] uppercutFxOffsetY = new float[] { 12f, 27f, -24f, -24f, -18f, -16f, -43f, -28f };
        [Tooltip("升龙属性特效逐帧旋转角（8 帧，顺时针为正）")]
        public float[] uppercutFxRotation = new float[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        [Tooltip("升龙属性特效逐帧前后层级（8 帧，1=画在身体后；0/缺=身前）")]
        public int[] uppercutFxBehind = new int[] { 0, 0, 0, 0, 0, 0, 0, 0 };

        // ===== 【v120】电升龙独立逐帧对齐（用户重调，火电不再共用）=====
        // v117 时用户实测电可直接用火数据；v120 用户在工作台重调电，给独立值。
        // 索引语义与火完全一致（fx 帧号 0..7），仅当 uppercutElementFx==2(电)时取用。
        [Tooltip("电升龙逐帧 X 偏移 px（8 帧，叠加在源码基准上）")]
        public float[] uppercutFxOffsetXElec = new float[] { 0f, 17f, 19f, 19f, 18f, 19f, -11f, -11f };
        [Tooltip("电升龙逐帧 Y 偏移 px（8 帧）")]
        public float[] uppercutFxOffsetYElec = new float[] { 0f, 27f, 0f, 0f, 0f, 0f, -49f, -44f };
        [Tooltip("电升龙逐帧旋转角（8 帧，顺时针为正）")]
        public float[] uppercutFxRotationElec = new float[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        [Tooltip("电升龙逐帧前后层级（8 帧，1=画在身体后；0/缺=身前）")]
        public int[] uppercutFxBehindElec = new int[] { 0, 0, 0, 0, 0, 0, 0, 0 };

        // ===== 终极甲下劈·独立逐帧剑影（2026-12-04，Jump Zero Saber 9 帧）=====
        // 终甲下劈身体/剑光在 _diag/jumpsaber_seq 已朝右定稿（工作台 mirror=false），
        // 坐标基准是工作台 SABER_BASE（107 画布），与裸X/Zero 的 downSlashFrame*（朝左、
        // 游戏代码取负）完全不同，故独立字段，绝不复用/取负。
        // 值是"游戏 px"（相对人偶脚底原点，x 右正 / y 同 Godot px），直接喂给 overlay。
        [Tooltip("终极甲下劈剑影逐帧 X 游戏 px（9 帧，相对脚底原点；直接定位不取负）")]
        public float[] ultDownSlashSaberX = new float[0];
        [Tooltip("终极甲下劈剑影逐帧 Y 游戏 px（9 帧）")]
        public float[] ultDownSlashSaberY = new float[0];
        [Tooltip("终极甲下劈剑影逐帧旋转角（9 帧，顺时针为正，随朝向自动镜像）")]
        public float[] ultDownSlashFrameRotation = new float[0];
        [Tooltip("终极甲下劈剑影逐帧前后层级（9 帧，1=画在身体后）")]
        public int[] ultDownSlashFrameBehind = new int[0];
        [Tooltip("终极甲下劈剑影层帧率。默认30")]
        public float ultDownSlashSaberFps = 30f;

        // ===== 猎鹰甲下劈·独立逐帧剑影（2026-12-07，Jump Zero Saber 8 帧）=====
        // 身体/盔甲按帧序 [0,1,2,3,4,5,5,6] 合成后已逐帧镜像为朝右；剑光用猎鹰专用
        // 8 帧（armors/falcon/down_slash_saber），但保持通用原始方向，不再镜像。
        // 偏移来自 falcon_downslash.html 的
        // tune JSON（工作台基准 (18,-4)，朝右时取负，等同工作台预览水平镜像），
        // 不污染 downSlashFrame*。
        [Tooltip("猎鹰甲下劈剑影逐帧 X 偏移 px（8 帧，加在 (18,-4) 基准上）")]
        public float[] falconDownSlashFrameOffsetX = new float[] { -9f, -17f, -34f, -34f, -36f, -12f, -14f, -8f };
        [Tooltip("猎鹰甲下劈剑影逐帧 Y 偏移 px（8 帧）")]
        public float[] falconDownSlashFrameOffsetY = new float[] { -24f, -5f, -4f, -6f, -3f, -2f, -2f, -29f };
        [Tooltip("猎鹰甲下劈剑影逐帧旋转角（8 帧，顺时针为正，随朝向自动镜像）")]
        public float[] falconDownSlashFrameRotation = new float[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        [Tooltip("猎鹰甲下劈剑影逐帧前后层级（8 帧，1=画在身体后）")]
        public int[] falconDownSlashFrameBehind = new int[] { 1, 1, 1, 0, 0, 0, 0, 0 };
        [Tooltip("猎鹰甲下劈剑影层帧率。默认30")]
        public float falconDownSlashSaberFps = 30f;

        // ===== 设置入口（2026-12-22 v140）=====
        [Tooltip("强制使用不依赖 ModMenu 的原生 Options 设置入口（1=即使装了 ModMenu 也用原生入口，仅用于测试；默认0）")]
        public int settingsMenuForceNative = 0;

        // ===== X8 独立血条（2026-12-07 v3 定稿，工作台验证后接入）=====
        [Tooltip("X8 血条总开关。1=显示 0=关闭")]
        public int x8HudEnabled = 1;
        [Tooltip("X8 血条基准倍数（1080p 基准；实机截图调小为 1.5，约为原一半）")]
        public float x8HudScale = 1.2617f;
        [Tooltip("X8 血条左上角 X 偏移 px（1080p 基准，随屏幕高度同比缩放）")]
        public float x8HudOffsetX = 20f;
        [Tooltip("X8 血条左上角 Y 偏移 px（1080p 基准，负值上移；-104=主绿血条对齐原生面具排）")]
        public float x8HudOffsetY = -104f;
        [Tooltip("X8 能量条填充比例（暂无独立能量，1=满 100）")]
        public float x8HudEnergyRatio = 1f;
        [Tooltip("接管期间隐藏原生大黄蜂血条渲染（只关渲染器，不改血量判定）。1=隐藏 0=保留")]
        public int x8HudHideNative = 1;
        [Tooltip("X8 血条相对原生锚点的屏幕像素 X 微调（负值左移，正值右移）。默认 -55")]
        public float x8HudAnchorShiftX = -55f;

        // ===== 终极甲 天星击（2026-12-04：原版完整复刻，伤害/冲刺距离可调）=====
        // 原版: giga_attack=I，穿终极甲才能放；0.33s起手(6帧@18fps,第5帧触发) →
        //       0.5s飞行(伤害99/判定96x60/无敌/3.4倍速冲刺) → 撞墙中断 或 400冲刺后摇。
        [Tooltip("天星击 总开关。1=开启(默认) 0=关闭")]
        public int novaStrikeEnabled = 1;
        [Tooltip("天星击 伤害（原版99）。HitInstance.DamageDealt")]
        public int novaStrikeDamage = 99;
        [Tooltip("天星击 冲刺距离（世界单位）。原版 dir=3.4x朝向约12单位；2026-12-05 用户要求略缩短→11（×1.5倍率实际位移16.5，速度33单位/秒）")]
        public float novaStrikeDashDistance = 11f;
        [Tooltip("天星击 判定时长秒（原版0.5s）")]
        public float novaStrikeDuration = 0.5f;
        [Tooltip("天星击 判定盒宽 px（原版 extents=48 → 96px 宽）")]
        public float novaStrikeHitboxWidthPx = 96f;
        [Tooltip("天星击 判定盒高 px（原版 extents=30 → 60px 高）")]
        public float novaStrikeHitboxHeightPx = 60f;
        [Tooltip("天星击 击退硬直（MagnitudeMultiplier）。默认0.5")]
        public float novaStrikeStun = 0.5f;
        [Tooltip("天星击起手时长秒（前4帧@18fps≈0.222s）")]
        public float novaStrikeWindup = 0.2222f;
        [Tooltip("天星击起手上升速度（世界单位/秒）。地面/空中都生效；0=不起跳；默认6为小跳")]
        public float novaStrikeGroundHopVy = 6f;
        [Tooltip("天星击起手前冲速度（世界单位/秒，方向触发即锁）。默认3；0=原地起手")]
        public float novaStrikeWindupForwardVx = 3f;
        [Tooltip("天星击起手位移衰减到0的时长秒。默认0.18；关重力后靠它限制高度/距离")]
        public float novaStrikeHopDuration = 0.18f;
        [Tooltip("天星击飞行段水平速度倍率（2026-12-05 用户要求提速）。默认1.5=36单位/秒；1=原版12单位/0.5秒")]
        public float novaStrikeSpeedMul = 1.5f;
        // ===== 【v61】普通X(裸甲)天星击：专属帧 + 能量消耗 =====
        [Tooltip("普通X(裸甲)天星击开关。1=开启(默认) 0=关闭，关闭时按C回退旧必杀动作")]
        public int bareXNovaEnabled = 1;

        // ===== Zero 升龙斩 Uppercut（2026-12-06：X6 原版四段状态机）=====
        // 原版：起手 0.1667s 站定 → velocity.y=-455(=0.56875×JUMP_SPEED 800) 上冲
        //       → Uppercut_intro 0.1333s / Loop 循环 → 下落 vy*=0.2 收招 0.1667s。
        // 2026-12-06 实测：0.56875 直接套到丝之歌宿主重力只有 rise=0.83（约普通跳 1/3），
        // 用户反馈"高度没变化/太矮"，故上冲倍率改为 1.0（≈2.57，普通跳高度）作为新的可见基准；
        // 四段时序、水平动量、顶点 ×0.2 收招全部不变。
        [Tooltip("升龙斩位移状态机总开关。1=开启 0=仅播贴图不位移")]
        public int uppercutEnabled = 1;
        [Tooltip("升龙斩起手站定时长秒（原版 Uppercut clip 0.1667s）")]
        public float uppercutWindup = 0.1667f;
        [Tooltip("升龙斩上冲初速 = JUMP_SPEED × 本倍率（实测调高到 1.0；原版源码比值为 0.56875）")]
        public float uppercutRiseVyRatio = 1.0f;
        [Tooltip("升龙斩自研上升重力（单位/s²，替代被宿主污染的 gravityScale）。h≈JUMP_SPEED²/(2×本值)")]
        public float uppercutRiseGravity = 55f;
        [Tooltip("升龙斩水平动量 = 走速 × 本倍率（原版 400/100=4；v119 实测 1.5 仍偏多，降到 1.0）")]
        public float uppercutMomentumMul = 1.0f;
        [Tooltip("升龙斩水平动量每帧衰减（原版 get_inertia 空中攻击 lerp 0.05）")]
        public float uppercutMomentumDecay = 0.05f;
        [Tooltip("升龙斩 intro 段时长秒（原版 Uppercut_intro 0.1333s）")]
        public float uppercutIntro = 0.1333f;
        [Tooltip("升龙斩 Loop 段安全上限秒（防宿主重力异常时无限悬停）")]
        public float uppercutLoopMax = 1.2f;
        [Tooltip("升龙斩下落时 vy / 水平动量衰减倍率（原版 0.2）")]
        public float uppercutFallCutMul = 0.2f;
        [Tooltip("升龙斩收招时长秒（原版 Uppercut_End 0.1667s）")]
        public float uppercutEnd = 0.1667f;
        [Tooltip("升龙斩上升段判定盒缩放（Uppercut_Loop 原版 pos24,-42/ext20,24；实测剑光比判定大，默认 1.4）")]
        public float uppercutHitboxScale = 1.4f;
        [Tooltip("升龙斩上升段判定盒竖直偏移像素（正=更靠头顶；剑光偏上可微调）")]
        public float uppercutHitboxOffsetYPx = 0f;

        // ===== 幻梦零状态（2026-12-21 用户定案：Zero 按 2 进入）=====
        [Tooltip("幻梦零状态总开关。1=开启 0=关闭")]
        public int genmuEnabled = 1;
        [Tooltip("进入幻梦零所需最低能量（默认 50，能量小于50无法进入）")]
        public int genmuEnterMinEnergy = 50;
        [Tooltip("幻梦零退出能量阈值（默认 1，能量低于1自动退出）")]
        public float genmuExitMinEnergy = 1f;
        [Tooltip("幻梦零状态每秒回复血量（默认 1）")]
        public int genmuHealPerSec = 1;
        [Tooltip("幻梦零状态每秒消耗能量（默认 10）")]
        public float genmuDrainPerSec = 10f;
        [Tooltip("幻梦零伤害规则：1=免疫1血伤害/2血变1血 0=关闭")]
        public int genmuDamageRules = 1;
        [Tooltip("幻梦零受击不进硬直/不播受击帧/直接无敌帧 1=开启")]
        public int genmuNoHitReact = 1;
        [Tooltip("幻梦零普通攻击放剑气伤害（默认 34）")]
        public int genmuWaveDamage = 34;
        [Tooltip("幻梦零剑气飞行速度（单位/秒）")]
        public float genmuWaveSpeed = 30f;
        [Tooltip("幻梦零剑气存活秒数")]
        public float genmuWaveLife = 1.2f;
        [Tooltip("空圆斩 360 度剑气数量（默认 12）")]
        public int genmuCircleWaveCount = 12;
        [Tooltip("空圆斩 360 度剑气伤害（默认 34）")]
        public int genmuCircleWaveDamage = 34;
        [Tooltip("空圆斩剑气起点距角色中心的剑光半径（像素；默认55，让剑气从剑光外圈释放）")]
        public float genmuCircleWaveRadiusPx = 55f;
        [Tooltip("空圆斩剑气存活秒数（默认0.6，短一点防连击堆积掉帧）")]
        public float genmuCircleWaveLife = 0.6f;
        [Tooltip("空圆斩剑气先飞多久再显示/判定（秒；默认0.04，参考落凤破）")]
        public float genmuCircleWaveHideAge = 0.04f;
        [Tooltip("幻梦零全屏攻击伤害（单按C，默认 50）")]
        public int genmuFullscreenDamage = 50;
        [Tooltip("幻梦零超大蓄力剑气伤害（默认 100）")]
        public int genmuChargedWaveDamage = 100;
        [Tooltip("幻梦零合成帧播放帧率（默认 30）")]
        public float genmuBodyFps = 30f;
        [Tooltip("上加特效攻击(大光剑剑气)释放延迟秒：对齐21帧pose挥剑帧f11≈0.37s")]
        public float genmuGigaReleaseDelay = 0.37f;
        [Tooltip("上加特效攻击大剑气飞行速度（单位/秒）")]
        public float genmuGigaWaveSpeed = 34f;
        [Tooltip("上加特效攻击大剑气存活秒数（决定飞行距离）")]
        public float genmuGigaWaveLife = 2.6f;
        [Tooltip("上加特效攻击大剑气伤害（默认100）")]
        public int genmuGigaWaveDamage = 100;
        [Tooltip("上加特效攻击大剑气发射点相对【屏幕中央】的Y像素偏移（剑气固定从屏幕中央发射，默认0）")]
        public float genmuGigaWaveYOffsetPx = 0f;
        [Tooltip("上加特效攻击大剑气判定盒宽度下限（世界单位，默认9.0；实际取 max(本值, 相机视野宽度*0.45) 保证横向覆盖大月牙全宽）")]
        public float genmuGigaWaveHitWidth = 9.0f;
        [Tooltip("上加特效攻击大剑气判定盒高度下限（世界单位，默认24.0；实际取 max(本值, 相机视野高度+6) 保证竖向穿屏）")]
        public float genmuGigaWaveHitHeight = 24.0f;
        [Tooltip("上加特效攻击释放期间锁输入/悬停的物理帧数（默认36≈0.72s覆盖21帧pose，期间不被其他输入打断）")]
        public int genmuGigaControlLockFrames = 36;
        // ===== 【v199】幻梦零 buster 独立动作模组（按「缚丝」射击，338.png + 064.png）=====
        [Tooltip("幻梦零 buster 开关：1=按缚丝射击 0=关闭（恢复原生缚丝）")]
        public int genmuBusterEnabled = 1;
        [Tooltip("幻梦零 buster 炮弹伤害（默认18）")]
        public int genmuBusterDamage = 54;
        [Tooltip("幻梦零 buster 炮弹飞行速度（默认36）")]
        public float genmuBusterSpeed = 36f;
        [Tooltip("幻梦零 buster 最小射击间隔秒（默认0.22，对齐立ちバスター5帧≈0.333s的连射节奏）")]
        public float genmuBusterInterval = 0.22f;
        [Tooltip("幻梦零气焰动画帧速（默认20fps=每帧0.05秒）")]
        public float genmuAuraFps = 20f;
        [Tooltip("幻梦零【站立】气焰Y像素偏移（默认44=内容贴脚底；站立帧内容贴图片底）")]
        public float genmuAuraYOffsetPx = 44f;
        [Tooltip("幻梦零【冲刺】气焰Y像素偏移（默认22；冲刺帧内容在图片上半部，内容底边贴人物脚底）")]
        public float genmuAuraDashYOffsetPx = 22f;
        [Tooltip("幻梦零【冲刺】气焰Y额外修正（默认-8；用户反馈冲刺气焰偏高，22-8=14px 贴脚底）")]
        public float genmuAuraDashYDeltaPx = -8f;
        [Tooltip("幻梦零气焰内容中心X修正像素（仅站立：站立内容偏左4.5px→+4.5；随朝向翻转）")]
        public float genmuAuraXCorrectPx = 4.5f;
        [Tooltip("幻梦零【冲刺】气焰X像素偏移（默认-10；负值=往后收，用户反馈冲刺气焰偏前；随朝向翻转）")]
        public float genmuAuraDashXOffsetPx = -10f;
        [Tooltip("灵丝升腾到顶贴天花板时人偶Y额外微调像素（默认0；180°旋转帧脚底已自动对齐碰撞盒顶面）")]
        public float silkAscentCeilingYOffsetPx = 0f;

        // ===== 普通 Zero 天照霸：程序化 6 条环绕光柱（先出效果，后续可换素材）=====
        [Tooltip("普通 Zero 天照霸环绕光柱总开关：1=开启（替换原单道光柱） 0=关闭（回退原单道光柱）")]
        public int tenshouhaPillarsEnabled = 1;
        [Tooltip("环绕光柱数量（截图=6）")]
        public int tenshouhaPillarCount = 6;
        [Tooltip("光柱环绕半径像素：人物为圆心，光柱沿圆周平移环绕（用户实测 260 离人物太远，收紧到人物周围 60）")]
        public float tenshouhaOrbitRadiusPx = 60f;
        [Tooltip("光柱环绕角速度（度/秒，360=约0.5秒从右扫到左；正=逆时针，负=顺时针）")]
        public float tenshouhaOrbitSpeedDegPerSec = 360f;
        [Tooltip("光柱基准宽度像素（6 条按 0.70~1.15 递增；用户要求再粗 3 倍 8→24）")]
        public float tenshouhaPillarBaseWidthPx = 24f;
        [Tooltip("光柱闪烁频率 Hz（各柱相位错开，视频里是缓慢明暗脉动）")]
        public float tenshouhaFlickerHz = 6f;
        [Tooltip("光柱基础不透明度 0~1（用户要求不降低不透明度，恢复 1.0；遮挡靠前后图层切换解决）")]
        public float tenshouhaPillarAlpha = 1f;
        [Tooltip("普通 Zero 天照霸环绕光柱每次命中伤害（默认10）")]
        public int tenshouhaPillarDamage = 10;
        [Tooltip("普通 Zero 天照霸环绕光柱出伤频率（次/秒，v153 默认6=每柱每1/6秒结算一次；各柱独立，不做跨柱伤害计数限制）")]
        public float tenshouhaPillarHitHz = 6f;

        // ===== 飞针挂圈复用 Zipline Attach 动作（2026-12-21）=====
        [Tooltip("飞针挂圈期间是否套用 Zipline Attach 挂索帧：1=开启 0=关闭")]
        public int harpoonZiplineEnabled = 1;
        [Tooltip("飞针挂圈的 Zipline 帧循环播放速率（帧/秒）")]
        public float harpoonZiplineFps = 12f;

        // ===== Zero 必杀技 Giga（2026-12-06：C+方向键三招）=====
        [Tooltip("Zero 必杀技总开关。1=开启 0=关闭")]
        public int zeroGigaEnabled = 1;
        [Tooltip("砸地前摇时长秒（三招共用）")]
        public float gigaSlamTime = 0.18f;
        [Tooltip("特效释放/判定持续秒（三招共用）")]
        public float gigaActiveTime = 0.9f;
        [Tooltip("收尾时长秒")]
        public float gigaRecoverTime = 0.2f;
        [Tooltip("【v34】Zero 特殊攻击每发/每个特效命中伤害50；按敌人碰到球的数量逐发结算（不再同敌一次必杀只算一次）")]
        public int gigaDamage = 50;
        [Tooltip("命中硬直")]
        public float gigaStun = 0.5f;
        [Tooltip("判定盒缩放倍率")]
        public float gigaHitboxScale = 1.0f;
        [Tooltip("天照霸光柱宽度像素")]
        public float gigaBeamWidthPx = 26f;
        [Tooltip("天照霸光柱高度像素（纵向极远）")]
        public float gigaBeamHeightPx = 900f;
        [Tooltip("真·灭闪光 地面垂直上射光弹数量（原版9枚）")]
        public int gigaMessenkouCount = 9;
        [Tooltip("真·灭闪光 光弹横向铺开范围（世界单位，越大间隔越远）")]
        public float gigaMessenkouSpread = 16f;
        [Tooltip("真·灭闪光 相邻弹出现时间间隔秒：中心先出、两边依次（0=同时）")]
        public float gigaMessenkouStagger = 0.055f;
        [Tooltip("落凤破 扇形弹数量")]
        public int gigaRakuhouhaCount = 9;
        [Tooltip("落凤破 扇形张角（度，绕竖直方向对称；180=完整上半圆，原版X4截图=180）")]
        public float gigaRakuhouhaSpreadDeg = 180f;
        [Tooltip("落凤破 单颗能量球直径像素（用户实测56太大，默认30）")]
        public float gigaRakuhouhaOrbPx = 30f;
        [Tooltip("落凤破 炮弹飞离人物后才显示的隐藏秒数（先飞一小段再显现，避免出生遮挡人物；默认0.10）")]
        public float gigaRakuhouhaHideTime = 0.10f;
        [Tooltip("落凤破 炮弹相对人物的 sortingOrder 偏移。负值会被地形遮挡；默认+2=人物前但贴身")]
        public int gigaRakuhouhaSortOffset = 2;
        [Tooltip("光弹/扇形弹单发宽度像素")]
        public float gigaShotWidthPx = 14f;
        [Tooltip("真·灭闪光 垂直光弹高度像素")]
        public float gigaShotHeightPx = 26f;
        [Tooltip("光弹/扇形弹飞行速度（世界单位/秒，原版较快）")]
        public float gigaShotSpeed = 26f;
        [Tooltip("炮弹 shot_20~23 四帧循环播放帧率")]
        public float gigaShotFps = 16f;
        [Tooltip("人物必杀动作 body_01~11 播放帧率（用户实测12太慢，默认18=动作约0.61s）")]
        public float gigaBodyFps = 18f;
        [Tooltip("必杀释放后第 N 物理帧解锁移动/允许被打断（无敌不缩短）。默认7")]
        public int gigaUnlockFrame = 7;
        // Zero 特殊攻击角色语音 ID10 的随机播放概率（0~1）。默认 1/8。
        public float zeroSpecialVoiceChance = 0.125f;
        // 【v71】Zero 特殊攻击武器音统一换成阿特拉织巢电梯离站音 weaver_lift_off_2d。
        // 绝对音量(0~1)，默认1.0=满音量(已绕过全局0.55衰减)；0=关闭。
        public float zeroSpecialLiftOffVolume = 1.0f;
        [Tooltip("地面升起特效 ground_15~19 播放帧率")]
        public float gigaGroundFxFps = 15f;
        [Tooltip("地面升起特效播放时长秒（播完即出炮弹）")]
        public float gigaGroundFxTime = 0.34f;
        [Tooltip("地面特效缩放倍率")]
        public float gigaGroundFxScale = 1.2f;

        // ===== 特效 =====
        // ===== 终极甲专属蓄力炮 Plasma Shot（2026-12-04）=====
        [Tooltip("终极甲 Plasma Shot 命中残留球伤害（原版3）")]
        public int plasmaBallDamage = 3;
        [Tooltip("终极甲 Plasma Shot 残留球寿命秒（原版2.0）")]
        public float plasmaBallLife = 2f;
        [Tooltip("终极甲 Plasma Shot 残留球再次伤害间隔（物理帧，原版linger_frames=5）")]
        public int plasmaBallLingerTicks = 5;

        [Tooltip("特效整体尺寸倍率")]
        public float fxScaleMul = 1.0f;

        // ===== 【2026-12-14 v58】能量系统 =====
        [Tooltip("能量上限。默认100")]
        public int energyMax = 100;
        [Tooltip("进游戏默认能量。默认10")]
        public float energyStart = 10f;
        [Tooltip("自然回复门槛：能量低于此值时每秒 +energyRegenPerSec，到达门槛即停。默认10")]
        public float energyRegenCap = 10f;
        [Tooltip("低于门槛时每秒自然回复。默认2")]
        public float energyRegenPerSec = 2f;
        [Tooltip("普通攻击命中敌人回能。默认5")]
        public float hitEnergyGain = 5f;
        [Tooltip("【2026-12-22】Zero 普通攻击命中敌人回能（含幻梦零状态，默认2）。X 仍用 hitEnergyGain；特殊攻击命中不回能")]
        public float zeroHitEnergyGain = 2f;
        [Tooltip("终极甲普通攻击命中回能（等离子球除外）。默认1")]
        public float ultimateHitGain = 1f;
        [Tooltip("换甲消耗（除终极甲）。默认10")]
        public float armorSwitchCost = 10f;
        [Tooltip("换终极甲消耗。默认50")]
        public float ultimateSwitchCost = 50f;
        [Tooltip("换终极甲所需最低能量（严格大于）。默认80")]
        public float ultimateUnlockEnergy = 80f;
        [Tooltip("换上终极甲时回复的生命（封顶 xMaxHp）。无限能量时不生效。默认10")]
        public int ultimateSwitchHeal = 10;
        [Tooltip("终极甲每秒持续消耗。默认5")]
        public float ultimateDrainPerSec = 5f;
        [Tooltip("猎鹰甲飞行每秒消耗。默认1")]
        public float falconFlightDrainPerSec = 1f;
        [Tooltip("猎鹰能量盾命中敌人额外消耗。默认1")]
        public float falconShieldHitCost = 1f;
        [Tooltip("猎鹰甲千兆攻击消耗。默认10")]
        public int falconGigaCost = 10;
        [Tooltip("忍者甲(影甲)千兆攻击消耗。默认10")]
        public int shadowGigaCost = 10;
        [Tooltip("Zero 特殊攻击(必杀)消耗。默认10")]
        public int zeroSpecialCost = 10;
        [Tooltip("【v61】普通X(裸甲)天星击每次消耗。默认50")]
        public int bareXNovaCost = 50;
        [Tooltip("秘籍(上上下下左右左右)是否已解锁。0=未解锁 1=永久解锁。由秘籍输入写回")]
        public int energyCheatUnlocked = 0;
        [Tooltip("无限能量开关（需先解锁秘籍）。1=无限 0=正常")]
        public int energyInfinite = 0;
        [Tooltip("秘籍触发音效索引：指向 AudioManager 里的洛克人音效名，留空=用默认。等用户试听后填")]
        public string energyCheatSound = "";

        // ===== 【2026-12-17 v96】X/Zero 独立能量 + Zero 后台回血 =====
        [Tooltip("【v96】X/Zero 能量分开计算：1=各自独立能量槽(默认) 0=回退共用单槽。切换角色时各自保留自己的能量")]
        public int splitEnergyByCharacter = 1;
        [Tooltip("【v96】Zero 后台回血：1=开启(默认) 0=关闭。Zero不在前台且在关卡内时，每隔一定秒数回1格血；阵亡(Hp<=0)不回")]
        public int zeroBackgroundHealEnabled = 1;
        [Tooltip("【v96】Zero 后台回血间隔秒数。默认3.0=每3秒+1格")]
        public float zeroBackgroundHealInterval = 3.0f;
        [Tooltip("【v96】Zero 后台回血每次格数。默认1")]
        public int zeroBackgroundHealAmount = 1;

        // 【v64 换终极甲入场特效】三层丝之歌原生特效叠加，全部走 tuning 方便实机调。
        [Tooltip("换终极甲入场特效总开关。默认1")]
        public int ultimateEntryFxEnabled = 1;
        [Tooltip("特效整体时长倍率（越大越慢）。默认1")]
        public float ultimateEntryTimeScale = 1f;
        [Tooltip("第4层 中心爆闪 缩放倍率（252x246原图）。默认1.8")]
        public float ultimateEntryCoreScale = 1.8f;
        [Tooltip("第3层 同心涟漪 缩放倍率（512x512原图）。默认1.2")]
        public float ultimateEntryRippleScale = 1.2f;
        [Tooltip("第2层 放射尖刺环 缩放倍率（502x493原图）。默认1.5")]
        public float ultimateEntrySpikeScale = 1.5f;
        [Tooltip("特效染色 R（0~1）。默认1=原生白。终极甲可染浅金 R1 G0.88 B0.5")]
        public float ultimateEntryTintR = 1f;
        [Tooltip("特效染色 G（0~1）。默认1")]
        public float ultimateEntryTintG = 1f;
        [Tooltip("特效染色 B（0~1）。默认1")]
        public float ultimateEntryTintB = 1f;

        // ===== v65 =====
        [Tooltip("【v65】裸X天星击伤害（终甲仍用 novaStrikeDamage=99）。默认70")]
        public int bareXNovaDamage = 70;
        [Tooltip("【v65】裸X天星击视觉缩放（只缩人偶显示，判定盒不变）。默认0.85 抵消128帧格放大")]
        public float novaStrikeVisualScale = 0.85f;

        [Tooltip("【v65】换回大黄蜂入场特效总开关。默认1")]
        public int hornetEntryFxEnabled = 1;
        [Tooltip("【v67】大黄蜂入场特效时长倍率（越大越慢；0.42≈2.4倍速，对齐洛克人换人节奏）。默认0.42")]
        public float hornetEntryTimeScale = 0.42f;
        [Tooltip("【v65】大黄蜂入场-发光层缩放。默认1.0")]
        public float hornetEntryGlowScale = 1.0f;
        [Tooltip("【v65】大黄蜂入场-silkBomb层缩放。默认0.9")]
        public float hornetEntrySilkBombScale = 0.9f;
        [Tooltip("【v65】大黄蜂入场-runeRage层缩放。默认0.7")]
        public float hornetEntryRuneRageScale = 0.7f;
        [Tooltip("【v65】大黄蜂入场-silkSphere层缩放。默认0.7")]
        public float hornetEntrySilkSphereScale = 0.7f;
        [Tooltip("【v65】大黄蜂入场特效染色 R。默认1=原生白")]
        public float hornetEntryTintR = 1f;
        [Tooltip("【v65】大黄蜂入场特效染色 G。默认1")]
        public float hornetEntryTintG = 1f;
        [Tooltip("【v65】大黄蜂入场特效染色 B。默认1")]
        public float hornetEntryTintB = 1f;

        // ===== v66 终极甲震撼增强 =====
        [Tooltip("【v66】终极甲涟漪/尖刺是否淡出。0=不淡出(保持不透明到结束,更震撼)。默认0")]
        public int ultimateEntryFadeOut = 0;
        [Tooltip("【v66】换终极甲镜头震动开关(原生BigShake,同Zero必杀)。默认1")]
        public int ultimateEntryShake = 1;
        [Tooltip("【v66】换终极甲加长时停时长(秒,原生FreezeMoment wait)。默认0.45")]
        public float ultimateEntryFreezeWait = 0.45f;
        [Tooltip("【v67】终极甲17帧入场时长倍率（越大越慢）。默认0.8")]
        public float ultimateEntry14DurationMul = 0.8f;
        [Tooltip("【v67】换终极甲只在特效触发那一下震动：BigShake 原生幅度不变，时长压到该秒数。默认0.08")]
        public float ultimateEntryShakeSeconds = 0.08f;
        [Tooltip("【v68】换终极甲入场动画版本：0=新15帧X4原版(默认，已去竖线前置帧+翻正方向)，1=旧v66 14帧混拼版。两套帧都内嵌，实时切。默认0")]
        public int ultimateEntryStyle = 0;
        [Tooltip("【v70】新入场每帧停留秒数。v70b设0.04用户仍嫌鬼畜，调为0.06；调大更慢。时停自动覆盖到播完。")]
        public float ultimateEntryFrameSeconds = 0.06f;
        [Tooltip("【v70】阿特拉织巢电梯音(weaver_lift_arrive)绝对音量(0~1)。默认1.0=满音量(已绕过全局0.55衰减)；0=关闭。终极甲与原生换甲音叠加。")]
        public float entryArriveSfxVolume = 1.0f;
        [Tooltip("【v71】换终极甲外放特效对全屏敌人造成的伤害。默认5；0=关闭。白闪帧(f09)触发一次，不回能。")]
        public int ultimateEntryBurstDamage = 5;

        // ===== v66 换大黄蜂增强 =====
        [Tooltip("【v66】大黄蜂入场-发光层持续时间(秒)。默认0.55(v65为0.30太短)")]
        public float hornetEntryGlowLife = 0.55f;
        [Tooltip("【v66】大黄蜂入场-不透明白闪遮罩(瞬间完全盖住人物,消除硬切)。默认1")]
        public int hornetEntryCoverEnabled = 1;
        [Tooltip("【v66】大黄蜂入场特效层级偏移(相对宿主身体,越大越靠前遮住人物)。默认20")]
        public int hornetEntrySortOffset = 20;
        [Tooltip("【v66】换回大黄蜂时停开关(原生FreezeMoment)。默认1")]
        public int hornetEntryFreezeEnabled = 1;
        [Tooltip("【v66】换回大黄蜂时停时长(秒)。默认0.35")]
        public float hornetEntryFreezeWait = 0.35f;

        // ===== v67 大黄蜂白闪完全覆盖 + 洛克人换人节奏 =====
        [Tooltip("【v67】大黄蜂白闪遮罩缩放倍率（192x192不透明圆盘）。默认1")]
        public float hornetEntryCoverScale = 1f;
        [Tooltip("【v67】大黄蜂白闪遮罩相对碰撞盒中心的Y偏移（世界单位，往上盖住头部/角）。默认0.22")]
        public float hornetEntryCoverOffsetY = 0.22f;
    }

    /// <summary>运行时单例：加载/热检测 tuning.json，各系统直接读 Values。</summary>
    public static class TuningConfig
    {
        private static ManualLogSource _log;
        private static string _path;
        private static DateTime _lastWrite;
        private static float _nextCheck;
        public static TuningValues Values { get; private set; } = new TuningValues();
        public static bool LoadedFromFile { get; private set; }

        /// <summary>下劈逐帧参数是否就绪：X/Y 偏移数组都非空且长度>=2。否则回退全局单一偏移。</summary>
        public static bool HasDownSlashFrameTune
        {
            get
            {
                var v = Values;
                return v != null && v.downSlashFrameOffsetX != null && v.downSlashFrameOffsetY != null
                    && v.downSlashFrameOffsetX.Length >= 2
                    && v.downSlashFrameOffsetY.Length >= v.downSlashFrameOffsetX.Length;
            }
        }

        /// <summary>取某帧剑影相对基准的 X/Y 偏移（px）。无逐帧参数时返回全局单一偏移。</summary>
        public static Vector2 GetDownSlashFrameOffset(int frameIndex)
        {
            var v = Values;
            if (!HasDownSlashFrameTune)
                return new Vector2(v.downSlashSaberOffsetXPx, v.downSlashSaberOffsetYPx);
            int i = Mathf.Clamp(frameIndex, 0, v.downSlashFrameOffsetX.Length - 1);
            return new Vector2(v.downSlashFrameOffsetX[i], v.downSlashFrameOffsetY[i]);
        }

        /// <summary>取某帧剑影旋转角（度，顺时针为正）。无逐帧参数返回 0。</summary>
        public static float GetDownSlashFrameRotation(int frameIndex)
        {
            var v = Values;
            var arr = v.downSlashFrameRotation;
            if (arr == null || arr.Length == 0) return 0f;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)];
        }

        /// <summary>取某帧剑影是否画在身体后。无逐帧参数返回 false。</summary>
        public static bool GetDownSlashFrameBehind(int frameIndex)
        {
            var v = Values;
            var arr = v.downSlashFrameBehind;
            if (arr == null || arr.Length == 0) return false;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)] != 0;
        }

        // ---- 升龙属性特效逐帧参数（v117，火电共用）----
        /// <summary>升龙属性特效逐帧参数是否就绪（X/Y 数组非空且长度>=2）。</summary>
        public static bool HasUppercutFxTune
        {
            get
            {
                var v = Values;
                return v != null && v.uppercutFxOffsetX != null && v.uppercutFxOffsetY != null
                    && v.uppercutFxOffsetX.Length >= 2
                    && v.uppercutFxOffsetY.Length >= v.uppercutFxOffsetX.Length;
            }
        }

        /// <summary>升龙属性特效某帧 X/Y 偏移（px，叠加在源码基准上）。fxMode=2 取电独立数组，其余取火。无逐帧参数返回 0。</summary>
        public static Vector2 GetUppercutFxOffset(int frameIndex, int fxMode = 1)
        {
            var v = Values;
            if (!HasUppercutFxTune) return Vector2.zero;
            float[] ax = fxMode == 2 ? v.uppercutFxOffsetXElec : v.uppercutFxOffsetX;
            float[] ay = fxMode == 2 ? v.uppercutFxOffsetYElec : v.uppercutFxOffsetY;
            if (ax == null || ay == null || ax.Length == 0) return Vector2.zero;
            int i = Mathf.Clamp(frameIndex, 0, ax.Length - 1);
            int j = Mathf.Clamp(frameIndex, 0, ay.Length - 1);
            return new Vector2(ax[i], ay[j]);
        }

        /// <summary>升龙属性特效某帧旋转角（度，顺时针为正）。fxMode=2 取电独立数组，其余取火。</summary>
        public static float GetUppercutFxRotation(int frameIndex, int fxMode = 1)
        {
            var v = Values;
            var arr = fxMode == 2 ? v.uppercutFxRotationElec : v.uppercutFxRotation;
            if (arr == null || arr.Length == 0) return 0f;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)];
        }

        /// <summary>升龙属性特效某帧是否画在身体后。fxMode=2 取电独立数组，其余取火。</summary>
        public static bool GetUppercutFxBehind(int frameIndex, int fxMode = 1)
        {
            var v = Values;
            var arr = fxMode == 2 ? v.uppercutFxBehindElec : v.uppercutFxBehind;
            if (arr == null || arr.Length == 0) return false;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)] != 0;
        }

        // ---- 终极甲下劈独立逐帧参数（朝右定稿，直接定位，不取负）----
        /// <summary>终甲下劈逐帧参数是否就绪（X/Y 数组非空且长度>=2）。</summary>
        public static bool HasUltDownSlashFrameTune
        {
            get
            {
                var v = Values;
                return v != null && v.ultDownSlashSaberX != null && v.ultDownSlashSaberY != null
                    && v.ultDownSlashSaberX.Length >= 2
                    && v.ultDownSlashSaberY.Length >= v.ultDownSlashSaberX.Length;
            }
        }

        /// <summary>终甲下劈某帧剑影的游戏 px 位置（相对脚底原点）。</summary>
        public static Vector2 GetUltDownSlashSaberPos(int frameIndex)
        {
            var v = Values;
            if (!HasUltDownSlashFrameTune) return new Vector2(18f, -4f);
            int i = Mathf.Clamp(frameIndex, 0, v.ultDownSlashSaberX.Length - 1);
            return new Vector2(v.ultDownSlashSaberX[i], v.ultDownSlashSaberY[i]);
        }

        public static float GetUltDownSlashFrameRotation(int frameIndex)
        {
            var v = Values;
            var arr = v.ultDownSlashFrameRotation;
            if (arr == null || arr.Length == 0) return 0f;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)];
        }

        public static bool GetUltDownSlashFrameBehind(int frameIndex)
        {
            var v = Values;
            var arr = v.ultDownSlashFrameBehind;
            if (arr == null || arr.Length == 0) return false;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)] != 0;
        }

        // ---- 猎鹰甲下劈独立逐帧参数（工作台 falcon_downslash.html，朝左调参，取负）----
        public static bool HasFalconDownSlashFrameTune
        {
            get
            {
                var v = Values;
                return v != null && v.falconDownSlashFrameOffsetX != null && v.falconDownSlashFrameOffsetY != null
                    && v.falconDownSlashFrameOffsetX.Length >= 2
                    && v.falconDownSlashFrameOffsetY.Length >= v.falconDownSlashFrameOffsetX.Length;
            }
        }

        public static Vector2 GetFalconDownSlashFrameOffset(int frameIndex)
        {
            var v = Values;
            if (!HasFalconDownSlashFrameTune) return new Vector2(18f, -4f);
            int i = Mathf.Clamp(frameIndex, 0, v.falconDownSlashFrameOffsetX.Length - 1);
            return new Vector2(v.falconDownSlashFrameOffsetX[i], v.falconDownSlashFrameOffsetY[i]);
        }

        public static float GetFalconDownSlashFrameRotation(int frameIndex)
        {
            var v = Values;
            var arr = v.falconDownSlashFrameRotation;
            if (arr == null || arr.Length == 0) return 0f;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)];
        }

        public static bool GetFalconDownSlashFrameBehind(int frameIndex)
        {
            var v = Values;
            var arr = v.falconDownSlashFrameBehind;
            if (arr == null || arr.Length == 0) return false;
            return arr[Mathf.Clamp(frameIndex, 0, arr.Length - 1)] != 0;
        }

        public static void Initialize(ManualLogSource log)
        {
            _log = log;
            // 插件目录 = 本 DLL 所在目录
            string dir = Path.GetDirectoryName(typeof(TuningConfig).Assembly.Location);
            _path = Path.Combine(dir ?? ".", "tuning.json");
            if (string.IsNullOrEmpty(dir))
            {
                // 兜底：BepInEx 5 固定相对结构
                _path = Path.Combine(Application.dataPath, "..", "BepInEx", "plugins",
                                     "megamanx-insilksong", "tuning.json");
            }

            if (!File.Exists(_path))
            {
                // 首次运行生成一份带注释的模板，方便直接编辑
                try
                {
                    string json = JsonUtility.ToJson(new TuningValues(), true);
                    File.WriteAllText(_path, json);
                    _log?.LogInfo($"[Tuning] 已生成默认调参表: {_path}");
                }
                catch (Exception e)
                {
                    _log?.LogWarning($"[Tuning] 无法生成调参表: {e.Message}");
                }
            }
            else Reload(true);

            // 游戏内 F7 手动重载（比等 mtime 轮询更快反馈）
            _nextCheck = Time.unscaledTime + 0.5f;
        }

        /// <summary>每帧调用；检测文件变化自动重载。开销极小（每 0.5s 一次 FileInfo）。</summary>
        public static void Tick()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 0.5f;
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path)) return;
            try
            {
                var wi = new FileInfo(_path);
                if (wi.LastWriteTimeUtc != _lastWrite) Reload(false);
            }
            catch (Exception e)
            {
                _log?.LogDebug($"[Tuning] 检测失败: {e.Message}");
            }
        }

        public static void Reload(bool silent)
        {
            try
            {
                string json = File.ReadAllText(_path);
                var loaded = JsonUtility.FromJson<TuningValues>(json);
                if (loaded == null) throw new Exception("JSON 解析为空");
                string rawJson = json ?? "";
                // 新增字段兜底：旧 tuning.json 缺字段时 JsonUtility 填 0，
                // 判定盒缩放 0 会让攻击完全失效，必须恢复默认值 1.0。
                if (loaded.meleeHitboxScale <= 0f) loaded.meleeHitboxScale = 1.0f;
                // 【v101】旧 tuning.json 缺该键时 JsonUtility 填 0，会把残影误关；显式写 0 仍可关闭。
                if (rawJson.IndexOf("dashAfterimageEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.dashAfterimageEnabled = 1;
                // 【v191】旧 JSON 缺键填 0，正好等于默认模式 0（原地拖尾+收拢）。
                if (rawJson.IndexOf("dashGhostMode", System.StringComparison.Ordinal) < 0)
                    loaded.dashGhostMode = 0;
                // 【v199】新增幻梦零 buster 旋钮：旧 JSON 缺键时 JsonUtility 填 0，
                // 会把开关误关 / 速度归零，缺键必须补默认值（显式写 0 仍可关闭/调整）。
                if (rawJson.IndexOf("genmuBusterEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.genmuBusterEnabled = 1;
                if (loaded.genmuBusterDamage <= 0) loaded.genmuBusterDamage = 54;
                if (loaded.genmuBusterSpeed <= 0f) loaded.genmuBusterSpeed = 36f;
                if (loaded.genmuBusterInterval <= 0f) loaded.genmuBusterInterval = 0.22f;
                // 【v187】高速退出条件新增旋钮：旧 JSON 缺键填 0，正好等于 X6 原版默认行为。
                if (rawJson.IndexOf("dashExitOnDoubleJump", System.StringComparison.Ordinal) < 0)
                    loaded.dashExitOnDoubleJump = 0;
                if (rawJson.IndexOf("dashExitOnDirectionRelease", System.StringComparison.Ordinal) < 0)
                    loaded.dashExitOnDirectionRelease = 0;
                // 【v104】旧 tuning.json 缺该键时 JsonUtility 填 0 会误把水体穿透关掉；显式写 0 仍可关闭。
                if (rawJson.IndexOf("projectileSoftWaterPassthrough", System.StringComparison.Ordinal) < 0)
                    loaded.projectileSoftWaterPassthrough = 1;
                // 【v100】旧 tuning.json 缺新键时 JsonUtility 填 0；判定缩放 0 会让横向三段斩失效，
                // 必须补默认值。布尔开关只在 JSON 文本完全没有该键时补 1，用户显式写 0 仍生效。
                if (loaded.zeroHorizontalSaberHitboxScale <= 0f) loaded.zeroHorizontalSaberHitboxScale = 1.30f;
                if (rawJson.IndexOf("zeroHorizontalSaberOffsetXPx", System.StringComparison.Ordinal) < 0)
                    loaded.zeroHorizontalSaberOffsetXPx = 8f;
                // 【v101】跳跃斩专用旋钮缺键兜底：缩放 0 会让 Air_slash 完全无判定。
                if (loaded.zeroAirSaberHitboxScale <= 0f) loaded.zeroAirSaberHitboxScale = 1.45f;
                if (rawJson.IndexOf("zeroAirSaberOffsetXPx", System.StringComparison.Ordinal) < 0)
                    loaded.zeroAirSaberOffsetXPx = 14f;
                if (rawJson.IndexOf("tinkFxExactHitPoint", System.StringComparison.Ordinal) < 0)
                    loaded.tinkFxExactHitPoint = 1;
                if (rawJson.IndexOf("propHitRecoilEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.propHitRecoilEnabled = 0;
                if (rawJson.IndexOf("ignoreHostDirectionalBlock", System.StringComparison.Ordinal) < 0)
                    loaded.ignoreHostDirectionalBlock = 1;
                // 【v50】旧 JSON 没有 hostBodyHeightOverride 键时 JsonUtility 填 0，
                // 0 会被当成"关闭覆盖" → 退回被 DLC 放大的碰撞盒高度 → 隔空打怪复发。
                // 缺键必须补 1.5（DLC 前的正确身高基准）；显式写 -1 才是"跟随真实碰撞盒"。
                if (rawJson.IndexOf("hostBodyHeightOverride", System.StringComparison.Ordinal) < 0)
                    loaded.hostBodyHeightOverride = 1.5f;
                // 【v205/v1.0.4】旧 JSON 缺 heroVisualScaleMul 键时 JsonUtility 填 0，
                // 0 会被 Mathf.Max(0.1f, ...) 夹成 0.1 让人偶缩成极小；缺键必须补默认 1.0。
                if (rawJson.IndexOf("heroVisualScaleMul", System.StringComparison.Ordinal) < 0)
                    loaded.heroVisualScaleMul = 1.0f;
                if (loaded.heroVisualScaleMul <= 0f) loaded.heroVisualScaleMul = 1.0f;
                // 【v98】Air_slash 剑光对齐：旧 JSON 缺键时 JsonUtility 填 0 会覆盖源码默认值，
                // 导致工作台调出的 (7,-14) 失效；仅当 JSON 文本完全没有这两个键时补默认值。
                // Y 用文本判定而不能用 <=0（默认 -14 本身就是负数）。
                if (rawJson.IndexOf("airSlashSaberOffsetXPx", System.StringComparison.Ordinal) < 0)
                    loaded.airSlashSaberOffsetXPx = 7f;
                if (rawJson.IndexOf("airSlashSaberOffsetYPx", System.StringComparison.Ordinal) < 0)
                    loaded.airSlashSaberOffsetYPx = -14f;
                if (loaded.dashSlashHitboxScale <= 0f) loaded.dashSlashHitboxScale = 1.0f;
                if (loaded.downSlashHitboxScale <= 0f) loaded.downSlashHitboxScale = 3.6f;
                // 【2026-12-05】新增下劈判定盒偏移/高度缩放：旧 JSON 缺键时分别为 0，
                // 高度缩放 0 会让 ext.y=0 直接 return（下劈完全无判定），必须补默认。
                if (loaded.downSlashHitboxHeightScale <= 0f) loaded.downSlashHitboxHeightScale = 1.35f;
                // 【2026-12-05】原生下劈判定盒高度缩放：旧 JSON 缺键填 0 会让判定盒被压扁，补默认 1.0。
                if (loaded.nativeDownSlashHeightScale <= 0f) loaded.nativeDownSlashHeightScale = 1.0f;
                if (rawJson.IndexOf("downSlashHitboxOffsetXPx", System.StringComparison.Ordinal) < 0)
                    loaded.downSlashHitboxOffsetXPx = 25f;
                if (loaded.projectileHitboxScale <= 0f) loaded.projectileHitboxScale = 1.0f;
                // 新增字段兜底：bool 用 int 表示，旧 JSON 缺字段=0 会被误当成"关闭"。
                // 但用户可能真写 0 来关闭，所以这里只在 JSON 文本里完全没有该键时补 1。
                // 下坠限速：旧 JSON 缺 maxFallSpeed 填 0 会让限速失效，默认 22。
                if (rawJson.IndexOf("maxFallSpeed", System.StringComparison.Ordinal) < 0)
                    loaded.maxFallSpeed = 22f;
                if (rawJson.IndexOf("fallSpeedLimitEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.fallSpeedLimitEnabled = 1;
                // 过门放行开关：旧 JSON 缺键填 0 会让修复失效，默认 1。
                if (rawJson.IndexOf("doorVelocityGateFix", System.StringComparison.Ordinal) < 0)
                    loaded.doorVelocityGateFix = 1;
                if (rawJson.IndexOf("doorHeroInPositionFix", System.StringComparison.Ordinal) < 0)
                    loaded.doorHeroInPositionFix = 1;
                if (rawJson.IndexOf("doorFacingFix", System.StringComparison.Ordinal) < 0)
                    loaded.doorFacingFix = 1;
                // 新增字段兜底：旧 JSON 缺 busterShotInterval 时为 0，恢复默认 0.12。
                if (loaded.busterShotInterval <= 0f) loaded.busterShotInterval = 0.12f;
                // 【2026-12-08 影甲手里剑】旧 JSON 缺键兜底。enabled 默认 1、月轮默认 1。
                if (rawJson.IndexOf("shadowShurikenEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.shadowShurikenEnabled = 1;
                if (rawJson.IndexOf("shadowShurikenSpeed", System.StringComparison.Ordinal) < 0)
                    loaded.shadowShurikenSpeed = 34f;
                if (loaded.shadowShurikenSpeed <= 0f) loaded.shadowShurikenSpeed = 34f;
                if (rawJson.IndexOf("shadowShurikenSpreadDeg", System.StringComparison.Ordinal) < 0)
                    loaded.shadowShurikenSpreadDeg = 3f;
                if (loaded.shadowShurikenSpreadDeg <= 0f) loaded.shadowShurikenSpreadDeg = 3f;
                if (rawJson.IndexOf("shadowShurikenFps", System.StringComparison.Ordinal) < 0)
                    loaded.shadowShurikenFps = 24f;
                if (loaded.shadowShurikenFps <= 0f) loaded.shadowShurikenFps = 24f;
                if (rawJson.IndexOf("shadowMoonEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonEnabled = 1;
                if (rawJson.IndexOf("shadowMoonOffsetBodyW", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonOffsetBodyW = 2.4f;
                if (rawJson.IndexOf("shadowMoonOffsetPx", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonOffsetPx = 62f;
                if (rawJson.IndexOf("shadowMoonOffsetYPx", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonOffsetYPx = -8f;
                if (rawJson.IndexOf("shadowMoonScale", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonScale = 1.5f;
                if (rawJson.IndexOf("shadowMoonHitSizePx", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonHitSizePx = 46f;
                if (rawJson.IndexOf("shadowMoonHitLife", System.StringComparison.Ordinal) < 0)
                    loaded.shadowMoonHitLife = 0.3f;
                if (rawJson.IndexOf("shadowWallClingNoSlide", System.StringComparison.Ordinal) < 0)
                    loaded.shadowWallClingNoSlide = 1;
                // 【v32】新键缺键回退
                if (rawJson.IndexOf("shadowSpikeImmunity", System.StringComparison.Ordinal) < 0)
                    loaded.shadowSpikeImmunity = 1;
                // 【v32→v35】用户实测确认：影甲默认应「禁用空中冲刺」。
                // 旧部署 JSON 写死 0（允许空冲），v35 起旧值 0 一律迁移到 1。
                // 若用户确实想放开空冲，可在 JSON 里显式写 2（非 0/1 的值不再被迁移）。
                if (rawJson.IndexOf("shadowDisableAirDash", System.StringComparison.Ordinal) < 0
                    || loaded.shadowDisableAirDash == 0)
                    loaded.shadowDisableAirDash = 1;
                if (rawJson.IndexOf("switchFreezeEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.switchFreezeEnabled = 1;
                if (loaded.switchFreezeWait <= 0f) loaded.switchFreezeWait = 0.10f;
                if (rawJson.IndexOf("shadowChargeSaber", System.StringComparison.Ordinal) < 0)
                    loaded.shadowChargeSaber = 1;
                if (rawJson.IndexOf("shadowEnkourin", System.StringComparison.Ordinal) < 0)
                    loaded.shadowEnkourin = 1;
                if (loaded.shadowEnkourinDuration <= 0f) loaded.shadowEnkourinDuration = 2.0f;
                if (loaded.shadowEnkourinFps <= 0f) loaded.shadowEnkourinFps = 18f;
                if (loaded.shadowEnkourinOrbitDegPerSec <= 0f) loaded.shadowEnkourinOrbitDegPerSec = 720f;
                if (rawJson.IndexOf("shadowEnkourinSpinDegPerSec", System.StringComparison.Ordinal) < 0)
                    loaded.shadowEnkourinSpinDegPerSec = -1080f;
                if (loaded.shadowEnkourinOrbitRadiusPx <= 0f) loaded.shadowEnkourinOrbitRadiusPx = 55f;
                if (loaded.shadowEnkourinChargeSeconds <= 0f) loaded.shadowEnkourinChargeSeconds = 0.55f;
                if (loaded.shadowEnkourinMoonIntroSeconds <= 0f) loaded.shadowEnkourinMoonIntroSeconds = 0.28f;
                if (loaded.shadowEnkourinMoonLoopFps <= 0f) loaded.shadowEnkourinMoonLoopFps = 14f;
                if (loaded.shadowEnkourinMoonScale <= 0f) loaded.shadowEnkourinMoonScale = 1.2f;
                if (loaded.shadowEnkourinHitSizePx <= 0f) loaded.shadowEnkourinHitSizePx = 56f;
                if (loaded.shadowEnkourinHitTicks <= 0) loaded.shadowEnkourinHitTicks = 3;
                if (rawJson.IndexOf("shadowEnkourinDamage", System.StringComparison.Ordinal) < 0)
                    loaded.shadowEnkourinDamage = 10;
                if (loaded.shadowEnkourinDamageMul <= 0f) loaded.shadowEnkourinDamageMul = 3f;
                if (rawJson.IndexOf("shadowEnkourinInvuln", System.StringComparison.Ordinal) < 0)
                    loaded.shadowEnkourinInvuln = 1;
                if (rawJson.IndexOf("floatSlowEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.floatSlowEnabled = 1;
                if (rawJson.IndexOf("windFloatSlowEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.windFloatSlowEnabled = 1;
                // 换人/阵亡特效开关：旧 JSON 缺键时补默认值（1=开启）。
                if (rawJson.IndexOf("switchInFxEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.switchInFxEnabled = 1;
                if (rawJson.IndexOf("deathRelayEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.deathRelayEnabled = 1;
                if (rawJson.IndexOf("deathReturnHornetOnBothDown", System.StringComparison.Ordinal) < 0)
                    loaded.deathReturnHornetOnBothDown = 1;
                if (rawJson.IndexOf("dialogueAutoRevertHornet", System.StringComparison.Ordinal) < 0)
                    loaded.dialogueAutoRevertHornet = 1;
                // 终极甲两个开关默认 0（关闭）；旧 JSON 缺键时 JsonUtility 已填 0，正好符合默认，
                // 无需补值。用户显式写 1 才开启。
                // 【1~4 外观键兼容】旧 JSON 没有 xArmorVisual 时，沿用 ultimateArmorVisual：
                // 旧值 1 = 终极甲 → 新值 3；旧值 0 = 裸 X → 新值 0。
                if (rawJson.IndexOf("xArmorVisual", System.StringComparison.Ordinal) < 0)
                    loaded.xArmorVisual = loaded.ultimateArmorVisual != 0 ? 3 : 0;
                // 【猎鹰甲能力】旧 JSON 缺键恢复默认（JsonUtility 会把缺省填 0）
                if (rawJson.IndexOf("falconFlightEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightEnabled = 1;
                if (rawJson.IndexOf("falconFlightEnterMinEnergy", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightEnterMinEnergy = 5;
                if (rawJson.IndexOf("falconFlightUnlimited", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightUnlimited = 1;
                if (loaded.falconFlightDuration <= 0f) loaded.falconFlightDuration = 5.0f;
                if (rawJson.IndexOf("falconFlightSoundVariant", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightSoundVariant = 0;
                if (loaded.falconFlightSpeed <= 0f) loaded.falconFlightSpeed = 14f;
                // 【2026-12-06】旧 JSON 缺键补齐；0 值是合法关闭项，必须看键名。
                if (rawJson.IndexOf("falconFlightBobAmplitude", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightBobAmplitude = 0.8f;
                if (rawJson.IndexOf("falconFlightBobHz", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightBobHz = 1.6f;
                if (rawJson.IndexOf("falconThrusterOffsetX", System.StringComparison.Ordinal) < 0)
                    loaded.falconThrusterOffsetX = 0.36f;
                if (rawJson.IndexOf("falconThrusterOffsetY", System.StringComparison.Ordinal) < 0)
                    loaded.falconThrusterOffsetY = 0.10f;
                if (rawJson.IndexOf("falconThrusterScale", System.StringComparison.Ordinal) < 0)
                    loaded.falconThrusterScale = 0.9f;
                if (rawJson.IndexOf("falconThrusterBehindBody", System.StringComparison.Ordinal) < 0)
                    loaded.falconThrusterBehindBody = 1;
                if (rawJson.IndexOf("falconThrusterComposite", System.StringComparison.Ordinal) < 0)
                    loaded.falconThrusterComposite = 1;
                if (rawJson.IndexOf("falconGigaEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaEnabled = 1;
                if (loaded.falconGigaDuration <= 0f) loaded.falconGigaDuration = 1.6f;
                if (loaded.falconGigaChargeSeconds <= 0f) loaded.falconGigaChargeSeconds = 0.8f;
                if (loaded.falconGigaFps <= 0f) loaded.falconGigaFps = 20f;
                // 【v201】波峰自动对齐释放，缺键回退 0 帧额外微调。
                if (rawJson.IndexOf("falconGigaSfxDelayFrames", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaSfxDelayFrames = 0;
                if (loaded.falconGigaUnlockFrame <= 0) loaded.falconGigaUnlockFrame = 7;
                if (rawJson.IndexOf("falconGigaSpearStorm", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaSpearStorm = 1;
                // 【v32 用户定案】玩家旧 JSON 已写死这些键，单纯改代码默认值不生效 → 迁移旧默认值到新值。
                if (rawJson.IndexOf("falconGigaSpearInterval", System.StringComparison.Ordinal) < 0
                    || Mathf.Abs(loaded.falconGigaSpearInterval - 0.12f) < 0.001f)
                    loaded.falconGigaSpearInterval = 0.16f;
                // 【v177】移除 v32 遗留的「PerWave==6 强制回退 4」：它使 v175 加发永久失效，
                // 与 Lanes=12 组合后每波只铺半屏 → 实测画面大片空荡。现仅缺键/非法值时兜底 6。
                if (rawJson.IndexOf("falconGigaSpearPerWave", System.StringComparison.Ordinal) < 0
                    || loaded.falconGigaSpearPerWave <= 0)
                    loaded.falconGigaSpearPerWave = 6;
                if (rawJson.IndexOf("falconGigaSpearSpeed", System.StringComparison.Ordinal) < 0
                    || Mathf.Abs(loaded.falconGigaSpearSpeed - 320f) < 0.5f)
                    loaded.falconGigaSpearSpeed = 180f;
                if (loaded.falconGigaSpearDamageMul <= 0f) loaded.falconGigaSpearDamageMul = 1.5f;
                if (rawJson.IndexOf("falconGigaSpearDamage", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaSpearDamage = 10;
                if (loaded.falconGigaSpearLife <= 0f) loaded.falconGigaSpearLife = 2.2f;
                if (loaded.falconGigaSpearSpreadPx <= 0f) loaded.falconGigaSpearSpreadPx = 260f;
                if (rawJson.IndexOf("falconGigaSpearFullScreen", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaSpearFullScreen = 1;
                if (rawJson.IndexOf("falconGigaSpearPattern", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaSpearPattern = 0;
                if (rawJson.IndexOf("falconGigaSpearScale", System.StringComparison.Ordinal) < 0
                    || Mathf.Abs(loaded.falconGigaSpearScale - 1.25f) < 0.001f)
                    loaded.falconGigaSpearScale = 0.70f;

                // 【v34】伤害平衡：旧部署 JSON 已写死 gigaDamage=14，必须迁移到50；
                // 其余 v34 新键缺键时由字段初始化器给默认值，这里再兜底钳制一次。
                if (rawJson.IndexOf("gigaDamage", System.StringComparison.Ordinal) < 0
                    || loaded.gigaDamage == 14)
                    loaded.gigaDamage = 50;
                if (loaded.xBusterNormalDamage <= 0) loaded.xBusterNormalDamage = 18;
                if (loaded.xCharge1Damage <= 0) loaded.xCharge1Damage = 25;
                if (loaded.xCharge2Damage <= 0) loaded.xCharge2Damage = 54;
                if (loaded.xUltimateCharge2Damage <= 0) loaded.xUltimateCharge2Damage = 70;
                if (loaded.shadowMoonDamage <= 0) loaded.shadowMoonDamage = 54;
                if (loaded.zeroSaberDamage <= 0) loaded.zeroSaberDamage = 34;
                if (loaded.falconGigaSpearLanes <= 0) loaded.falconGigaSpearLanes = 8;
                if (loaded.falconGigaSpearJitterPx < 0f) loaded.falconGigaSpearJitterPx = 24f;
                if (loaded.falconGigaSpearScaleVariance < 0f) loaded.falconGigaSpearScaleVariance = 0.18f;
                if (loaded.falconGigaSpearSpeedVariance < 0f) loaded.falconGigaSpearSpeedVariance = 0.12f;
                if (rawJson.IndexOf("falconFlightHazardInvuln", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightHazardInvuln = 1;
                if (rawJson.IndexOf("falconHazardStuckFix", System.StringComparison.Ordinal) < 0)
                    loaded.falconHazardStuckFix = 1;
                if (rawJson.IndexOf("falconShieldContactDamageEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldContactDamageEnabled = 1;
                if (loaded.falconShieldContactDamage <= 0) loaded.falconShieldContactDamage = 1;
                if (loaded.falconShieldContactInterval <= 0f) loaded.falconShieldContactInterval = 0.35f;
                if (loaded.falconShieldContactRadius <= 0f) loaded.falconShieldContactRadius = 1.1f;
                if (rawJson.IndexOf("falconSpearEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.falconSpearEnabled = 1;
                // 【猎鹰甲能量护盾·用户素材定稿 2026-12-06】旧 JSON 缺键恢复默认；
                // 缺省填 0 会毁尺寸/透明/倾角，需补回用户工作台确认值。
                if (rawJson.IndexOf("falconShieldEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldEnabled = 1;
                if (loaded.falconShieldScale <= 0f) loaded.falconShieldScale = 1.35f;
                if (loaded.falconShieldFps <= 0f) loaded.falconShieldFps = 12f;
                if (rawJson.IndexOf("falconShieldBackAlpha", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldBackAlpha = 1.0f;
                if (rawJson.IndexOf("falconShieldFrontAlpha", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldFrontAlpha = 1.0f;
                if (rawJson.IndexOf("falconShieldOffsetX", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldOffsetX = 0.05f;
                if (rawJson.IndexOf("falconShieldOffsetUpX", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldOffsetUpX = 0.05f;
                if (rawJson.IndexOf("falconShieldOffsetDownX", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldOffsetDownX = 0.05f;
                // 倾角缺省不能填 0：上飞 -30 / 下飞 22 是用户实测定稿，0 会让方向感丢失
                if (rawJson.IndexOf("falconShieldRotUp", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldRotUp = -30f;
                if (rawJson.IndexOf("falconShieldRotDown", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldRotDown = 22f;
                // 【2026-12-06】旧 JSON 没有 rotSign 键时 JsonUtility 会填 0 → 旋转全失效；
                // 必须补回 -1（严格等价工作台 Canvas 的 y 向下正角）。1=旧 tilt*dir 行为。
                if (rawJson.IndexOf("falconShieldRotSign", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldRotSign = -1f;
                // 缺键时 JsonUtility 填 0 会关掉对调；默认必须对调。
                if (rawJson.IndexOf("falconShieldSwapUpDown", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldSwapUpDown = 1;
                if (loaded.falconShieldPulseHz <= 0f) loaded.falconShieldPulseHz = 1.5f;
                if (loaded.switchInDurationMul <= 0f) loaded.switchInDurationMul = 1.0f;
                if (loaded.deathRelayInvulnSeconds < 0f) loaded.deathRelayInvulnSeconds = 1.0f;
                // 【2026-12-07 受击反馈】旧 JSON 缺键兜底（JsonUtility 会填 0）
                if (rawJson.IndexOf("xMaxHp", System.StringComparison.Ordinal) < 0)
                    loaded.xMaxHp = 30;
                if (loaded.xMaxHp < 1) loaded.xMaxHp = 30;
                if (rawJson.IndexOf("xHurtDamageScale", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtDamageScale = 0.5f;
                if (loaded.xHurtDamageScale <= 0f) loaded.xHurtDamageScale = 0.5f;
                // 【v81】受击伤害同步开关：旧 JSON 缺键默认 1（同步原作伤害）
                if (rawJson.IndexOf("xHurtDamageSyncNative", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtDamageSyncNative = 1;
                if (loaded.xHurtDamageSyncNative < 0 || loaded.xHurtDamageSyncNative > 1)
                    loaded.xHurtDamageSyncNative = 1;
                // 【v96】受击无敌时长 0.6→1.2：旧 JSON 有显式 0.6 时保留用户值；缺键/非法值补 1.2。
                if (rawJson.IndexOf("xHurtInvulnSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtInvulnSeconds = 1.2f;
                if (loaded.xHurtInvulnSeconds <= 0f) loaded.xHurtInvulnSeconds = 1.2f;
                // 【2026-12-22】蒸汽只扣血不传送：默认关闭(0)，仅作为可选设置存在
                if (rawJson.IndexOf("steamDamageOnlyNoTeleport", System.StringComparison.Ordinal) < 0)
                    loaded.steamDamageOnlyNoTeleport = 0;
                if (loaded.steamDamageOnlyNoTeleport < 0 || loaded.steamDamageOnlyNoTeleport > 1)
                    loaded.steamDamageOnlyNoTeleport = 0;
                if (rawJson.IndexOf("xHurtVisualEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtVisualEnabled = 1;
                if (rawJson.IndexOf("xHurtVisualSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtVisualSeconds = 0.28f;
                if (loaded.xHurtVisualSeconds <= 0f) loaded.xHurtVisualSeconds = 0.28f;
                if (rawJson.IndexOf("xHurtVolume", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtVolume = 2.0f;
                if (loaded.xHurtVolume <= 0f) loaded.xHurtVolume = 2.0f;
                if (rawJson.IndexOf("xHurtKnockbackEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtKnockbackEnabled = 1;
                if (loaded.xHurtKnockbackVelocity <= 0f) loaded.xHurtKnockbackVelocity = 10.0f;
                if (loaded.xHurtKnockbackUpRatio <= 0f) loaded.xHurtKnockbackUpRatio = 0.5f;
                if (rawJson.IndexOf("xHurtKnockbackSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtKnockbackSeconds = 0.26f;
                if (loaded.xHurtKnockbackSeconds <= 0f) loaded.xHurtKnockbackSeconds = 0.26f;
                if (rawJson.IndexOf("xHurtFreezeEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtFreezeEnabled = 1;
                if (loaded.xHurtFreezeScale <= 0f) loaded.xHurtFreezeScale = 1.0f;
                if (rawJson.IndexOf("xHurtFreezeTargetSpeed", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtFreezeTargetSpeed = 0.0001f;
                if (loaded.xHurtFreezeTargetSpeed < 0f) loaded.xHurtFreezeTargetSpeed = 0.0001f;
                if (rawJson.IndexOf("xHurtFreezeWait", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtFreezeWait = 0.18f;
                if (loaded.xHurtFreezeWait <= 0f) loaded.xHurtFreezeWait = 0.18f;
                if (rawJson.IndexOf("xHurtParticleEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtParticleEnabled = 1;
                if (rawJson.IndexOf("xHurtEffectFsmEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtEffectFsmEnabled = 1;
                if (rawJson.IndexOf("xHurtNativeTakeHit", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtNativeTakeHit = 1;
                // 【2026-12-07 第三轮震撼】新旋钮旧 JSON 缺键兜底
                if (rawJson.IndexOf("xHurtCameraShake", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtCameraShake = 1;
                if (rawJson.IndexOf("zeroUppercutLandingShake", System.StringComparison.Ordinal) < 0)
                    loaded.zeroUppercutLandingShake = 1;
                // 【v154】洛克人自带二段跳/攀墙：旧 JSON 缺键默认开启。
                if (rawJson.IndexOf("mmxNativeMovementEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.mmxNativeMovementEnabled = 1;
                if (loaded.mmxNativeMovementEnabled < 0 || loaded.mmxNativeMovementEnabled > 1)
                    loaded.mmxNativeMovementEnabled = 1;
                // 升龙特效层：默认回原版光剑升龙(0)。显式写 0=光剑 / 1=火焰 / 2=电柱，夹紧非法值。
                if (rawJson.IndexOf("uppercutElementFx", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElementFx = 0;
                if (loaded.uppercutElementFx < 0 || loaded.uppercutElementFx > 2) loaded.uppercutElementFx = 0;
                // 升龙属性轮换开关：默认关闭(0)，固定用 uppercutElementFx。
                if (rawJson.IndexOf("uppercutElementFxCycle", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElementFxCycle = 0;
                if (loaded.uppercutElementFxCycle < 0 || loaded.uppercutElementFxCycle > 1) loaded.uppercutElementFxCycle = 0;
                // 【v119】特效循环帧停留：旧 JSON 缺键默认 0.06，非法值回退。
                if (rawJson.IndexOf("uppercutElementFxLoopStep", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElementFxLoopStep = 0.06f;
                if (loaded.uppercutElementFxLoopStep < 0.02f || loaded.uppercutElementFxLoopStep > 0.5f)
                    loaded.uppercutElementFxLoopStep = 0.06f;
                // 【v128】属性升龙 DoT：三套伤害独立固定值，无任何倍率。旧 json 里的 *Mul 键一律忽略。
                // 火灼烧每tick 默认 12（独立固定值，与光剑伤害/骨钉无关）。
                if (rawJson.IndexOf("uppercutFireDotEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFireDotEnabled = 1;
                if (loaded.uppercutFireDotEnabled < 0 || loaded.uppercutFireDotEnabled > 1) loaded.uppercutFireDotEnabled = 1;
                if (rawJson.IndexOf("uppercutFireDotTicks", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFireDotTicks = 4;
                if (loaded.uppercutFireDotTicks < 0 || loaded.uppercutFireDotTicks > 20) loaded.uppercutFireDotTicks = 4;
                if (rawJson.IndexOf("uppercutFireDotTickDamage", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFireDotTickDamage = 12;
                if (loaded.uppercutFireDotTickDamage < 1 || loaded.uppercutFireDotTickDamage > 999) loaded.uppercutFireDotTickDamage = 12;
                if (rawJson.IndexOf("uppercutFireDotInterval", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFireDotInterval = 0.25f;
                if (loaded.uppercutFireDotInterval < 0.05f || loaded.uppercutFireDotInterval > 3f) loaded.uppercutFireDotInterval = 0.25f;
                if (rawJson.IndexOf("uppercutElectricDotEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElectricDotEnabled = 1;
                if (loaded.uppercutElectricDotEnabled < 0 || loaded.uppercutElectricDotEnabled > 1) loaded.uppercutElectricDotEnabled = 1;
                if (rawJson.IndexOf("uppercutElectricDotTicks", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElectricDotTicks = 3;
                if (loaded.uppercutElectricDotTicks < 0 || loaded.uppercutElectricDotTicks > 20) loaded.uppercutElectricDotTicks = 3;
                if (rawJson.IndexOf("uppercutElectricDotTickDamage", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElectricDotTickDamage = 12;
                if (loaded.uppercutElectricDotTickDamage < 0 || loaded.uppercutElectricDotTickDamage > 99) loaded.uppercutElectricDotTickDamage = 12;
                if (rawJson.IndexOf("uppercutElectricDotInterval", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutElectricDotInterval = 0.2f;
                if (loaded.uppercutElectricDotInterval < 0.05f || loaded.uppercutElectricDotInterval > 3f) loaded.uppercutElectricDotInterval = 0.2f;
                // 【v126】DoT 视觉特效旋钮缺键回退/夹紧
                if (rawJson.IndexOf("uppercutDotVisualEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutDotVisualEnabled = 1;
                if (loaded.uppercutDotVisualEnabled < 0 || loaded.uppercutDotVisualEnabled > 1) loaded.uppercutDotVisualEnabled = 1;
                if (rawJson.IndexOf("uppercutDotVisualScale", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutDotVisualScale = 1.0f;
                if (loaded.uppercutDotVisualScale < 0.2f || loaded.uppercutDotVisualScale > 5f) loaded.uppercutDotVisualScale = 1.0f;
                if (rawJson.IndexOf("uppercutDotVisualOffsetY", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutDotVisualOffsetY = 0.15f;
                if (loaded.uppercutDotVisualOffsetY < -3f || loaded.uppercutDotVisualOffsetY > 3f) loaded.uppercutDotVisualOffsetY = 0.15f;
                // 【v117】升龙属性特效逐帧参数（火电共用）：旧 JSON 缺键时 JsonUtility 给数组填 null，
                // 恢复成工作台导出的 8 帧默认；这样缺键与显式写值行为一致，不会静默失去对齐。
                if (rawJson.IndexOf("uppercutFxOffsetX", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxOffsetX = new TuningValues().uppercutFxOffsetX;
                if (rawJson.IndexOf("uppercutFxOffsetY", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxOffsetY = new TuningValues().uppercutFxOffsetY;
                if (rawJson.IndexOf("uppercutFxRotation", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxRotation = new TuningValues().uppercutFxRotation;
                if (rawJson.IndexOf("uppercutFxBehind", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxBehind = new TuningValues().uppercutFxBehind;
                // 【v120】电升龙独立 tune 缺键回退到代码默认（用户新调值）
                if (rawJson.IndexOf("uppercutFxOffsetXElec", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxOffsetXElec = new TuningValues().uppercutFxOffsetXElec;
                if (rawJson.IndexOf("uppercutFxOffsetYElec", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxOffsetYElec = new TuningValues().uppercutFxOffsetYElec;
                if (rawJson.IndexOf("uppercutFxRotationElec", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxRotationElec = new TuningValues().uppercutFxRotationElec;
                if (rawJson.IndexOf("uppercutFxBehindElec", System.StringComparison.Ordinal) < 0)
                    loaded.uppercutFxBehindElec = new TuningValues().uppercutFxBehindElec;
                if (rawJson.IndexOf("zeroGigaShakeSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.zeroGigaShakeSeconds = 0.2f;
                if (loaded.zeroGigaShakeSeconds <= 0f) loaded.zeroGigaShakeSeconds = 0.2f;
                if (rawJson.IndexOf("xHurtScalePunch", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtScalePunch = 1;
                if (rawJson.IndexOf("xHurtScalePunchFactor", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtScalePunchFactor = 1.18f;
                if (loaded.xHurtScalePunchFactor <= 1f) loaded.xHurtScalePunchFactor = 1.18f;
                if (rawJson.IndexOf("xHurtScalePunchSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.xHurtScalePunchSeconds = 0.14f;
                if (loaded.xHurtScalePunchSeconds <= 0f) loaded.xHurtScalePunchSeconds = 0.14f;
                // 下劈 pogo：旧 JSON 缺键时 JsonUtility 填 0，需要恢复默认值。
                // 开关 downSlashEnabled 默认 1 必须补（否则下劈被误关）。
                if (rawJson.IndexOf("downSlashEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.downSlashEnabled = 1;
                // 原生下劈默认开启：旧 JSON 无此键时 JsonUtility 填 0，必须补回 1。
                if (rawJson.IndexOf("downSlashUseNative", System.StringComparison.Ordinal) < 0)
                    loaded.downSlashUseNative = 1;
                if (loaded.downSlashBounceHollowKnight <= 0f) loaded.downSlashBounceHollowKnight = 18f;
                if (loaded.downSlashBounceSilksong <= 0f) loaded.downSlashBounceSilksong = 20f;
                if (loaded.downSlashWindow <= 0f) loaded.downSlashWindow = 0.35f;
                if (loaded.downSlashSaberFps <= 0f) loaded.downSlashSaberFps = 30f;
                if (loaded.ultDownSlashSaberFps <= 0f) loaded.ultDownSlashSaberFps = 30f;
                // 【2026-12-03 下蹲】旧 JSON 缺键时 JsonUtility 填 0，恢复默认。
                // 两个开关默认 1（开启）、速度阈值默认 0.6 —— 否则下蹲会被误关/让位失效。
                if (rawJson.IndexOf("crouchEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.crouchEnabled = 1;
                if (rawJson.IndexOf("crouchYieldToMove", System.StringComparison.Ordinal) < 0)
                    loaded.crouchYieldToMove = 1;
                if (rawJson.IndexOf("crouchMoveSpeedThreshold", System.StringComparison.Ordinal) < 0)
                    loaded.crouchMoveSpeedThreshold = 0.6f;
                // 【2026-12-05 十轮】新字段兜底：crouchHitboxHeightScale 旧 JSON 缺=0 会禁用，
                // 但 0 也是合法"禁用"值，故只在键缺失时补默认 0.65。
                if (rawJson.IndexOf("crouchHitboxHeightScale", System.StringComparison.Ordinal) < 0)
                    loaded.crouchHitboxHeightScale = 0.65f;
                if (rawJson.IndexOf("crouchHurtboxHeightScale", System.StringComparison.Ordinal) < 0)
                    loaded.crouchHurtboxHeightScale = loaded.crouchHitboxHeightScale;
                // 【v75】旧 JSON 无此键时默认开启下蹲躲避头顶攻击。
                if (rawJson.IndexOf("crouchDodgeOverhead", System.StringComparison.Ordinal) < 0)
                    loaded.crouchDodgeOverhead = 1;
                if (rawJson.IndexOf("crouchFrameOffsetXPx", System.StringComparison.Ordinal) < 0)
                    loaded.crouchFrameOffsetXPx = 0f;
                // 2026-12-06 新字段：旧 JSON 缺键时恢复默认，避免下蹲帧率退化为 1x。
                if (rawJson.IndexOf("crouchFpsMul", System.StringComparison.Ordinal) < 0)
                    loaded.crouchFpsMul = 3.0f;
                if (rawJson.IndexOf("gigaUnlockFrame", System.StringComparison.Ordinal) < 0)
                    loaded.gigaUnlockFrame = 7;
                if (rawJson.IndexOf("zeroSpecialVoiceChance", System.StringComparison.Ordinal) < 0)
                    loaded.zeroSpecialVoiceChance = 0.125f;
                if (loaded.zeroSpecialVoiceChance < 0f) loaded.zeroSpecialVoiceChance = 0f;
                if (loaded.zeroSpecialVoiceChance > 1f) loaded.zeroSpecialVoiceChance = 1f;
                // 【v71】Zero 特殊攻击武器音(weaver_lift_off)绝对音量，缺键默认1.0。
                if (rawJson.IndexOf("zeroSpecialLiftOffVolume", System.StringComparison.Ordinal) < 0)
                    loaded.zeroSpecialLiftOffVolume = 1.0f;
                loaded.zeroSpecialLiftOffVolume = Mathf.Clamp01(loaded.zeroSpecialLiftOffVolume);
                // 天星击：旧 JSON 缺键时 JsonUtility 填 0，恢复原版默认。
                if (rawJson.IndexOf("novaStrikeEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeEnabled = 1;
                if (loaded.novaStrikeDamage <= 0) loaded.novaStrikeDamage = 99;
                if (loaded.novaStrikeDashDistance <= 0f) loaded.novaStrikeDashDistance = 11f;
                if (loaded.novaStrikeDuration <= 0f) loaded.novaStrikeDuration = 0.5f;
                if (loaded.novaStrikeHitboxWidthPx <= 0f) loaded.novaStrikeHitboxWidthPx = 96f;
                if (loaded.novaStrikeHitboxHeightPx <= 0f) loaded.novaStrikeHitboxHeightPx = 60f;
                if (loaded.novaStrikeStun <= 0f) loaded.novaStrikeStun = 0.5f;
                if (loaded.novaStrikeWindup <= 0f) loaded.novaStrikeWindup = 0.2222f;
                // 天星击前摇位移：旧 JSON 无键时保持默认（不能让 JsonUtility 的 0 关掉起跳预备）。
                if (rawJson.IndexOf("novaStrikeGroundHopVy", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeGroundHopVy = 6f;
                if (rawJson.IndexOf("novaStrikeWindupForwardVx", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeWindupForwardVx = 3f;
                if (rawJson.IndexOf("novaStrikeHopDuration", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeHopDuration = 0.18f;
                // 2026-12-05 新增提速倍率：旧 JSON 缺键时保持 1.5（用户要求更快）。
                if (rawJson.IndexOf("novaStrikeSpeedMul", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeSpeedMul = 1.5f;
                // Plasma Shot 残留球：旧 JSON 缺键时恢复原版默认。
                if (loaded.plasmaBallDamage <= 0) loaded.plasmaBallDamage = 3;
                if (loaded.plasmaBallLife <= 0f) loaded.plasmaBallLife = 2f;
                if (loaded.plasmaBallLingerTicks <= 0) loaded.plasmaBallLingerTicks = 5;
                // 【v58 能量系统】旧 JSON 缺键兜底（JsonUtility 会填 0）。
                // 关键字段：上限/默认/回能/门槛不能为 0，否则能量系统失效或锁死。
                if (rawJson.IndexOf("energyMax", System.StringComparison.Ordinal) < 0)
                    loaded.energyMax = 100;
                if (loaded.energyMax <= 0) loaded.energyMax = 100;
                if (rawJson.IndexOf("energyStart", System.StringComparison.Ordinal) < 0)
                    loaded.energyStart = 10f;
                if (rawJson.IndexOf("energyRegenCap", System.StringComparison.Ordinal) < 0)
                    loaded.energyRegenCap = 10f;
                if (rawJson.IndexOf("energyRegenPerSec", System.StringComparison.Ordinal) < 0)
                    loaded.energyRegenPerSec = 2f;
                if (rawJson.IndexOf("hitEnergyGain", System.StringComparison.Ordinal) < 0)
                    loaded.hitEnergyGain = 5f;
                if (rawJson.IndexOf("zeroHitEnergyGain", System.StringComparison.Ordinal) < 0)
                    loaded.zeroHitEnergyGain = 2f;
                if (rawJson.IndexOf("ultimateHitGain", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateHitGain = 1f;
                if (rawJson.IndexOf("armorSwitchCost", System.StringComparison.Ordinal) < 0)
                    loaded.armorSwitchCost = 10f;
                if (rawJson.IndexOf("ultimateSwitchCost", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateSwitchCost = 50f;
                if (rawJson.IndexOf("ultimateUnlockEnergy", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateUnlockEnergy = 80f;
                if (rawJson.IndexOf("ultimateSwitchHeal", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateSwitchHeal = 10;
                if (rawJson.IndexOf("ultimateDrainPerSec", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateDrainPerSec = 5f;
                if (rawJson.IndexOf("falconFlightDrainPerSec", System.StringComparison.Ordinal) < 0)
                    loaded.falconFlightDrainPerSec = 1f;
                if (rawJson.IndexOf("falconShieldHitCost", System.StringComparison.Ordinal) < 0)
                    loaded.falconShieldHitCost = 1f;
                if (rawJson.IndexOf("falconGigaCost", System.StringComparison.Ordinal) < 0)
                    loaded.falconGigaCost = 10;
                if (rawJson.IndexOf("shadowGigaCost", System.StringComparison.Ordinal) < 0)
                    loaded.shadowGigaCost = 10;
                if (rawJson.IndexOf("zeroSpecialCost", System.StringComparison.Ordinal) < 0)
                    loaded.zeroSpecialCost = 10;
                // 【v61】普通X天星击：缺键兜底
                if (rawJson.IndexOf("bareXNovaEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.bareXNovaEnabled = 1;
                if (rawJson.IndexOf("bareXNovaCost", System.StringComparison.Ordinal) < 0)
                    loaded.bareXNovaCost = 50;
                // 【v64】换终极甲入场特效：缺键兜底（旧 tuning.json 没有这些键）
                if (rawJson.IndexOf("ultimateEntryFxEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryFxEnabled = 1;
                if (rawJson.IndexOf("ultimateEntryTimeScale", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryTimeScale = 1f;
                if (rawJson.IndexOf("ultimateEntryCoreScale", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryCoreScale = 1.8f;
                if (rawJson.IndexOf("ultimateEntryRippleScale", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryRippleScale = 1.2f;
                if (rawJson.IndexOf("ultimateEntrySpikeScale", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntrySpikeScale = 1.5f;
                // 染色三通道：缺键补 1（原生白）；用户显式写 0 表示去掉该通道，不用 <=0 判断。
                if (rawJson.IndexOf("ultimateEntryTintR", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryTintR = 1f;
                if (rawJson.IndexOf("ultimateEntryTintG", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryTintG = 1f;
                if (rawJson.IndexOf("ultimateEntryTintB", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryTintB = 1f;
                // 【v65】裸X天星击伤害=70 / 视觉缩放=0.85；缺键兜底。
                if (rawJson.IndexOf("bareXNovaDamage", System.StringComparison.Ordinal) < 0)
                    loaded.bareXNovaDamage = 70;
                if (rawJson.IndexOf("novaStrikeVisualScale", System.StringComparison.Ordinal) < 0)
                    loaded.novaStrikeVisualScale = 0.85f;
                // 【v65】换大黄蜂入场特效：缺键兜底。
                if (rawJson.IndexOf("hornetEntryFxEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryFxEnabled = 1;
                if (rawJson.IndexOf("hornetEntryTimeScale", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryTimeScale = 0.42f;
                if (rawJson.IndexOf("hornetEntryGlowScale", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryGlowScale = 1.0f;
                if (rawJson.IndexOf("hornetEntrySilkBombScale", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntrySilkBombScale = 0.9f;
                if (rawJson.IndexOf("hornetEntryRuneRageScale", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryRuneRageScale = 0.7f;
                if (rawJson.IndexOf("hornetEntrySilkSphereScale", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntrySilkSphereScale = 0.7f;
                if (rawJson.IndexOf("hornetEntryTintR", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryTintR = 1f;
                if (rawJson.IndexOf("hornetEntryTintG", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryTintG = 1f;
                if (rawJson.IndexOf("hornetEntryTintB", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryTintB = 1f;
                // 【v66】终极甲震撼 + 大黄蜂增强：缺键兜底。
                if (rawJson.IndexOf("ultimateEntryFadeOut", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryFadeOut = 0;
                if (rawJson.IndexOf("ultimateEntryShake", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryShake = 1;
                if (loaded.ultimateEntryFreezeWait <= 0f) loaded.ultimateEntryFreezeWait = 0.45f;
                if (loaded.ultimateEntry14DurationMul <= 0f) loaded.ultimateEntry14DurationMul = 0.8f;
                if (loaded.ultimateEntryShakeSeconds <= 0f) loaded.ultimateEntryShakeSeconds = 0.08f;
                // 【v68】换甲动画版本：0=新15帧(默认)/1=旧14帧；缺键 JsonUtility 已填0。夹紧非法值。
                if (loaded.ultimateEntryStyle < 0 || loaded.ultimateEntryStyle > 1) loaded.ultimateEntryStyle = 0;
                // 【v70c】新入场每帧秒数，缺键兜底 0.06。
                if (rawJson.IndexOf("ultimateEntryFrameSeconds", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryFrameSeconds = 0.06f;
                if (loaded.ultimateEntryFrameSeconds <= 0f) loaded.ultimateEntryFrameSeconds = 0.06f;
                // 【v70】电梯音音量：0=合法(关闭)，只有缺键才兜底 1.0。
                if (rawJson.IndexOf("entryArriveSfxVolume", System.StringComparison.Ordinal) < 0)
                    loaded.entryArriveSfxVolume = 1.0f;
                if (loaded.entryArriveSfxVolume < 0f || loaded.entryArriveSfxVolume > 1f)
                    loaded.entryArriveSfxVolume = Mathf.Clamp01(loaded.entryArriveSfxVolume);
                // 【v71】换甲外放全屏伤害，缺键默认5。
                if (rawJson.IndexOf("ultimateEntryBurstDamage", System.StringComparison.Ordinal) < 0)
                    loaded.ultimateEntryBurstDamage = 5;
                if (loaded.ultimateEntryBurstDamage < 0) loaded.ultimateEntryBurstDamage = 0;
                if (loaded.hornetEntryGlowLife <= 0f) loaded.hornetEntryGlowLife = 0.55f;
                if (rawJson.IndexOf("hornetEntryCoverEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryCoverEnabled = 1;
                if (loaded.hornetEntrySortOffset <= 0) loaded.hornetEntrySortOffset = 20;
                if (rawJson.IndexOf("hornetEntryFreezeEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.hornetEntryFreezeEnabled = 1;
                if (loaded.hornetEntryFreezeWait <= 0f) loaded.hornetEntryFreezeWait = 0.35f;
                // 【v67】新键缺键兜底。
                if (loaded.hornetEntryTimeScale <= 0f) loaded.hornetEntryTimeScale = 0.42f;
                if (loaded.hornetEntryCoverScale <= 0f) loaded.hornetEntryCoverScale = 1f;
                if (loaded.hornetEntryCoverOffsetY < 0f) loaded.hornetEntryCoverOffsetY = 0.22f;
                // 【v86】Zero 拼刀：旧 JSON 缺键默认开启（JsonUtility 填 0 会误关）。
                if (rawJson.IndexOf("zeroParryEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.zeroParryEnabled = 1;
                if (rawJson.IndexOf("zeroParryReflectRanged", System.StringComparison.Ordinal) < 0)
                    loaded.zeroParryReflectRanged = 1;
                if (loaded.zeroParryInvulnSeconds <= 0f) loaded.zeroParryInvulnSeconds = 0.7f;
                if (loaded.zeroParryFreezeWait <= 0f) loaded.zeroParryFreezeWait = 0.04f;
                // 【v96】拼刀补强音效：缺键默认开启(JsonUtility 填 0 会误关)，音量/变体补默认。
                if (rawJson.IndexOf("zeroParrySfxEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.zeroParrySfxEnabled = 1;
                if (loaded.zeroParrySfxVolume <= 0f) loaded.zeroParrySfxVolume = 2.5f;
                if (loaded.zeroParrySfxVariant < 0 || loaded.zeroParrySfxVariant > 2)
                    loaded.zeroParrySfxVariant = 0;
                // 【v96】能量分槽 + Zero 后台回血：开关缺键默认开启，间隔/格数补默认。
                if (rawJson.IndexOf("splitEnergyByCharacter", System.StringComparison.Ordinal) < 0)
                    loaded.splitEnergyByCharacter = 1;
                if (rawJson.IndexOf("zeroBackgroundHealEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.zeroBackgroundHealEnabled = 1;
                if (loaded.zeroBackgroundHealInterval <= 0f) loaded.zeroBackgroundHealInterval = 3.0f;
                if (loaded.zeroBackgroundHealAmount <= 0) loaded.zeroBackgroundHealAmount = 1;
                // 【2026-12-21 幻梦零】旧 tuning.json 缺键补默认：开关默认开、数值补默认。
                if (rawJson.IndexOf("genmuEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.genmuEnabled = 1;
                if (rawJson.IndexOf("genmuDamageRules", System.StringComparison.Ordinal) < 0)
                    loaded.genmuDamageRules = 1;
                if (rawJson.IndexOf("genmuNoHitReact", System.StringComparison.Ordinal) < 0)
                    loaded.genmuNoHitReact = 1;
                if (loaded.genmuHealPerSec <= 0) loaded.genmuHealPerSec = 1;
                if (loaded.genmuDrainPerSec <= 0f) loaded.genmuDrainPerSec = 10f;
                if (rawJson.IndexOf("genmuEnterMinEnergy", System.StringComparison.Ordinal) < 0)
                    loaded.genmuEnterMinEnergy = 50;
                if (rawJson.IndexOf("genmuExitMinEnergy", System.StringComparison.Ordinal) < 0)
                    loaded.genmuExitMinEnergy = 1f;
                if (loaded.genmuWaveDamage <= 0) loaded.genmuWaveDamage = 34;
                if (loaded.genmuWaveSpeed <= 0f) loaded.genmuWaveSpeed = 30f;
                if (loaded.genmuWaveLife <= 0f) loaded.genmuWaveLife = 1.2f;
                if (loaded.genmuCircleWaveCount <= 0) loaded.genmuCircleWaveCount = 12;
                if (loaded.genmuCircleWaveDamage <= 0) loaded.genmuCircleWaveDamage = 34;
                if (rawJson.IndexOf("genmuCircleWaveRadiusPx", System.StringComparison.Ordinal) < 0) loaded.genmuCircleWaveRadiusPx = 55f;
                if (rawJson.IndexOf("genmuCircleWaveLife", System.StringComparison.Ordinal) < 0) loaded.genmuCircleWaveLife = 0.6f;
                if (rawJson.IndexOf("genmuCircleWaveHideAge", System.StringComparison.Ordinal) < 0) loaded.genmuCircleWaveHideAge = 0.04f;
                if (loaded.genmuFullscreenDamage <= 0) loaded.genmuFullscreenDamage = 50;
                if (loaded.genmuChargedWaveDamage <= 0) loaded.genmuChargedWaveDamage = 100;
                if (loaded.genmuBodyFps <= 0f) loaded.genmuBodyFps = 30f;
                if (loaded.genmuGigaReleaseDelay <= 0f) loaded.genmuGigaReleaseDelay = 0.37f;
                if (loaded.genmuGigaWaveSpeed <= 0f) loaded.genmuGigaWaveSpeed = 34f;
                if (loaded.genmuGigaWaveLife <= 0f) loaded.genmuGigaWaveLife = 2.6f;
                if (loaded.genmuGigaWaveDamage <= 0) loaded.genmuGigaWaveDamage = 100;
                // 剑气固定从屏幕中央发射，Y偏移默认0（缺键 JsonUtility 已填0，符合默认）。
                if (loaded.genmuGigaWaveHitWidth <= 0f) loaded.genmuGigaWaveHitWidth = 9.0f;
                if (loaded.genmuGigaWaveHitHeight <= 0f) loaded.genmuGigaWaveHitHeight = 24.0f;
                if (loaded.genmuGigaControlLockFrames <= 0) loaded.genmuGigaControlLockFrames = 36;
                if (loaded.genmuAuraFps <= 0f) loaded.genmuAuraFps = 20f;
                if (rawJson.IndexOf("genmuAuraYOffsetPx", System.StringComparison.Ordinal) < 0)
                    loaded.genmuAuraYOffsetPx = 44f;
                if (rawJson.IndexOf("genmuAuraDashYOffsetPx", System.StringComparison.Ordinal) < 0)
                    loaded.genmuAuraDashYOffsetPx = 22f;
                // 负默认值：JsonUtility 缺键填 0 会丢掉修正，必须按缺键显式补回。
                if (rawJson.IndexOf("genmuAuraDashYDeltaPx", System.StringComparison.Ordinal) < 0)
                    loaded.genmuAuraDashYDeltaPx = -8f;
                if (rawJson.IndexOf("genmuAuraXCorrectPx", System.StringComparison.Ordinal) < 0)
                    loaded.genmuAuraXCorrectPx = 4.5f;
                if (rawJson.IndexOf("genmuAuraDashXOffsetPx", System.StringComparison.Ordinal) < 0)
                    loaded.genmuAuraDashXOffsetPx = -10f;
                if (rawJson.IndexOf("silkAscentCeilingYOffsetPx", System.StringComparison.Ordinal) < 0)
                    loaded.silkAscentCeilingYOffsetPx = 0f;
                // 普通 Zero 天照霸环绕光柱：旧 tuning.json 缺键时 JsonUtility 填 0 会误关/尺寸为 0，
                // 只在键完全不存在时补源码默认值；用户显式写 0 仍可关闭。
                if (rawJson.IndexOf("tenshouhaPillarsEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.tenshouhaPillarsEnabled = 1;
                if (loaded.tenshouhaPillarCount <= 0) loaded.tenshouhaPillarCount = 6;
                if (loaded.tenshouhaOrbitRadiusPx <= 0f) loaded.tenshouhaOrbitRadiusPx = 60f;
                if (loaded.tenshouhaOrbitSpeedDegPerSec == 0f) loaded.tenshouhaOrbitSpeedDegPerSec = 360f;
                if (loaded.tenshouhaPillarBaseWidthPx <= 0f) loaded.tenshouhaPillarBaseWidthPx = 24f;
                if (loaded.tenshouhaFlickerHz <= 0f) loaded.tenshouhaFlickerHz = 6f;
                // alpha 用户要求不降（1.0）；缺键仍是 0 → JsonUtility 填 0，这里补 1.0。
                if (rawJson.IndexOf("tenshouhaPillarAlpha", System.StringComparison.Ordinal) < 0)
                    loaded.tenshouhaPillarAlpha = 1f;
                // 天照霸光柱伤害/出伤频率：旧 tuning.json 缺键时补默认 10 / 6Hz（v153 提高频率）。
                if (rawJson.IndexOf("tenshouhaPillarDamage", System.StringComparison.Ordinal) < 0)
                    loaded.tenshouhaPillarDamage = 10;
                if (rawJson.IndexOf("tenshouhaPillarHitHz", System.StringComparison.Ordinal) < 0)
                    loaded.tenshouhaPillarHitHz = 6f;
                // 飞针挂圈 Zipline：缺键补默认（enabled=1, fps=12）。
                if (rawJson.IndexOf("harpoonZiplineEnabled", System.StringComparison.Ordinal) < 0)
                    loaded.harpoonZiplineEnabled = 1;
                if (loaded.harpoonZiplineFps <= 0f) loaded.harpoonZiplineFps = 12f;
                // 秘籍解锁/无限开关默认 0（缺键 JsonUtility 已填 0，符合默认）。
                Values = loaded;
                ApplyEnergyCheatGate();
                _lastWrite = new FileInfo(_path).LastWriteTimeUtc;
                LoadedFromFile = true;
                if (!silent) _log?.LogInfo($"[Tuning] 已热重载: {_path}");
            }
            catch (Exception e)
            {
                // 解析失败保留上一份有效值，绝不把游戏改坏
                _log?.LogWarning($"[Tuning] 重载失败（保留旧值）: {e.Message}");
            }
        }

        /// <summary>
        /// 【数字键 1~4】设置 X 外观盔甲并立即写回 tuning.json。
        /// 写回后同步 _lastWrite，避免 0.5s 后的 mtime 轮询把内存选择重新读回去。
        /// </summary>
        public static void SetXArmorVisual(int value)
        {
            int v = Mathf.Clamp(value, 0, 3);
            Values.xArmorVisual = v;
            Values.ultimateArmorVisual = v == 3 ? 1 : 0;
            try
            {
                if (string.IsNullOrEmpty(_path)) return;
                string json = JsonUtility.ToJson(Values, true);
                File.WriteAllText(_path, json);
                _lastWrite = new FileInfo(_path).LastWriteTimeUtc;
                LoadedFromFile = true;
                _log?.LogInfo($"[Tuning] X armor visual -> {v} (saved: {_path})");
            }
            catch (Exception e)
            {
                // 写失败不影响内存切换，只记录警告
                _log?.LogWarning($"[Tuning] 无法保存 X armor visual: {e.Message}");
            }
        }

        /// <summary>
        /// 【v185】秘籍门禁：秘籍关闭（energyCheatUnlocked==0）时，
        /// 所有能量设置旋钮强制回到代码默认值，且「能量设置」页在菜单中隐藏。
        /// 仅关闭「无限能量」开关（秘籍仍开）不会触发本门禁。
        /// </summary>
        public static void ApplyEnergyCheatGate()
        {
            if (Values == null || Values.energyCheatUnlocked != 0) return;
            var d = new TuningValues();
            Values.energyMax = d.energyMax;
            Values.energyStart = d.energyStart;
            Values.energyRegenCap = d.energyRegenCap;
            Values.energyRegenPerSec = d.energyRegenPerSec;
            Values.hitEnergyGain = d.hitEnergyGain;
            Values.ultimateHitGain = d.ultimateHitGain;
            Values.armorSwitchCost = d.armorSwitchCost;
            Values.ultimateSwitchCost = d.ultimateSwitchCost;
            Values.ultimateUnlockEnergy = d.ultimateUnlockEnergy;
            Values.ultimateDrainPerSec = d.ultimateDrainPerSec;
            Values.falconFlightDrainPerSec = d.falconFlightDrainPerSec;
            Values.falconShieldHitCost = d.falconShieldHitCost;
            Values.falconGigaCost = d.falconGigaCost;
            Values.shadowGigaCost = d.shadowGigaCost;
            Values.zeroSpecialCost = d.zeroSpecialCost;
            Values.bareXNovaCost = d.bareXNovaCost;
            Values.energyInfinite = 0;
        }

        /// <summary>
        /// 【v55】把当前内存里的 Values 持久化到 tuning.json，并同步 _lastWrite
        /// 避免 0.5s 后的 mtime 轮询把刚改的值读回去。供 ModMenu 原生设置页调用。
        /// </summary>
        public static void SaveSettings()
        {
            try
            {
                if (string.IsNullOrEmpty(_path)) return;
                string json = JsonUtility.ToJson(Values, true);
                File.WriteAllText(_path, json);
                _lastWrite = new FileInfo(_path).LastWriteTimeUtc;
                LoadedFromFile = true;
                _log?.LogInfo("[Tuning] 设置已保存到 tuning.json");
            }
            catch (Exception e)
            {
                _log?.LogWarning($"[Tuning] 保存设置失败: {e.Message}");
            }
        }

        /// <summary>供配置管理器/按键调用，打印当前生效值。</summary>
        public static void Dump()
        {
            _log?.LogInfo($"[Tuning] 当前值: {JsonUtility.ToJson(Values)}");
        }
    }
}
