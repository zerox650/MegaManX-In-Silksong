using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// TerraKnight 式角色渲染接管。
///
/// 核心思路（与图集对齐替换完全不同）：
///  1. 每帧把 Hornet 本体 MeshRenderer.forceRenderingOff = true —— 只关绘制，
///     不动 enabled / GameObject / PlayMaker FSM / 碰撞 / 刚体，游戏逻辑照常跑。
///  2. 用一个常驻 SpriteRenderer 人偶，锚定到 HeroController 碰撞盒脚底，
///     读 cState 自行决定播 idle/run/jump/attack 哪套帧。
///  3. 素材来自 BakedSpriteSheet（我们烘焙好的独立 RGBA 精灵表），
///     完全不需要对齐 Hornet 的 tk2d 图集。
///
/// 参考：TerraKnight TerraMod.cs:2731-2742 / TerraPlayerSprite.cs:359-858。
/// </summary>
public sealed class HeroVisualController : MonoBehaviour
{
    private ManualLogSource _log;
    public static HeroVisualController Instance { get; private set; }

    /// <summary>
    /// 【2026-12-05 最终潜跃】过场由 FinalDiveOverride 直接接管宿主 hornet 的 SpriteRenderer，
    /// 此时自绘人偶必须让位，否则同一个 X 会叠两层。只在过场活跃期置 true。
    /// </summary>
    public bool ExternalDollHidden { get; set; }

    /// <summary>
    /// 【2026-12-05 BOSS 房间人偶消失修复】过场（Lace 入场/战吼）会把宿主
    /// MeshRenderer.enabled=false 表示"游戏想隐藏主角"，PosePlayer 据此 SetActive(false)
    /// 人偶 → 用户实测进 BOSS 房间人物消失约 3 秒。FinalDiveOverride 守卫期间置 true，
    /// 强制忽略该信号保持人偶显示（大黄蜂本体仍由 forceRenderingOff 隐藏）。
    /// </summary>
    public bool ForceDollVisible { get; set; }

    /// <summary>
    /// 【2026-12-05 BOSS 房间闪回守卫】自绘人偶当前是否真的在显示。
    /// FinalDiveOverride 在过场结束后靠这个判断"新场景的人偶已接管"，
    /// 才释放守卫（关自绘层 + 恢复宿主 renderer + 解除本体强制隐藏）。
    /// 注意必须看 GameObject.activeSelf，不能只看 _takeover（切场景瞬间
    /// HeroController.instance 为 null，PosePlayer 早退会 SetActive(false)）。
    /// </summary>
    public bool IsDollVisible => _doll != null && _doll.activeSelf;

    /// <summary>
    /// 【2026-12-05 最终潜跃】外部过场释放接管后立刻重绘一次。
    /// FinalDiveOverride 在 HeroVisualController 之后 AddComponent，其 LateUpdate 同帧最后执行；
    /// 若只在 End() 里把 ExternalDollHidden 置 false，自绘人偶要到下一帧 PosePlayer 才显示，
    /// 中间会闪一帧原生大黄蜂（用户实测「进 BOSS 房间先变回大黄蜂再变回洛克人」）。
    /// </summary>
    public void RedrawNow()
    {
        if (_takeover) PosePlayer();
    }

    // 【2026-12-05 BOSS 房间闪回根治】宿主过场（Lace emerge / wet_land 等）会在
    // LateUpdate 之后重新启用大黄蜂本体 MeshRenderer，导致我们每帧 LateUpdate 的
    // forceRenderingOff 被"慢一拍"覆盖 → 画面闪回大黄蜂。守卫窗口/定时压制都治标。
    // 正解：挂 Camera.onPreCull（渲染管线最晚阶段，晚于所有 Update/LateUpdate/Animator），
    // 只要接管开着，就把 hero 本体所有 MeshRenderer 强制 off —— 渲染时永远是 X。
    private bool _preCullHooked;
    private float _flashLogAt;
    private int _flashRestoreCount;
    // 【v45】即死重生期显示锁定诊断（只打一次，避免刷屏）
    private bool meshHiddenLogged;
    // 【v48】蒸汽即死死亡演出对象（Knight Steam Death(Clone)）独立缓存：
    // 它存活可跨过 2.6s 守卫期，守卫期一结束 _sceneHornetRenderers 会被清空，
    // 若只靠它压，death clone 会重新露出。此数组接管期全程压制，交还时才清空。
    private Renderer[] _hazardDeathRenderers = System.Array.Empty<Renderer>();

    // 【BOSS 房间闪回·全场景兜底】过场会临时创建独立的大黄蜂对象（不在 HeroController
    // 层级下），且可能是 SpriteRenderer —— 只压玩家本体 MeshRenderer 抓不到。
    // 低频扫描全场景名字含 hornet 的 Renderer（含 SpriteRenderer），缓存后每帧压制。
    private float _hornetScanAt;
    private Renderer[] _sceneHornetRenderers = System.Array.Empty<Renderer>();
    private float _sceneDumpAt;

    // 【v161 性能根治】OnPreCull 每个相机每帧调用，旧版每次都 GetComponentsInChildren<MeshRenderer>(true)
    // 造成接管态持续掉帧。改为缓存 hero 层级 MeshRenderer，0.1s 低频刷新，每帧只压缓存数组。
    private MeshRenderer[] _cachedHeroMeshes = System.Array.Empty<MeshRenderer>();
    private float _heroMeshScanAt;
    private HeroController _cachedMeshOwner;

    // 【2026-12-05 大白蜂攻击特效消失根治】接管期间 OnPreCull 会把 hero 本体/子级
    // 以及全场景 hornet Renderer 设 forceRenderingOff=true；交还渲染时必须逐个还原，
    // 否则切回大黄蜂后她的攻击月牙 mesh 永远 off（日志实证：交还后攻击特效消失）。
    // 只记录"我们真正改成 off 的"renderer，避免把本就 off 的对象误开。
    private readonly System.Collections.Generic.HashSet<Renderer> _suppressedRenderers =
        new System.Collections.Generic.HashSet<Renderer>();

    private void HookPreCull()
    {
        if (_preCullHooked) return;
        Camera.onPreCull += OnPreCullSuppressHornet;
        _preCullHooked = true;
    }

    // OnDestroy 里的 preCull 反注册见文件末尾的 OnDestroy()。

    private void OnPreCullSuppressHornet(Camera cam)
    {
        if (!_takeover) return;                 // 玩家没接管：大黄蜂正常显示
        // 【2026-12-22 菜单卡顿根治】回主菜单/初始化页后 _takeover 仍为 true，
        // 旧版每帧在 Menu_Title 里重新压制 161 个 MeshRenderer（日志实测 3 秒 161 次），
        // 菜单完全不需要隐藏大黄蜂。非游玩场景直接跳过，回到关卡自动恢复压制。
        if (MegaManXPlugin.InMenuOrInit()) return;
        // 潜跃期间 ExternalDollHidden=true 也不能放行：自绘层是独立 GameObject，
        // 本体 mesh 全程都该隐藏（宿主过场可能在渲染阶段把它点亮）。
        var hero = HeroController.instance;
        if (hero == null) return;
        // 【v161】缓存 hero 层级 MeshRenderer，避免每相机每帧全层级组件扫描。
        if (_cachedMeshOwner != hero || Time.unscaledTime >= _heroMeshScanAt)
        {
            _heroMeshScanAt = Time.unscaledTime + 0.1f;
            _cachedMeshOwner = hero;
            _cachedHeroMeshes = hero.GetComponentsInChildren<MeshRenderer>(true);
        }
        var meshes = _cachedHeroMeshes;
        int restored = 0;
        for (int i = 0; i < meshes.Length; i++)
        {
            var m = meshes[i];
            if (m == null) continue;
            if (m.forceRenderingOff) continue;  // 已经是 off，跳过
            m.forceRenderingOff = true;         // 宿主刚恢复的，这里在渲染前压回去
            _suppressedRenderers.Add(m);        // 交还时逐个还原
            restored++;
        }

        // 【全场景兜底】BOSS 房间过场会临时创建独立大黄蜂对象（名字含 hornet），
        // 不在 HeroController 层级下、可能是 SpriteRenderer。低频扫描一次，缓存后每帧压制。
        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        // 【2026-12-06 场景地板消失修复】这段按名字压制只对 BOSS/潜跃过场场景必要
        // （历史实证闪回源只在 Abyss_* 过场临时创建的独立大黄蜂对象）。此前对所有场景
        // 生效，把普通场景里名字含 hornet 的场景装饰（如 Song_20b 带大黄蜂浮雕的地板）
        // 误压 → 用户实测换洛克人后脚下地板消失、切回大黄蜂恢复。
        // 非过场场景：清空缓存、完全不扫，场景素材一律不碰。
        bool needSceneSweep = scene == "Abyss_Cocoon" ||
                              scene.StartsWith("Abyss_", System.StringComparison.Ordinal) ||
                              scene == "Last_Dive_Return";
        // 【v46 蒸汽重生显示根治】原生即死重生(HAZARD RELOAD)会在 HeroController 层级之外
        // 重建一套独立大黄蜂渲染（日志铁证：命中后 hero 层级 re-suppressed=0、initialized 仅1次，
        // 但画面大黄蜂+洛克人同时出现）。此前扫描只在 Abyss_* 过场场景开启，普通场景(Library_02)
        // 完全不扫 → 抓不到这套独立对象。现在即死重生守卫期内对所有场景开启扫描。
        bool hazardRespawnSweep = NovaInvulnShared.RespawnGuard;
        if (!needSceneSweep && !hazardRespawnSweep && _sceneHornetRenderers.Length != 0)
            _sceneHornetRenderers = System.Array.Empty<Renderer>();
        if ((needSceneSweep || hazardRespawnSweep) && Time.unscaledTime >= _hornetScanAt)
        {
            // 【v48】蒸汽即死死亡演出对象（Knight Steam Death(Clone)）是短暂、间断生成的，
            // 0.25s 低频扫描会漏掉刚实例化又即将销毁的它。守卫期(2.6s)内高频扫描兜住。
            _hornetScanAt = Time.unscaledTime + (hazardRespawnSweep ? 0.05f : 0.25f);
            var all = UnityEngine.Object.FindObjectsOfType<Renderer>(false);
            var list = new System.Collections.Generic.List<Renderer>();
            var deathList = new System.Collections.Generic.List<Renderer>();
            var names = new System.Collections.Generic.Dictionary<string, int>();
            foreach (var r in all)
            {
                if (r == null) continue;
                string go = r.gameObject.name;
                // 只记录当前仍可见的渲染器（诊断用）
                if (r.enabled && !r.forceRenderingOff)
                {
                    if (names.ContainsKey(go)) names[go]++; else names[go] = 1;
                }
                // 【v48 蒸汽死亡演出根治】原生即死会 Instantiate 独立的大黄蜂死亡对象
                // （日志铁证：Knight Steam Death(Clone)，存活约2.5s，名字不含 hornet、
                // 也不是 hero 根节点）→ 绕过 v46 hornet 扫描 + v47 enabled setter 双封锁，
                // 叠在洛克人上 → "大黄蜂+洛克人同屏"。精确匹配名字压掉。
                bool isHornet = go.IndexOf("hornet", System.StringComparison.OrdinalIgnoreCase) >= 0;
                bool isSteamDeath = go.IndexOf("Steam Death", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    go.IndexOf("Knight Steam", System.StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isHornet && !isSteamDeath) continue;
                // 排除我们自己的 X 人偶 + FinalDive 自绘层
                if (go.IndexOf("MegaManX", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
                // 【v46 防地板消失】普通场景重生期扫描：只压带 Animator 的角色对象，
                // 名字含 hornet 的场景装饰（浮雕地板等无 Animator）绝不碰 —— 历史 bug 就是误压地板。
                // Steam Death 是精确的角色死亡演出对象，名字已足够特化，跳过 actor 判据。
                if (isHornet && !isSteamDeath && hazardRespawnSweep && !needSceneSweep)
                {
                    bool actor = r.GetComponent<Animator>() != null ||
                                 (r.transform.parent != null && r.transform.parent.GetComponent<Animator>() != null);
                    if (!actor) continue;
                }
                list.Add(r);
                // v48: steam death 单独进持久数组，跨守卫期压制（不随 sceneHornet 清空）
                if (isSteamDeath) deathList.Add(r);
            }
            _sceneHornetRenderers = list.ToArray();
            if (deathList.Count > 0) _hazardDeathRenderers = deathList.ToArray();

            // BOSS 房间 或 即死重生守卫期：低频 dump 一次可见渲染器名字，一锤定音定位闪回对象
            if ((scene == "Abyss_Cocoon" || hazardRespawnSweep) && Time.unscaledTime >= _sceneDumpAt)
            {
                _sceneDumpAt = Time.unscaledTime + 0.5f;
                var sb = new System.Text.StringBuilder();
                foreach (var kv in names)
                    sb.Append(kv.Key).Append('(').Append(kv.Value).Append(") ");
                _log?.LogInfo($"[MMX][FLASHdiag] {(hazardRespawnSweep ? "hazardRespawn" : "cocoon")} visible renderers: {sb}");
            }
        }
        for (int i = 0; i < _sceneHornetRenderers.Length; i++)
        {
            var r = _sceneHornetRenderers[i];
            if (r == null || r.forceRenderingOff) continue;
            r.forceRenderingOff = true;
            _suppressedRenderers.Add(r);        // 交还时逐个还原
            restored++;
        }

        // 【v48】蒸汽死亡演出对象(Knight Steam Death(Clone))每帧压制，跨守卫期。
        // 它存活可超 2.6s，守卫期结束 _sceneHornetRenderers 清空后这里继续兜住，
        // 直到对象被原生销毁（Unity null）才丢弃缓存。
        if (_hazardDeathRenderers.Length != 0)
        {
            var keep = new System.Collections.Generic.List<Renderer>(_hazardDeathRenderers.Length);
            for (int i = 0; i < _hazardDeathRenderers.Length; i++)
            {
                var r = _hazardDeathRenderers[i];
                if (r == null) continue;        // 原生已销毁 → 丢弃
                keep.Add(r);
                if (r.forceRenderingOff) continue;
                r.forceRenderingOff = true;
                _suppressedRenderers.Add(r);
                restored++;
            }
            _hazardDeathRenderers = keep.ToArray();
        }

        // 低频诊断：如果确实有宿主反复恢复，记录（不写文件，走主日志）
        _flashRestoreCount += restored;
        if (Time.unscaledTime >= _flashLogAt + 3f)
        {
            _flashLogAt = Time.unscaledTime;
            _log?.LogInfo($"[MMX][FLASHdiag] preCull re-suppressed {_flashRestoreCount} meshes (scene={scene}, hornetScene={_sceneHornetRenderers.Length})");
            _flashRestoreCount = 0;
        }
    }

    // 人偶本体 + 剑光叠加层 + 特效层
    private GameObject _doll;
    private SpriteRenderer _renderer;
    private GameObject _overlayObject;       // Zero 挥剑剑光层（Code Red 里叠在身体上的独立 AnimatedSprite）
    private SpriteRenderer _overlayRenderer;
    private GameObject _fxObject;
    private SpriteRenderer _fxRenderer;

    // 特效帧播放：图集切片后逐帧推进，不再整张显示
    private Sprite[] _fxFrames;
    private float _fxFrameFloat;
    private float _fxTimer;          // 剩余显示时间（<=0 隐藏）
    private float _fxFps;            // 特效播放帧率
    // 【炮口双层特效】源码 Muzzle(front) + Muzzle_Back(back) 是两个独立 AnimatedSprite：
    //   EntityPlayer_X.tscn Lv2/Lv3 同时播放 buster_3/buster_4 的 front+back。
    // 旧实现只有一个 renderer，永远缺"角色身后那一层月牙环"（用户 X4 参考图铁证）。
    private GameObject _fxBackObject;
    private SpriteRenderer _fxBackRenderer;
    // 【2026-12-08 X6 影子甲】蓄力円月輪外圈专用独立层（不占用炮口 front/back 层）
    private GameObject _moonFxObject;
    private SpriteRenderer _moonFxRenderer;
    private Sprite[] _moonFrames;
    private float _moonTimer;
    private float _moonFrameFloat;
    // 【2026-12-21】幻梦零觉醒气焰：常驻叠加层，挂在人偶背后（sortingOrder 更低）。
    // 站立4帧/冲刺4帧，仅幻梦零状态显示，4帧循环。
    private GameObject _auraObject;
    private SpriteRenderer _auraRenderer;
    private Sprite[] _auraStandFrames;
    private Sprite[] _auraDashFrames;
    private float _auraFrameFloat;
    // 【v7】月牙视觉/独立判定共用同一朝向与落点；生成时锁定，保证视觉与判定严格同源。
    private bool _moonFacingRight = true;
    private Vector2 _moonWorldPos;
    private Sprite[] _fxBackFrames;
    private float _fxBackFrameFloat;
    // 一次性特效发射瞬间锁定的相对偏移（Godot px，Y 向下）。行走时 vx 抖动会让
    // ShootPose() 在 Idle/Run 间横跳，导致炮口位置每帧变 → 实机"炮口特效抖动"。
    // 锁定后整个特效生命周期内偏移不变，只跟随角色根节点平移。
    private Vector2? _fxLockedOffsetPx;
    // 【2026-12-01 炮口朝左反向修复】炮口火花是左右不对称图（蓝色月牙在左、开口朝右），
    // 朝左时必须水平镜像；而斩击命中火花(zero_saber_slash)径向对称、不该翻。
    // 由 SpawnEffect 按文件名判定，UpdateEffect 依此决定 scale.x 是否乘 dir。
    private bool _fxFlipWithDir;
    // 【2026-12-02 攀墙射击】X6 源码 Entity_Player_X_Weapon_manager.gd:275-278：
    //   WALLSLIDING/WALLCLING 时 bullet.BulletDire = PlayerDirection * -1
    //   —— 枪口火花朝"背离墙"一侧开，而不是朝人偶面朝方向（面朝=朝墙）。
    // 炮口特效的水平镜像因此要反向；普通状态保持原样。
    private bool _fxAgainstFacing;

    // 蓄力环绕光球（x_charge_fx 第 0 行粒子 / 第 1 行光球），常驻显示
    private Sprite[] _chargeGlowFrames;
    private Sprite[] _chargeOrbFrames;
    // 【2026-12-06 尾焰重切】源图 b17 三组分帧：水平4帧 + 上飞3帧 + 下飞3帧。
    // 旧 thruster.png 只有3帧且蓝甲/尾焰被软阈值挖空，改用这三组。
    private Sprite[] _thrusterFrames;     // 水平尾焰（兼容旧名）
    private Sprite[] _thrusterHFrames;    // 水平飞行尾焰 4帧
    private Sprite[] _thrusterUpFrames;   // 向上飞行尾焰 3帧
    private Sprite[] _thrusterDownFrames; // 向下飞行尾焰 3帧

    // 【Code Red 1:1 换人入场】Switch_In 播 Spawn 精灵表抽样帧，0.25s 期间
    // 身体帧被入场帧覆盖，播完自动回正常动画。用时间戳表精确对齐 Godot 关键帧。
    private bool _switchInActive;
    private float _switchInElapsed;
    private Sprite[] _switchInFrames;
    private static readonly float[] SwitchInTimesX = { 0f, 0.05f, 0.10f, 0.15f };
    private static readonly int[] SwitchInFramesX = { 3, 5, 18, 19 };
    private static readonly float[] SwitchInTimesZero = { 0f, 0.05f, 0.10f, 0.15f, 0.20f, 0.30f };
    private static readonly int[] SwitchInFramesZero = { 4, 6, 8, 10, 13, 15 };

    // 【v67】换终极甲完整17帧入场（X4 原版：光束→能量球→蓝X→白闪→金甲），
    // 时停期间走 unscaledTime 照常播。文件名沿用 ult_entry14 以复用既有嵌入路径。
    private bool _ultEntry14Active;
    private Sprite[] _ultEntry14Frames;
    private float _ultEntry14Elapsed;
    // 【v70d】12帧关键帧时间：v70用户删掉f00/f01/f04(球跳变/半身剪影)，只剩 f02,f03,f05..f14。
    // 球中人形→齿轮壳→球中蓝X→蓝X蹲起→站姿→【f09 白闪】→金甲登场→金甲站姿。
    // 这里只放"帧序号"，实际秒数 = index * ultimateEntryFrameSeconds(默认0.06)，便于实时调。
    private static readonly float[] UltEntry14Times =
    {
        0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 11f
    };
    // 【v70d】外放三层光效在这一帧触发（对齐白闪 f09=索引9）。
    private const int UltEntryFxTriggerFrame = 9;
    private bool _ultEntryFxTriggered;
    // 【v68】旧 v66 的 14 帧入场时间表（换甲动画开关 style=1 时用）。
    private static readonly float[] UltEntryLegacy14Times =
    {
        0.00f, 0.06f, 0.12f, 0.18f, 0.24f, 0.30f, 0.36f,
        0.42f, 0.48f, 0.54f, 0.60f, 0.66f, 0.74f, 0.86f
    };
    // 【v68】当前入场序列使用的时间表（null=用新表）。
    private float[] _ultEntryTimes;
    // 【v69】新表存的是帧序号，乘 _ultEntryStep(=每帧秒数) 得到实际时间；旧表存实际秒数，step=1。
    private float _ultEntryStep = 1f;

    // 【2026-12-03 双死阵亡帧】开关关闭时双角色全灭 → 播 X/Zero 的 Dying 单帧，
    // 保持洛克人偶可见（宿主大黄蜂继续隐藏），随后宿主原生死亡流程回存档点。
    private bool _deathPoseActive;
    private Sprite _deathPoseSprite;

    // 稳定缩放：从碰撞盒采样一次，避免跑动时 bounds 每帧微小波动导致人偶抖动/模糊
    private float _stableScale = -1f;
    private float _stableBodyW = -1f;
    private float _stableBodyH = -1f;
    // 【v51】视觉缩放与判定缩放分离：判定继续用 _stableScale（钉回 DLC 前 1.5），
    // 人偶显示用 _stableVisualScale（跟随真实碰撞盒 ~2.079，和大黄蜂一样大）。
    private float _stableVisualScale = -1f;
    private float _stableVisualBodyH = -1f;
    // 【浮空根因】丝之歌 HeroController.transform.position 不是碰撞盒中心：
    // 直接用 transform.position - bodyH/2 算脚底会整体抬高（用户实机截图：角色悬空）。
    // 改为缓存 col.bounds.min.y 相对 transform.position 的真实偏移，每帧从 transform
    // 加上这个固定偏移 → 既贴地，又不引入 bounds 逐帧抖动。
    private float _stableFootOffsetY;
    private bool _footOffsetCaptured;
    // 【2026-12-03 贴地微抖根治】碰撞盒会在跑动/落地/攀墙时微伸缩，
    // 旧实现只在首次采样一次 footOffset，之后碰撞盒变了却仍用旧值 →
    // 实机偶发浮空/陷地几像素。改为每帧向真实 bounds.min.y 缓慢收敛，
    // 既消除碰撞盒微伸缩传导抖动，又不会让脚底长期偏离地面。
    private float _footOffsetLerpRate = 16f;
    // 【2026-12-04 八次纠错·空中/墙滑模糊抖动】上面那套"每帧收敛"在空中和墙滑
    // 时是错的：丝之歌碰撞盒在 jump/fall/wallSliding 会周期性微伸缩（±几像素），
    // footDelta 阈值 0.015 挡不住 → 每帧把噪声传给 dollPos.y → 全人物上升/下落/
    // 墙滑时上下模糊抖动（用户实机反馈，截图抓不到）。正解：只在 onGround 时
    // 采样/收敛，离地期间冻结最后一次贴地值。与 _stableScale 同一思路。
    // 墙面 x 同理：col.bounds.max/min.x 每帧微抖 → 角色左右模糊抖，锚点有效期内冻结。
    private float _wallAnchorWallX;

    // 【2026-12-05 十轮】下蹲受击框：下蹲是 mod 伪造状态，宿主 heroBox 仍是站立高度。
    // 只在状态切换时写一次碰撞盒（禁止每帧追 col.bounds 噪声，遵守通用抖动铁律）。
    private bool _crouchHitboxApplied;
    private Vector2 _crouchHitboxOriginalSize;
    private Vector2 _crouchHitboxOriginalOffset;
    private BoxCollider2D _crouchHitboxCollider;
    private float _crouchHitboxTargetHeight;   // 期望缩小高度：宿主若改写 size 可检测并重贴

    // 【2026-12-06 受击盒根治】丝之歌有两套盒，敌人攻击走的是 HeroBox.box 而不是
    // hero.GetComponent<BoxCollider2D>()（那是青色物理盒）。反射拿 HeroController.heroBox
    // (HeroBox 组件) 的私有字段 box(BoxCollider2D)，下蹲时一起缩，退出精确还原。
    // 反射结果缓存，命中一次后不再重复 GetField（遵守只在切换瞬间写一次的铁律）。
    private static System.Reflection.FieldInfo _heroBoxField;
    private static System.Reflection.FieldInfo _heroBoxColliderField;
    private static bool _heroBoxResolveTried;
    private BoxCollider2D _crouchHurtboxCollider;
    private Vector2 _crouchHurtboxOriginalSize;
    private Vector2 _crouchHurtboxOriginalOffset;
    private bool _crouchHurtboxApplied;

    // 招式表现状态（由 CombatManager 事件驱动）
    private float _attackPoseTimer;   // 攻击姿势保持窗口
    private float _specialPoseTimer;  // 必杀姿势保持窗口
    // 【2026-12-07 受击反馈】mod 独立受击姿势/闪烁计时器。
    // 原生 TakeDamage 被 Prefix 短路后 cs.recoiling/cs.invulnerable 永不置位，
    // 绝不能去写宿主 cState（会干扰输入恢复/过场链导致卡死）。这里只驱动自绘人偶。
    private float _hurtVisualUntil;
    private float _hurtPunchUntil;    // 【2026-12-07 第三轮】受击挤压放大脉冲窗口
    private bool _charging;           // X 蓄力中（由 CombatManager 推送）
    private int _chargeLevel;         // 当前蓄力等级（0/1/2），用于选 Lv2/Lv3 光球帧行
    // 【2026-12-04】蓄力开始时锁定蹲姿：松开攻击键那一刻玩家常已松开下键，
    // 若届时再调 ShootPose() 会因 IsCrouchIdleNow()=false 走站立帧，
    // 蹲蓄力炮专属 6 帧永远放不出来（普通 X 与甲 X 都中招）。蓄力起点记一次即可。
    private bool _chargeStartedCrouched;
    private bool _chargeResetPending; // 释放后延迟清零等级，保证攻击判定能读到
    private float _chargeResetAt;
    private float _nextStuckClear;    // 【v37】接管期低频清 no_input 残留的节流时间戳
    private float _nextNoInputProbe;  // 【v72】独立 no_input 巡检节流（不受 ActiveTakeover 限制）
    private int _noInputProbeStreak;  // 连续命中次数，>=3 才真正强清，避免误伤原生短暂无输入窗口
    // 【v42 受击后动不了根治】普通受击后一次性移动自愈的触发时刻（unscaledTime）。
    // -1=无待办。独立于 ClearStuckHazardRespawn 的 transitioning/RespawnGuard skip，
    // 因为日志铁证：受击当帧清一次 + 0.3s 兜底两头都被 skip → no_input 永久残留。
    internal float HurtMoveRestoreAt = -1f;
    private int _hurtRestoreRetries;   // 自愈后 hero_state 仍 no_input 时的跟进次数（最多3次）
    // 【v80】v77 的抓取护栏（_grabWaitRetries/GrabActiveFrames）已移除：它用
    // cState.GetField("controlReqlinquished") 取错了类（字段在 HeroController 本体），
    // 护栏全程死代码；且真正故障是抓取结束后控制位残留未清，需在受击自愈里直接清。
    // 【2026-12-09 v10】蓄力释放保护窗口：释放后的挥剑/蓄力帧不能被紧接着的快速点射覆盖。
    // 根因：影甲蓄力挥剑帧 Charge/ChargeWall/ChargeJump 不属于 IsShootAnim，
    // 快速点射 FireShot 的 shotInProgress=false → 直接重装 shoot 帧把挥剑动作打断。
    private float _chargeReleaseGuardUntil;

    // 渲染接管开关：false 时 Hornet 正常显示，按切换键后才接管为洛克人
    private bool _takeover;
    /// <summary>渲染是否由洛克人接管（供伤害 patch 判断是否生效）。</summary>
    public static bool ActiveTakeover { get; private set; }
    public bool Takeover
    {
        get => _takeover;
        set
        {
            if (_takeover == value) return;
            _takeover = value;
            ActiveTakeover = value;
            if (!_takeover)
            {
                // 【2026-12-07 受伤分离】移除宿主官方无敌源：交还后大黄蜂恢复正常受伤。
                SetHostInvincible(false);

                // 【2026-12-07 第八轮·交还姿态卡死根治】接管期间大黄蜂可能被原生受击链
                // 写入 hazardDeath/no_input/recoiling/hero_state 残留（ero 短路前的漏网），
                // 交还这一刻统一清理一次，确保大黄蜂拿回的是干净、能动的正常态。
                NovaInvulnShared.ClearStuckHazardRespawn(HeroController.instance);

                // 交还渲染给 Hornet：恢复 MeshRenderer + 隐藏自绘人偶/特效
                var hero = HeroController.instance;
                // 【2026-12-07 扣血根治】恢复大黄蜂接管前血量（双死路径已恢复且清了标记，
                // 这里会因 _hornetSavedHp<0 自动跳过，不重复）。手动 revert 走这里补上。
                HeroSwitchService.Instance.RestoreHornetHpOnRevert(hero);
                if (hero != null)
                {
                    var mesh = hero.GetComponent<MeshRenderer>();
                    if (mesh != null)
                    {
                        // 【v47】交还时必须先还原 enabled=true，再清 forceRenderingOff，否则
                        // Patch_LockHornetRendererEnabled 在接管期锁过 enabled，交还后大黄蜂会消失。
                        // 此刻 ActiveTakeover 已为 false，setter 补丁已放行，写入生效。
                        mesh.enabled = true;
                        mesh.forceRenderingOff = false;
                    }
                    // 【2026-12-07 切回大黄蜂朝向反根治】接管期间 MegaDash/Nova/Giga/飞行
                    // 都直接写 cState.facingRight，从不写 transform.localScale.x；宿主
                    // FaceRight/FaceLeft 有 early-return 保护，两者一旦脱节，交还后大黄蜂
                    // 前进方向(读 cState)与 sprite 朝向(读 localScale.x)就相反。
                    // 宿主符号基准：localScale.x<0 = 面朝右（见 HeroSwitchService 注释）。
                    // 交还这一刻按 cState 对齐一次，宿主后续按输入转向自然一致。
                    var hcs = hero.cState;
                    if (hcs != null)
                    {
                        var sc = hero.transform.localScale;
                        float wantX = Mathf.Abs(sc.x) * (hcs.facingRight ? -1f : 1f);
                        hero.transform.localScale = new Vector3(wantX, sc.y, sc.z);
                    }
                }
                // 【2026-12-22 蒸汽后换回大黄蜂帧定格根治】交还这一刻对齐宿主动画控制闸门：
                // HeroAnimationController.Update() 的开头硬门槛是 controlEnabled && !waitingToEnter，
                // 任一残留 true/false 都会让动画彻底停在最后一次 clip（受击帧），而
                // ForceRecoverNoInput 只清了 waitingToEnter、没恢复 controlEnabled。
                // 这里调用原生 StartAnimationControlToIdle() 权威恢复并打快照日志。
                RestoreHornetAnimation(hero, "handback");
                RestoreHornetSprint(hero);
                // 【2026-12-22 换回大黄蜂镜头不跟随根治】交还这一刻走原生 StopFreeze(true)
                // 完整解冻 CameraTarget（FreezeInPlace(false) 不会解它），确保镜头跟人。
                NovaInvulnShared.RestoreCameraFollow();

                // 【攻击特效消失根治】还原接管期间被 OnPreCull 压掉的所有子级/场景
                // hornet renderer（含大黄蜂攻击月牙），只还原我们真正改过的对象。
                foreach (var r in _suppressedRenderers)
                    if (r != null) r.forceRenderingOff = false;
                _suppressedRenderers.Clear();
                _sceneHornetRenderers = System.Array.Empty<Renderer>();
                _hazardDeathRenderers = System.Array.Empty<Renderer>();   // v48: 交还清空死亡演出缓存
                if (_doll != null) _doll.SetActive(false);
                if (_overlayObject != null) _overlayObject.SetActive(false);
                if (_fxObject != null) _fxObject.SetActive(false);
                if (_fxBackObject != null) _fxBackObject.SetActive(false);
                _fxTimer = 0f;
                _ultEntry14Active = false;   // v66: 交还时清掉终极甲14帧残留
                _switchInActive = false;
                // 【2026-12-22 交还后平移根治】交还这一刻安排一次移动自愈（0.5s 后），
                // 清掉接管期残留的重力关闭/控制剥夺/no_input/doubleJumped → 大黄蜂能正常
                // 移动+二段跳。原 HurtMoveRestoreAt 只在受击路径设置，双死交还不会设，
                // 于是自愈从不触发，大黄蜂只能水平平移。这里显式补排。
                HurtMoveRestoreAt = Time.unscaledTime + 0.5f;
                _hurtRestoreRetries = 2;   // 跟进重试，覆盖 FSM 延迟写回 no_input

                // 【v65→v66】换回大黄蜂入场特效：白闪遮罩→发光→silkBomb→runeRage→silkSphere。
                // 放在交还收尾（人偶已隐藏、ActiveTakeover=false）之后，特效跟宿主大黄蜂位置。
                UltimateEntryFxController.Instance?.TriggerHornet();
                // 【v66】换回大黄蜂加时停，让白闪遮罩/入场特效有展示时间（纯原生 FreezeMoment）。
                TriggerHornetEntryFreeze();
                // 【v70】换回大黄蜂也播电梯到达音（与终极甲同一资源，音量走 entryArriveSfxVolume）。
                AudioManager.PlayArriveSfx();
                _log?.LogInfo("Rendering handed back to Hornet.");
            }
            else
            {
                // 【2026-12-07 受伤分离】注册宿主官方无敌源 HeroInvincibilitySource：
                // 宿主 CanTakeDamage()/TakeDamage() 原生检查这个源 → 大黄蜂不再受任何伤害、
                // 不触发受击特效/语音、playerData.health 冻结。伤害改由 TakeDamage Prefix
                // 转发给洛克人独立槽位血（见 HeroSwitchService.ApplyXDamage）。
                SetHostInvincible(true);
                // 【v47 照搬小骑士 mod】源头封堵：接管瞬间把大黄蜂本体 MeshRenderer.enabled=false。
                // 配合 Patch_LockHornetRendererEnabled（接管期禁止写回 true），原生即死重生/
                // 死亡动画/FSM 都无法再把大黄蜂本体点亮 → 蒸汽重生不会"大黄蜂+洛克人同时出现"。
                // 交还时 Takeover setter 的 false 分支会还原 enabled=true。
                var hostMesh = HeroController.instance != null
                    ? HeroController.instance.GetComponent<MeshRenderer>() : null;
                if (hostMesh != null) hostMesh.enabled = false;
                _log?.LogInfo($"Rendering taken over as {_character}; host invuln source ON. (hornet mesh.enabled=false)");
            }
        }
    }

    /// <summary>
    /// 【2026-12-07 受伤分离】用宿主官方多源无敌机制把大黄蜂与洛克人受击解耦。
    /// HeroInvincibilitySource.Add/Remove(object) 是反射调用（该类可能是 internal/conditional）。
    /// source 用本实例，生命周期与接管一致，交还/禁用时必须 Remove。
    /// </summary>
    private void SetHostInvincible(bool on)
    {
        try
        {
            var t = AccessTools.TypeByName("HeroInvincibilitySource");
            if (t == null) { _log?.LogWarning("[DMGsep] HeroInvincibilitySource type not found"); return; }
            var bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var add = t.GetMethod("Add", new[] { typeof(object) });
            var remove = t.GetMethod("Remove", new[] { typeof(object) });
            if (add == null || remove == null) { _log?.LogWarning("[DMGsep] Add/Remove(object) not found"); return; }
            if (on) add.Invoke(null, new object[] { this });
            else remove.Invoke(null, new object[] { this });
            _log?.LogInfo($"[DMGsep] host invuln source {(on ? "ADDED" : "REMOVED")}");
        }
        catch (System.Exception e) { _log?.LogWarning($"[DMGsep] SetHostInvincible failed: {e.Message}"); }
    }

    private CharacterId _character = CharacterId.X;
    private string _currentAnim = Anim.Idle;
    private float _frameFloat;
    private float _tickAccumulator;
    private float _onceTimer;
    // 底层移动动画的帧相位：攻击覆盖帧不破坏它，招式结束后从这里继续（消除行走攻击鬼畜）
    private float _savedMoveFrame;

    // 【2026-12-01 相位表·单层】用预生成的 14(p0=起始腿相位) x 8(t=挥剑进度) 相位表，
    // 单层渲染（不双层→不消失）。攻击从点击瞬间的腿相位 p0 对应行起播 t=0..7：
    //   - 挥剑 body[0..7] 顺序正确（不再从随机挥剑帧开始，修复"第一帧是末帧"）
    //   - 腿 legs[p0..p0+7] 从点击相位连续走，结束时正好 p0+8，切回行走零跳变
    // 两者在同一张图里，无运行时叠加 → 不会出现"人物消失"。
    private bool _isRunSlashFrames;
    private int _runSlashStartPhase;   // 点击攻击瞬间的行走腿相位 0..13（相位表行号）
    // 【2026-12-01 帧定格回归修复】停下衔接只能执行一次。
    // 上一版保留 _isRunSlashFrames=true 让归零分支工作，却导致衔接块每帧重复进入：
    // 每帧都把 _frameFloat 拉回 FloorToInt(当前帧) 并重置计时器 → 永远卡在那一帧。
    private bool _runSlashStopBridged;

    // 【X6 源码 1:1·第8次纠错】Zero 的 Jump/Fall 首段是非循环动画，播完由
    // animation_finished 一次性切到 Jump_Loop/Fall_Loop（Zero_animation.gd:62-67）。
    // 旧实现靠 _airPhaseTimer 每帧判定"首段是否播完"，但切换动画时又把它归零，
    // 于是下一帧立刻判定"首段没播完"再切回去 —— 首段↔Loop 每帧横跳，且每次
    // 切换都把 _frameFloat 归零 → 实机"Zero 下落时一个动作疯狂重复"。
    // 用一次性锁存：进入 Loop 后直到落地 / 跳落家族切换才解除。
    private bool _airLoopLatched;
    private bool _airFamilyIsJump;
    // 射击覆盖期间底层移动相位继续推进（源码移动动画并未被冻结）。

    // 【攀墙两段状态】EntityPlayer.gd:594 进入 WALLCLING；animation_finished(:1102)
    // 才转 WALLSLIDING。旧实现贴墙全程播整张 walljump 图集 → 两个角色都会
    // "动作重复播放"（把 Wallcling/Walljump/Wallslide 全轮了一遍）。
    private bool _wasWallSliding;
    private bool _wallClingLatch;
    private float _wallClingTimer;
    // 【2026-12-04 攀爬鬼畜】贴墙时 vy 在 -0.6 阈值附近抖动会让 WallCling↔WallSlide
    // 每帧横跳，每次又走"移动类切换→_frameFloat=0"重播首帧 → 鬼畜。
    // 用家族锁存消抖：已在 WallSlide 家族要 vy > -0.3 才回 Cling；已在 Cling 家族
    // 要 vy < -0.75 才进 Slide（比进入阈值更严），中间死区不再切换。
    private bool _wallSlideFamily;
    // 【2026-12-04 射击脚抖】行走换向时 vx 过零，ShootPose 在 Shoot↔RunShoot
    // 阈值 0.15 附近反复横跳，两套帧源脚部姿势不同 → 视觉抖动。同样加家族锁存。
    private bool _shootRunFamily;
    // 【v18 贴墙/空中射击鬼畜根治】射击覆盖帧还在播时，姿势沿用开火那一刻的墙/空分支。
    // 旧实现每帧重新 ShootPose：贴墙 vy 微抖切 WallClingShoot↔WallSlideShoot，
    // 空中过顶点 vy 过零切 JumpShoot↔FallShoot；shoot→shoot 分支每帧重装帧并 +1 → 鬼畜。
    // 只对墙/空分支上锁，地面跑↔站继续动态跟随。
    private string _shootPoseLock;
    // 【v30】贴墙攻击(墙射/贴墙挥剑)收尾切回墙待机时，帧号必须对齐墙动画末帧。
    // 旧代码走 isMoveAnim 分支把 _frameFloat 设成移动相位(0..3)，若此刻帧源仍是
    // 10 帧 charge_wall，就会用 0..3 索引到 f1-f3 的剑光帧 = 实机「尾帧闪一帧光剑」。
    private bool _wallReturnNeedsEndFrame;
    // 【v30】墙状态保持诊断节流：宿主 cState.wallSliding 单帧丢失但物理接触仍在时打一次。
    private float _wallHoldDiagNextLog;
    // 【v30】贴墙攻击收尾末帧对齐诊断节流，便于从 LogOutput.log 核对确实生效。
    private float _wallTailDiagNextLog;
    // 每帧可见内容相对 pivot 的 X 范围缓存（用于贴墙精确对齐，避免嵌墙/悬空）。
    private static readonly Dictionary<int, Vector2> VisibleXCache = new Dictionary<int, Vector2>();

    private static bool IsMoveAnimName(string a)
        => a == Anim.Idle || a == Anim.Run || a == Anim.Crouch || a == Anim.Jump || a == Anim.Fall ||
           a == Anim.Wall || a == Anim.WallCling || a == Anim.WallSlide ||
           a == Anim.ZeroJump || a == Anim.ZeroJumpLoop ||
           a == Anim.ZeroFall || a == Anim.ZeroFallLoop || a == Anim.Damage;

    /// <summary>
    /// 贴墙锚点只区分「贴墙家族」而非具体动画名：WallCling↔WallSlide 是多帧/单帧
    /// 同一组墙素材的两种姿势，逐帧可见边缘不同。按动画名重算锚点会让两者横跳时
    /// 人偶左右微跳（用户实机"攀墙下滑人物模糊抖动"）。家族内共用同一个锚点，
    /// 只在真正离墙/换墙侧/视觉翻转时重算。
    /// </summary>
    private static bool IsWallFamilyAnim(string a)
        => a == Anim.WallCling || a == Anim.WallSlide
        || a == Anim.WallClingShoot || a == Anim.WallSlideShoot;

    /// <summary>贴墙攻击帧族：墙射 / 攀墙蓄力挥剑。收尾回墙待机时要用它们判断末帧对齐。</summary>
    private static bool IsWallAttackAnim(string a)
        => a == Anim.WallClingShoot || a == Anim.WallSlideShoot || a == Anim.ChargeWall;

    /// <summary>
    /// 【v30 静止抓墙抽动根治】宿主 cState.wallSliding 在静止抓墙时会偶发单帧丢失，
    /// PickAnimation 一丢就切 Fall/Idle 并把 WallCling 一次性动画从 f0 重播；同时
    /// LateUpdate 锚点分支会因当前动画非墙家族清掉锚点，下一帧用不同可见边缘重算 →
    /// 人偶左右/姿势抽一下。这里以「物理接触仍在 + 当前/上次是墙家族 + 未向上离墙」
    /// 作为墙状态保持条件，cState 瞬时抖动不再改动画族，锚点也不会被清。
    /// 与 CombatManager.IsOnWallNow 同源（接触法线 + 射线兜底），不读抖动的 facing。
    /// </summary>
    private bool WallVisualStateActive(HeroController hero, Vector2 vel)
    {
        var cs = hero != null ? hero.cState : null;
        if (cs == null || cs.onGround) return false;
        if (cs.wallSliding) return true;
        // 向上离墙（蹬墙跳）必须立刻放行，不能靠宽限把人钉在墙上。
        if (vel.y > 0.2f) return false;
        if (!_wasWallSliding && !IsWallFamilyAnim(_currentAnim)) return false;
        var col = hero.GetComponent<BoxCollider2D>();
        if (col == null) return false;
        // 接触法线优先（不受宿主 facingRight 抖动影响）；射线兜底与 CombatManager 同源。
        bool sideFound;
        bool held = TryWallSideFromContacts(hero, col, out sideFound)
                    || CombatManager.IsOnWallNow(col, cs.facingRight);
        if (held && !cs.wallSliding && Time.unscaledTime >= _wallHoldDiagNextLog)
        {
            _wallHoldDiagNextLog = Time.unscaledTime + 1f;
            _log?.LogInfo($"[WALLstate] hostSlide=False held=True anim={_currentAnim} vy={vel.y:0.00}");
        }
        return held;
    }

    /// <summary>
    /// 【2026-12-04 八次纠错】贴墙家族锁存的唯一入口。ShootPose() 与 PickAnimation()
    /// 必须共用它：PickAnimation 在 _attackPoseTimer>0 时会提前 return（攻击中不跑
    /// 墙判定），若 ShootPose 只读上次锁存就会拿到旧值 → 静止贴墙攻击播了斜身蹬墙帧。
    /// 两处都调用本函数、用同一个 Rigidbody2D 速度，保证同帧判定一致。
    /// </summary>
    private bool UpdateWallSlideFamily(HeroController hero)
    {
        var rb = hero != null ? hero.GetComponent<Rigidbody2D>() : null;
        float wallVy = rb != null ? rb.linearVelocity.y : 0f;
        // 已在 Slide 家族要 vy > -0.3 才回 Cling；已在 Cling 家族 vy < -0.75 才进 Slide。
        bool wantSlide = _wallSlideFamily ? wallVy < -0.3f : wallVy < -0.75f;
        _wallSlideFamily = wantSlide;
        return wantSlide;
    }

    /// <summary>X 的各状态专属射击帧（Code Red _shooting_or_not_animation 的 firing_anim）。</summary>
    private static bool IsShootAnim(string a)
        => a == Anim.Shoot || a == Anim.RunShoot || a == Anim.JumpShoot
        || a == Anim.FallShoot || a == Anim.DashShoot
        || a == Anim.CrouchShoot || a == Anim.CrouchChargeShot
        || a == Anim.WallClingShoot || a == Anim.WallSlideShoot;

    /// <summary>攻击覆盖期间底层应播的移动动画（用于让移动相位继续推进）。</summary>
    private string PredictMoveAnim(HeroController hero)
    {
        var cs = hero.cState;
        if (cs == null) return Anim.Idle;
        var rb = hero.GetComponent<Rigidbody2D>();
        Vector2 vel = rb != null ? rb.linearVelocity : Vector2.zero;
        bool isZero = _character == CharacterId.Zero;
        if (!cs.onGround)
            return isZero
                ? (vel.y > 0f ? Anim.ZeroJumpLoop : Anim.ZeroFallLoop)
                : (vel.y > 0f ? Anim.Jump : Anim.Fall);
        return Mathf.Abs(vel.x) > 0.15f ? Anim.Run : Anim.Idle;
    }

    // 每像素对应的 Unity 世界单位。丝之歌待实测，默认 100（与空洞骑士一致）
    private const float PixelsPerUnit = 100f;
    // 人偶相对碰撞盒脚底的 Y 偏移（世界单位），用于微调对齐
    private const float FootOffset = 0f;
    // 渲染深度：放在 Hornet 原位置上，避免被场景遮挡
    private const float BaseZ = 0.0039f;

    /// <summary>
    /// 人偶的世界缩放（像素图集 → 世界单位）。投射物/特效必须复用它，
    /// 才能与原版保持"弹体 16px / 角色 46px"的像素比例；固定 scale 会导致
    /// 子弹大小与角色脱节（用户实机反馈）。
    /// </summary>
    public float CharacterScale => _stableScale > 0f ? _stableScale : 1f;

    /// <summary>
    /// 【v51】人偶视觉缩放。判定/投射物/近战判定一律继续读 CharacterScale（1.5 口径），
    /// 只有人偶本体、贴墙锚点与纯视觉特效读 VisualScale（真实碰撞盒 ~2.079 口径）。
    /// 这样 DLC 后恢复洛克人原大小，又不会把已修好的"隔空打怪"带回。
    /// </summary>
    public float VisualScale => (_stableVisualScale > 0f ? _stableVisualScale : CharacterScale) * HeroVisualScaleMul;
    /// <summary>【v205】整体人物视觉放大倍率（默认 1.5）。只作用于视觉口径，绝不改判定/碰撞盒。</summary>
    private static float HeroVisualScaleMul => Mathf.Max(0.1f, TuningConfig.Values.heroVisualScaleMul);
    /// <summary>【v51】人偶视觉身高（世界单位）。炮口/子弹/特效位置按它换算，
    /// 近战判定仍用 CharacterBodyHeight（判定口径），两者不可混用。</summary>
    public float VisualBodyHeight => (_stableVisualBodyH > 0f ? _stableVisualBodyH : 1.5f) * HeroVisualScaleMul;
    /// <summary>【v201】人偶原点（脚底）相对宿主 transform.position.y 的稳定偏移，供炮口坐标精确对齐。</summary>
    public float StableFootOffsetY => _footOffsetCaptured ? _stableFootOffsetY : 0f;

    /// <summary>供独立特效控制器对齐人偶图层：月牙要在人物/剑光外侧(+2)。</summary>
    public int BodySortingLayerID => _renderer != null ? _renderer.sortingLayerID : 0;
    public int BodySortingOrder => _renderer != null ? _renderer.sortingOrder : 0;
    public float CharacterBodyWidth => _stableBodyW > 0f ? _stableBodyW : 1f;
    public float CharacterBodyHeight => _stableBodyH > 0f ? _stableBodyH : 1.5f;
    /// <summary>供冲刺残影读取当前实际身体帧（含攻击覆盖帧）。</summary>
    public SpriteRenderer BodyRenderer => _renderer;
    /// <summary>
    /// 【v188 起残影不再使用本属性】旧实现用 Run/Jump/Fall/Idle 基础帧避开攻击帧；
    /// 现改为对齐原版 tracking：残影直接跟随 BodyRenderer.sprite（当前动作帧），
    /// 并通过纯白 alpha 剪影抹掉人物细节。保留本属性只为兼容旧调用。
    /// </summary>
    public Sprite DashGhostSprite
    {
        get
        {
            if (_renderer == null) return null;
            var cs = HeroController.instance != null ? HeroController.instance.cState : null;
            string baseAnim = Anim.Idle;
            if (cs != null)
            {
                if (!cs.onGround)
                {
                    var rb = HeroController.instance.GetComponent<Rigidbody2D>();
                    baseAnim = rb != null && rb.linearVelocity.y > 0f ? Anim.Jump : Anim.Fall;
                }
                else
                {
                    var rb = HeroController.instance.GetComponent<Rigidbody2D>();
                    baseAnim = rb != null && Mathf.Abs(rb.linearVelocity.x) > 0.15f ? Anim.Run : Anim.Idle;
                }
            }
            // 【2026-12-04 装甲链路统一】冲刺残影必须跟随当前外观（甲X不能留裸X残影）。
            var frames = GetFramesForCurrent(_character, baseAnim);
            if (frames == null || frames.Length == 0) return _renderer.sprite;
            int idx = Mathf.Clamp(Mathf.FloorToInt(_frameFloat), 0, frames.Length - 1);
            return frames[idx];
        }
    }

    /// <summary>
    /// 【枪口/剑击基准统一】子弹与特效必须从"人偶实际渲染位置"推导，
    /// 而不是 col.bounds.center —— 丝之歌里这两个基准不重合，
    /// 这正是子弹从身体里冒出、特效偏移的根因（用户实机截图/video 铁证）。
    /// 人偶脚底 = transform.position + 缓存的真实脚底偏移；
    /// 与原版 34x46px 角色对应：枪口(22,-7)px、Zero剑击(38,1.25)px。
    /// 返回以"角色中心"(脚底 + 半身高)为基准的世界坐标换算。
    /// </summary>
    public Vector2 CharacterCenterWorld
    {
        get
        {
            var hero = HeroController.instance;
            if (hero == null) return Vector2.zero;
            float footY = hero.transform.position.y + (_footOffsetCaptured ? _stableFootOffsetY : 0f);
            float halfH = (_stableBodyH > 0f ? _stableBodyH : 1.5f) * 0.5f;
            // 【2026-12-05 下蹲攻击前后抖动根治】旧实现 X 取 col.bounds.center.x，
            // 每帧读碰撞盒：下蹲/下蹲攻击时碰撞盒微伸缩（宽/中心随姿势变），
            // 噪声直接传给 CharacterCenterWorld → MeleeCombat 判定盒、Melee 火花、
            // 枪口一起左右抖（用户"下蹲普通攻击前后抖动依旧存在"）。
            // 与【通用人偶抖动铁律】一致：渲染/判定基准只用角色根节点，
            // 不读每帧变化的 col.bounds。人偶 dollPos.x 本来就是 transform.position.x
            // （贴墙再由锚点覆盖），判定/枪口必须同源。
            float cx = hero.transform.position.x;
            return new Vector2(cx, footY + halfH);
        }
    }

    /// <summary>
    /// 【枪口世界坐标·2026-11-30 源码根治】
    /// Code Red 的枪口不是"精灵包围盒 + 固定像素偏移"，而是
    /// EntityPlayer_X.tscn 的 Projectile_Spawn_Point_Sync AnimationPlayer 按当前
    /// 动画逐帧驱动的位置：Idle=(22,-7)、Run=(29~31,-8)、Jump=(25,-11)、
    /// Falling=(23,-10)、Dash=(36,6)、Dash_skid=(31,-4)... 单位是角色 34x46 坐标
    /// （Godot Y 向下，所以 -7 表示枪口在角色中心上方 7px）。
    ///
    /// 之前用 _renderer.bounds.center 作基准有三个问题：
    ///  ① 它是 108px 画布的几何中心（脚上方 27px），而角色根节点在脚上方 23px；
    ///  ② 它在 CombatManager.Update 里读到的是上一帧的 sprite/位置，跑跳时会滞后；
    ///  ③ 帧尺寸按动作变化（dash 108px、空斩 82px…），同一偏移在各动作里不一样。
    /// 因此连续几轮只调 (15,7) 这类偏移，实机几乎看不出变化。
    ///
    /// 现在统一用碰撞盒中心（= Godot 角色根节点原点）+ 源码逐状态坐标，
    /// 单位换算只按身高 46px，绝不用宽度（丝之歌碰撞盒宽高比与 34x46 不同）。
    /// </summary>
    /// <summary>
    /// 【防抖基准】角色根节点 + 一次性缓存的脚底偏移，不读每帧变化的 col.bounds。
    /// 人偶/尾焰/炮口特效都用它定位，行走时碰撞盒微伸缩不会再传导成特效抖动。
    /// </summary>
    public Vector2 StableCenterWorld
    {
        get
        {
            var hero = HeroController.instance;
            if (hero == null) return Vector2.zero;
            float footY = hero.transform.position.y + (_footOffsetCaptured ? _stableFootOffsetY : 0f);
            float halfH = (_stableBodyH > 0f ? _stableBodyH : 1.5f) * 0.5f;
            return new Vector2(hero.transform.position.x, footY + halfH);
        }
    }

    /// <summary>
    /// 【2026-12-05 炮口特效偏离根治】人偶"实际渲染中心"——贴墙时 renderer 被
    /// _wallAnchorWallX + _wallSlashAnchorX 推到墙面，而 CharacterCenterWorld/
    /// StableCenterWorld 仍读 transform.position / col.bounds.center，二者在攀墙时
    /// 相差可达 1 个世界单位。子弹/炮口特效必须从人偶实际渲染位置派生，否则
    /// 贴墙开火时特效留在未对齐的 transform 处 → 用户截图"炮口特效偏离炮口"。
    /// </summary>
    public Vector2 DollCenterWorld
    {
        get
        {
            var doll = _doll;
            if (doll == null) return StableCenterWorld;
            // 【v51】炮口/子弹/特效从"人偶实际渲染中心"派生，必须用人偶视觉身高；
            // 用判定口径(1.5)会让放大后的人偶炮口偏下 0.29 单位。
            float halfH = VisualBodyHeight * 0.5f;
            return new Vector2(doll.transform.position.x, doll.transform.position.y + halfH);
        }
    }

    public Vector2 MuzzleWorld(bool facingRight)
    {
        string pose = ShootPose();
        Vector2 px = SpawnPointPx(pose);
        // 【实时调参】枪口像素微调（默认 0，行为不变）
        var t = TuningConfig.Values;
        px.x += t.muzzleOffsetXPx;
        px.y += t.muzzleOffsetYPx;
        // 【2026-12-05】基准统一到人偶实际渲染位置（贴墙锚点已应用），
        // 不再是 col.bounds.center —— 后者在攀墙/下落时与人偶错位。
        Vector2 center = DollCenterWorld;
        // 【v51】枪口像素偏移按人偶视觉高度换算，与放大后的 sprite 对齐；
        // 判定盒尺寸仍由 CharacterScale(1.5 口径) 决定，不受此处影响。
        float worldPerPx = VisualBodyHeight / 46f;
        return center + new Vector2(px.x * worldPerPx * (facingRight ? 1f : -1f),
                                    -px.y * worldPerPx);   // Godot Y 向下，Unity 向上
    }

    /// <summary>
    /// 【2026-12-03 下蹲统一判定】是否应进入"下蹲待机"状态。
    /// 用户明确语义：单按下键才下蹲；按住下键同时往前走 → 立刻站起来用行走逻辑；
    /// 冲刺 / 跳跃同理（优先级高于下蹲）。
    /// CombatManager（下蹲攻击分派）、ShootPose（蹲射）、PickAnimation（蹲姿）共用此判定，
    /// 保证"下蹲攻击只在真下蹲状态触发"，不会再出现"下+走+攻"错乱动画。
    /// </summary>
    public static bool IsCrouchIdleNow()
    {
        if (TuningConfig.Values.crouchEnabled == 0) return false;
        // 【2026-12-06 下蹲抖动根治】落凤破=↓+C，玩家按住下键放技能期间，
        // IsCrouchIdleNow 会误判为"下蹲待机"→碰撞盒反复缩小/还原→蹲下起立振荡，
        // 且 PickAnimation 在 giga 动作帧与 Crouch 帧之间来回切。giga 激活期间
        // 一律禁止下蹲判定（动作/碰撞盒都不参与），技能结束自然恢复。
        var giga = ZeroGigaController.Instance;
        if (giga != null && giga.IsActive) return false;
        var hero = HeroController.instance;
        if (hero == null) return false;
        var cs = hero.cState;
        if (cs == null || !cs.onGround) return false;         // 空中/跳跃 → 不下蹲
        if (cs.wallSliding) return false;                      // 贴墙 → 交给墙状态
        var rb = hero.GetComponent<Rigidbody2D>();
        float vx = rb != null ? rb.linearVelocity.x : 0f;
        var dash = MegaDashController.Instance;
        if (dash != null && (dash.IsDashing || dash.IsDashJumping)) return false;  // 冲刺优先

        var input = CombatInput.Instance;
        if (input == null || input.VerticalInput <= 0f) return false;  // 没按下键

        // 让位移动：有水平方向输入 或 仍在水平滑行 → 站起来走行走逻辑。
        if (TuningConfig.Values.crouchYieldToMove != 0)
        {
            if (Mathf.Abs(input.HorizontalInput) > 0.1f) return false;
            if (Mathf.Abs(vx) > TuningConfig.Values.crouchMoveSpeedThreshold) return false;
        }
        return true;
    }

    /// <summary>
    /// 【v18】墙/空射击姿势锁：仅覆盖帧有效期内生效，避免 vy 微抖换帧源。
    /// 地面 Shoot↔RunShoot 仍走原有家族锁存，不影响跑射连续帧。
    /// </summary>
    private string ShootPose()
    {
        // 【v29 落地残留下落射击帧 / 蹲射鬼畜根治】旧锁只看 timer>0，不看状态是否还匹配：
        // 空中高速连射时 lock=FallShoot，落地后每发都读旧锁 → 一直播下落射击帧；
        // 蹲射时 lock 未覆盖，vy/vx 微抖让 IsCrouchIdleNow 反复翻转 → 每帧重装帧鬼畜。
        // 正解：墙/空/蹲三类姿势锁带“状态有效性”检查，状态一变立即作废重选；
        // 蹲射也纳入锁，避免连发时蹲↔站横跳。地面站射/走射仍走原有家族锁存。
        if (_comboFramesTimer > 0f && !string.IsNullOrEmpty(_shootPoseLock))
        {
            string locked = _shootPoseLock;
            var hero = HeroController.instance;
            var cs = hero != null ? hero.cState : null;
            bool onGround = cs == null || cs != null && cs.onGround;
            bool onWall = cs != null && cs.wallSliding;
            var rb = hero != null ? hero.GetComponent<Rigidbody2D>() : null;
            float vx = rb != null ? rb.linearVelocity.x : 0f;
            bool valid;
            if (IsWallShootPose(locked))
                valid = onWall;
            else if (locked == Anim.JumpShoot || locked == Anim.FallShoot)
                valid = !onGround && !onWall;
            else if (locked == Anim.CrouchShoot)
            {
                var input = CombatInput.Instance;
                bool downHeld = input != null && input.VerticalInput > 0f;
                valid = onGround && !onWall && downHeld
                        && Mathf.Abs(vx) <= TuningConfig.Values.crouchMoveSpeedThreshold * 2f;
            }
            else valid = false;
            if (valid) return locked;
            _shootPoseLock = null;   // 状态已变（尤其空中→落地），旧锁必须作废
        }
        return ChooseShootPose();
    }

    /// <summary>与 FireShot 共用同一状态判定，保证发射点和射击帧严格同源。</summary>
    private string ChooseShootPose()
    {
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;
        var rb = hero != null ? hero.GetComponent<Rigidbody2D>() : null;
        float vy = rb != null ? rb.linearVelocity.y : 0f;
        float vx = rb != null ? rb.linearVelocity.x : 0f;
        // 只认自研 X6 冲刺状态机；宿主 cState.dashing 已被短路且会被 PlayMaker 脏读写，
        // 混进来会把静止射击误判成 DashShoot（枪口从 (22,-7) 跳到 (36,6)）。
        bool megaDash = MegaDashController.Instance != null && MegaDashController.Instance.IsDashing;
        if (megaDash) return Anim.DashShoot;
        // 【2026-12-02 X 攀墙射击修复】X6 原版没有"攀墙射击"专属帧（x6_x.json 只有
        // WallCling/Wallslide/Walljump 身体动画 + WallCling/Wallslide 枪口坐标），
        // 攀墙开火应保持攀墙姿势、只放炮口特效。旧代码没有墙分支，攀墙时 onGround=false、
        // vy<0 → 落到 FallShoot → 身体切成下落射击姿势（用户实机反馈）。
        // 这里优先返回墙状态，让 FireShot/蓄力炮跳过身体帧覆盖、只用墙状态枪口。
        // 【v30】与 PickAnimation 共用墙状态保持：宿主 wallSliding 偶发单帧丢失时，
        // 物理接触仍在就继续按墙射取帧；否则身体回 WallCling / 枪口走 FallShoot
        // 两套判定分叉，正是用户说的「射击收尾错一帧」。
        bool wallStateNow = cs != null && WallVisualStateActive(hero, rb != null ? rb.linearVelocity : Vector2.zero);
        if (wallStateNow)
        {
            // 【2026-12-02 攀墙射击离开墙面根因】X6 区分两个状态：
            //   WALLCLING（静止抓墙）→ Wallcling_shoot = idx10/1/8，人物竖直贴墙；
            //   WALLSLIDING（下滑）→ Wallslide_shoot = idx9，倾斜蹬墙姿势。
            // 旧代码用时间 latch（上墙 0.1s 后无条件切 WallSlideShoot），
            // 静止贴墙开火也被塞进倾斜蹬墙帧 → 实机"开火就飞离墙面"（用户截图）。
            // 正解：按真实竖直速度判定——只有明显下滑才用 Wallslide_shoot。
            // 【2026-12-04 八次纠错·攀墙攻击错帧根治】上一版 ShootPose 用裸 vy<-0.6
            // 自行判定，而身体动画 PickAnimation 用 _wallSlideFamily 家族锁存（-0.75/-0.3
            // 死区）。两套判定不同步：静止抓墙时 vy 常在 -0.6 附近 →
            // 身体是 WallCling（竖直）但攻击帧被判成 WallSlideShoot（斜身蹬墙），
            // 正是用户截图「攀墙攻击帧错」。正解：两处都走同一个 UpdateWallSlideFamily，
            // 每帧用当前 vy 更新锁存（攻击中 PickAnimation 会提前 return，所以这里必须
            // 自己更新，不能只读上次结果）。
            bool sliding = UpdateWallSlideFamily(hero);
            return sliding ? Anim.WallSlideShoot : Anim.WallClingShoot;
        }
        // 【2026-12-04 五次纠错·对齐裸 X】上一版加了 Mathf.Abs(vy)<0.15f 的
        // 独立离地判定，但那套补丁在甲 X 上没生效且引入了"站立时 vy 微抖"
        // 的误判。裸 X 只用 cState.onGround；这里回退到同一套判定，让
        // 甲 X 与裸 X 走完全相同的状态机，差别只在取帧层。
        bool groundPose = cs == null || cs.onGround;
        if (groundPose)
        {
            // 【2026-12-03】蹲射只在"真下蹲状态"触发：单按下键静止。
            // 按住下键同时移动/冲刺/跳跃 → 用对应的 Run/Jump/Dash shoot（用户要求下蹲让位）。
            if (IsCrouchIdleNow()) return Anim.CrouchShoot;
            // 【2026-12-04 射击脚抖·根因】行走换向 vx 过零时 0.15 硬阈值让
            // Shoot↔RunShoot 每帧横跳（甲X是 shoot 5帧 / run_shoot 15帧两套帧源，
            // 脚部姿势不同 → 视觉抖动）。家族锁存：已在走射家族要 vx 降到 0.06
            // 才回站立射击；已在站射家族要 vx 升到 0.15 才进走射，中间死区不切。
            bool wantRun = _shootRunFamily ? Mathf.Abs(vx) > 0.06f
                                           : Mathf.Abs(vx) > 0.15f;
            _shootRunFamily = wantRun;
            return wantRun ? Anim.RunShoot : Anim.Shoot;
        }
        _shootRunFamily = false;
        return vy > 0.05f ? Anim.JumpShoot : Anim.FallShoot;
    }

    /// <summary>射击姿态是否为攀墙开火（X6 专属 Wallcling_shoot / Wallslide_shoot）。</summary>
    private static bool IsWallShootPose(string pose)
        => pose == Anim.WallClingShoot || pose == Anim.WallSlideShoot
        || pose == Anim.WallCling || pose == Anim.WallSlide;  // 兼容旧调用

    /// <summary>
    /// 【2026-12-02 子弹反向根因】X6 源码 Entity_Player_X_Weapon_manager.gd:275-278：
    ///   if [WALLSLIDING,WALLCLING].has(current_state):
    ///       bullet.BulletDire = Player.PlayerDirection * -1
    ///   else:
    ///       bullet.BulletDire = Player.PlayerDirection
    /// 攀墙时人偶面朝墙，子弹必须背墙飞。CombatManager 用此方法取射击方向，
    /// 与 ShootPose()/枪口坐标严格同源，避免子弹朝墙飞+炮口埋进墙里。
    /// </summary>
    public bool ShotFacingRight(bool bodyFacingRight)
        => IsWallShootPose(ShootPose()) ? !bodyFacingRight : bodyFacingRight;

    /// <summary>
    /// EntityPlayer_X.tscn 的 Projectile_Spawn_Point_Sync 逐状态坐标（X6Data 机械导出）。
    /// 源码里 Idle=(22,-7)、Run=(29,-8)、Jump=(26,-11)、Falling=(23,-10)、
    /// Dash=(36,6)、Dash_Start=(30,-4)、Crouch=(28,6) —— 旧版全状态统一用一个偏移，
    /// 冲刺/跳跃时子弹就会从身体里冒出来。
    /// </summary>
    private static Vector2 SpawnPointPx(string pose)
    {
        string src;
        switch (pose)
        {
            case Anim.RunShoot:  src = "Run"; break;
            case Anim.JumpShoot: src = "Jump"; break;
            case Anim.FallShoot: src = "Falling"; break;
            case Anim.DashShoot: src = "Dash"; break;
            // X6 muzzleTracks: Crouch=(28,6)，下蹲射击枪口比站立 Issle=(22,-7) 低且靠前。
            case Anim.CrouchShoot:
            case Anim.CrouchChargeShot: src = "Crouch"; break;
            // X6 原版数据有 WallCling/Wallslide 枪口坐标，攀墙开火用它
            case Anim.WallCling: src = "WallCling"; break;
            case Anim.WallSlide: src = "Wallslide"; break;
            // 攀墙开火专属身体帧：枪口坐标仍取对应墙状态（数据无 *_shoot 枪口项）
            case Anim.WallClingShoot: src = "WallCling"; break;
            case Anim.WallSlideShoot: src = "Wallslide"; break;
            case Anim.Charge:    src = "Idle"; break;
            default:             src = "Idle"; break;
        }
        var clip = X6Data.FindMuzzle(src);
        if (clip != null && clip.positions != null && clip.positions.Length > 0)
        {
            // 【2026-12-02 攀墙子弹反向/炮口特效消失根因】源码 muzzle track 的单位是
            // "面朝方向为 +x" 的局部坐标：Idle=(22,-7) 在身前；而 Wallslide=(-22,-9)、
            // WallCling 后半段=(-23,-9) 是负值 —— 攀墙时 X 面朝墙，枪口实际在
            // **背墙那一侧**，子弹也朝背墙飞（Weapon_manager.gd:275-278）。
            // 旧代码无脑取 positions[0]：WallCling 拿到 (23,-8) 正 x → 炮口落进墙里
            // （实机"没有炮口特效"），再叠加 CombatManager 用 facingRight 直射 →
            // 子弹朝墙飞（实机"子弹是反的"）。这里攀墙统一取负 x 的那组关键帧。
            if (IsWallShootPose(pose))
            {
                foreach (var k in clip.positions)
                    if (k.v.x < 0f) return k.v;
            }
            return clip.positions[0].v;     // Godot px；MuzzleWorld 负责朝向/Y 翻转换算
        }
        return new Vector2(22f, -7f);       // 数据表缺失时的保守回退
    }

    public CharacterId Character
    {
        get => _character;
        set
        {
            if (_character == value) return;
            _character = value;
            _attackPoseTimer = 0f;
            _specialPoseTimer = 0f;
            _shootPoseLock = null;
            _charging = false;
            _stableScale = -1f;   // 角色身高不同，切换后重新采样缩放
            _stableVisualScale = -1f;   // 【v51】视觉口径一起重采样，避免换人后停在上一次的小尺寸
            _stableVisualBodyH = -1f;
            _stableBodyW = -1f;
            _stableBodyH = -1f;
            _footOffsetCaptured = false;
            ResetAnimation();
        }
    }

    /// <summary>
    /// 【2026-12-07 受击反馈】洛克人受击时由 HeroSwitchService.ApplyXDamage 调用。
    /// 只开自绘人偶的 damage 帧 + 闪烁窗口，绝不写宿主 cState（避免受击后卡死/交还卡死）。
    /// </summary>
    public void TriggerHurtVisual(float seconds)
    {
        if (seconds <= 0f) return;
        _hurtVisualUntil = Time.unscaledTime + seconds;
        // 立刻清掉会盖住受击帧的其他姿势（攻击/蓄力/必杀），但不动 Nova/飞行锁（技能无敌期本就吞伤害）
        _attackPoseTimer = 0f;
        _specialPoseTimer = 0f;
        _comboFramesTimer = 0f;
        _charging = false;
    }

    /// <summary>
    /// 【2026-12-07 受击体感】参考丝之歌/小骑士 StartRecoil：斜向上击退 + 顿帧。
    /// 关键约束：绝不写宿主 cState(no_input/recoiling/recoilFrozen)、不设 disablePause、
    /// 不调 SetState —— 那些是前几轮"受击后卡死"的根源。
    /// 击退只写 Rigidbody2D.linearVelocity（物理层可逆，下一帧宿主自行接管），
    /// 顿帧走宿主原生 GameManager.FreezeMoment(HeroDamage)（宿主自己的时间控制，会自动释放）。
    /// </summary>
    /// <param name="fromRight">伤害来源在角色右侧=true → 向左击退；左侧=false → 向右击退</param>
    // 【2026-12-07 第二轮受击体感】击退持续窗口：宿主 Move() 每物理帧重算速度，
    // 瞬时写一次下一帧就被摩擦清零。这里记一个限时窗口，由 CombatPatches 的
    // Patch_HurtKnockbackMove (Postfix on HeroController.Move) 每帧写回击退速度。
    internal float KnockbackUntil;
    internal float KnockbackVx;
    internal float KnockbackVy;
    // 【v17】窗口起点/时长：用 unscaledTime 计时，写回速度按剩余比例衰减，防顿帧续期飞天。
    internal float KnockbackStart;
    internal float KnockbackDuration;
    // 【v102】顿帧补偿：xHurtFreezeWait 用 unscaledTime 走，Window 必须在顿帧之外
    // 再保留完整 KnockbackDuration，否则 0.26s 窗口被 0.18s FreezeMoment 吃掉，
    // 玩家实际看不到击退位移。此字段只参与衰减计算，不改变窗口过期判定。
    internal float KnockbackFreezeComp;
    // 【v102】帧末兜底写回：Move Postfix 之后任何 LateUpdate 仍可能覆盖速度，
    // 这里在 WaitForEndOfFrame 再写一次，确保击退位移真正发生。
    private Coroutine _knockbackWriter;

    public void ApplyHurtImpulse(bool fromRight)
    {
        var hero = HeroController.instance;
        if (hero == null || !_takeover) return;
        var t = TuningConfig.Values;

        // 1) 斜向上击退：启动限时窗口，由 Move Postfix 每帧写回。
        //    （不碰 cState.recoiling —— 那是前几轮卡死的根源；只写刚体速度，物理层可逆）
        if (t.xHurtKnockbackEnabled > 0)
        {
            float vx = (fromRight ? -1f : 1f) * t.xHurtKnockbackVelocity;
            float vy = t.xHurtKnockbackVelocity * t.xHurtKnockbackUpRatio;
            // 【2026-12-09 v17 受 BOSS 特殊攻击飞天根治】
            // 根因：旧窗口用 Time.time，BOSS 攻击带 FreezeMoment(target≈0)，顿帧里游戏时间几乎停滞
            // → 0.26s 窗口现实里拖成数秒；BOSS 多段命中又每次 ApplyHurtImpulse 续期窗口；
            // 叠加 Patch_HurtKnockbackMove 每物理帧无条件写回固定 vy=5 → 持续上抛 = 直接飞天。
            // 正解：①窗口改 unscaledTime（顿帧照常走，不会被冻结拉长）；
            // ②窗口未过期时不续期（多段命中不再叠加/延长总时长）；③每帧写回的 vy 按剩余时间衰减。
            float nowUnscaled = Time.unscaledTime;
            if (nowUnscaled >= KnockbackUntil)
            {
                // 【v102】顿帧补偿：FreezeMoment 按 unscaledTime 消耗 0.18s，
                // 若窗口仍只有 0.26s，真正能运动的时间只剩 0.08s → 用户看到"没有击退"。
                // 把顿帧时长追加到窗口尾部，但衰减只按 KnockbackDuration 计算，
                // 既不吞位移，也不会恢复成旧版"BOSS 多段命中持续上抛飞天"。
                float freezeComp = t.xHurtFreezeEnabled > 0 ? Mathf.Max(0f, t.xHurtFreezeWait) : 0f;
                KnockbackStart = nowUnscaled;
                KnockbackDuration = Mathf.Max(0.05f, t.xHurtKnockbackSeconds);
                KnockbackFreezeComp = freezeComp;
                KnockbackVx = vx;
                KnockbackVy = vy;
                KnockbackUntil = nowUnscaled + KnockbackDuration + freezeComp;
                try
                {
                    var rb0 = hero.GetComponent<Rigidbody2D>();
                    if (rb0 != null) rb0.linearVelocity = new Vector2(vx, Mathf.Max(rb0.linearVelocity.y, vy));
                }
                catch { }
                StartKnockbackWriter();
                _log?.LogDebug($"[HURTfeel][v102] knockback window vx={vx:0.0} vy={vy:0.0} sec={KnockbackDuration:0.00} " +
                               $"freezeComp={freezeComp:0.00} fromRight={fromRight}");
            }
        }

        // 【v42】普通受击后安排一次性移动自愈（覆盖击退窗口0.26s + 顿帧0.18s）：
        // 原生 DamageHeroDirectly/TakeDamage 的 Prefix 被短路，但 FSM 后续 action
        // 仍可能写 hero_state=no_input / cState.recoiling，把水平移动 gate 掉。
        // 到点后 LateUpdate 无条件恢复（避开真实 hazard 链）。不续期：多段伤害只取最早一次。
        if (HurtMoveRestoreAt < 0f)
        {
            HurtMoveRestoreAt = Time.unscaledTime + Mathf.Max(0.45f, t.xHurtKnockbackSeconds + 0.25f);
            _hurtRestoreRetries = 3;   // 允许最多3次跟进（防状态被FSM延迟写回）
        }

        // 1.5) 受击"震撼"三件套（参考小骑士/丝之歌原生 TakeDamage）：
        //   a) 自绘人偶瞬间白闪（比无敌半透明闪烁更强烈）
        //   b) 宿主原生受击粒子 takeHitSingleEffectPrefab.Spawn()
        //   c) 宿主原生闪光 FSM damageEffectFSM.SendEvent("DAMAGE")
        // 全部反射 + try/catch，绝不写 cState / SetState。
        // 【2026-12-07 用户定稿】不要自绘红闪：白色放射光环交给宿主原生粒子。
        if (t.xHurtScalePunch > 0)
            _hurtPunchUntil = Time.unscaledTime + Mathf.Max(0.02f, t.xHurtScalePunchSeconds);
        SpawnHurtEffects(hero, t);
        if (t.xHurtCameraShake > 0) TriggerHurtCameraShake();

        // 2) 顿帧：宿主原生 GameManager.FreezeMoment 只有 5 参数重载
        //    (rampDown, wait, rampUp, targetSpeed, Action) —— 反编译 GameManager.decompiled.cs:5150。
        //    之前误传 targetSpeed=0f + wait=0.28s = 整个游戏完全静止 0.28 秒（"定在原地"根因）。
        // 第三轮：击退窗口改走游戏时间后，可以把 wait 提到 0.18s（原生 HeroDamage 为 0.28s）
        // 做真正的"卡一下"，不再担心顿帧吃掉击退；targetSpeed 保持 0.0001。
        if (t.xHurtFreezeEnabled > 0)
        {
            try
            {
                var gmType = typeof(GameManager);
                var instanceProp = gmType.GetProperty("instance",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var gm = instanceProp != null ? instanceProp.GetValue(null, null) : null;
                if (gm != null)
                {
                    var fm = gmType.GetMethod("FreezeMoment",
                        new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(System.Action) });
                    if (fm != null)
                    {
                        float s = t.xHurtFreezeScale;
                        var routine = fm.Invoke(gm, new object[]
                        {
                            0.01f * s,                    // rampDown
                            Mathf.Max(0.01f, t.xHurtFreezeWait * s), // wait (unscaled)
                            0.08f * s,                    // rampUp（短促回速，避免"定住"）
                            Mathf.Clamp01(t.xHurtFreezeTargetSpeed), // targetSpeed: 减速不停死
                            null                          // onFinish
                        });
                        if (routine is System.Collections.IEnumerator en) StartCoroutine(en);
                        _log?.LogDebug($"[HURTfeel] FreezeMoment target={t.xHurtFreezeTargetSpeed:0.00} wait={t.xHurtFreezeWait:0.00}s");
                    }
                    else _log?.LogWarning("[HURTfeel] FreezeMoment(5-arg) not found");
                }
            }
            catch (System.Exception e) { _log?.LogWarning($"[HURTfeel] freeze failed: {e.Message}"); }
        }
    }

    /// <summary>
    /// 【v102】帧末击退兜底：Move Postfix 之后仍可能有 LateUpdate 覆盖刚体速度
    /// （冲刺接管、浮空/风场、技能速度等）。WaitForEndOfFrame 在所有 LateUpdate 之后执行，
    /// 窗口内持续写回击退速度，确保位移真正发生；窗口结束立即停手，交还宿主物理。
    /// </summary>
    private void StartKnockbackWriter()
    {
        if (_knockbackWriter != null)
        {
            StopCoroutine(_knockbackWriter);
            _knockbackWriter = null;
        }
        if (TuningConfig.Values.xHurtKnockbackEnabled <= 0) return;
        _knockbackWriter = StartCoroutine(KnockbackWriter());
    }

    private IEnumerator KnockbackWriter()
    {
        var hero = HeroController.instance;
        if (hero == null) yield break;
        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb == null) yield break;

        while (ActiveTakeover
               && TuningConfig.Values.xHurtKnockbackEnabled > 0
               && Time.unscaledTime < KnockbackUntil)
        {
            yield return new WaitForEndOfFrame();
            if (!ActiveTakeover || TuningConfig.Values.xHurtKnockbackEnabled <= 0
                || Time.unscaledTime >= KnockbackUntil) break;

            // 顿帧期间不消耗衰减；顿帧结束后才按真实可运动时间衰减。
            float elapsed = Mathf.Max(0f, (Time.unscaledTime - KnockbackStart) - KnockbackFreezeComp);
            float remain = Mathf.Clamp01(1f - elapsed / Mathf.Max(0.01f, KnockbackDuration));
            if (remain <= 0f) break;
            try { rb.linearVelocity = new Vector2(KnockbackVx, KnockbackVy * remain); }
            catch { break; }
        }
        _knockbackWriter = null;
    }

    /// <summary>
    /// 【v42】普通受击后一次性移动自愈：把被 FSM 残留写坏的 no_input/recoiling/hero_state
    /// 状态位恢复到可操作态。只在真实 hazard 重生链未运行时执行，绝不打断黑屏传送。
    /// 只动 cState 状态位 + kinematic，不碰 layer/renderer/heroBox/gravity（那些才是过场卡死根）。
    /// </summary>
    private void RestoreMoveAfterHurt()
    {
        // 【2026-12-22 纠正】去掉 !ActiveTakeover 门控：双死交还后 ActiveTakeover=false，
        // 大黄蜂带着接管期残留的重力关闭/控制剥夺/names no_input 只能水平平移。
        // 交还后更需要这次自愈，门控恰好把它挡住——这正是"换回大黄蜂只能平移"的根因。
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        const System.Reflection.BindingFlags BF =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        try
        {
            var cs = hero.cState;
            var ct = cs.GetType();
            // 换场景过场期间宿主 EnterHero 自己会复位，绝不插手（否则门反复弹/穿地/镜头不跟）。
            if (FalconFlightController.InLevelTransition())
            {
                if (_hurtRestoreRetries > 0)
                {
                    _hurtRestoreRetries--;
                    HurtMoveRestoreAt = Time.unscaledTime + 0.4f;
                    _log?.LogInfo("[MMX][MOVERESTORE] defer (level transition)");
                }
                return;
            }
            // 真实即死重生链进行中：一律不碰，否则打断原生黑屏传送。
            bool doingHazard = false;
            var dhf = typeof(HeroController).GetField("doingHazardRespawn", BF);
            if (dhf != null && dhf.FieldType == typeof(bool)) doingHazard = (bool)dhf.GetValue(hero);
            var hdf = ct.GetField("hazardDeath", BF);
            bool hazardDeath = hdf != null && hdf.FieldType == typeof(bool) && (bool)hdf.GetValue(cs);
            var hrf = ct.GetField("hazardRespawning", BF);
            bool hazardResp = hrf != null && hrf.FieldType == typeof(bool) && (bool)hrf.GetValue(cs);
            if (doingHazard || hazardDeath || hazardResp)
            {
                // 【2026-12-22】原生链进行中不能直接丢弃这次自愈：交还时排的那一次
                // 恰好落在黑屏传送期，链跑完后 HazardRespawnReset 虽清状态位，但交还特效
                // 的 FreezeMoment/控制剥夺可能在其后写回。有重试额度就重排，等链结束兜底。
                if (_hurtRestoreRetries > 0)
                {
                    _hurtRestoreRetries--;
                    HurtMoveRestoreAt = Time.unscaledTime + 0.4f;
                    _log?.LogInfo("[MMX][MOVERESTORE] defer (real hazard chain active)");
                }
                else _log?.LogInfo("[MMX][MOVERESTORE] skip (real hazard chain active)");
                return;
            }

            // 【v77】抓取投技进行中保护：丝母等敌人的抓取会调宿主 RelinquishControl()
            // 置 controlReqlinquished=true + controlRelinquishedFrame=当前帧，并
            // AffectedByGravity(false) 关重力。v75/v76 的受击自愈会在 0.45s/跟进重试
            // 里清控制位+AcceptInput+恢复重力+kinematic=false——若此刻抓取仍在进行，
            // 等于替玩家强行挣脱，敌人 FSM 抓取判定失败 → "投技打不中"。
            // 判据：controlReqlinquished=true 且距离 relinquishedFrame 很近（<窗口帧）
            // → 判定抓取进行中，只推迟复查、绝不介入；窗口外仍置位才是真残留，照常清理。
            // 【v80 根治】controlReqlinquished / controlRelinquishedFrame 定义在 HeroController
            // 本体（反编译 823/847 行），不在 cState！v75/v77 用 ct = cState.GetType() 反射，
            // 两个字段恒 null → "抓取残留清理"与"抓取中护栏"全是死代码（日志 skip grab
            // 零触发即铁证）。后果：第一次抓取后 controlReqlinquished 残留 true，宿主
            // RelinquishControlNotVelocity() 的 if(!controlReqlinquished) 守卫拒绝第二次抓取
            // → "第一次能抓、后面抓不到"。
            // 修正类后：本自愈只在受击（抓取伤害结算）后 0.45s 触发，此刻抓取已近尾声，
            // 直接清残留是安全的；不再用 frameAge 窗口推迟（那会把残留拖到 2.5s 后，
            // Boss 连续抓取时仍被拒）。
            var heroType = typeof(HeroController);
            var relField = heroType.GetField("controlReqlinquished", BF);
            var crfField = heroType.GetField("controlRelinquishedFrame", BF);
            bool relNow = relField != null && relField.FieldType == typeof(bool) && (bool)relField.GetValue(hero);
            int crf = crfField != null && crfField.FieldType == typeof(int) ? (int)crfField.GetValue(hero) : -1;
            int frameAge = crf >= 0 ? Time.frameCount - crf : int.MaxValue;
            if (relNow)
                _log?.LogInfo($"[MMX][MOVERESTORE] grab residual detected (frameAge={frameAge}) -> clear");

            string before = "?";
            var hsField = typeof(HeroController).GetField("hero_state", BF);
            if (hsField != null)
            {
                object v = hsField.GetValue(hero);
                before = v != null ? v.ToString() : "null";
                if (v != null && v.ToString() == "no_input")
                {
                    string target = cs.onGround ? "idle" : "airborne";
                    hsField.SetValue(hero, System.Enum.Parse(v.GetType(), target));
                }
            }
            // 清 recoil 残留位（这些会让宿主 Move 把速度算成 0）
            foreach (string flag in new[] { "recoiling", "recoilFrozen" })
            {
                var f = ct.GetField(flag, BF);
                if (f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(cs)) f.SetValue(cs, false);
            }
            // 【2026-12-22 无限二段跳根治】受击自愈(0.45s 后)若在空中清跳跃位，
            // 会给玩家额外一次二段跳；跳跃位只由即死传送落地那一刻的 HazardRespawnReset 复位。
            // 【v75】丝母投技扣血后"动不了"根治：投技(抓取)期间宿主把控制权剥夺
            // (cState.controlReqlinquished=true / hero_state 特殊态)。原生 TakeDamage 被
            // 我们 Prefix 短路，投技结束的"恢复控制"链没跑完 → 输入闸门仍关。
            // 这里显式补一次 AcceptInput()（幂等），并清 controlReqlinquished 残留。
            // 【v80】这两个字段在 HeroController 本体而非 cState，用 heroType+hero 读写。
            foreach (string flag in new[] { "controlReqlinquished" })
            {
                var f = heroType.GetField(flag, BF);
                if (f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(hero)) f.SetValue(hero, false);
            }
            var acceptM = heroType.GetMethod("AcceptInput", BF);
            if (acceptM != null) acceptM.Invoke(hero, null);
            // 【v75】漂移根治：投技拖行期间脚底偏移采样被污染，重置后下一帧按真实
            // 站立碰撞盒重采，人偶不再停在被抓位置的错位上。
            _footOffsetCaptured = false;
            var rb = hero.GetComponent<Rigidbody2D>();
            if (rb != null && rb.isKinematic) rb.isKinematic = false;

            // 【v76】丝母投技后"空中平移"根治：
            // 抓取期宿主 RelinquishControl()+AffectedByGravity(false) 把 gravityScale 清 0
            // （原值存进 prevGravityScale），释放靠 RegainControl()->AffectedByGravity(true) 写回。
            // 原生 TakeDamage 被本 mod Prefix 短路 → 该恢复链没跑完；v75 只重开了输入闸门，
            // 结果变成"水平能走但 y 恒 0、悬在空中平移"（日志铁证 gnd=0 v=(8.25,0.00)）。
            // 这里显式把重力钉回宿主标准值，并同步 prevGravityScale 防止污染缓存再次写回。
            // 护栏：任何故意关重力的技能/状态进行中都不碰，否则会打断飞行/空冲/升龙/墙滑。
            bool gravitySkillActive = false;
            {
                var dashC = MegaDashController.Instance;
                var novaC = NovaStrikeController.Instance;
                var zgC = ZeroGigaController.Instance;
                var zuC = ZeroUppercutController.Instance;
                var ffC = FalconFlightController.Instance;
                var fgC = FalconGigaController.Instance;
                var seC = ShadowEnkourinController.Instance;
                gravitySkillActive = (dashC != null && dashC.IsAirDash)
                    || (novaC != null && novaC.IsActive)
                    || (zgC != null && zgC.IsActive)
                    || (zuC != null && zuC.IsActive)
                    || (ffC != null && ffC.IsActive)
                    || (fgC != null && fgC.IsActive)
                    || (seC != null && seC.IsActive)
                    || cs.wallSliding || cs.shadowDashing || cs.superDashing;
            }
            float gBefore = rb != null ? rb.gravityScale : -1f;
            if (rb != null && rb.gravityScale <= 0.01f && !gravitySkillActive)
            {
                float normalG = hero.DEFAULT_GRAVITY > 0.01f ? hero.DEFAULT_GRAVITY : 1f;
                rb.gravityScale = normalG;
                // 同步缓存：投技可能把 prevGravityScale 污染成 0，
                // 否则宿主下一次 AffectedByGravity(true) 又会把 0 写回 gravityScale。
                var pgsF = typeof(HeroController).GetField("prevGravityScale", BF);
                if (pgsF != null) pgsF.SetValue(hero, normalG);
                _log?.LogInfo($"[MMX][MOVERESTORE] gravity restored {gBefore:0.000}->{normalG:0.000} (throw residual)");
            }
            string after = hsField != null && hsField.GetValue(hero) != null ? hsField.GetValue(hero).ToString() : "?";
            _log?.LogInfo($"[MMX][MOVERESTORE] hero_state {before}->{after} recoil/hazard cleared g={gBefore:0.000}");
            // 交还后跟进复核动画闸门：接管期 StopAnimationControl 的残留可能在交还后才被写回。
            bool animFixed = !ActiveTakeover && RestoreHornetAnimation(hero, "moverestore");
            // 若刚清完又被写回 no_input（FSM 延迟写入），再安排一次跟进自愈
            // 【v75】投技场景：hero_state 可能是 idle/airborne（非 no_input），但控制
            // 被 FSM 延迟重剥夺（controlReqlinquished 再次置位）。检查该位也安排跟进。
            // 【2026-12-22】动画控制闸门 controlEnabled 也可能被 FSM 延迟写回 false，
            // 纳入跟进判据，避免"能行动但帧定格"在交还后才复发。
            bool controlLost = animFixed;
            {
                var cf = heroType.GetField("controlReqlinquished", BF);
                if (cf != null && cf.FieldType == typeof(bool) && (bool)cf.GetValue(hero)) controlLost = true;
                var animObj = typeof(HeroController).GetField("animCtrl", BF)?.GetValue(hero);
                var ctrlP = animObj?.GetType().GetProperty("controlEnabled", BF);
                if (ctrlP != null && !(ctrlP.GetValue(animObj, null) is bool ce && ce)) controlLost = true;
            }
            // 【v76】gravityStillOff：跟进采样时若仍在空中且重力又被 FSM 延迟关掉，
            // 也安排一次跟进重恢复（护栏同上：有技能锁重力时不算残留）。
            bool gravityStillOff = false;
            if (rb != null && rb.gravityScale <= 0.01f && !cs.onGround && !gravitySkillActive)
                gravityStillOff = true;
            if (_hurtRestoreRetries > 0 && (after == "no_input" || controlLost || gravityStillOff))
            {
                _hurtRestoreRetries--;
                HurtMoveRestoreAt = Time.unscaledTime + 0.3f;
            }
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][MOVERESTORE] failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【2026-12-22 交还大黄蜂帧定格根治】对齐宿主动画控制闸门。
    /// 反编译铁证：HeroAnimationController.Update() 首行 `if (!controlEnabled || waitingToEnter)`
    /// 直接跳过 UpdateAnimation()；RemapTk2DSpriteAnimator.LateUpdate(syncFrames=true) 又逐帧
    /// 把 sourceAnimator.CurrentFrame 同步到 targetSprite，于是大黄蜂就停在最后一次
    /// clip（蒸汽受击帧）不动，而 hero_state/acceptingInput 已被我们恢复 → 能移动/攻击但帧定格。
    /// 调用原生 HeroController.StartAnimationControlToIdle() 权威恢复 controlEnabled + 播当前态动画。
    /// </summary>
    private bool RestoreHornetAnimation(HeroController hero, string phase)
    {
        if (hero == null || hero.cState == null || hero.cState.dead) return false;
        const BindingFlags BF =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        try
        {
            var anim = typeof(HeroController).GetField("animCtrl", BF)?.GetValue(hero);
            if (anim == null) return false;
            var at = anim.GetType();
            var ctrlProp = at.GetProperty("controlEnabled", BF);
            var wteField = at.GetField("waitingToEnter", BF);
            var iphaProp = at.GetProperty("IsPlayingHurtAnim", BF);
            var tkAnim = at.GetField("animator", BF)?.GetValue(anim);
            var tt = tkAnim?.GetType();
            System.Reflection.MemberInfo clipProp = tt != null
                ? (System.Reflection.MemberInfo)tt.GetProperty("CurrentClip", BF) ?? tt.GetField("CurrentClip", BF)
                : null;
            System.Reflection.MemberInfo frameProp = tt != null
                ? (System.Reflection.MemberInfo)tt.GetProperty("CurrentFrame", BF) ?? tt.GetField("CurrentFrame", BF)
                : null;
            var pausedProp = tt?.GetProperty("Paused", BF);
            var curClip = ReadMember(clipProp, tkAnim);
            string clipName = curClip?.GetType().GetProperty("name", BF)?.GetValue(curClip, null)?.ToString()
                ?? curClip?.GetType().GetField("name", BF)?.GetValue(curClip)?.ToString() ?? "-";
            object frameObj = ReadMember(frameProp, tkAnim);
            bool ctrl = ctrlProp != null && ctrlProp.GetValue(anim, null) is bool b && b;
            bool wte = wteField != null && wteField.GetValue(anim) is bool w && w;
            bool paused = pausedProp != null && pausedProp.GetValue(tkAnim, null) is bool p && p;
            _log?.LogInfo($"[MMX][HORNETanim:{phase}] before ctrl={ctrl} wait={wte} paused={paused} clip={clipName} frame={frameObj} ts={Time.timeScale:0.000}");

            // 1 血时 "Idle Hurt" 是原版正常的残血待机，不强行打断；血>1 仍停在 Hurt/Prostrate
            // 就是本次蒸汽定格残留。
            bool lowHp = hero.playerData != null && hero.playerData.health <= 1;
            bool needFix = !ctrl || wte || paused
                || (!lowHp && (clipName.IndexOf("Hurt", System.StringComparison.OrdinalIgnoreCase) >= 0
                               || clipName.IndexOf("Prostrate", System.StringComparison.OrdinalIgnoreCase) >= 0));
            if (needFix)
            {
                if (wteField != null) wteField.SetValue(anim, false);
                if (iphaProp != null) iphaProp.SetValue(anim, false);
                if (pausedProp != null && paused) pausedProp.SetValue(tkAnim, false);
                // 原生权威入口：设 controlEnabled=true + actorState=hero_state + UpdateAnimation()
                var startM = typeof(HeroController).GetMethod("StartAnimationControlToIdle", BF,
                    null, System.Type.EmptyTypes, null);
                if (startM != null) startM.Invoke(hero, null);
                else
                {
                    var startA = at.GetMethod("StartControlToIdle", BF,
                        null, new[] { typeof(bool) }, null);
                    startA?.Invoke(anim, new object[] { false });
                }
                curClip = ReadMember(clipProp, tkAnim);
                clipName = curClip?.GetType().GetProperty("name", BF)?.GetValue(curClip, null)?.ToString()
                    ?? curClip?.GetType().GetField("name", BF)?.GetValue(curClip)?.ToString() ?? "-";
                _log?.LogInfo($"[MMX][HORNETanim:{phase}] restored -> ctrl={ctrlProp?.GetValue(anim, null)} wait={wteField?.GetValue(anim)} clip={clipName}");
            }
            return needFix;
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][HORNETanim:{phase}] failed: {e.Message}");
            return false;
        }
    }

    private static object ReadMember(System.Reflection.MemberInfo m, object target)
    {
        if (m == null || target == null) return null;
        if (m is System.Reflection.PropertyInfo p) return p.GetValue(target, null);
        if (m is System.Reflection.FieldInfo f) return f.GetValue(target);
        return null;
    }

    /// <summary>
    /// 【2026-12-22 大黄蜂冲刺后跑速变慢根治】交还时对齐宿主 sprintFSM（疾跑状态机）。
    /// 反编译铁证：HeroController.HeroDash() 末尾 sprintFSM.SendEvent("DASHED")，
    /// FinishedDashing() 末尾发 "CANCEL SPRINT" / "TRY SPRINT"；接管期我们短路了
    /// HeroDash/HeroDashPressed，sprintFSM 收不到这些事件，交还后可能留在 Dash 态，
    /// 导致冲刺结束后没能按原生链切回疾跑（表现为跑速掉档）。
    /// 只在明确卡在 Dash 态时补发原生 FinishedDashing 的事件组合，其余只打诊断快照。
    /// </summary>
    private void RestoreHornetSprint(HeroController hero)
    {
        if (hero == null || hero.cState == null || hero.cState.dead) return;
        const System.Reflection.BindingFlags BF =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        try
        {
            var fsm = typeof(HeroController).GetField("sprintFSM", BF)?.GetValue(hero);
            string state = fsm?.GetType().GetProperty("ActiveStateName", BF)?.GetValue(fsm, null)?.ToString() ?? "-";
            var cs = hero.cState;
            var sprintFlag = cs.GetType().GetField("isSprinting", BF);
            bool isSprinting = sprintFlag != null && sprintFlag.FieldType == typeof(bool) && (bool)sprintFlag.GetValue(cs);
            var runF = typeof(HeroController).GetField("RUN_SPEED", BF);
            var qRunF = typeof(HeroController).GetField("QUICKENING_RUN_SPEED", BF);
            string run = runF != null ? ((float)runF.GetValue(hero)).ToString("0.00") : "?";
            string qrun = qRunF != null ? ((float)qRunF.GetValue(hero)).ToString("0.00") : "?";
            _log?.LogInfo($"[MMX][HORNETsprint:handback] state={state} isSprinting={isSprinting} run={run} quicken={qrun}");
            if (fsm != null && state.IndexOf("Dash", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                fsm.GetType().GetMethod("SendEvent", BF, null, new[] { typeof(string) }, null)
                   ?.Invoke(fsm, new object[] { "CANCEL SPRINT" });
                fsm.GetType().GetMethod("SendEvent", BF, null, new[] { typeof(string) }, null)
                   ?.Invoke(fsm, new object[] { "TRY SPRINT" });
                string after = fsm.GetType().GetProperty("ActiveStateName", BF)?.GetValue(fsm, null)?.ToString() ?? "-";
                _log?.LogInfo($"[MMX][HORNETsprint:handback] recovered dash-stuck -> {after}");
            }
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][HORNETsprint:handback] failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【v32 用户定案】换人/换甲瞬间的短时停：复用宿主原生 GameManager.FreezeMoment，
    /// targetSpeed 不降到 0（只短促卡顿，不冻结 UI/动画逻辑）。由 HeroSwitchService 换人
    /// 与 CombatInput 换甲两处调用。开关 switchFreezeEnabled 默认开。
    /// </summary>
    public void TriggerSwitchFreeze()
    {
        var t = TuningConfig.Values;
        if (t.switchFreezeEnabled <= 0) return;
        try
        {
            var gmType = typeof(GameManager);
            var instanceProp = gmType.GetProperty("instance",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            var gm = instanceProp != null ? instanceProp.GetValue(null, null) : null;
            if (gm == null) return;
            var fm = gmType.GetMethod("FreezeMoment",
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(System.Action) });
            if (fm == null) { _log?.LogWarning("[SWITCHfreeze] FreezeMoment(5-arg) not found"); return; }
            float wait = Mathf.Max(0.02f, t.switchFreezeWait);
            var routine = fm.Invoke(gm, new object[]
            {
                0.01f,   // rampDown
                wait,    // wait (unscaled)
                0.06f,   // rampUp
                0.0001f, // targetSpeed：极慢但不完全停死
                null
            });
            if (routine is System.Collections.IEnumerator en) StartCoroutine(en);
            _log?.LogInfo($"[SWITCHfreeze] FreezeMoment wait={wait:0.00}s");
        }
        catch (System.Exception e) { _log?.LogWarning($"[SWITCHfreeze] freeze failed: {e.Message}"); }
    }

    /// <summary>
    /// 【2026-12-07 原生对齐】受击白色放射光环 + 闪光 FSM + 原生震撼受击音。
    /// 宿主 TakeDamage 反编译：5454 行 audioCtrl.PlaySound(HeroSounds.TAKE_HIT, playVibration:true)、
    /// 5520 行 takeHitSingleEffectPrefab.Spawn(transform.position)、9650 行 damageEffectFSM DAMAGE。
    /// 关键：必须走宿主 ObjectPoolExtensions.Spawn —— 内部会检查 ActiveRecycler 并发 "A SPAWN"；
    /// 直接 Instantiate+SetActive(true) 不会触发回收器的激活 FSM，光环/粒子根本不播（本次根治）。
    /// </summary>
    private void SpawnHurtEffects(HeroController hero, TuningValues values)
    {
        if (hero == null) return;
        var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var t = typeof(HeroController);

        // a) 白色放射光环：takeHitSingleEffectPrefab.Spawn(position)，走原生对象池激活
        if (values.xHurtParticleEnabled > 0)
        {
            try
            {
                var pf = t.GetField("takeHitSingleEffectPrefab", bf);
                var prefab = pf != null ? pf.GetValue(hero) as GameObject : null;
                if (prefab != null)
                {
                    var spawn = ObjectPoolExtensions.Spawn(prefab, hero.transform.position);
                    if (spawn != null)
                        _log?.LogDebug($"[HURTfeel] native hit halo spawned: {spawn.name}");
                }
            }
            catch (System.Exception e) { _log?.LogWarning($"[HURTfeel] halo spawn failed: {e.Message}"); }
        }

        // b) 原生闪光 FSM：damageEffectFSM.SendEvent("DAMAGE")
        if (values.xHurtEffectFsmEnabled > 0)
        {
            try
            {
                var ff = t.GetField("damageEffectFSM", bf);
                var fsm = ff != null ? ff.GetValue(hero) : null;
                if (fsm != null)
                {
                    var sendEvt = fsm.GetType().GetMethod("SendEvent", new[] { typeof(string) });
                    if (sendEvt != null) { sendEvt.Invoke(fsm, new object[] { "DAMAGE" }); _log?.LogDebug("[HURTfeel] damageEffectFSM DAMAGE sent"); }
                }
            }
            catch (System.Exception e) { _log?.LogWarning($"[HURTfeel] fsm effect failed: {e.Message}"); }
        }

        // c) 原生震撼受击音：audioCtrl.PlaySound(HeroSounds.TAKE_HIT, playVibration:true)
        //    不写死枚举命名空间：从方法参数类型取枚举再 Parse("TAKE_HIT")。
        if (values.xHurtNativeTakeHit > 0)
        {
            try
            {
                var acField = t.GetField("audioCtrl", bf);
                var ac = acField != null ? acField.GetValue(hero) : null;
                if (ac == null) return;
                MethodInfo play = null;
                foreach (var m in ac.GetType().GetMethods(bf))
                {
                    if (m.Name != "PlaySound") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType.IsEnum && ps[1].ParameterType == typeof(bool))
                    { play = m; break; }
                }
                if (play == null) return;
                object takeHit = System.Enum.Parse(play.GetParameters()[0].ParameterType, "TAKE_HIT");
                play.Invoke(ac, new object[] { takeHit, true });
                _log?.LogDebug("[HURTfeel] native TAKE_HIT sound sent");
            }
            catch (System.Exception e) { _log?.LogWarning($"[HURTfeel] native hurt sound failed: {e.Message}"); }
        }
    }

    /// <summary>
    /// 【2026-12-07 原生对齐】借用宿主原生镜头震动 FSM。
    /// CameraShake.ShakeSingle(CameraShakeCues cue) 的实现就是
    /// cameraShakeFSM.SendEvent(cue.ToString())；枚举值 SmallShake = 短促画面震动。
    /// 比之前复用的 EnemyKillShake 更贴合"受击画面震一下"。纯相机效果，不碰 cState/血量。
    /// </summary>
    private void TriggerHurtCameraShake(string cueName = "SmallShake", string tag = "HURTfeel")
    {
        try
        {
            // 【v21 震动失效根治】旧实现 GameCameras.instance.cameraShakeFSM.SendEvent("SmallShake")
            // 静默无效：反编译 Assembly-CSharp.dll 确认 GameCameras.cameraShakeFSM 只处理
            // "CANCEL SHAKE"/"RESUME SHAKE"，根本不认 "SmallShake" 事件 → 事件被吞。
            // 真正的原生 API 是 CameraShake.Shake(CameraShakeCues cue) 静态方法，内部遍历所有
            // CameraShake 组件调 ShakeSingle → FSM.SendEvent(cue.ToString())。
            // 【v26】cue 可指定：SmallShake 太弱时改 MedRumble / BigRumble，仍走原生 FSM。
            var asm = typeof(HeroController).Assembly;
            var shakeType = asm.GetType("CameraShake");
            var cueType = asm.GetType("CameraShakeCues");
            if (shakeType == null || cueType == null)
            {
                _log?.LogWarning($"[{tag}] CameraShake/CameraShakeCues type not found, shake skipped");
                return;
            }
            var shake = shakeType.GetMethod("Shake",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic);
            if (shake == null) { _log?.LogWarning($"[{tag}] CameraShake.Shake method not found"); return; }
            object cue = System.Enum.Parse(cueType, cueName);
            shake.Invoke(null, new object[] { cue });
            _log?.LogDebug($"[{tag}] CameraShake.Shake({cueName}) sent");
        }
        catch (System.Exception e) { _log?.LogDebug($"[{tag}] camera shake skipped: {e.Message}"); }
    }

    /// <summary>
    /// 【v18】招式砸地复用受击同款原生 SmallShake，程度完全一致（不另造自绘震动）。
    /// 只由技能控制器在落地瞬间调用一次。
    /// </summary>
    public void TriggerGameplayCameraShake()
    {
        TriggerHurtCameraShake();
    }

    /// <summary>
    /// 【v29 参考 KnightInSilkSong 定案】Zero 必杀改走小骑士法术同款原生事件：
    /// 反编译 KIS 资源包 Spell Control FSM 铁证——Desolate Dive 落地 / Abyss Shriek
    /// 都是 SendEventByName("BigShake") 到相机 FSM；丝之歌 coremanagers 的 CameraShake
    /// FSM 全局事件也确实包含 BigShake / EnemyKillShake。
    /// 旧版走 CameraShake.Shake(MedRumble) 只是 Normal 状态里的弱 rumble，幅度太小，
    /// 用户只看到打碎物件自带震动。这里直接对 GameCameras.cameraShakeFSM 发 BigShake。
    /// </summary>
    public void TriggerGameplayCameraShake(string cueName)
    {
        try
        {
            var gc = GameCameras.SilentInstance;
            var fsm = gc != null ? gc.cameraShakeFSM : null;
            if (fsm == null)
            {
                _log?.LogWarning("[GIGAshake] cameraShakeFSM missing, shake skipped");
                return;
            }
            string evt = cueName == "SmallShake" ? "SmallShake"
                       : cueName == "EnemyKillShake" ? "EnemyKillShake"
                       : "BigShake";
            fsm.SendEvent(evt);
            _log?.LogInfo($"[GIGAshake] cameraShakeFSM.SendEvent({evt}) sent");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[GIGAshake] camera shake failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【v67】只在特效触发的那一下震动：原生 BigShake 幅度不变，
    /// 但发事件后 0.03s（避开 FSM 状态动作写回 1.0s）把 "Big Shake Time" 压到指定秒数。
    /// </summary>
    public void TriggerShortCameraShake(string cueName, float seconds)
    {
        TriggerGameplayCameraShake(cueName);
        StartCoroutine(CompressCameraShake(seconds));
    }

    private IEnumerator CompressCameraShake(float seconds)
    {
        yield return new WaitForSecondsRealtime(0.03f);
        var gc = GameCameras.SilentInstance;
        var fsm = gc != null ? gc.cameraShakeFSM : null;
        if (fsm == null || fsm.FsmVariables == null) yield break;
        try
        {
            var f = fsm.FsmVariables.FindFsmFloat("Big Shake Time");
            if (f != null)
            {
                f.Value = Mathf.Max(0.02f, seconds);
                _log?.LogInfo($"[ENTRYshake] BigShake Time -> {f.Value:0.00}s");
            }
        }
        catch (System.Exception e) { _log?.LogDebug($"[ENTRYshake] compress skipped: {e.Message}"); }
    }

    /// <summary>
    /// 【Code Red 1:1】触发换人入场动画 Switch_In。
    /// X: times[0,0.05,0.1,0.15] frames[3,5,18,19]；Zero: times[0,0.05,0.1,0.15,0.2,0.3] frames[4,6,8,10,13,15]。
    /// 动画长度 0.25s（Zero 的 0.3 关键帧是 Godot 原表值，超过 length 会被截断，这里忠实保留时间轴）。
    /// </summary>
    public void PlaySwitchIn()
    {
        if (TuningConfig.Values.switchInFxEnabled <= 0) return;
        _switchInFrames = BakedSpriteSheet.GetSpawnFrames(_character);
        if (_switchInFrames == null || _switchInFrames.Length == 0)
        {
            _log?.LogWarning("[SWITCHfx] Spawn frames missing, skip entry anim");
            return;
        }
        _switchInActive = true;
        _switchInElapsed = 0f;
        // 入场期间清掉攻击/蓄力姿势，避免入场帧被招式覆盖
        _attackPoseTimer = 0f;
        _specialPoseTimer = 0f;
        _comboFramesTimer = 0f;
        _charging = false;
        _fxTimer = 0f;
        if (_overlayObject != null) _overlayObject.SetActive(false);
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_moonFxObject != null) { _moonFxObject.SetActive(false); _moonTimer = 0f; }

        // Code Red SND_PL_TELEPORT_IN（若已烘焙）
        AudioManager.Play(AudioManager.TeleportIn);
        _log?.LogInfo($"[SWITCHfx] PlaySwitchIn {_character}: {_switchInFrames.Length} spawn frames");
    }

    /// <summary>
    /// 【v67】换终极甲专用：播完整17帧 X4 原版入场序列（光束→能量球→蓝X→白闪→金甲），
    /// 覆盖简略版 PlaySwitchIn。仅在 X 接管态、换入终极甲时由 CombatInput 调用。
    /// 时序走 unscaledDeltaTime，配合延长的 FreezeMoment 时停也不冻住。
    /// </summary>
    public void PlayUltimateSwitchIn()
    {
        if (TuningConfig.Values.switchInFxEnabled <= 0) return;
        // 【v68】换甲动画开关：0=新17帧X4原版(默认)，1=旧v66 14帧混拼版。
        int style = Mathf.Clamp(TuningConfig.Values.ultimateEntryStyle, 0, 1);
        if (style == 1)
        {
            _ultEntry14Frames = BakedSpriteSheet.GetUltimateEntryLegacy14Frames();
            _ultEntryTimes = UltEntryLegacy14Times;
            _ultEntryStep = 1f;  // 旧表已是实际秒数
        }
        else
        {
            _ultEntry14Frames = BakedSpriteSheet.GetUltimateEntry14Frames();
            _ultEntryTimes = UltEntry14Times;
            // 【v69】每帧秒数走 tuning（默认0.5），时间表里存的是帧序号。
            _ultEntryStep = Mathf.Max(0.02f, TuningConfig.Values.ultimateEntryFrameSeconds);
        }
        if (_ultEntry14Frames == null || _ultEntry14Frames.Length == 0)
        {
            _log?.LogWarning("[ULTentry14] frames missing, fallback to PlaySwitchIn");
            _ultEntryTimes = null;
            PlaySwitchIn();
            return;
        }
        // 关掉简略入场，避免两套同时写 _renderer.sprite 打架
        _switchInActive = false;
        _switchInFrames = null;
        _ultEntry14Active = true;
        _ultEntry14Elapsed = 0f;
        _ultEntryFxTriggered = false;   // 【v70d】每次入场重置，等播放到白闪帧再触发外放光效
        _attackPoseTimer = 0f;
        _specialPoseTimer = 0f;
        _comboFramesTimer = 0f;
        _charging = false;
        _fxTimer = 0f;
        if (_overlayObject != null) _overlayObject.SetActive(false);
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_moonFxObject != null) { _moonFxObject.SetActive(false); _moonTimer = 0f; }
        AudioManager.Play(AudioManager.TeleportIn);
        // 【v71】电梯到达音不再在入场瞬间播：改为对齐白闪帧(f09)的外放特效触发点，
        // 与光效/全屏伤害同一帧爆发，音画同步。见下方 pick>=UltEntryFxTriggerFrame 分支。
        _log?.LogInfo($"[ULTentry14] PlayUltimateSwitchIn: {_ultEntry14Frames.Length} frames");
    }

    /// <summary>
    /// 【v66】换终极甲的加长时停：复用原生 FreezeMoment，wait 用专门的更长值，
    /// 让14帧入场有足够展示时间。其它换甲/换人仍走短的 TriggerSwitchFreeze()。
    /// </summary>
    /// <summary>
    /// 【v69】当前换甲入场动画的总时长（秒），供时停覆盖到播放结束。
    /// style=0 新表存帧序号×每帧秒数；style=1 旧表存实际秒数。
    /// </summary>
    public float UltimateEntryTotalSeconds()
    {
        int style = Mathf.Clamp(TuningConfig.Values.ultimateEntryStyle, 0, 1);
        float[] times = style == 1 ? UltEntryLegacy14Times : UltEntry14Times;
        float step = style == 1 ? 1f : Mathf.Max(0.02f, TuningConfig.Values.ultimateEntryFrameSeconds);
        if (times == null || times.Length == 0) return 0f;
        return times[times.Length - 1] * step + 0.5f * step;
    }

    /// <summary>
    /// 【v71】换终极甲外放特效触发时，对全屏敌人造成固定伤害（音画/判定同帧）。
    /// 伤害值走 tuning.ultimateEntryBurstDamage，0=关闭。白闪帧触发一次（由 _ultEntryFxTriggered 保证）。
    /// </summary>
    private void TriggerUltimateBurstDamage()
    {
        int dmg = TuningConfig.Values.ultimateEntryBurstDamage;
        if (dmg <= 0) return;
        try
        {
            int n = DamageService.HitAllOnScreen(dmg);
            _log?.LogInfo($"[ULTburst] on-screen enemies damaged {dmg}, hits={n}");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[ULTburst] failed: {e.Message}");
        }
    }

    public void TriggerUltimateSwitchFreeze()
    {
        var t = TuningConfig.Values;
        if (t.switchFreezeEnabled <= 0) return;
        try
        {
            var gmType = typeof(GameManager);
            var instanceProp = gmType.GetProperty("instance",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            var gm = instanceProp != null ? instanceProp.GetValue(null, null) : null;
            if (gm == null) return;
            var fm = gmType.GetMethod("FreezeMoment",
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(System.Action) });
            if (fm == null) { _log?.LogWarning("[ULTfreeze] FreezeMoment(5-arg) not found"); return; }
            // 【v69】时停持续到换甲动画播完：wait = 入场序列总时长（帧数×每帧秒数）。
            float animTotal = UltimateEntryTotalSeconds();
            float wait = Mathf.Max(0.02f, animTotal > 0f ? animTotal : t.ultimateEntryFreezeWait);
            var routine = fm.Invoke(gm, new object[]
            {
                0.01f, wait, 0.06f, 0.0001f, null
            });
            if (routine is System.Collections.IEnumerator en) StartCoroutine(en);
            _log?.LogInfo($"[ULTfreeze] FreezeMoment wait={wait:0.00}s");
        }
        catch (System.Exception e) { _log?.LogWarning($"[ULTfreeze] freeze failed: {e.Message}"); }
    }

    /// <summary>
    /// 【v66】换回大黄蜂时停：原生 FreezeMoment，让白闪遮罩/入场特效有展示时间。
    /// </summary>
    public void TriggerHornetEntryFreeze()
    {
        var t = TuningConfig.Values;
        if (t.switchFreezeEnabled <= 0 || t.hornetEntryFreezeEnabled <= 0) return;
        try
        {
            var gmType = typeof(GameManager);
            var instanceProp = gmType.GetProperty("instance",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            var gm = instanceProp != null ? instanceProp.GetValue(null, null) : null;
            if (gm == null) return;
            var fm = gmType.GetMethod("FreezeMoment",
                new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(System.Action) });
            if (fm == null) { _log?.LogWarning("[HORNETfreeze] FreezeMoment(5-arg) not found"); return; }
            float wait = Mathf.Max(0.02f, t.hornetEntryFreezeWait);
            var routine = fm.Invoke(gm, new object[] { 0.01f, wait, 0.06f, 0.0001f, null });
            if (routine is System.Collections.IEnumerator en) StartCoroutine(en);
            _log?.LogInfo($"[HORNETfreeze] FreezeMoment wait={wait:0.00}s");
        }
        catch (System.Exception e) { _log?.LogWarning($"[HORNETfreeze] freeze failed: {e.Message}"); }
    }

    /// <summary>
    /// 【双死阵亡帧】双角色全灭且"切回大黄蜂"开关关闭时调用：
    /// 锁定当前角色的 Dying 帧并保持人偶显示，宿主大黄蜂仍隐藏，
    /// 随后宿主原生死亡流程负责回上次存档点。复活时由 ClearDeathPose() 清除。
    /// </summary>
    public void PlayDeathPose(CharacterId character)
    {
        _deathPoseSprite = BakedSpriteSheet.GetDyingFrame(character);
        _deathPoseActive = true;
        _switchInActive = false;
        _ultEntry14Active = false;
        _attackPoseTimer = 0f;
        _comboFramesTimer = 0f;
        _charging = false;
        _fxTimer = 0f;
        if (_overlayObject != null) _overlayObject.SetActive(false);
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_fxBackObject != null) _fxBackObject.SetActive(false);
        _log?.LogInfo($"[DEATHdiag] PlayDeathPose {character}: dying frame={(_deathPoseSprite != null)}");
    }

    public void ClearDeathPose()
    {
        _deathPoseActive = false;
        _deathPoseSprite = null;
    }

    public void Initialize(ManualLogSource log, CharacterId character)
    {
        _log = log;
        Instance = this;
        _character = character;
        BuildDoll();

        // 预加载 X 蓄力特效帧（粒子行 + 光球行）
        _chargeGlowFrames = BakedSpriteSheet.GetEffectFrames("x_charge_fx.png", 0);
        _chargeOrbFrames = BakedSpriteSheet.GetEffectFrames("x_charge_fx.png", 1);
        // 【2026-12-08 X6 影子甲】蓄力円月輪外圈 9 帧（PS1 Weapons.png b20 下行）
        _moonFrames = BakedSpriteSheet.GetEffectFrames("shadow_moon.png");
        // 【2026-12-06 尾焰重切】飞行推进器三向尾焰（源图 b17 硬切，蓝甲/尾焰完整）
        _thrusterFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, Anim.Thruster);
        _thrusterHFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, "thruster_h");
        _thrusterUpFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, "thruster_up");
        _thrusterDownFrames = BakedSpriteSheet.GetArmorFrame(ArmorId.Falcon, "thruster_down");

        // 默认不接管：进游戏是大黄蜂，按切换键才变洛克人
        Takeover = false;
        HookPreCull();   // 渲染前最后一道防线：接管期强制隐藏大黄蜂本体（BOSS 房间闪回根治）
        _log.LogInfo($"HeroVisualController initialized. Character={_character}, takeover=OFF (Hornet visible)");
    }

    private void BuildDoll()
    {
        _doll = new GameObject("MegaManX Player");
        _doll.transform.SetParent(transform, false);
        _renderer = _doll.AddComponent<SpriteRenderer>();

        // 剑光叠加层：挂在人偶下，跟随身体帧同步翻转/缩放。
        // 只有 Zero 挥剑时显示，帧来自 Attacks/Saber/*（纯剑气，无身体）。
        _overlayObject = new GameObject("Zero Saber Overlay");
        _overlayObject.transform.SetParent(_doll.transform, false);
        _overlayRenderer = _overlayObject.AddComponent<SpriteRenderer>();
        _overlayObject.SetActive(false);

        // 招式特效层：不挂在人偶下，独立定位到角色前方（避免受翻转缩放影响）
        _fxObject = new GameObject("MegaManX FX");
        _fxObject.transform.SetParent(transform, false);
        _fxRenderer = _fxObject.AddComponent<SpriteRenderer>();
        _fxObject.SetActive(false);

        // 炮口后层（Muzzle_Back）：源码 show_behind_parent=true、z_index=-1。
        _fxBackObject = new GameObject("MegaManX FX Back");
        _fxBackObject.transform.SetParent(transform, false);
        _fxBackRenderer = _fxBackObject.AddComponent<SpriteRenderer>();
        _fxBackObject.SetActive(false);

        // 【2026-12-08 X6 影子甲】蓄力円月輪外圈层：z 在人偶之后，包住角色
        _moonFxObject = new GameObject("MegaManX Shadow Moon FX");
        _moonFxObject.transform.SetParent(transform, false);
        _moonFxRenderer = _moonFxObject.AddComponent<SpriteRenderer>();
        _moonFxObject.SetActive(false);

        // 【2026-12-21】幻梦零觉醒气焰：挂在人偶下，跟随翻转/缩放；
        // sortingOrder 压到人物本体之后（红色气焰叠加层在人物后面）。
        _auraObject = new GameObject("Genmu Aura");
        _auraObject.transform.SetParent(_doll.transform, false);
        _auraRenderer = _auraObject.AddComponent<SpriteRenderer>();
        _auraObject.SetActive(false);

        _doll.SetActive(false);
    }

    private bool _reportedError;

    private void LateUpdate()
    {
        // 【2026-12-22 菜单卡顿根治】主菜单/初始化页不跑 pose、碰撞盒、卡死巡检、
        // 气焰等游玩期每帧逻辑，接管标志原样保留，回到关卡下一帧自然恢复。
        if (MegaManXPlugin.InMenuOrInit()) return;
        try
        {
            PosePlayer();
            UpdateCrouchHitbox();

            // 蓄力等级延迟清零：给攻击判定留出读取窗口
            if (_chargeResetPending && Time.unscaledTime >= _chargeResetAt)
            {
                DamageService.ChargeLevel = 0;
                _chargeResetPending = false;
            }

            // 【v42 受击后动不了根治】一次性移动自愈：普通受击后到点无条件恢复移动状态。
            // 不吃 transitioning/RespawnGuard skip —— 它们正是这次两头落空、no_input 残留的元凶。
            // 唯一护栏：真实 hazard 重生链（hazardDeath/hazardRespawning/doingHazardRespawn）进行中绝不碰。
            if (HurtMoveRestoreAt >= 0f && Time.unscaledTime >= HurtMoveRestoreAt)
            {
                HurtMoveRestoreAt = -1f;   // 一次性，先清标记避免重入
                RestoreMoveAfterHurt();
            }

            // 【v37 兜底 / v39 修正】接管期低频清 no_input/doingHazardRespawn 残留：
            // 【v39】原生即死链进行中（RespawnGuard，覆盖黑屏+场景重载+复活约2.6s）时
            // 必须跳过——原生 DieFromHazard/HazardRespawn 正依赖 doingHazardRespawn/no_input/
            // hazardDeath 这些状态跑完黑屏传送，兜底清掉会把原生链打断（回到"动不了/黑屏不亮"）。
            // 原生链结束后若真有残留（短路路径遗留），下一轮 0.3s 兜底会清。
            if (ActiveTakeover && Time.unscaledTime >= _nextStuckClear
                && !NovaInvulnShared.RespawnGuard)
            {
                _nextStuckClear = Time.unscaledTime + 0.3f;
                NovaInvulnShared.ClearStuckHazardRespawn(HeroController.instance);
            }

            // 【v72】独立 no_input 巡检：不依赖 ActiveTakeover 标志。
            // 日志铁证：Song_Enclave→Song_Enclave_Tube 过场后 hero_state=no_input 残留，
            // 方向键能改 facing 但 velocity 恒 (0,0)；原 0.3s 兜底只在接管态跑，漏网。
            if (Time.unscaledTime >= _nextNoInputProbe)
            {
                _nextNoInputProbe = Time.unscaledTime + 0.3f;
                ProbeNoInputStuck();
            }

            // 【2026-12-21】幻梦零觉醒气焰（常驻叠加层，仅状态期间显示）。
            UpdateGenmuAura();
        }
        catch (System.Exception e)
        {
            // 单帧异常不应让渲染器永久失效；只报一次避免日志刷屏
            if (!_reportedError)
            {
                _log?.LogError($"HeroVisualController.LateUpdate failed: {e}");
                _reportedError = true;
            }
        }
    }

    /// <summary>
    /// 【2026-12-21】幻梦零觉醒气焰：常驻叠加层，仅状态期间显示，4帧循环。
    /// 站立用上行4帧（竖火团），冲刺用下行4帧（横火团）——对齐用户"红色气焰叠加层在人物后面"。
    /// 挂在 _doll 下自动跟随翻转/缩放；这里只管帧推进、显隐、排序层压到人物之后。
    /// </summary>
    private void UpdateGenmuAura()
    {
        if (_auraObject == null || _auraRenderer == null) return;
        var g = GenmuStateController.Instance;
        bool active = ActiveTakeover && g != null && g.IsActive
                      && _character == CharacterId.Zero;

        if (!active)
        {
            if (_auraObject.activeSelf) _auraObject.SetActive(false);
            return;
        }

        // 懒加载帧（首次进入幻梦零才加载，避免常态开销）。
        if (_auraStandFrames == null || _auraStandFrames.Length == 0)
        {
            _auraStandFrames = BakedSpriteSheet.GetGenmuAuraStand();
            _auraDashFrames = BakedSpriteSheet.GetGenmuAuraDash();
        }

        bool dashing = MegaDashController.Instance != null && MegaDashController.Instance.IsDashing;
        var frames = dashing ? _auraDashFrames : _auraStandFrames;
        if (frames == null || frames.Length == 0)
        {
            if (_auraObject.activeSelf) _auraObject.SetActive(false);
            return;
        }

        if (!_auraObject.activeSelf) _auraObject.SetActive(true);

        // 4 帧循环，专用帧速 genmuAuraFps（用户定案每帧 0.05s = 20fps）。
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuAuraFps);
        _auraFrameFloat += Time.deltaTime * fps;
        int idx = Mathf.FloorToInt(_auraFrameFloat) % frames.Length;
        _auraRenderer.sprite = frames[idx];

        // 人偶本体 localScale 已含翻转；气焰跟随，无需额外 flip。
        // 【2026-12-21 二次层级修正】Unity 2D 相机看 +z，z 越大越远离相机、绘制越靠后。
        // 旧值 local z=-0.0005 → 世界 z=0.0034 < 人物 0.0039 → 气焰在人物【前面】遮住人物。
        // 改为 local z=+0.0015 → 世界 z=0.0054 > 人物 0.0039 → 气焰在人物【后面】；
        // 同时 sortingOrder 保持与人物相同（不 -1），避免掉到背景之后被吞。
        // 【2026-12-21 三次修正】站立/冲刺帧内容布局不同，必须分别设 Y：
        // 站立帧内容贴图片底(bbox y=88/89)→ Y≈44px 让内容贴脚底；
        // 冲刺帧内容在图片上半(bbox y=0~54/64，内容底边距中心约22px)→ Y≈22px 让底边贴脚底。
        // X 修正：站立内容偏左4.5px→+4.5，冲刺内容偏右→-4.5。
        // 【2026-12-21 四修】气焰是 _doll 子物体，父级 localScale.x=-1 已经完成左右镜像；
        // 旧代码再乘 xSign 等于二次取反，朝左时气焰跑到人物右侧。这里直接用局部空间常量，不再乘朝向。
        var av = TuningConfig.Values;
        // 【2026-12-22 用户反馈】冲刺气焰偏高且偏前：
        // 冲刺 Y 在旧 22 基础上叠加 genmuAuraDashYDeltaPx(-8) → 实际 14px；
        // 冲刺 X 用独立 genmuAuraDashXOffsetPx(-10)，比旧 -4.5 再往后收 5.5px；
        // 站立仍走原 genmuAuraYOffsetPx / genmuAuraXCorrectPx，不受影响。
        float auraY = (dashing ? (av.genmuAuraDashYOffsetPx + av.genmuAuraDashYDeltaPx)
                               : av.genmuAuraYOffsetPx) / BakedSpriteSheet.PixelsPerUnit;
        float auraX = (dashing ? av.genmuAuraDashXOffsetPx : av.genmuAuraXCorrectPx)
                      / BakedSpriteSheet.PixelsPerUnit;
        _auraObject.transform.localPosition = new Vector3(auraX, auraY, 0.0015f);
        _auraObject.transform.localScale = Vector3.one;
        _auraRenderer.sortingLayerID = _renderer != null ? _renderer.sortingLayerID : 0;
        _auraRenderer.sortingOrder = _renderer != null ? _renderer.sortingOrder : 0;
    }

    /// <summary>
    /// 【v72】独立 no_input 卡死巡检：每 0.3s 采一次样，连续 3 次（~0.9s）都停在
    /// hero_state=no_input 且不在真实 hazard 重生链里，就强制走一次轻量恢复。
    /// 与 v37 兜底的区别：不看 ActiveTakeover —— 本次事故日志显示切场景后
    /// 过了场仍 v=(0,0)、facing 随输入变，正是 no_input 残留而原兜底恰好没覆盖。
    /// </summary>
    private void ProbeNoInputStuck()
    {
        try
        {
            // 【2026-12-22 大黄蜂冲刺后跑速变慢根治】非接管期一律不碰宿主状态机：
            // 日志铁证（LogOutput.log 981-1014）大黄蜂正常移动时 hero_state 会周期性
            // 处于 no_input（宿主 sprintFSM / Dash 链路的正常过渡态），本巡检不看
            // ActiveTakeover，每 0.9s 就强改 hero_state + 调 SetStartingMotionState()
            // （清 extraAirMoveVelocities / FilterInput / SetState）和 RestoreCameraFollow，
            // 打断原生冲刺→疾跑(sprintFSM TRY SPRINT)衔接 → 冲刺一段距离后跑速退回慢档。
            // no_input 残留自愈只服务洛克人接管期；交还后大黄蜂完全交给宿主原生链。
            if (!ActiveTakeover) { _noInputProbeStreak = 0; return; }
            // 【v151】钟道站/快速传送面板与骑行过场期间，no_input 是宿主的正当过场态
            if (BellwayTravelDiag.IsActive) { _noInputProbeStreak = 0; return; }
            if (NovaInvulnShared.RespawnGuard) { _noInputProbeStreak = 0; return; }
            // 【2026-12-22 换场景四连故障根治】EnterHero/EXITING_LEVEL 期间
            // hero_state=no_input 是宿主的正常过场态，不是卡死；此时强改
            // isHeroInPosition/transitioning/acceptingInput 会打断过场链 →
            // 看不到人物、撞入口门反复弹回上一场景、镜头不跟随、穿地板。
            if (FalconFlightController.InLevelTransition())
            {
                _noInputProbeStreak = 0;
                return;
            }
            var hero = HeroController.instance;
            if (hero == null || hero.cState == null || hero.cState.dead)
            {
                _noInputProbeStreak = 0;
                return;
            }
            const System.Reflection.BindingFlags BF =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var cs = hero.cState;
            var ht = typeof(HeroController);
            var ct = cs.GetType();

            // 真实的即死/复活链进行中绝不碰（黑屏传送依赖这些状态跑完）。
            var dhf = ht.GetField("doingHazardRespawn", BF);
            var hdf = ct.GetField("hazardDeath", BF);
            var hrf = ct.GetField("hazardRespawning", BF);
            bool doingHazard = dhf != null && dhf.FieldType == typeof(bool) && (bool)dhf.GetValue(hero);
            bool hazardDeath = hdf != null && hdf.FieldType == typeof(bool) && (bool)hdf.GetValue(cs);
            bool hazardResp = hrf != null && hrf.FieldType == typeof(bool) && (bool)hrf.GetValue(cs);
            if (doingHazard || hazardDeath || hazardResp)
            {
                _noInputProbeStreak = 0;
                return;
            }
            var transField = ct.GetField("transitioning", BF);
            if (transField != null && transField.FieldType == typeof(bool)
                && (bool)transField.GetValue(cs))
            {
                _noInputProbeStreak = 0;
                return;
            }

            // 只在 hero_state 真的是 no_input 时累计；原本 idle/airborne 不动是正常的。
            var hsField = ht.GetField("hero_state", BF);
            object v = hsField == null ? null : hsField.GetValue(hero);
            if (v == null || v.ToString() != "no_input")
            {
                _noInputProbeStreak = 0;
                return;
            }

            if (++_noInputProbeStreak < 3) return;
            _noInputProbeStreak = 0;
            // 【2026-12-22 收敛】不再调 ClearStuckHazardRespawn——它在 cState.transitioning /
            // levelTransition / Active 等层层 early return 处跳过（日志铁证），no_input 从没被
            // 真正清掉。改用一步到位的 ForceRecoverNoInput：此处已确认无真实 hazard 链、
            // 连续 0.9s no_input，直接钉回可操作态（只动状态位/跳跃位/重力/kinematic，
            // 不碰 layer/renderer/heroBox 过场恢复链字段）。
            NovaInvulnShared.ForceRecoverNoInput(hero);
            _log?.LogWarning("[MMX][STUCKprobe] no_input >=0.9s -> ForceRecoverNoInput");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[MMX][STUCKprobe] failed: {e.Message}");
        }
    }

    /// <summary>
    /// 【2026-12-05 十轮】下蹲时同步缩小宿主受击碰撞盒。
    /// 下蹲是 mod 纯视觉伪造状态（宿主无原生 crouch），若不改 heroBox，
    /// 人物视觉蹲下但受击框仍是站立高度 → 判定与外观不符（用户实测要求）。
    /// 只在状态切换瞬间写一次 size/offset（保持脚底不动），退出时精确还原；
    /// 绝不在每帧读 col.bounds 追噪声（通用抖动铁律）。
    /// </summary>
    private void UpdateCrouchHitbox()
    {
        var hero = HeroController.instance;
        var t = TuningConfig.Values;
        if (hero == null || !_takeover || t.crouchHitboxHeightScale <= 0f)
        {
            if (_crouchHitboxApplied) RestoreCrouchHitbox();
            return;
        }
        var col = hero.GetComponent<BoxCollider2D>();
        if (col == null) return;

        // 【2026-12-06】giga 激活期间强制还原已缩小的下蹲碰撞盒（落凤破按住↓触发）。
        var gigaNow = ZeroGigaController.Instance;
        if (gigaNow != null && gigaNow.IsActive)
        {
            if (_crouchHitboxApplied) RestoreCrouchHitbox();
            return;
        }

        bool crouch = IsCrouchIdleNow();
        if (crouch && !_crouchHitboxApplied)
        {
            _crouchHitboxCollider = col;
            _crouchHitboxOriginalSize = col.size;
            _crouchHitboxOriginalOffset = col.offset;
            float bottomBefore = col.bounds.min.y;
            ShrinkCrouchCollider(col, bottomBefore);
            _crouchHitboxApplied = true;
            ApplyCrouchHurtbox(true, bottomBefore);
            _log?.LogInfo($"[CROUCHdiag] ON who={(Character == CharacterId.X ? "X" : "Zero")} " +
                          $"size {_crouchHitboxOriginalSize.y:0.000}->{col.size.y:0.000} " +
                          $"bottom {bottomBefore:0.000}->{col.bounds.min.y:0.000} " +
                          $"off {_crouchHitboxOriginalOffset.y:0.000}->{col.offset.y:0.000}");
        }
        else if (crouch && _crouchHitboxApplied && _crouchHitboxCollider == col)
        {
            // 【2026-12-06 三问题根治③】状态锁存期间若宿主把 size 改回去，
            // 判定框会保持站立高度（用户"判定框还是高了"）。检测到尺寸漂移就重贴一次，
            // 底边仍以"还原后的站立脚底"为准，绝不让缩小盒整体抬高。
            if (Mathf.Abs(col.size.y - _crouchHitboxTargetHeight)
                > Mathf.Max(0.01f, _crouchHitboxTargetHeight * 0.02f))
            {
                float standFoot = RestoreCrouchFootWorldY(col);
                ShrinkCrouchCollider(col, standFoot);
                ApplyCrouchHurtbox(true, standFoot);
                _log?.LogWarning($"[CROUCHdiag] REAPPLY size={col.size.y:0.000} bottom={col.bounds.min.y:0.000}");
            }
        }
        else if (!crouch && _crouchHitboxApplied)
        {
            _log?.LogInfo($"[CROUCHdiag] OFF who={(Character == CharacterId.X ? "X" : "Zero")}");
            RestoreCrouchHitbox();
        }
    }

    /// <summary>
    /// 【2026-12-06 受击盒根治】缩放/还原 HeroBox.box —— 敌人攻击(含飞行物从上飞过)
    /// 的命中检测盒。与青色物理盒是两套独立 collider，必须同步缩。
    /// 从 HeroController.heroBox (自定义 HeroBox 组件) 反射取私有字段 box(BoxCollider2D)。
    /// 底边用实测 bounds 补偿锚定，绝不让受击盒整体上移（否则下蹲悬空判定）。
    /// </summary>
    private void ApplyCrouchHurtbox(bool shrink, float targetBottom)
    {
        var hero = HeroController.instance;
        if (hero == null) return;
        var t = TuningConfig.Values;
        if (!_heroBoxResolveTried)
        {
            _heroBoxResolveTried = true;
            var bf = System.Reflection.BindingFlags.Instance |
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            _heroBoxField = typeof(HeroController).GetField("heroBox", bf);
            if (_heroBoxField != null)
            {
                var heroBoxObj = _heroBoxField.GetValue(hero);
                if (heroBoxObj != null)
                    _heroBoxColliderField = heroBoxObj.GetType().GetField("box", bf);
            }
            bool ok = _heroBoxField != null && _heroBoxColliderField != null;
            _log?.LogInfo($"[CROUCHdiag] HURTBOX resolve={ok} " +
                          $"heroField={_heroBoxField != null} boxField={_heroBoxColliderField != null}");
            if (!ok) return;
        }
        if (_heroBoxField == null || _heroBoxColliderField == null) return;

        var heroBoxInst = _heroBoxField.GetValue(hero);
        var col = heroBoxInst != null ? _heroBoxColliderField.GetValue(heroBoxInst) as BoxCollider2D : null;
        if (col == null) return;

        float scale = Mathf.Clamp01(t.crouchHurtboxHeightScale);
        if (!shrink || scale <= 0f)
        {
            if (_crouchHurtboxApplied && _crouchHurtboxCollider != null)
            {
                _crouchHurtboxCollider.size = _crouchHurtboxOriginalSize;
                _crouchHurtboxCollider.offset = _crouchHurtboxOriginalOffset;
                _log?.LogInfo($"[CROUCHdiag] HURT-OFF size restored {_crouchHurtboxCollider.size.y:0.000}");
            }
            _crouchHurtboxApplied = false;
            _crouchHurtboxCollider = null;
            return;
        }

        if (!_crouchHurtboxApplied || _crouchHurtboxCollider != col)
        {
            _crouchHurtboxCollider = col;
            _crouchHurtboxOriginalSize = col.size;
            _crouchHurtboxOriginalOffset = col.offset;
        }
        float bottomBefore = col.bounds.min.y;
        float h = Mathf.Max(0.1f, _crouchHurtboxOriginalSize.y * scale);
        float dy = (_crouchHurtboxOriginalSize.y - h) * 0.5f;
        col.size = new Vector2(_crouchHurtboxOriginalSize.x, h);
        col.offset = new Vector2(_crouchHurtboxOriginalOffset.x, _crouchHurtboxOriginalOffset.y - dy);
        // 底边锚定：用传入的站立脚底(与青色盒同一世界 Y)，不受缩小盒自身 bounds 影响
        float err = targetBottom - col.bounds.min.y;
        float sy = col.transform.lossyScale.y;
        if (Mathf.Abs(err) > 1e-4f && Mathf.Abs(sy) > 1e-4f)
            col.offset = new Vector2(col.offset.x, col.offset.y + err / sy);
        _crouchHurtboxApplied = true;
        _log?.LogInfo($"[CROUCHdiag] HURT-ON size {_crouchHurtboxOriginalSize.y:0.000}->{col.size.y:0.000} " +
                      $"bottom {bottomBefore:0.000}->{col.bounds.min.y:0.000} target={targetBottom:0.000}");
    }

    /// <summary>把 heroBox 缩到蹲姿高度，并用实测 bounds 底边补偿 offset。
    /// 不假设 Unity 的 size/offset 代数关系能自动钉住底边——实机证明不一定。</summary>
    private void ShrinkCrouchCollider(BoxCollider2D col, float targetBottom)
    {
        float h = Mathf.Max(0.1f, _crouchHitboxOriginalSize.y
                                  * Mathf.Clamp01(TuningConfig.Values.crouchHitboxHeightScale));
        _crouchHitboxTargetHeight = h;
        float dy = (_crouchHitboxOriginalSize.y - h) * 0.5f;
        col.size = new Vector2(_crouchHitboxOriginalSize.x, h);
        col.offset = new Vector2(_crouchHitboxOriginalOffset.x, _crouchHitboxOriginalOffset.y - dy);
        float err = targetBottom - col.bounds.min.y;
        float sy = col.transform.lossyScale.y;
        if (Mathf.Abs(err) > 1e-4f && Mathf.Abs(sy) > 1e-4f)
            col.offset = new Vector2(col.offset.x, col.offset.y + err / sy);
    }

    /// <summary>下蹲碰撞盒生效时，算出"若还原成站立碰撞盒"脚底的世界 Y。
    /// 用于角色切换/重采样时避免用缩小后的碰撞盒底污染 _stableFootOffsetY。</summary>
    private float RestoreCrouchFootWorldY(BoxCollider2D col)
    {
        if (!_crouchHitboxApplied || _crouchHitboxCollider != col)
            return col.bounds.min.y;
        // 站立碰撞盒中心 = offset(世界) ; 脚底 = 中心 - 原高/2。
        Vector3 c = col.transform.TransformPoint(_crouchHitboxOriginalOffset);
        return c.y - _crouchHitboxOriginalSize.y * 0.5f * col.transform.lossyScale.y;
    }

    private void RestoreCrouchHitbox()
    {
        // 受击盒必须与物理盒一起还原，否则退出下蹲后飞行物仍打不到/一直被误伤。
        // 走同一个汇聚点，覆盖 giga 激活、下蹲禁用、退出下蹲所有路径。
        ApplyCrouchHurtbox(false, 0f);
        if (_crouchHitboxApplied && _crouchHitboxCollider != null)
        {
            _crouchHitboxCollider.size = _crouchHitboxOriginalSize;
            _crouchHitboxCollider.offset = _crouchHitboxOriginalOffset;
        }
        _crouchHitboxApplied = false;
        _crouchHitboxCollider = null;
    }

    private void PosePlayer()
    {
        var hero = HeroController.instance;
        if (hero == null || _renderer == null || !_takeover || ExternalDollHidden)
        {
            if (_doll != null) _doll.SetActive(false);
            if (_overlayObject != null) _overlayObject.SetActive(false);
            if (_fxObject != null) _fxObject.SetActive(false);
            if (_moonFxObject != null) { _moonFxObject.SetActive(false); _moonTimer = 0f; }
            return;
        }

        // ---- 1. 隐藏 Hornet 渲染，但保留全部游戏逻辑 ----
        var mesh = hero.GetComponent<MeshRenderer>();
        if (mesh != null && !mesh.forceRenderingOff)
            mesh.forceRenderingOff = true;

        // 渲染层与排序序继承 Hornet 本体，避免被地形/特效遮挡或盖住 HUD
        if (mesh != null)
        {
            _renderer.sortingLayerID = mesh.sortingLayerID;
            _renderer.sortingOrder = mesh.sortingOrder;
        }

        // 游戏自己想藏起主角时（过场/传送/死亡）用 enabled 作信号，
        // 我们跟随它隐藏自绘人偶，避免过场里出现幽灵角色。
        // 【v47】接管期我们自己把 host mesh.enabled 锁成了 false（Patch_LockHornetRendererEnabled
        // 源头封堵大黄蜂），此时 enabled 不再代表"游戏想隐藏"，不能再据此隐藏人偶，
        // 否则洛克人偶永远消失。接管期一律视为可见，隐藏信号只交 guard/过场守卫处理。
        bool gameWantsVisible = mesh == null || mesh.enabled || _takeover;
        bool dead = hero.cState != null && hero.cState.dead;
        // 【v45 蒸汽即死复活变回大黄蜂根治】原生即死链(DieFromHazard)会置 cState.dead=true，
        // 复活淡入期该位可能残留。接管期这个 dead 只是原生链的状态位，绝不能据此
        // 隐藏洛克人偶/恢复大黄蜂本体 —— 那正是"黑屏传送成功后画面又变回大黄蜂"的根因。
        // 双死交还大黄蜂走 Takeover=false 分支(本方法开头已 return)，不依赖这里的 dead。
        // 即死重生守卫期内强制人偶可见、忽略 dead 的显示信号。
        bool hazardRespawnNow = NovaInvulnShared.RespawnGuard;
        if (_takeover && hazardRespawnNow && !_deathPoseActive)
        {
            gameWantsVisible = true;
            dead = false;
            if (!meshHiddenLogged)
            {
                meshHiddenLogged = true;
                _log?.LogInfo("[MMX][RESPAWNvisual] takeover locked during hazard respawn (ignore host dead/mesh hidden)");
            }
        }
        else meshHiddenLogged = false;
        // 【消失诊断】宿主 MeshRenderer.enabled 在游戏攻击/协程重启时会被临时关掉，
        // 旧逻辑据此隐藏自绘人偶 → 攻击瞬间人物消失。攻击覆盖期内豁免此项。
        bool inAttackWindow = _comboFramesTimer > 0f || _attackPoseTimer > 0f;
        // 【BOSS 房间守卫】过场把 mesh.enabled=false 让原主角消失；此时人偶必须继续显示，
        // 否则进 BOSS 房间会出现"人物消失一段时间再出现"。ForceDollVisible 时豁免隐藏信号。
        if (ForceDollVisible) gameWantsVisible = true;
        // 【2026-12-03 双死阵亡帧】开关关闭时双角色全灭：保持人偶可见并锁定 Dying 帧，
        // 大黄蜂 MeshRenderer 继续隐藏（死亡流程仍由宿主跑，只是不显示她的尸体）。
        if (dead && _deathPoseActive)
        {
            if (_doll != null) _doll.SetActive(true);
            if (_deathPoseSprite != null) _renderer.sprite = _deathPoseSprite;
            if (_overlayObject != null) _overlayObject.SetActive(false);
            if (_fxObject != null) _fxObject.SetActive(false);
            if (mesh != null && !mesh.forceRenderingOff) mesh.forceRenderingOff = true;
            return;
        }

        if ((!gameWantsVisible && !inAttackWindow) || dead)
        {
            _doll.SetActive(false);
            if (_overlayObject != null) _overlayObject.SetActive(false);
            if (_fxObject != null) _fxObject.SetActive(false);
            _fxTimer = 0f;
            _comboFramesTimer = 0f;
            // 双死回大黄蜂（开关开）：清掉可能残留的洛克人阵亡姿势
            if (dead) ClearDeathPose();
            // 【2026-12-03 阵亡】宿主真死亡时恢复大黄蜂 MeshRenderer：
            // 平时我们 forceRenderingOff=true 隐藏她；若死亡时不还原，宿主的死亡
            // 动画/尸体也一起被藏掉 → 只剩黑屏。此处仅 dead 时还原。
            if (dead && mesh != null && mesh.forceRenderingOff)
                mesh.forceRenderingOff = false;
            return;
        }

        // ---- 2a. 冲刺三段动画由自研 dash 状态机驱动 ----
        // 旧代码读宿主 cState.dashing 播三段帧，但位移/时长仍是 Hornet 的，
        // 实机就是"大黄蜂冲刺换了个皮"。现在 MegaDashController 掌管位移与
        // Dash_start→Dash→Dash_skid 时序，这里只同步动画名。
        var megaDash = MegaDashController.Instance;
        if (megaDash != null && megaDash.Phase != MegaDashPhase.None)
        {
            _dashPhase = megaDash.AnimName ?? Anim.Dash;
        }

        // ---- 2. 由游戏状态选动画 ----
        // 攻击招式由 CombatManager 发事件驱动（FireShot/FireSaber 等），
        // 这里不再读输入边沿，避免"渲染层寄生宿主状态"的换皮问题。
        string anim = PickAnimation(hero);
        // skid 阶段由 dash 状态机维持，直至收尾帧播完
        if (megaDash != null && megaDash.Phase == MegaDashPhase.Skid)
            anim = Anim.DashSkid;

        // 【行走攻击鬼畜根因·第5次纠错】
        // 旧逻辑：攻击时 PickAnimation 返回 Shoot/Attack，_currentAnim 从 Run 切走，
        // anim!=_currentAnim → ResetAnimation() 把帧号归零；攻击覆盖结束又切回 Run
        // 再归零一次。于是每射一枪，行走动画就从第 0 帧重播，表现为"走一步鬼畜一次"。
        // 正解：底层移动动画(Idle/Run/Jump/Fall)的帧相位独立保存，攻击覆盖帧只借用
        // _frameFloat 播放，不覆盖移动相位；攻击结束后从保存的移动相位继续，不归零。
        // 只有真正切换了"移动类动画"(Run↔Idle↔Jump) 才重置相位。
        bool isMoveAnim = IsMoveAnimName(anim);
        if (anim != _currentAnim)
        {
            string prev = _currentAnim;
            _currentAnim = anim;
            _airPhaseTimer = 0f;
            // 【源码 1:1】_shooting_or_not_animation 在 idle_shoot ↔ Run_shoot 等
            // 射击变体之间切换时用 `frame = old_frame + 1`，帧号连续，绝不重播第 0 帧。
            bool shootToShoot = IsShootAnim(prev) && IsShootAnim(anim);
            // 【2026-12-04 攀爬鬼畜】WallCling↔WallSlide 同属贴墙家族，
            // 切换只换姿势不该把帧号归零重播（那正是鬼畜的视觉来源）。
            bool wallToWall = (prev == Anim.WallCling || prev == Anim.WallSlide)
                              && (anim == Anim.WallCling || anim == Anim.WallSlide);
            // 【v30】贴墙攻击帧(WallClingShoot / WallSlideShoot / ChargeWall)结束切回
            // 墙待机(WallCling/WallSlide)时，同属贴墙家族：既不能归零重播，也不能让
            // 下面的 isMoveAnim 分支把帧号改成移动相位——收尾错帧/尾帧闪剑就源于此。
            bool prevWallAttack = prev == Anim.WallClingShoot || prev == Anim.WallSlideShoot
                                  || prev == Anim.ChargeWall;
            bool nowWallIdle = anim == Anim.WallCling || anim == Anim.WallSlide;
            bool wallAttackToIdle = prevWallAttack && nowWallIdle;
            if (wallAttackToIdle) _wallReturnNeedsEndFrame = true;
            if (shootToShoot || wallToWall || wallAttackToIdle)
            {
                // 同族变体切换：_frameFloat 交给各自覆盖逻辑处理，此处不归零。
            }
            // 进入/离开一次性招式时不重置移动相位；只有移动类之间切换才重置
            else if (isMoveAnim && IsMoveAnimName(prev))
            {
                _savedMoveFrame = 0f;
                _frameFloat = 0f;
            }
            else if (isMoveAnim)
            {
                // 招式结束回到移动：恢复保存的移动相位，避免重播
                _frameFloat = _savedMoveFrame;
            }
            else
            {
                // 进入招式：别用 _frameFloat 覆盖相位——FireShot 里 RestartPose
                // 已把它清零；_savedMoveFrame 由每帧移动播放时持续维护，才是正确相位。
                _frameFloat = 0f;
            }
            _onceTimer = 0f;
            // 【2026-12-01 连点卡顿修复】射击变体之间切换（Shoot↔RunShoot↔JumpShoot）
            // 绝不清 tick accumulator：清零会让本帧 ticks=0、帧号不推进，
            // 实机就是连点攻击时偶发卡住一帧。非射击切换才需要重置累积器。
            if (!shootToShoot) _tickAccumulator = 0f;
        }
        else
        {
            _airPhaseTimer += Time.deltaTime;
        }
        // 若当前是移动类动画且没有招式覆盖帧在播，记录相位（供招式结束后恢复）。
        // 有覆盖帧时 _frameFloat 正被攻击帧推进，不能拿来污染移动相位。
        if (isMoveAnim && _comboFramesTimer <= 0f) _savedMoveFrame = _frameFloat;

        // ---- 2b. 特效推进与定位（含蓄力持续特效）----
        UpdateEffect(hero, anim, facingRight: hero.cState == null || hero.cState.facingRight);

        // ---- 3. 60Hz tick 累加器推进帧（与游戏帧率解耦）----
        Sprite[] frames;
        // 【X6 源码 1:1·第8次纠错】射击覆盖期间状态会变（起跳 / 落地 / 起跑），
        // 源码 _shooting_or_not_animation() 每物理帧重选 firing_anim，并用
        // `frame = old_frame + 1` 保持帧号连续，绝不重播第 0 帧。
        // 旧实现只在 FireShot 那一刻装一次 idle_shoot，之后无论跑跳都一直播它，
        // 姿势结束才突然跳到 Run/Jump 首帧 → 实机"帧衔接不流畅"。
        if (_comboFramesTimer > 0f)
        {
            // 【v203 Zero buster 帧衔接根治】覆盖帧期间角色会立刻切换状态（走→站、
            // 站→冲刺、冲刺→走、贴墙→离地）。旧实现锁住开火瞬间的 group 直到 hold 结束，
            // 例如 walk_loop 14帧=0.47s，期间停下/冲刺仍在播行走腿 =「上一个动作帧残留」。
            // 每帧用与 GenmuBusterController.Fire 完全同源的 PickBusterGroup 重选，
            // 组一变立即换帧并从新组起手帧播，不影响发射节奏(_nextFireTime)。
            if (_genmuBusterPoseActive)
            {
                string nowGroup = GenmuBusterController.PickBusterGroup(
                    hero, hero.GetComponent<BoxCollider2D>());
                if (!string.IsNullOrEmpty(nowGroup) && nowGroup != _genmuBusterGroup)
                {
                    var nextBuster = BakedSpriteSheet.GetGenmuBusterFrames(nowGroup);
                    if (nextBuster != null && nextBuster.Length > 0)
                    {
                        _genmuBusterGroup = nowGroup;
                        _comboFrames = nextBuster;
                        _comboAnim = Anim.Attack;
                        _frameFloat = 0f;
                        _comboFramesTimer = Mathf.Max(0.08f, nextBuster.Length / _gigaPoseFps);
                        _attackPoseTimer = _comboFramesTimer;
                        _log?.LogDebug($"[GENMU-BUSTER] pose group switch -> {nowGroup} frames={nextBuster.Length}");
                    }
                }
            }
            // anim 已经是 PickAnimation 按当前状态选出的射击变体，直接跟随它，
            // 不再重复调 ShootPose()（避免跳跃顶点 vy 抖动导致两次判定不一致）。
            // 【2026-12-04 问题7 反复无效的根因】蹲蓄力释放帧 CrouchChargeShot
            // 也是 IsShootAnim，FireChargedShot 装好 6 帧后，下一帧 PickAnimation
            // 因 _attackPoseTimer>0 返回 ShootPose()=CrouchShoot，两者不同 →
            // 走这个分支把 _comboFrames 换成 crouch_shoot 单帧，6 帧从未播完。
            // 蓄力释放是专属一次性招式，覆盖期间不允许普通 shoot 变体切换。
            bool chargeReleaseLocked = _comboAnim == Anim.CrouchChargeShot;
            if (_character == CharacterId.X && IsShootAnim(_comboAnim)
                && IsShootAnim(anim) && anim != _comboAnim && !chargeReleaseLocked)
            {
                // 【2026-12-04 行走攻击换向掉回裸X·根因】这里原先直接
                // BakedSpriteSheet.Get(_character, anim) 绕过了 GetFramesForCurrent 的
                // 装甲链路。行走换向时 vx 过零 → ShootPose 在 Shoot↔RunShoot 间反复横跳，
                // 每次横跳都把 _comboFrames 换成裸X帧；而射击窗口内 FireShot 又因为
                // shotInProgress 不再重新装帧 → 一旦换成就一直是裸X，永不恢复。
                // 统一走 GetFramesForCurrent，保证任何变体切换都跟随当前外观装甲。
                var nextFrames = GetFramesForCurrent(_character, anim);
                if (nextFrames != null && nextFrames.Length > 0)
                {
                    _comboFrames = nextFrames;
                    _comboAnim = anim;
                    // 源码 _shooting_or_not_animation: frame = old_frame + 1
                    _frameFloat = Mathf.Min(_frameFloat + 1f, nextFrames.Length - 1);
                }
            }
            if (_isRunSlashFrames)
            {
                // 【2026-12-01 停下衔接第二斩】行走斩本质是三连斩第二斩从跑动中引出。
                // 若挥剑途中松开方向停下，继续播相位表会让「腿还在跑但人已停」很别扭。
                // 检测到停下时，把帧源从相位表换成静止第二斩(Saber_2)，
                // 帧号取当前挥剑进度 t（相位表 t0..t7 与第二斩 8 帧一一对应），
                // 下一帧直接续上第二斩对应帧，衔接自然。
                // 用 PredictMoveAnim==Idle 判定（速度阈值 0.15），比读输入更贴合实际停稳。
                // 【帧定格修复】只在第一次检测到停下时衔接一次。
                // 标志在下一次 FireSaber / 归零分支里清零。若不设此闸，
                // 每帧都会重新装载 Saber_2 并把 _frameFloat 钉回 t、计时器重设 → 帧定格。
                if (!_runSlashStopBridged && PredictMoveAnim(hero) == Anim.Idle
                    && hero.cState != null && hero.cState.onGround)
                {
                    int t = Mathf.Clamp(Mathf.FloorToInt(_frameFloat), 0,
                                        BakedSpriteSheet.RunSlashSwingCount - 1);
                    var saber2Body = BakedSpriteSheet.GetSaberBodyFrames(1);
                    var saber2Saber = BakedSpriteSheet.GetSaberComboOverlay(1);
                    if (saber2Body != null && saber2Body.Length > 0)
                    {
                        // 【2026-12-01「停下最后一帧错误」根因】
                        // 旧代码在这里清 _isRunSlashFrames=false，结果：
                        //   ① isPhaseGrid 靠帧数判定确实失效（8≠112），画面暂时正常；
                        //   ② 但下方「覆盖播完归零」分支的入口条件也是 _isRunSlashFrames，
                        //      标志被清 → 归零时不再切回真实移动帧，继续拿 _comboFrames
                        //      (Saber_2 8帧) 渲染；下一帧 _currentAnim 仍是 Attack，
                        //      GetFramesForCurrent(Zero,"attack") 取到 swing_1，
                        //      _frameFloat 却还是 Saber_2 的末帧号 7 → 显示 swing_1[7]
                        //      那张完全无关的姿势 = 用户截图里的「错误最后一帧」。
                        // 正解：保留标志为 true。isPhaseGrid 会因帧数不匹配自动失效
                        // （下面判定加了 frames.Length==112），而归零分支仍能识别这是
                        // 行走斩延续，正确切回 Idle 第 0 帧。
                        // 同时 overlay 时长必须与身体剩余帧数同步，否则剑光多播 1~2 帧。
                        _comboFrames = saber2Body;       // 换成静止第二斩身体帧
                        _overlayFrames = saber2Saber;    // 剑光层同步换（相位表是帧内剑光，无独立层）
                        _overlayBasePx = new Vector2(9f, -8f);  // Saber_2 剑光偏移（源码 track10）
                        _overlayAirShift = false;
                        _saberOverlayDelay = 0;          // Saber_2 与身体同起点，无延迟
                        _saberOverlayElapsed = 0f;
                        _comboAnim = Anim.Attack;        // 30fps，once 停末帧
                        _frameFloat = t;                 // 从当前挥剑进度续接，不 RestartPose
                        // 计时器按第二斩剩余帧数重设，保证从 t 播到末帧收招
                        int remain = Mathf.Max(1, saber2Body.Length - t);
                        float remainTime = remain / Anim.Fps(Anim.Attack);
                        _comboFramesTimer = remainTime;
                        _overlayTimer = remainTime;      // 剑光与身体同帧同长，杜绝多播一帧
                        _attackPoseTimer = remainTime;
                        _savedMoveFrame = 0f;            // 停下后是 Idle，腿相位归零避免随机起步
                        _runSlashStopBridged = true;     // 闸门锁上：本次行走斩不再重复衔接
                    }
                }
                // 未停下时：腿相位仍由挥剑进度 t 在帧推进段直接推导
                // (_savedMoveFrame = p0 + t + 1)，保证与相位表取帧严格同步、零偏差。
            }
            else
            {
                // 底层移动相位在射击期间继续推进：源码只是给 Sprite 换了 animation，
                // 移动动画本身没有被冻结，攻击结束应从当前步伐接着播。
                string moveAnim = PredictMoveAnim(hero);
                // 【2026-12-04】相位推进取帧数也必须走装甲链路：甲X run.png 15帧 vs 裸X 14帧，
                // 取错帧数会让攻击结束切回时相位错位（脚抖/跳帧）。
                var moveFrames = GetFramesForCurrent(_character, moveAnim);
                int moveCount = moveFrames != null && moveFrames.Length > 0 ? moveFrames.Length : 1;
                _savedMoveFrame = (_savedMoveFrame + Time.deltaTime * Anim.Fps(moveAnim)) % moveCount;
            }
        }
        // 【行走攻击鬼畜根因】覆盖帧(射击/挥剑)与 _currentAnim(Idle/Run) 的 fps 不同步：
        // 旧代码 frames 用 _comboFrames 但 fps 用 _currentAnim 的（Run=24），
        // 攻击帧序列被以 2 倍速播放；且 _attackPoseTimer 与 _comboFramesTimer 时长不同，
        // 一个归零另一个还在 → 帧源和帧率错配 → 实机"行走攻击鬼畜"。
        // 修正：覆盖期间记录覆盖动画名，fps 与 IsOnce 都跟随它，两个计时器用同一时长。
        string effectiveAnim = _currentAnim;
        if (_comboFramesTimer > 0f)
        {
            _comboFramesTimer -= Time.deltaTime;
            // 【2026-12-06 Giga 动作播完立即起身】body_01~11 是完整一套动作，
            // 播完（计时器归零）就清掉覆盖帧并把 _currentAnim 从 Attack 改回真实
            // 移动/待机动画，绝不让 _currentAnim=Attack 取 swing_1 造成尾帧定格/闪烁。
            if (_gigaPoseActive && _comboFramesTimer <= 0f)
            {
                // 【v203】buster 覆盖结束时续上射击期间已推进的移动相位（_savedMoveFrame），
                // 不归零重播移动第 0 帧；原有 giga 技能仍保持归零语义。
                bool wasGenmuBuster = _genmuBusterPoseActive;
                _genmuBusterPoseActive = false;
                _genmuBusterGroup = null;
                _gigaPoseActive = false;
                _gigaFlashOverlay = false;
                _gigaPoseHoldFrame = -1;
                _attackPoseTimer = 0f;
                _overlayTimer = 0f;
                _overlayFrames = null;
                _comboFrames = null;
                if (_overlayObject != null) _overlayObject.SetActive(false);
                string returnAnim = PredictMoveAnim(hero);
                _currentAnim = returnAnim;
                if (wasGenmuBuster)
                {
                    var returnFrames = GetFramesForCurrent(_character, returnAnim);
                    int returnCount = returnFrames != null && returnFrames.Length > 0
                        ? returnFrames.Length : 1;
                    _frameFloat = _savedMoveFrame % returnCount;
                    effectiveAnim = returnAnim;
                }
                else _frameFloat = 0f;
            }
            // 【相位表归零帧】覆盖播完立刻切回行走帧，相位取 _savedMoveFrame
            // （攻击期间已由 t 推导为 p0+8，正好是切回后该走的那一步）→ 零跳变。
            // 【2026-12-01 三段末斩帧闪烁根治】
            // 旧条件只在 _isRunSlashFrames 时走「切回真实移动帧」分支，普通三段斩
            // (Saber_1/2/3) 与空中斩归零后落到 664 行 else → GetFramesForCurrent
            // (Zero,"attack") 回退 swing_1(12帧)，而 _frameFloat 还带着专属帧末帧号
            // → 身体瞬间跳到无关姿势（闪一帧）；同时 _overlayTimer 比
            // _comboFramesTimer 长（Saber_3 body 6帧=0.2s / saber 7帧=0.233s），
            // 剑光多活一帧且用移动帧号索引 → 剑光也跟着闪。两者叠加即用户所见的
            // 「最后斩帧闪烁」。正解：所有 Zero 攻击覆盖归零走同一条切回路径。
            if (_comboFramesTimer <= 0f && _character == CharacterId.Zero
                && _comboAnim == Anim.Attack && !_gigaPoseActive)
            {
                _isRunSlashFrames = false;
                _runSlashStopBridged = false;   // 开锁：下次行走斩可重新衔接
                // 停下衔接路径下 overlay 时长已与身体同步，这里再强制清一次，
                // 杜绝 update 顺序导致剑光比身体多显示一帧（用户反馈的「错误末帧」）。
                _overlayTimer = 0f;
                if (_overlayObject != null) _overlayObject.SetActive(false);
                // 【消失根因根治】归零时 _currentAnim 可能仍是 Attack，而
                // GetFramesForCurrent(Zero,"attack") 返回 swing_1 帧源，与移动
                // 相位帧数不同 → 相位跳变/取帧异常。必须走真实移动动画。
                string moveAnim = PredictMoveAnim(hero);
                frames = GetFramesForCurrent(_character, moveAnim);
                if (frames == null || frames.Length == 0)
                    frames = GetFramesForCurrent(_character, Anim.Run); // 保底绝不空
                if (frames == null || frames.Length == 0)
                    frames = GetFramesForCurrent(_character, Anim.Idle);
                effectiveAnim = moveAnim;
                _frameFloat = _savedMoveFrame % (frames != null && frames.Length > 0 ? frames.Length : 1);
            }
            else if (_comboFrames != null && _comboFrames.Length > 0)
            {
                frames = _comboFrames;
                effectiveAnim = _comboAnim;   // 帧率/一次性判定跟随覆盖动画
            }
            else
                frames = GetFramesForCurrent(_character, _currentAnim);
        }
        else
        {
            frames = GetFramesForCurrent(_character, _currentAnim);
        }

        if (frames == null || frames.Length == 0)
        {
            // 该动画没素材就回退 idle，避免角色消失
            frames = GetFramesForCurrent(_character, Anim.Idle);
        }
        if (frames == null || frames.Length == 0)
        {
            frames = GetFramesForCurrent(_character, Anim.Run);
        }
        if (frames == null || frames.Length == 0)
        {
            // 【绝不消失】历史多轮"人物消失"都源于某帧帧源返回空 → 这里直接
            // SetActive(false)。改为：执行游戏逻辑时宁可借用 Run 帧，也绝不隐藏
            // 人偶。只有真正的 takeover 关闭 / 死亡 / 过场才会走上面的隐藏分支。
            _log?.LogWarning("[MMX] frames empty after all fallbacks, keeping doll visible");
        }
        if (frames == null || frames.Length == 0)
            return;   // 极端情况：连 Run 都没有，跳过本帧渲染但不隐藏人偶

        // 自研姿势计时器递减（宿主攻击已被短路，姿势完全由我们维持）
        if (_attackPoseTimer > 0f) _attackPoseTimer -= Time.deltaTime;
        if (_specialPoseTimer > 0f) _specialPoseTimer -= Time.deltaTime;

        float fps = _gigaPoseActive ? _gigaPoseFps : Anim.Fps(effectiveAnim);
        // 【2026-12-06 下蹲"每帧停留过长"】crouch 系列基础 fps 偏低（Crouch=5），
        // 用户实测蹲下动作拖沓。用专用倍率独立调高蹲下动画节奏，不影响其它动画。
        if (!_gigaPoseActive && (effectiveAnim == Anim.Crouch
            || effectiveAnim == Anim.CrouchShoot || effectiveAnim == Anim.CrouchChargeShot))
            fps = Mathf.Max(1f, fps * Mathf.Max(1f, TuningConfig.Values.crouchFpsMul));
        // 【相位表】8 帧挥剑按可调 runSlashBodyFps 推进（默认 24），
        // 腿相位由 t 同步推导。F7 可热调（调高只加快挥剑+腿同步，二者不脱节）。
        // 停下衔接后 _isRunSlashFrames 仍为 true，但帧源已换成 Saber_2(8帧)；
        // 必须靠帧数区分，否则静止第二斩会被错误地按 runSlashBodyFps 播放。
        if (_isRunSlashFrames && _character == CharacterId.Zero
            && frames != null
            && frames.Length == BakedSpriteSheet.RunSlashPhaseCount * BakedSpriteSheet.RunSlashSwingCount)
            fps = Mathf.Max(1f, TuningConfig.Values.runSlashBodyFps);
        // 源码 EntityPlayer_Zero.tscn: Dash_skid speed=18（X 是 24），
        // 同一个 Anim 名不能同时表达两个角色的帧率，这里按角色修正。
        if (_character == CharacterId.Zero && effectiveAnim == Anim.DashSkid) fps = 18f;
        // 源码 X Wallslide speed=5（单帧），Zero=16（3帧）；Fps() 只有一个名字，按角色修正。
        if (_character == CharacterId.X && effectiveAnim == Anim.WallSlide) fps = 5f;
        if (_character == CharacterId.X && effectiveAnim == Anim.WallCling) fps = 30f;
        // 2026-12-05：裸 X 攀墙射击已按用户实证改为蹬墙跳射击 4 帧组
        // (idx6/10/11/8)，对应 Godot Walljump_shoot speed=20；终极甲 PS1 条带
        // 仍按自身 24fps，不能一起改，故只对裸 X 覆盖。
        if (_character == CharacterId.X && effectiveAnim == Anim.WallClingShoot && !IsXArmorVisualActive) fps = 20f;
        // 【盔甲帧率自适应】对所有 PS1 大图链路的盔甲（猎鹰/影子/终极甲）生效：
        // 它们帧数与 Code Red 裸 X 不同，需按帧数等比放大保持一轮动画时长恒定。
        // 【2026-12-04】终极甲已回到 PS1 链路，按原版帧表重导后帧数与原版一致，
        // ArmorAdjustedFps 会以原版帧数为 reference，此时倍率≈1，不会拖慢。
        if (_character == CharacterId.X && IsXArmorVisualActive)
            fps = ArmorAdjustedFps(effectiveAnim, frames.Length, fps);
        _tickAccumulator += Time.deltaTime * 60f;
        int ticks = Mathf.FloorToInt(_tickAccumulator);
        _tickAccumulator -= ticks;

        bool once = Anim.IsOnce(effectiveAnim);
        // 【X6 源码 1:1·第7次纠错】SpriteFrames 的 loop 字段（assets/data/x6_x.json / x6_zero.json）：
        //   X    Jump / Falling / Dash_start / Dash_skid 全部 loop=False —— 播完停在末帧；
        //   Zero Jump / Fall 也是 loop=False，但由 Sprite.animation_finished 信号切到
        //        Jump_Loop / Fall_Loop（loop=True）继续循环（Entity_Player_Zero_animation.gd:62-67）。
        // 旧版对所有非 IsOnce 动画一律 `_frameFloat %= frames.Length`，于是 X 下落的
        // 4 帧 @20fps 每 0.2s 重播一轮 → 实机"下落状态一直在一个动作疯狂重复"。
        // 这里让所有"首段"动画 clamp 在末帧；Zero 首段播完后 PickAnimation 按
        // _airPhaseTimer 切到 *_Loop，那时 once=false，循环才真正开始。
        string a = effectiveAnim;
        // 【2026-12-04 取帧链路】终极甲 jump.png 已拆成上升 0-3 / 下落 4-7，
        // 恢复裸 X 语义：Jump/Fall 各自 once 4 帧停在末帧，不再循环整条弧线
        // （旧版 8 帧 @40fps 循环，每 0.2 秒从落地姿势硬跳回起跳 → 空中疯狂抽搐）。
        // 猎鹰/影子仍是整段 jump.png 循环，保持 armorXAirLoop。
        bool ultimateVisualNow = TuningConfig.Values.xArmorVisual == 3
                                 || TuningConfig.Values.ultimateArmorVisual != 0;
        // 【2026-12-05 猎鹰跳跃重复帧根治】猎鹰(visual==1)也必须与裸 X/终极甲一致：
        // Jump/Fall 播完停末帧，不循环。旧代码让所有非终极甲（含猎鹰）airLoop=true，
        // 猎鹰 Jump 前 4 帧无限循环 → 用户实测"跳跃帧重复播放/截断"。
        bool falconVisualNow = TuningConfig.Values.xArmorVisual == 1;
        // 【2026-12-09 v5 影甲跳跃抽搐根治】旧代码只排除终极甲(3)/猎鹰(1)，漏了影甲(2)：
        // 影甲 remap 后 jump=6帧(起跳)/fall=6帧(顶点→下落→落地)，因 armorXAirLoop=true
        // 走 `%frames.Length` 无限循环，每 0.2s 从落地站姿硬跳回起跳/顶点 = 用户实测「跳跃抽搐」。
        // 影甲 Jump/Fall 与裸X/终甲/猎鹰同语义：播完停末帧，不循环。
        bool shadowVisualNow = TuningConfig.Values.xArmorVisual == 2;
        bool armorXAirLoop = _character == CharacterId.X && IsXArmorVisualActive
                             && !ultimateVisualNow && !falconVisualNow && !shadowVisualNow
                             && (a == Anim.Jump || a == Anim.Fall);
        if (!armorXAirLoop &&
            (a == Anim.Jump || a == Anim.Fall ||
             a == Anim.JumpShoot || a == Anim.FallShoot ||
             // 【v19】x6_x.json Wallcling_shoot loop=False：攀墙开火是一次性动作，
             // 播完停末帧。旧实现按循环反复 f0↔f3（竖直↔斜身）才被用户判成“鬼畜”。
             a == Anim.WallClingShoot ||
             // 【v21】下蹲射击同理：影甲 crouch_shoot 2帧（半蹲+全蹲）无限循环
             // 会 r17↔r18 反复跳=鬼畜；源码 crouch_shoot 亦是一次性射击姿势，停末帧。
             a == Anim.CrouchShoot ||
             a == Anim.ZeroJump || a == Anim.ZeroFall ||
             a == Anim.DashStart || a == Anim.DashSkid))
            once = true;
        if (once)
        {
            _onceTimer += Time.deltaTime;
        }

        // 【相位表】Run_slash 期间 _frameFloat 表示挥剑进度 t(0..7)，从 0 起、到 7 停末帧。
        // 实际 sprite 索引 = 起始腿相位 p0*8 + t，一行对应一个点击相位。
        // 这样挥剑永远从起手顺序播（修复"第一帧是末帧"），腿相位也连续。
        bool isPhaseGrid = _isRunSlashFrames && _character == CharacterId.Zero
                           && _comboFramesTimer > 0f
                           && frames != null
                           && frames.Length == BakedSpriteSheet.RunSlashPhaseCount * BakedSpriteSheet.RunSlashSwingCount;

        if (isPhaseGrid)
        {
            // t 按 tick 推进，clamp 到 [0, swingCount-1]（末帧收招停住，不循环）
            _frameFloat += ticks * fps / 60f;
            _frameFloat = Mathf.Min(_frameFloat, BakedSpriteSheet.RunSlashSwingCount - 1);
        }
        else
        {
            // 60Hz tick -> 以 fps 推进浮点帧号，循环动画取模，一次性动画停在末帧
            _frameFloat += ticks * fps / 60f;
            // 【2026-12-04 天星击 4+2】PS1 b16 8 帧：前 4 帧(0-3)是起手预备，
            // 后 4 帧(4-7)是特效；按用户定案只循环特效的第 2/4 帧(绝对格 5/7)。
            // _frameFloat 保持单调递增，实际取帧在下方 frameIndex 处映射，
            // 避免在这里改写浮点累加器导致帧速被拖慢。
            if (a == Anim.NovaStrike && frames.Length >= 8)
            {
                // 天星击不受 IsOnce 的末帧 clamp 约束，累加器单调递增，
                // 取帧在下方按 4+2 规则映射，保证特效 5/7 帧持续循环。
            }
            // 【v21 千兆起手帧重现根治】_gigaPoseLoopCount>1（猎鹰蓄力 f0起手→f1/f2循环）
            // 时若走下方 `%= frames.Length`，累加器回到 0 → idx<introFrames → frameIndex=0
            // = f0/f4 起手帧周期性重现 = 用户实测"蓄力还在播f0/f4鬼畜"。
            // 正解：与 NovaStrike 同口径单调递增，取帧在下方 loop 分支映射，绝不取模回 0。
            else if (_gigaPoseActive && _gigaPoseLoopCount > 1)
            {
                // 累加器单调递增，不 clamp 不取模；起手/循环全部由下方 loop 分支决定。
            }
            else if (once && !(_gigaPoseActive && _gigaPoseLoopCount > 1))
                _frameFloat = Mathf.Min(_frameFloat, frames.Length - 1);
            else if (_frameFloat >= frames.Length)
                _frameFloat %= frames.Length;
        }

        int frameIndex;
        if (isPhaseGrid)
        {
            int t = Mathf.Clamp(Mathf.FloorToInt(_frameFloat), 0, BakedSpriteSheet.RunSlashSwingCount - 1);
            // 【相位锁定】相位表 14 列内容相同，腿固定 leg=t+2（与 body 同源）。
            // _runSlashStartPhase 仅作兼容索引，取帧用固定列 0 即可。
            frameIndex = Mathf.Clamp(t, 0, frames.Length - 1);
            // 【收招零跳变】攻击腿固定 leg2..leg9，末帧 t=7 → leg9。
            // 收招必须切到 leg9 的下一帧 = Run 帧 10，且与点击相位 p0 无关，
            // 否则会跳到 leg8/13/4… 造成随机前后抖动。
            // Run 帧 k 的腿 == leg[k]（素材严格同源），故 _savedMoveFrame=10 精确接续。
            _savedMoveFrame = (t + 3) % BakedSpriteSheet.RunSlashPhaseCount;  // 末帧 (7+3)=10
        }
        else if (a == Anim.NovaStrike && frames.Length >= 8 && _frameFloat >= 4f)
        {
            // 【v61 普通X天星击】普通X(裸甲)专属蓝色特效帧表：
            //   0-3 = 蓝X过渡（播一次）；4=O0蓝X起手；5=O1光束；6=O2光束+闪电；7=O3蓝X包裹光束。
            //   "特效帧用Original后3帧(=O1/O2/O3)，前进阶段特效帧2、3循环" → O2/O3 = 绝对格 6/7 循环（用户实测定案）。
            //   即 4→5→(6↔7循环)。终极甲仍走原版 4+2：起手 0-3 一次，之后绝对格 5/7 循环。
            bool isBareXNova = TuningConfig.Values.xArmorVisual != 3
                               && TuningConfig.Values.ultimateArmorVisual == 0;
            int eff = Mathf.FloorToInt(_frameFloat - 4f);
            if (isBareXNova)
                frameIndex = eff < 2 ? 4 + eff : (((eff - 2) & 1) == 0 ? 6 : 7); // 4,5 各一次 → 6/7 循环
            else
                frameIndex = (eff & 1) == 0 ? 5 : 7;   // 终极甲：原版 5/7 循环
        }
        else
        {
            frameIndex = Mathf.Clamp(Mathf.FloorToInt(_frameFloat), 0, frames.Length - 1);
        }
        // 【2026-12-06 升龙斩位移】状态机按原版四段强制指定身体帧；只在 Zero 的
        // Uppercut 覆盖帧仍生效时接管，避免离地切回 Jump/Fall 时误覆盖正常帧。
        if (UppercutFrameOverride >= 0 && _character == CharacterId.Zero
            && _comboFramesTimer > 0f && _comboFrames != null && frames == _comboFrames)
        {
            frameIndex = Mathf.Clamp(UppercutFrameOverride, 0, frames.Length - 1);
            // 剑光偏移按 bodyFrameIndex 计算，这里同步 _frameFloat 让两帧映射一致。
            _frameFloat = frameIndex;
        }

        // 【2026-12-06 猎鹰千兆】前 3 帧过渡播完后锁在第 4 帧直到技能结束。
        if (_gigaPoseActive && _gigaPoseHoldFrame >= 0 && frames == _comboFrames
            && frameIndex >= _gigaPoseHoldFrame)
        {
            frameIndex = Mathf.Clamp(_gigaPoseHoldFrame, 0, frames.Length - 1);
        }
        // 【v20】千兆首帧过渡后双帧循环：前 introFrames 帧按正常序列播一次，
        // 之后才在 loopStart 起的 loopCount 帧间取模；不写回 _frameFloat，帧速不受影响。
        if (_gigaPoseActive && _gigaPoseLoopCount > 1 && frames == _comboFrames)
        {
            int idx = Mathf.FloorToInt(_frameFloat);
            if (idx >= _gigaPoseIntroFrames)
            {
                int rel = (idx - _gigaPoseIntroFrames) % _gigaPoseLoopCount;
                frameIndex = Mathf.Clamp(_gigaPoseLoopStart + rel, 0, frames.Length - 1);
            }
        }
        // 【v30】贴墙攻击收尾对齐末帧：切换那一帧帧源可能仍是 charge_wall(10帧)/
        // wallcling_shoot(4帧)，而 _frameFloat 被同族分支写进小号(0..3)。用 0..3
        // 索引 charge_wall 会落在 f1-f3 的剑光帧 = 尾帧闪剑/收尾错一帧。钉到末帧
        // （charge_wall f9 收招无剑、wallcling f3 贴墙、wallslide f0 单帧）即可根治。
        if (_wallReturnNeedsEndFrame)
        {
            // 只在「帧源仍是墙攻击覆盖」或「已经回到墙待机」时钉末帧。
            // 若中途跳离墙/被新招式覆盖，标志必须立刻作废，否则会把任意别的帧源
            // 钉到末帧（例如 Jump 被钉成落地帧），引入新的错帧。
            bool wallComboSource = frames == _comboFrames && IsWallAttackAnim(_comboAnim);
            bool wallIdleNow = a == Anim.WallCling || a == Anim.WallSlide;
            // 宿主状态已经切到地面/空中且帧源也不是墙攻击覆盖 → 收尾标志立刻作废。
            bool hostWallState = _currentAnim == Anim.WallCling || _currentAnim == Anim.WallSlide;
            if (!wallComboSource && !hostWallState)
            {
                _wallReturnNeedsEndFrame = false;
            }
            else if (wallComboSource || wallIdleNow)
            {
                frameIndex = frames.Length - 1;
                _frameFloat = frameIndex;
                // 【v30】贴墙挥剑收尾：月牙/剑光残留层一并掐断，杜绝尾帧再闪一帧光剑。
                if (_moonFxObject != null) { _moonFxObject.SetActive(false); _moonTimer = 0f; }
                if (Time.unscaledTime >= _wallTailDiagNextLog)
                {
                    _wallTailDiagNextLog = Time.unscaledTime + 0.25f;
                    _log?.LogInfo($"[WALLtail] pinEnd frame={frameIndex}/{frames.Length - 1} " +
                                  $"anim={_currentAnim} combo={_comboAnim} moonOff={_moonTimer <= 0f}");
                }
                // 覆盖帧已结束且动画稳定在墙待机 → 本次收尾完成，解锁。
                if (!wallComboSource && wallIdleNow)
                    _wallReturnNeedsEndFrame = false;
            }
            else
            {
                _wallReturnNeedsEndFrame = false;
            }
        }

        // 【2026-12-06 用户定案】猎鹰甲 Free Move：人物帧按输入直接切换，不循环整条 7 帧。
        // 合成模式(flight_composited.png 12帧)：f0/f1=过渡, f2-f5=平飞(尾焰h0-3),
        //   f6-f8=下飞(尾焰down0-2), f9-f11=上飞(尾焰up0-2)。上/下/平由垂直输入决定，
        //   段内按 20fps 循环尾焰相位（与工作台 falcon_fx.html 一致）。
        // 回退模式(flight.png 7帧)：f2=平飞/悬停, f3=下飞, f4=上飞，静态帧。
        var flightOverride = FalconFlightController.Instance;
        if (TuningConfig.Values.falconFlightEnabled != 0 && _character == CharacterId.X
            && a == Anim.Flight && !_gigaPoseActive && flightOverride != null && flightOverride.IsActive
            && frames.Length >= 5)
        {
            var flightInput = CombatInput.Instance;
            float flightVy = flightInput != null ? -flightInput.VerticalInput : 0f;
            if (TuningConfig.Values.falconThrusterComposite != 0 && frames.Length >= 12)
            {
                int tp = Mathf.FloorToInt(Time.unscaledTime * 20f);
                frameIndex = flightVy > 0.35f ? 9 + (tp % 3)
                           : flightVy < -0.35f ? 6 + (tp % 3)
                           : 2 + (tp % 4);
            }
            else
                frameIndex = flightVy > 0.35f ? 4 : flightVy < -0.35f ? 3 : 2;
        }

        // 【v66】换终极甲完整14帧入场优先于简略版，时停期间走 unscaledDeltaTime。
        if (_ultEntry14Active && _ultEntry14Frames != null && _ultEntry14Frames.Length > 0)
        {
            _ultEntry14Elapsed += Time.unscaledDeltaTime;
            float[] entryTimes = _ultEntryTimes ?? UltEntry14Times;
            float step = _ultEntryStep;
            int pick = 0;
            for (int k = entryTimes.Length - 1; k >= 0; k--)
            {
                if (_ultEntry14Elapsed >= entryTimes[k] * step) { pick = k; break; }
            }
            _renderer.sprite = _ultEntry14Frames[Mathf.Clamp(pick, 0, _ultEntry14Frames.Length - 1)];
            // 【v70d】外放三层光效改到白闪帧(f09)触发，不再在换甲瞬间提前放。
            // 【v71】音效(电梯到达音)、全屏伤害与外放光效同一帧爆发，音画判定对齐。
            if (!_ultEntryFxTriggered && pick >= UltEntryFxTriggerFrame)
            {
                _ultEntryFxTriggered = true;
                UltimateEntryFxController.Instance?.Trigger();
                // 【v71】终极甲电梯到达音对齐外放特效帧（从入场瞬间移来）。
                AudioManager.PlayArriveSfx();
                // 【v71】换甲特效对全屏敌人造成伤害（新表 f09 触发；旧表同样在 pick>=9 触发）。
                TriggerUltimateBurstDamage();
            }
            // 【v69】每帧停留 step 秒，最后一帧多留半帧再结束；时停覆盖到此时刻。
            float total = entryTimes[entryTimes.Length - 1] * step + 0.5f * step;
            if (_ultEntry14Elapsed >= total)
            {
                _ultEntry14Active = false;
                _ultEntry14Frames = null;
                _frameFloat = 0f;
                _currentAnim = Anim.Idle;
                _log?.LogDebug("[ULTentry14] finished");
            }
        }
        // 【Code Red 1:1 换人入场】Switch_In 期间用 Spawn 抽样帧覆盖身体帧。
        // 按 Godot 动画关键帧时间表取帧：X times[0,0.05,0.1,0.15]/frames[3,5,18,19]，
        // Zero times[0,0.05,0.1,0.15,0.2,0.3]/frames[4,6,8,10,13,15]（长度 0.25×倍率）。
        else if (_switchInActive && _switchInFrames != null && _switchInFrames.Length > 0)
        {
            // 【v33】换人短冻结把 timeScale 压到 0.0001，若用 deltaTime 入场动画会被一起冻住。
            // 入场是纯视觉过渡，必须走 unscaledDeltaTime，才能"世界卡顿、换人动画照常播"。
            _switchInElapsed += Time.unscaledDeltaTime;
            float dur = 0.25f * Mathf.Max(0.05f, TuningConfig.Values.switchInDurationMul);
            float[] times = _character == CharacterId.X ? SwitchInTimesX : SwitchInTimesZero;
            int[] gframes = _character == CharacterId.X ? SwitchInFramesX : SwitchInFramesZero;
            int pick = 0;
            for (int k = times.Length - 1; k >= 0; k--)
            {
                if (_switchInElapsed >= times[k] * Mathf.Max(0.05f, TuningConfig.Values.switchInDurationMul))
                { pick = k; break; }
            }
            // Godot 帧号可能超出映射表长度（如 Zero 帧15/17），clamp 保护
            int spawnIdx = Mathf.Clamp(gframes[pick], 0, _switchInFrames.Length - 1);
            _renderer.sprite = _switchInFrames[spawnIdx];
            if (_switchInElapsed >= dur)
            {
                _switchInActive = false;
                _switchInFrames = null;
                // 入场结束回到正常移动帧相位（Code Red 动画结束 current_state=IDLE）
                _frameFloat = 0f;
                _currentAnim = Anim.Idle;
                _log?.LogDebug("[SWITCHfx] Switch_In finished");
            }
        }
        else
        {
            _renderer.sprite = frames[frameIndex];
        }

        // 【v33 用户定案】SilkAscentController 喂入的已是【旋转好的帧图像】，
        // 这里只替换身体 sprite；绝不再写 _doll.transform，否则整个人偶/剑光/月牙层
        // 会跟着一起转，变成"人物翻转 90°"而不是"帧内容翻转 90°"。
        if (_silkAscentActive && _silkAscentSprite != null)
        {
            _renderer.sprite = _silkAscentSprite;
        }

        // 【2026-12-21 用户定案】飞针挂圈（Harpoon Dash 挂住期间）：Zipline Attach 挂索帧覆盖。
        // 放最后一层，确保盖过 idle/fall 等常规帧；挂圈与升腾互斥，正常不会同时 active。
        if (_ziplineActive && _ziplineSprite != null)
        {
            _renderer.sprite = _ziplineSprite;
        }

        // 【v31】把最终生效的 giga 身体帧号暴露给技能控制器（Zero 震动必须在第4帧）。
        // 只认当前帧源就是 giga 覆盖帧，防止 Switch_In / 飞行覆盖等污染帧号。
        GigaBodyFrameIndex = _gigaPoseActive && frames == _comboFrames ? frameIndex : -1;

        // 【强制可见保护】能走到这里说明已通过 hero/takeover/死亡/过场 全部隐藏检查。
        // 只要取到了有效 sprite，就强制人偶可见——杜绝任何残留路径把它藏掉。
        if (_renderer.sprite != null && !_doll.activeSelf)
            _doll.SetActive(true);

        // 受伤闪烁：宿主无敌帧 或 mod 自己受击窗口内半透明
        // 【2026-12-07】原生 TakeDamage 短路后 cState.invulnerable 不置位，
        // 必须叠加 _hurtVisualUntil，否则受击只有掉血没有任何视觉反馈。
        // 【v101】拼刀无敌同样不写 cState（避免卡死），但 NovaInvulnShared.ParryGuard
        // 已经让伤害链短路；这里补上视觉闪烁，用户才能看到"拼刀处于无敌状态"。
        bool invuln = (hero.cState != null && hero.cState.invulnerable)
                      || Time.unscaledTime < _hurtVisualUntil
                      || NovaInvulnShared.ParryGuard;
        // 【2026-12-07 用户定稿】去掉自绘红闪；受击视觉完全交给宿主原生光环/粒子。
        _renderer.color = invuln
            ? new Color(1f, 1f, 1f, (Mathf.FloorToInt(Time.unscaledTime * 20f) % 2 == 0) ? 0.35f : 1f)
            : Color.white;

        // ---- 剑光叠加层：Zero 挥剑时与身体帧同步播放 ----
        UpdateSaberOverlay(frameIndex, frames.Length, invuln);

        // ---- 4. 定位到碰撞盒脚底 ----
        var col = hero.GetComponent<BoxCollider2D>();
        Vector3 feet = col != null
            ? new Vector3(col.bounds.center.x, col.bounds.min.y, BaseZ)
            : new Vector3(hero.transform.position.x, hero.transform.position.y, BaseZ);

        // 稳定缩放：只在首次/角色切换时从碰撞盒采样一次。
        // 旧代码每帧用 col.bounds.size.y 重算 scale，而碰撞盒在跑动动画里会
        // 周期性微小伸缩（±几像素）→ scale 每帧抖动 → 人偶看起来模糊/发抖（用户实机反馈）。
        if (_stableScale < 0f && col != null)
        {
            // 【2026-12-06 互换变小根治】角色切换会重置 _stableScale=-1 触发重采样。
            // 若此刻正好处于下蹲（↓+C 落凤破或按住↓），col 高度已被缩小到 0.45×，
            // 用它采样 → scale 偏小 → 换人后整个人变小且不会恢复（缓存）。
            // 采样一律用"下蹲前的原始站立高度"，绝不用缩小中的碰撞盒。
            float sampleH = _crouchHitboxApplied && _crouchHitboxCollider == col
                ? Mathf.Max(0.1f, _crouchHitboxOriginalSize.y)
                : col.bounds.size.y;
            _stableBodyW = col.bounds.size.x;
            _stableBodyH = sampleH;
            // 【v50 DLC 兼容】1.1.33339 把大黄蜂碰撞盒高度从约1.5改成2.079，
            // worldPerPx=身高/46 等比放大→近战/天星击/投射物判定盒全部变大→隔空打怪。
            // 用可回滚旋钮把"px→世界"口径钉回 DLC 前基准（人偶缩放与判定盒统一口径）。
            // 脚底偏移 _stableFootOffsetY 仍用真实碰撞盒底，贴地不受影响。设 -1 关闭覆盖。
            float bodyHeightBase = TuningConfig.Values.hostBodyHeightOverride;
            if (bodyHeightBase > 0f) _stableBodyH = bodyHeightBase;
            float heroHeightPx = _stableBodyH * BakedSpriteSheet.PixelsPerUnit;
            _stableScale = Mathf.Clamp(heroHeightPx / BakedSpriteSheet.CharacterHeightPx(_character), 0.1f, 10f);

            // 【v51】视觉口径与判定口径分离：
            // 判定 _stableScale 继续钉在 1.5（v50 修好的"隔空打怪"不回退）；
            // 人偶本体用真实碰撞盒高度（DLC 后 2.079，和大黄蜂同款大小）。
            // 旋钮 >0 可手动钉住视觉高度，<=0 跟随真实碰撞盒。
            float visualH = sampleH;
            float visualOverride = TuningConfig.Values.visualBodyHeightOverride;
            if (visualOverride > 0f) visualH = visualOverride;
            _stableVisualBodyH = visualH;
            _stableVisualScale = Mathf.Clamp(visualH * BakedSpriteSheet.PixelsPerUnit
                / BakedSpriteSheet.CharacterHeightPx(_character), 0.1f, 10f);
            if (_log != null)
                _log.LogInfo($"[MMX][SCALE] char={_character} hitH={_stableBodyH:0.000} hitScale={_stableScale:0.000} " +
                             $"visualH={visualH:0.000} visualScale={_stableVisualScale:0.000} sampleH={sampleH:0.000} " +
                             $"mul={HeroVisualScaleMul:0.00} drawnScale={_stableVisualScale * HeroVisualScaleMul:0.000}");
            // 缓存一次：碰撞盒底相对角色原点的真实偏移（丝之歌该偏移 ≠ -bodyH/2）
            // 下蹲时碰撞盒底被上移，用它采样脚底偏移会让换人后整个人下沉/上浮。
            float sampleFoot = (_crouchHitboxApplied && _crouchHitboxCollider == col)
                ? RestoreCrouchFootWorldY(col) - hero.transform.position.y
                : col.bounds.min.y - hero.transform.position.y;
            _stableFootOffsetY = sampleFoot;
            _footOffsetCaptured = true;
        }
        else if (!_footOffsetCaptured && col != null)
        {
            float sampleFoot2 = (_crouchHitboxApplied && _crouchHitboxCollider == col)
                ? RestoreCrouchFootWorldY(col) - hero.transform.position.y
                : col.bounds.min.y - hero.transform.position.y;
            _stableFootOffsetY = sampleFoot2;
            _footOffsetCaptured = true;
        }
        // 【2026-12-03 贴地微抖根治】碰撞盒高度/位置会在跑、落地、攀墙时微变，
        // 旧实现把 footOffset 永远钉在首次采样值，导致脚底相对地面偶发浮空/陷入。
        // 这里在贴地时每帧向真实值收敛：抖动被平滑，但不会长期停在错误偏移上。
        // 【2026-12-04 八次纠错】离地期间（jump/fall/wallSliding）碰撞盒周期性微伸缩，
        // 继续收敛会把噪声传给 dollPos.y → 全人物上升/下落/墙滑上下模糊抖动。
        // 离地期间冻结最后一次贴地采样值，跟 _stableScale 一样处理。
        bool groundedForFoot = hero.cState != null && hero.cState.onGround;
        if (col != null && groundedForFoot)
        {
            // 【2026-12-06 三问题根治②】下蹲期间碰撞盒被缩小，哪怕底边已实测补偿，
            // 持续拿它做收敛目标仍可能把脚底偏移带偏 → 人偶视觉离地。
            // 下蹲时用"还原成站立盒"的脚底作为目标（和站立时完全同一个基准），
            // 退出下蹲自然恢复实时收敛。
            float targetFoot = (_crouchHitboxApplied && _crouchHitboxCollider == col)
                ? RestoreCrouchFootWorldY(col) - hero.transform.position.y
                : col.bounds.min.y - hero.transform.position.y;
            float footDelta = targetFoot - _stableFootOffsetY;
            // 亚像素级抖动不要追：追它只会把碰撞盒噪声原样传给脚底。
            // 超过约 0.3px 才认为是真实贴地变化，再平滑收敛。
            if (Mathf.Abs(footDelta) > 0.015f)
            {
                // 大跳变（换场景/换人/传送）直接对齐，避免人偶飞过去。
                if (Mathf.Abs(footDelta) > 0.5f)
                    _stableFootOffsetY = targetFoot;
                else
                {
                    float maxStep = _footOffsetLerpRate * Time.deltaTime;
                    _stableFootOffsetY = Mathf.MoveTowards(_stableFootOffsetY, targetFoot, maxStep);
                }
            }
            _footOffsetCaptured = true;
        }
        // 【v51】本段之后的 scale 只用于人偶本体/贴墙锚点，必须走视觉口径；
        // 判定用的 CharacterScale（1.5）不受影响，外部 Buster/Melee/Nova 仍读它。
        float scale = VisualScale;

        // 【贴地修正】用缓存的真实脚底偏移，而不是假设原点在碰撞盒中心。
        Vector3 stableFeet = _footOffsetCaptured && hero.transform != null
            ? new Vector3(hero.transform.position.x,
                          hero.transform.position.y + _stableFootOffsetY, BaseZ)
            : feet;

        Vector3 dollPos = stableFeet + new Vector3(0f, FootOffset, 0f);
        var hcs = hero.cState;
        // 【2026-12-04 天星击/冲刺分流】天星击期间朝向只看触发瞬间锁定的方向，
        // 不读宿主 cState（那会被空中输入改写，正是"空中换向"的视觉来源）。
        // 【v119】升龙斩期间朝向锁定为触发瞬间方向，不随空中方向键换向（X6 原版升龙不可换向）。
        var upcutNow = ZeroUppercutController.Instance;
        var novaNow = NovaStrikeController.Instance;
        bool facingRight = upcutNow != null && upcutNow.IsActive
            ? upcutNow.LockedFacingRight
            : (novaNow != null && novaNow.IsActive
                ? novaNow.FacingRightLocked
                : (hcs == null || hcs.facingRight));
        // 【2026-12-02 攀墙斩左右纠错】贴墙时宿主 facingRight 指向墙，但攀墙斩素材
        // 是朝右挥砍，须视觉翻转成背离墙（X6 源码 bullet.BulletDire = PlayerDir * -1）。
        // 只在攀墙斩覆盖帧显示期间翻转；攻击一结束（_comboFramesTimer 归零）即恢复，
        // 否则贴墙待机/下滑会被错误镜像。
        // _wallSlashFlipVisual 只在攀墙斩期间为 true；FireShot/FireChargedShot/
        // CancelAttackPoseForDash 都会在切换非攀墙招式时清掉它（方向反根治）。
        bool visualFlip = _wallSlashFlipVisual && _comboFramesTimer > 0f;
        bool renderFacingRight = visualFlip ? !facingRight : facingRight;
        _doll.transform.position = dollPos;
        // 【2026-12-07 第三轮受力脉冲】受击瞬间放大再衰减，给"被打飞"的视觉冲击。
        // 只改自绘人偶 scale，绝不碰宿主碰撞盒/刚体，避免碰撞/过门异常。
        float punchScale = 1f;
        if (TuningConfig.Values.xHurtScalePunch > 0 && Time.unscaledTime < _hurtPunchUntil)
        {
            float remain = (_hurtPunchUntil - Time.unscaledTime)
                         / Mathf.Max(0.02f, TuningConfig.Values.xHurtScalePunchSeconds);
            punchScale = 1f + Mathf.Max(0f, TuningConfig.Values.xHurtScalePunchFactor - 1f)
                              * Mathf.Clamp01(remain);
        }
        float drawnScale = scale * punchScale;
        // 【v65】天星击视觉缩放：v62 为防截断把帧格从 108→128，Sprite rect 变宽约 18%
        // 让整段特效看着偏大。这里只缩人偶视觉(localScale)，判定盒仍走 CharacterScale
        // (DoHitbox 独立计算)与位移，完全不受影响。仅裸X天星击生效，终甲链路不动。
        if (_currentAnim == Anim.NovaStrike
            && TuningConfig.Values.xArmorVisual == 0
            && TuningConfig.Values.ultimateArmorVisual == 0)
        {
            float nsVisual = TuningConfig.Values.novaStrikeVisualScale;
            if (nsVisual > 0f) drawnScale *= nsVisual;
        }
        _doll.transform.localScale = new Vector3((renderFacingRight ? 1f : -1f) * drawnScale, drawnScale, 1f);

        // 【2026-12-22 飞针方向根治】接管期间 mod 只写 cState.facingRight，从不写宿主
        // transform.localScale.x（见交还对齐 447-459 行注释）。但原版飞针（Harpoon Dash）FSM
        // 的 Direction 读的是【宿主 localScale.x】：挂圈时原生 Face 改过它后与人偶朝向脱节 →
        // 实机"飞针方向与人物方向不符"（日志铁证：两次 cState 都朝 L，飞针一次 -70 一次 +70）。
        // 这里每帧把宿主 localScale.x 对齐到人偶视觉朝向，符号基准 localScale.x<0=面朝右
        // （与交还对齐同一口径）。攀墙斩 visualFlip 只翻人偶、不改宿主朝向，故用 facingRight。
        // doorFacingFix 临门一帧翻 localScale 时会同步 cState，两者一致，不会被这里翻回。
        if (hero.transform != null)
        {
            var hostScale = hero.transform.localScale;
            float wantHostX = Mathf.Abs(hostScale.x) * (facingRight ? -1f : 1f);
            if (Mathf.Abs(hostScale.x - wantHostX) > 0.0001f)
            {
                hero.transform.localScale = new Vector3(wantHostX, hostScale.y, hostScale.z);
                _log?.LogDebug($"[HARPOONface] sync host localScale.x {hostScale.x:0.0}->{wantHostX:0.0} faceR={facingRight}");
            }
        }

        // 【贴墙对齐·第10次纠错】旧代码用固定 ContentOverhangPx=27 硬推，
        // 实机变成"角色离墙一截"（用户截图铁证）。正解不用任何猜测常数：
        // 墙的平面就是宿主碰撞盒贴墙那一侧的边界；按当前帧 alpha 可见内容的
        // 真实边缘对齐这个平面。换帧/换角色/换 scale 都自动正确。
        // 【2026-12-01】宿主 wallSliding 同样是脏读：截图里角色悬空却被推向墙面，
        // 再叠加攀墙斩帧 → 贴图错位。必须确认碰撞盒侧边真的有接触才做对齐。
        bool reallyOnWall = hcs != null && !hcs.onGround && col != null
                            && CombatManager.IsOnWallNow(col, facingRight);

        // 【2026-12-03 接触宽限】rb.GetContacts 在高速贴墙/攻击击退时会瞬时丢失，
        // 旧实现一丢就把锚点判失效，下一帧又按新帧重算 → 身体偶尔入墙/离墙。
        // 留 0.12s 宽限：期间继续沿用旧锚点，但动画组/墙侧变化仍强制重算。
        if (reallyOnWall || visualFlip) _wallContactGrace = 0.12f;
        else _wallContactGrace = Mathf.Max(0f, _wallContactGrace - Time.deltaTime);

        // 【攀墙斩攻击·锚点硬锁】攻击帧（8 帧合成）自带身体位移+大剑光，可见边缘
        // 逐帧剧变；攻击中 rb.GetContacts 会因击退扰动瞬时丢失 → reallyOnWall 抖，
        // 若因此重算锚点，就会拿挥剑中间帧的边缘定位 → 人偶左右跳（用户"攻击还抖"）。
        // 正解：攀墙斩首帧算一次锚点后，整段攻击无条件沿用，无视接触抖动；
        // 墙侧用缓存的 facingRight（贴墙攻击期间宿主朝向稳定）。
        bool wallSlashAnchorLocked = visualFlip && _wallSlashAnchorValid;
        if (wallSlashAnchorLocked && col != null)
        {
            // 【2026-12-04 八次纠错】墙面 x 不再每帧读 col.bounds：攀墙下滑时
            // 碰撞盒 x 边界微抖，直接读会把噪声传给 dollPos.x → 全人物左右模糊抖。
            // 改用锚点建立时锁存的墙面坐标。
            float lockedWallX = _wallAnchorWallX;
            dollPos.x = lockedWallX + _wallSlashAnchorX;
            _doll.transform.position = dollPos;
        }
        // 攀墙斩攻击窗口内（visualFlip）即使接触瞬时丢失也要建立锚点——
        // 招式本身由 CombatManager 的独立射线判定贴墙触发，必然在墙边。
        // 【2026-12-06 闪烁根治】宽限期(_wallContactGrace>0)进入此分支后，原来无条件重算
        // 的 anchorExpired 含 `!IsWallFamilyAnim(_currentAnim)`：攀墙跳瞬间动画切 Jump/Fall
        // 就不是墙家族 → 每一帧都重算 → 每帧读当前帧变化的 col.bounds 边缘 → x 逐帧跳=抽搐。
        // 正解：把"当前动画非墙家族"从重算理由改为直接排除锚点分支——Jump/Fall 本来就不该
        // 贴墙对齐，离墙就用 stableFeet 自然位置，不进锚点逻辑。
        else if ((IsWallFamilyAnim(_currentAnim) || visualFlip)
                 && (reallyOnWall || visualFlip || _wallContactGrace > 0f)
                 && _renderer.sprite != null && col != null)
        {
            // 【2026-12-06 进墙根治】墙侧死代码：旧逻辑 `wallSideRight = valid ? 旧缓存 : facingRight`
            // 让 wallSideRight 恒等于旧缓存 → `anchorExpired` 里 side 判断永远 false，真换墙不重算。
            // 墙侧必须取当前帧 facingRight（宿主贴墙时朝向指向墙）。击退翻转由 IsOnWallNow 的
            // GetContacts 实测抑制：朝向翻了但那侧没接触，reallyOnWall=false，不会误判换墙。
            // 【2026-12-09 v17 贴墙抽搐根治】日志铁证：faceR 在 True/False 反复跳，
            // 而 wallSideRight=facingRight → 每次翻转都触发 anchorExpired 重算锚点 →
            // 每帧读变化的 col.bounds 边缘推人偶 = 贴墙待机/下滑抽搐。
            // 正解：墙侧由刚体接触法线实测（不受宿主朝向抖动影响），与 IsOnWallNow 同源；
            // 实测不到时沿用锁存的 _wallAnchorFacingRight（有锚点）或 facingRight 兜底。
            bool wallSideRight;
            if (!TryWallSideFromContacts(hero, col, out wallSideRight))
                wallSideRight = _wallSlashAnchorValid ? _wallAnchorFacingRight : facingRight;
            float wallX = wallSideRight ? col.bounds.max.x : col.bounds.min.x;

            // 【通用贴墙锚点】X6 原版角色节点固定贴墙，帧内位移纯动画表现。
            // 多帧循环动画（Zero WallSlide 3帧、WallCling 3帧）帧间可见边缘不同，
            // 每帧用 VisibleXRange 重算会把动画位移当真实位移 → 抖动/进墙。
            // 锚点首帧算一次、贴墙期间锁定；换墙侧、视觉翻转或【动画组】变化时重算。
            // 【2026-12-04 本轮纠错】旧代码用 `_wallAnchorAnim != _currentAnim`
            // 判定重算：WallCling↔WallSlide 在 vy 阈值附近频繁互切，每次都拿
            // 不同帧的 VisibleXRange 重算锚点 → 人偶左右微跳，看起来像模糊抖动。
            // 改为家族判定：同一贴墙家族内锁定锚点；只有从非墙状态进入、
            // 换墙侧、视觉翻转变化才重算。
            bool anchorExpired = !_wallSlashAnchorValid
                              || _wallAnchorFacingRight != wallSideRight
                              || _wallAnchorFlip != visualFlip
                              || !IsWallFamilyAnim(_wallAnchorAnim)
                              || !IsWallFamilyAnim(_currentAnim);
            // 【2026-12-06 WALLdiag】重算瞬间打全判断值：换墙进墙=wallSideRight 是否被
            // 旧缓存锁死；闪烁=是否 !IsWallFamilyAnim(current) 每帧触发重算。
            if (anchorExpired && Time.unscaledTime >= _wallDiagNextLog)
            {
                _wallDiagNextLog = Time.unscaledTime + 0.05f;
                _log?.LogInfo($"[WALLdiag] anim={_currentAnim} old={_wallAnchorAnim} " +
                              $"faceR={facingRight} sideR={wallSideRight} oldSideR={_wallAnchorFacingRight} " +
                              $"flip={visualFlip} oldFlip={_wallAnchorFlip} real={reallyOnWall} " +
                              $"grace={_wallContactGrace:0.00} valid={_wallSlashAnchorValid} " +
                              $"colX[{col.bounds.min.x:0.00},{col.bounds.max.x:0.00}] wallX={wallX:0.00} " +
                              $"reason[!valid={!_wallSlashAnchorValid},side={_wallAnchorFacingRight != wallSideRight}," +
                              $"flip={_wallAnchorFlip != visualFlip},oldFam={!IsWallFamilyAnim(_wallAnchorAnim)}," +
                              $"newFam={!IsWallFamilyAnim(_currentAnim)}]");
            }
            if (anchorExpired)
            {
                Vector2 range = VisibleXRange(_renderer.sprite);
                // 【翻转符号】localScale.x=±scale 时可见边缘的 world 偏移：
                //   不翻转：world 右缘 = dollPos + range.y*scale，左缘 = dollPos + range.x*scale
                //   翻转  ：world 右缘 = dollPos - range.x*scale，左缘 = dollPos - range.y*scale
                // 贴右墙对齐 world 右缘、贴左墙对齐 world 左缘，解出 dollPos：
                if (wallSideRight)
                {
                    float edge = renderFacingRight ? range.y : -range.x;
                    dollPos.x = wallX - edge * scale;
                }
                else
                {
                    float edge = renderFacingRight ? range.x : -range.y;
                    dollPos.x = wallX - edge * scale;
                }
                // 存相对墙面偏移；墙移动时 dollPos=wallX+anchor 自动跟随。
                _wallSlashAnchorX = dollPos.x - wallX;
                _wallAnchorWallX = wallX;   // 【八次纠错】锁存墙面坐标，后续帧不再读碰撞盒
                _wallAnchorFacingRight = wallSideRight;
                _wallAnchorFlip = visualFlip;
                _wallAnchorAnim = _currentAnim;
                _wallSlashAnchorValid = true;
            }
            else
            {
                // 【八次纠错】锚点有效期内一律用锁存墙面坐标，杜绝 x 边界微抖传导。
                dollPos.x = _wallAnchorWallX + _wallSlashAnchorX;
            }
            _doll.transform.position = dollPos;
        }
        else
        {
            // 真正离墙（超过宽限）时锚点才失效，下次贴墙重新按当前帧计算。
            // 攀墙斩攻击窗口内不进这里（上面 locked 分支已拦截）。
            _wallSlashAnchorValid = false;
            _wallAnchorAnim = null;
        }

        // 【2026-12-22 灵丝升腾到顶浮空根治】到顶帧是 crouch 内容 180° 旋转：
        // RotateSpriteContent 把 pivot 从底部(0)映射到顶部(1)，即旋转后"脚底"就在 pivot 上；
        // 而 dollPos 一直锚在碰撞盒底(col.bounds.min.y) → 倒立人物从碰撞盒底往下挂，
        // 与天花板之间空出一个身位 = 用户看到的"人物浮空"。
        // 正解：脚底(pivot)抬到碰撞盒顶(col.bounds.max.y)，补偿量 = 碰撞盒真实高度。
        if (_silkAscentActive && _silkAscentCeiling && col != null)
        {
            float extra = TuningConfig.Values.silkAscentCeilingYOffsetPx / BakedSpriteSheet.PixelsPerUnit;
            var ceilingPos = _doll.transform.position;
            _doll.transform.position = new Vector3(
                ceilingPos.x,
                ceilingPos.y + (col.bounds.max.y - stableFeet.y) + extra,
                ceilingPos.z);
        }
        _doll.SetActive(true);

    }

    /// <summary>
    /// 当前帧 alpha 可见内容相对 sprite pivot 的 X 范围（Unity 世界单位，未乘角色 scale）。
    /// 用于贴墙时把"看得见的角色"而不是透明画布边缘对齐墙平面。
    /// 每帧 Sprite 不同，但同一 Sprite 只算一次并缓存。
    /// </summary>
    /// <summary>
    /// 【v17】从刚体实际接触法线判定墙在角色哪一侧，不受宿主 facingRight 抖动影响。
    /// 与 CombatManager.IsOnWallNow 同源：nx>0 → 墙在右、nx&lt;0 → 墙在左。
    /// 找不到有效墙面接触返回 false，让调用方用锁存朝向兜底。
    /// </summary>
    private static bool TryWallSideFromContacts(HeroController hero, BoxCollider2D col, out bool wallOnRight)
    {
        wallOnRight = false;
        if (hero == null || col == null) return false;
        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb == null) return false;
        var contacts = new ContactPoint2D[16];
        int n = rb.GetContacts(contacts);
        for (int i = 0; i < n; i++)
        {
            var c = contacts[i];
            if (c.collider == null || c.collider == col) continue;
            if (Mathf.Abs(c.normal.x) < 0.6f) continue;
            // 墙体法线水平分量：nx>0 表示墙把角色往右推=墙在左；nx<0=墙在右。
            // IsOnWallNow 里 facingRight(朝右)&&nx>0 判贴墙，那里语义是"接触面朝向"，
            // 这里取墙所在侧需反号：nx>0→墙左、nx<0→墙右。
            wallOnRight = c.normal.x < 0f;
            return true;
        }
        return false;
    }

    private static Vector2 VisibleXRange(Sprite sprite)
    {
        int key = sprite.GetInstanceID();
        Vector2 cached;
        if (VisibleXCache.TryGetValue(key, out cached)) return cached;

        float min = float.MaxValue, max = float.MinValue;
        try
        {
            var rect = sprite.rect;
            int x0 = Mathf.RoundToInt(rect.x);
            int y0 = Mathf.RoundToInt(rect.y);
            int w = Mathf.RoundToInt(rect.width);
            int h = Mathf.RoundToInt(rect.height);
            var tex = sprite.texture;
            var pixels = tex.GetPixels32();
            int texW = tex.width;
            float pivotPx = sprite.pivot.x;
            for (int y = y0; y < y0 + h; y++)
            {
                int row = y * texW;
                for (int x = x0; x < x0 + w; x++)
                {
                    if (pixels[row + x].a <= 20) continue;
                    float local = (x - x0 - pivotPx) / BakedSpriteSheet.PixelsPerUnit;
                    if (local < min) min = local;
                    if (local > max) max = local;
                }
            }
        }
        catch { /* 纹理不可读时回退到画布中心，至少不会悬空一整个身位 */ }

        if (min > max) { min = 0f; max = 0f; }
        cached = new Vector2(min, max);
        VisibleXCache[key] = cached;
        return cached;
    }

    /// <summary>
    /// 【全套盔甲】取当前该显示的帧。X 角色 + 选中 PS1 盔甲时，把 Code Red 的 anim
    /// 映射到盔甲动作名并从 assets/baked/armors 取帧；无对应帧则回退到原资源。
    /// Zero 与基础 X 完全走原逻辑，保证默认手感不变。
    /// </summary>
    private Sprite[] GetFramesForCurrent(CharacterId id, string anim)
    {
        if (id != CharacterId.X) return BakedSpriteSheet.Get(id, anim);

        int visual = TuningConfig.Values.xArmorVisual;
        bool ultLegacy = TuningConfig.Values.ultimateArmorVisual != 0;

        // 【2026-12-04 用户定案】终极甲走 PS1 大图链路 GetArmorFrame（完整人物帧）。
        // Code Red 的 Armor_parts/Ultimate_Armor 是**单盔甲层**，需要叠加普通 X 身体才完整，
        // 且缺多个元素（Nova/蹲姿等），不能当完整人物用 —— 已废弃该链路（GetUltimateArmorFrame）。
        // PS1 条带的帧数/帧序/朝向/对齐问题在烘焙阶段按原版帧表解决（见 import_x4_ultimate_to_game.py），
        // 这里只负责加载；缺帧动作回退裸 X，避免整个人偶消失。
        if (visual == 3 || ultLegacy)
        {
            string armorAnim = MapAnimToArmor(anim);
            if (armorAnim != null)
            {
                // 【2026-12-04 取帧链路】终极甲走 remap 入口，补齐裸 X 那层「跳过起步/
                // 剥收尾/重复保持帧/重排」语义。Fall 单独取 jump.png 后半段（4-7），
                // 与 Jump（0-3）分开，不再把完整起跳→落地弧线当循环片段播。
                if (anim == Anim.Fall) armorAnim = "fall";
                var af = BakedSpriteSheet.GetUltimateRemappedFrame(armorAnim);
                if (af != null && af.Length > 0) return af;
            }
        }
        else if (visual == 1 || visual == 2)
        {
            // 【数字键 2/3】猎鹰 / 影子。这里不再被 ArmorOverrideEnabled 挡住：
            // 该开关只管旧 PS1 能力层，当前只用于外观选择。
            ArmorId armorId = visual == 1 ? ArmorId.Falcon : ArmorId.Shadow;
            string armorAnim = MapAnimToArmor(anim);
            if (armorAnim != null)
            {
                // 【2026-12-05 猎鹰跳跃重复帧根治】MapAnimToArmor 里 Jump/Fall 都返回
                // "jump"，旧代码没像终极甲那样对 Fall 特判 → 猎鹰下落也在播 jump 的
                // 前 4 帧(上升段)，实机"跳跃帧重复播放/截断"（下落用了上升帧）。
                // 与终极甲同层处理：Fall 单独走 "fall"，GetFalconRemappedFrame 会
                // 重定向到 jump.png 后半段并取 [3,4,5,6]（真正的下落帧）。
                // 【2026-12-09 v4 影甲鬼畜】影甲同样需要 Fall 单独走 jump 后半段，
                // 否则 12 帧整条弧线被 3 倍速播完再跳回起跳帧 = 抽搐。
                if ((armorId == ArmorId.Falcon || armorId == ArmorId.Shadow) && anim == Anim.Fall)
                    armorAnim = "fall";
                // 【2026-12-05 猎鹰甲重做】与终极甲同层 remap：重切 v2 条带只解决素材
                // 本身（蓝底/标签串段/固定缩放），帧序抖动仍必须靠这一层剥掉摆腿帧、
                // 近同帧循环和上升/下落切段，不能再让 Falcon/Shadow 绕过它。
                var af = armorId == ArmorId.Falcon
                    ? BakedSpriteSheet.GetFalconRemappedFrame(armorAnim)
                    : armorId == ArmorId.Shadow
                        ? BakedSpriteSheet.GetShadowRemappedFrame(armorAnim)
                        : BakedSpriteSheet.GetArmorFrame(armorId, armorAnim);
                if (af != null && af.Length > 0) return af;
            }
            // 缺帧动作回退裸 X，避免整个人偶消失。
        }
        return BakedSpriteSheet.Get(id, anim);
    }

    /// <summary>
    /// 【最终潜跃通用模板】给过场替换器用的只读入口：与游戏内完全同一条
    /// GetFramesForCurrent 链路，自动跟随当前 X/Zero 与已穿盔甲，绝不绕过 remap。
    /// </summary>
    public Sprite[] GetVisualFrames(string anim) => GetFramesForCurrent(_character, anim);

    public CharacterId CurrentCharacter => _character;

    /// <summary>当前 X 是否穿着外观盔甲（用于帧率自适应与 HUD）。</summary>
    private static bool IsXArmorVisualActive
        => TuningConfig.Values.xArmorVisual != 0
           || TuningConfig.Values.ultimateArmorVisual != 0;

    /// <summary>
    /// 盔甲帧的 fps 自适应：按 PS1 帧数 / Code Red 基准帧数等比放大，
    /// 保持一轮动画时长恒定，切甲后动作快慢与原版一致。
    /// </summary>
    private static float ArmorAdjustedFps(string anim, int armorFrameCount, float baseFps)
    {
        float referenceFrames;
        switch (anim)
        {
            case Anim.Idle:
            case Anim.IdleLowHp:
            case Anim.Crouch: referenceFrames = 6f; break;
            case Anim.Run:
            case Anim.RunShoot: referenceFrames = 14f; break;
            case Anim.DashStart: referenceFrames = 3f; break;
            case Anim.Dash: referenceFrames = 2f; break;
            // 【v8】三甲 dash_skid 只有 3-4 帧，但 SkidDuration=7/24≈0.29s；
            // 按 8 帧基准换算 fps≈9-12，让刹车动作铺满整个收尾窗口而不是瞬间播完。
            case Anim.DashSkid: referenceFrames = 8f; break;
            case Anim.Jump:
            case Anim.Fall:
            case Anim.JumpShoot:
            case Anim.FallShoot: referenceFrames = 4f; break;
            case Anim.DashShoot: referenceFrames = 2f; break;
            case Anim.Wall:
            case Anim.WallCling:
            case Anim.WallClingShoot: referenceFrames = 4f; break;  // 2026-12-05 攀墙两组均为 4 帧
            case Anim.WallSlide:
            case Anim.WallSlideShoot: referenceFrames = 1f; break;
            case Anim.Shoot:
            case Anim.Charge: referenceFrames = 6f; break;
            case Anim.CrouchShoot: referenceFrames = 1f; break;
            case Anim.CrouchChargeShot: referenceFrames = 9f; break;
            default: return baseFps;
        }
        float f = baseFps * armorFrameCount / referenceFrames;
        return Mathf.Clamp(f, 1f, 60f);
    }

    /// <summary>Code Red anim 名 → PS1 盔甲动作名（烘焙时的命名）；无覆盖返回 null。</summary>
    private static string MapAnimToArmor(string anim)
    {
        switch (anim)
        {
            case Anim.Idle:
            case Anim.IdleLowHp: return "idle";
            case Anim.Crouch: return "crouch";   // 源码 crouch 图集，各甲都有
            case Anim.Run: return "run";
            // 【2026-12-04】PS1 全套盔甲的射击延伸状态：行走/冲刺/跳跃/落地/攀墙射击。
            // 只有终极甲烘焙了这些条带；其他盔甲取不到帧时自动回退裸 X。
            case Anim.RunShoot: return "run_shoot";
            case Anim.DashShoot: return "dash_shoot";
            case Anim.JumpShoot: return "jump_shoot";
            case Anim.FallShoot: return "fall_shoot";
            case Anim.Wall: return "wallkick";
            case Anim.WallCling: return "wallcling";
            // 【2026-12-04】终极甲 WallSlide 单帧循环（裸 X 单帧）；旧代码映射 wallcling
            // 让 4 帧贴墙序列被循环播放 → 攀墙抽搐。GetUltimateRemappedFrame 会把
            // "wallslide" 落到 wallcling.png 的 f3（蹬墙下滑姿势）。
            // 【2026-12-05 攀墙抽搐根治】猎鹰甲也必须走 wallslide 单帧：
            // 旧条件只认终极甲，猎鹰(visual==1)回退到 wallcling 4 帧循环，
            // 下滑时反复播 c0/c1/c2 → 用户实测"攀墙素材有问题"。
            case Anim.WallSlide: return (TuningConfig.Values.xArmorVisual == 1
                                         || TuningConfig.Values.xArmorVisual == 2   // 【v4】影甲下滑也走单帧，不循环 4 帧抓墙
                                         || TuningConfig.Values.xArmorVisual == 3
                                         || TuningConfig.Values.ultimateArmorVisual != 0)
                                        ? "wallslide" : "wallcling";
            case Anim.WallClingShoot: return "wallcling_shoot";
            case Anim.WallSlideShoot: return "wallslide_shoot";
            case Anim.DashStart: return "dash_start";
            case Anim.Dash: return "dash";
            // 【2026-12-09 v8】三甲冲刺刹车单独素材，不再复用 dash 循环帧
            case Anim.DashSkid: return "dash_skid";
            case Anim.Jump:
            case Anim.Fall: return "jump";
            // 【2026-12-04】受击使用 Hurt C（b17 f13-16），用户确认。
            case Anim.Damage: return "damage";
            case Anim.NovaStrike: return "nova_strike";
            // 【2026-12-06 尾焰合成】直接合成模式：飞行帧改用已烘焙尾焰的 12 帧条带。
            // 一张图/一个 renderer/一个 pivot → 消除独立层偏移与被建筑遮挡。
            // 开关=0 时回退原 flight.png + 独立尾焰分层渲染。
            case Anim.Flight: return TuningConfig.Values.falconThrusterComposite != 0
                                    ? "flight_composited" : "flight";
            case Anim.Thruster: return "thruster";
            case Anim.Shoot:
            case Anim.Special:
            // 【2026-12-03】终极甲 X4 表无独立挥剑行，普通攻击就是举枪射击；
            // Attack 映射到 shoot，避免攻击时回退裸 X（用户反馈"攻击状态变回裸X"）。
            case Anim.Attack: return "shoot";
            // 【2026-12-04】b02 Charged 格5-11 三阶段蓄力已切成独立 charge 条带。
            // 终极甲站立蓄力释放走它；其他甲无 charge.png 会回退裸 X（取帧逻辑自带 fallback）。
            case Anim.Charge: return "charge";
            // 【2026-12-09 X6 影甲】蓄力三姿态挥剑 + 円光輪 Special Attack 1/2。
            // 只有影甲烘焙了这些条带；其他甲取不到时 GetFramesForCurrent 自带回退。
            case Anim.ChargeJump: return "charge_jump";
            case Anim.ChargeWall: return "charge_wall";
            case Anim.SpecialAttack1: return "special_attack_1";
            case Anim.SpecialAttack2: return "special_attack_2";
            // X4 PS1 b07 已烘焙蹲射/蹲蓄力专属帧；其他盔甲取不到时空数组回退裸 X。
            case Anim.CrouchShoot: return "crouch_shoot";
            case Anim.CrouchChargeShot: return "crouch_charge_shot";
            default: return null;   // Damage/Spawn 等暂无 PS1 帧，回退原资源
        }
    }

    /// <summary>读 HeroController 的状态，决定播哪套帧。不修改任何游戏状态。</summary>
    private string PickAnimation(HeroController hero)
    {
        var cs = hero.cState;
        if (cs == null) return Anim.Idle;

        // 落地清除空中 Loop 锁存（下一次离地重新从 Jump/Fall 首段开始）。
        if (cs.onGround)
        {
            _airLoopLatched = false;
            _airFamilyIsJump = false;
        }

        // ---- 一次性动画保持窗口 ----
        // 【2026-12-01 三段末帧停顿根治】旧代码对 Anim.Attack（Zero 挥剑）也套用
        // MinDuration=0.32 保持，叠加 _attackPoseTimer 后形成双重锁：
        // 起跳/离地后 PickAnimation 仍返回 Attack，_frameFloat 又 clamp 在末帧
        // → 实机"第三段最后一帧卡住，跳起来还保持"。
        // 正解：攻击姿势完全由 CombatManager 事件计时器驱动，不做 MinDuration 兜底；
        // 且离地瞬间立即清攻击覆盖（X6 源码攻击中起跳 → JUMPING 状态）。
        if (Anim.IsOnce(_currentAnim) && !IsShootAnim(_currentAnim)
            && _currentAnim != Anim.Attack
            && _onceTimer < Anim.MinDuration(_currentAnim))
            return _currentAnim;
        // 【2026-12-01 纠错】上一轮在此处加了"离地就清 _attackPoseTimer/
        // _comboFramesTimer/_overlayTimer"，结果是每帧 PickAnimation 都会把
        // FireSaber 刚装好的跳跃攻击覆盖帧立刻清掉 → 实机"跳跃攻击全坏"。
        // 攻击覆盖帧的生命周期必须完全交给 FireSaber 里设置的计时器自然走完，
        // PickAnimation 只读不写，绝不在这里清。三段末帧停顿已由
        // `_comboFramesTimer = frames.Length / Fps` 解决，不需要靠离地强清。

        // 【2026-12-04】终极甲 天星击：状态机存活期间锁定 Nova 帧。
        // 原版 GIGA 状态关 hurtbox=无敌，不会被 recoiling 打断；且排斥一切普通移动。
        // 必须放在 recoiling 之前，否则触发前残留的受伤标记会盖掉 Nova 帧。
        var nova = NovaStrikeController.Instance;
        if (nova != null && nova.IsActive) return Anim.NovaStrike;

        // 【2026-12-05 X5 猎鹰甲】Free Move 飞行期间锁定飞行姿势（b17 f0-6）
        // 【2026-12-06 用户定案】飞行已开启：falconFlightEnabled=1，飞行活跃时锁飞行帧。
        // 关闭时仍由开关挡住，不会误锁普通空中按跳。
        var falconFlight = FalconFlightController.Instance;
        if (TuningConfig.Values.falconFlightEnabled != 0 && falconFlight != null && falconFlight.IsActive)
            return Anim.Flight;

        // 优先级：受伤 > 法术/必杀 > 攻击 > 冲刺 > 贴墙 > 空中 > 地面移动
        // 【2026-12-07】mod 自绘受击帧优先于宿主 recoiling：原生 TakeDamage 被短路后
        // 宿主 recoiling 不置位，靠 _hurtVisualUntil 驱动 damage 帧，不碰 cState。
        if (Time.unscaledTime < _hurtVisualUntil) return Anim.Damage;
        if (cs.recoiling || cs.castRecoiling) return Anim.Damage;

        // 【源码对齐·蓄力时身体动画不变】Entity_Player_X_animation.gd 的
        // _on_X_Weapon_manager_fire_chargeshot() 只在"松开开火键"那一刻才把
        // animation 切到 idle_charge_shot；蓄力过程中 Sprite 仍保持当前的
        // idle / Run / Jump / Fall（Entity_Player_X.tscn Charge_fxs 只是挂在
        // Sprite 下的独立 AnimatedSprite，靠光球表现蓄力，不动身体）。
        // 上一版蓄力中 return Anim.Charge，而 Charge 属于 IsOnce 一次性动画，
        // _frameFloat 被 clamp 在末帧 → 用户实机"蓄力移动时人物定格在发射末帧"。
        // 这里不再切身体动画，光芒由 UpdateEffect 负责，移动/跳跃照常播放。

        // 自研必杀姿势（CombatInput 触发，不再读宿主 cState.casting）
        if (_specialPoseTimer > 0f) return Anim.Special;

        var rb = hero.GetComponent<Rigidbody2D>();
        Vector2 vel = rb != null ? rb.linearVelocity : Vector2.zero;

        // 自研攻击姿势（CombatInput 触发，不再读宿主 cState.attacking）
        // 宿主 DoAttack 已被短路，cState.attacking 不再亮，必须靠自己的计时器保持姿势。
        // 【X6 源码 1:1·第8次纠错】Entity_Player_X_animation.gd 每物理帧按当前
        // current_state 调 _shooting_or_not_animation()：
        //   IDLE→idle_shoot / RUNNING→Run_shoot / JUMPING→Jump_shoot /
        //   FALLING→Falling_shoot / DASHING→Dash_shoot
        // 旧实现固定返回 Anim.Shoot（永远 idle_shoot），开枪后跑动/跳跃时身体
        // 一直卡在站立射击姿势，姿势结束才突然跳到 Run/Jump 第 0 帧 —— 用户实机
        // "X 普通攻击后前进或跳跃帧衔接不流畅"。这里改为按状态选射击变体。
        if (_attackPoseTimer > 0f)
        {
            // 【v202 攀墙 buster 人物进墙根治】FireGenmuBuster 走 StartGigaPose 会置
            // _attackPoseTimer>0；若这里无条件返回 Anim.Attack，_currentAnim 脱离墙家族，
            // 贴墙锚点分支(IsWallFamilyAnim) 失效 → 人偶从锚点位置回退到宿主碰撞盒位置，
            // 叠上 wall_loop buster 帧可见边缘差异即表现为"人物进到墙里"。
            // 攀墙 buster 覆盖期间保持墙家族动画名，锚点持续生效；身体帧仍由
            // _comboFrames(对齐后的 338 wall_loop 帧) 独立覆盖，两者互不影响。
            if (_gigaPoseActive && WallVisualStateActive(hero, vel))
                return UpdateWallSlideFamily(hero) ? Anim.WallSlide : Anim.WallCling;
            return _character == CharacterId.X ? ShootPose() : Anim.Attack;
        }

        // 【冲刺三段】由 MegaDashController 的独立状态机给出，
        // 不再读宿主 cState.dashing（那是 Hornet 的冲刺时序）。
        var dashCtl = MegaDashController.Instance;
        if (dashCtl != null && dashCtl.Phase != MegaDashPhase.None)
            return dashCtl.AnimName ?? _dashPhase;
        // 【攀墙两段】enter wall → 蹬墙跳身体组（4帧一次性）→ animation_finished → WALLSLIDING。
        // X/Zero 都按这个顺序，不再把整张 walljump 图集当循环播放。
        // 【v30】cs.wallSliding 在静止抓墙时偶发单帧丢失；旧代码一丢就切 Fall/Idle，
        // WallCling 一次性动画重播 + 锚点被清后重算 = 无规律抽动。以物理接触作为
        // 墙状态保持条件，只有真的离墙才放行。
        bool wallStateNow = WallVisualStateActive(hero, vel);
        if (wallStateNow)
        {
            if (!_wasWallSliding)
            {
                _wasWallSliding = true;
                _wallClingLatch = false;
                _wallClingTimer = 0f;
            }
            // 【2026-12-02 贴墙攻击飞离墙面根因】旧逻辑用纯时间 latch：上墙 0.1s
            // 后无条件切 WallSlide（idx3 倾斜蹬墙帧），即使静止抓墙也显示蹬墙姿势
            // → 实机"一攻击人就飞离墙面"（用户截图）。X6 区分 WALLCLING(静止贴墙)
            // 与 WALLSLIDING(下滑)：按真实竖直速度判定，静止就用竖直贴墙帧。
            // 【2026-12-04 八次纠错】与 ShootPose 共用同一个家族锁存入口，
            // 避免"身体=WallCling / 攻击帧=WallSlideShoot"判定错位。
            bool wantSlide = UpdateWallSlideFamily(hero);
            if (wantSlide) return Anim.WallSlide;
            // 静止抓墙：实际是 4 帧蹬墙跳组（idx4/1/2/3 ↔ 终极甲 c0-c3）一次性，
            // 播完停在末帧保持贴墙姿势。旧 3 帧计时会提前 latch，少播第 4 帧。
            if (!_wallClingLatch)
            {
                _wallClingTimer += Time.deltaTime;
                if (_wallClingTimer >= 4f / 30f - 0.01f) _wallClingLatch = true;
            }
            return Anim.WallCling;
        }
        _wasWallSliding = false;
        _wallClingLatch = false;
        _wallClingTimer = 0f;
        _wallSlideFamily = false;

        if (!cs.onGround)
        {
            // 【源码对齐】Zero 的 Jump/Fall 播完转 Jump_Loop/Fall_Loop（EntityPlayer_Zero_animation.gd:62-67），
            // X 无 loop 帧（Jump 4帧循环即可）。加迟滞消除顶点 vel.y 抖动导致的 Jump/Fall 横跳。
            bool isZero = _character == CharacterId.Zero;
            string jumpAnim = isZero ? Anim.ZeroJump : Anim.Jump;
            string jumpLoop = isZero ? Anim.ZeroJumpLoop : Anim.Jump;
            string fallAnim = isZero ? Anim.ZeroFall : Anim.Fall;
            string fallLoop = isZero ? Anim.ZeroFallLoop : Anim.Fall;

            // 【2026-12-04 取帧链路】终极甲的 jump.png 已按裸 X 语义拆成
            // 上升 0-3 / 下落 4-7 两段，GetFramesForCurrent 分别以 Jump/Fall 取帧，
            // 所以恢复 Jump/Fall 分工（各自 once 4 帧停末帧，贴裸 X 行为）。
            // 顶点横跳由下面的 inJumpFamily/inFallFamily 迟滞吸收，不会鬼畜。
            // 【2026-12-07 猎鹰下落末帧根治·同类路径漏改】旧条件只排除终极甲，
            // 猎鹰(visual==1)落到这里被强制 fallAnim=Jump → 下落时 _currentAnim=Jump，
            // 取帧层 `if(Falcon && anim==Fall) armorAnim="fall"`(1917 行)因此成死代码，
            // 下落实际走 jump.png 的 [0,1,2,3](起跳/顶点)，once 锁在 c3 蜷缩帧——
            // 用户实测"下落过程最后锁帧的帧用错了"即此。2026-12-05 只在取帧层加了
            // Fall 特判，忘了同步本层，导致特判永远不触发。猎鹰必须与终极甲一样
            // Jump/Fall 分家，走 fall remap [3,4,5,6]、锁在 c6 下落伸展帧。
            // 【2026-12-09 v8】影子甲(visual==2) v6 起也有独立 fall 段 [8..11]，
            // 与终甲/猎鹰同口径分家（见下方 shadowVisualNow）。
            bool ultimateVisualNow = TuningConfig.Values.xArmorVisual == 3
                                     || TuningConfig.Values.ultimateArmorVisual != 0;
            bool falconVisualNow = TuningConfig.Values.xArmorVisual == 1;
            // 【2026-12-09 v8】影甲(2)的 jump.png 同样有独立 fall 段 [8..11]，
            // v6 remap 已切好，但本层旧条件只排除终甲/猎鹰 → 影甲被强制 fallAnim=Jump，
            // 取帧层的 fall 特判成死代码（同类路径漏改，与猎鹰 2026-12-07 同一坑）。
            bool shadowVisualNow = TuningConfig.Values.xArmorVisual == 2;
            if (!isZero && IsXArmorVisualActive && !ultimateVisualNow && !falconVisualNow && !shadowVisualNow)
            {
                fallAnim = Anim.Jump;
                fallLoop = Anim.Jump;
            }

            bool inJumpFamily = _currentAnim == jumpAnim || _currentAnim == jumpLoop;
            bool inFallFamily = _currentAnim == fallAnim || _currentAnim == fallLoop;
            // 迟滞：已在跳/落家族时放宽阈值，避免顶点反复横跳
            bool wantJump = inJumpFamily ? vel.y > -0.5f
                          : inFallFamily ? vel.y > 0.5f
                          : vel.y > 0f;

            // 跳↔落家族切换时解除锁存：源码 FALLING 若当前不是 Fall_Loop 会重新
            // play("Fall") 首段；JUMPING 同理。但同家族内绝不再回退首段。
            if (_airFamilyIsJump != wantJump)
            {
                _airFamilyIsJump = wantJump;
                _airLoopLatched = false;
            }

            // Jump/Fall 首段播完（按源码 speed）后切到 loop 帧。
            // 【第8次纠错】X 的 jumpLoop/fallLoop 与首段同名，切换不会发生；
            // Zero 的 *_Loop 是独立动画，切过去时 _airPhaseTimer 会被归零，
            // 若仍用计时器判定就会立刻回退首段 → 每帧重播。故用一次性锁存。
            float firstDuration = wantJump
                ? (isZero ? 4f / 18f : 4f / 20f)   // Jump 4帧
                : (isZero ? 5f / 24f : 4f / 20f);  // Fall 5帧(Zero)/4帧(X)
            bool firstDone = _airLoopLatched || _airPhaseTimer >= firstDuration - 0.02f;
            string chosen = wantJump
                ? (firstDone ? jumpLoop : jumpAnim)
                : (firstDone ? fallLoop : fallAnim);
            if (isZero && firstDone) _airLoopLatched = true;
            return chosen;
        }

        // 【2026-12-03】静止下蹲待机：单按下键且不移动/不冲刺/不跳跃。
        // 放在移动判定之前——因为 IsCrouchIdleNow 已排除水平输入/速度，
        // 所以"按住下键往前走"会落到下面的 Run，立刻站起来（用户要求）。
        if (IsCrouchIdleNow())
            return Anim.Crouch;

        bool moving = Mathf.Abs(vel.x) > 0.15f;
        if (!moving && IsLowHealth())
            return Anim.IdleLowHp;

        return moving ? Anim.Run : Anim.Idle;
    }

    /// <summary>
    /// 低血量判定：X 原作有 idle_low_hp 待机动画（喘气/装甲破损表现）。
    /// 通过反射读 PlayerData 血量，失败时保守返回 false（不误触发）。
    /// </summary>
    private bool IsLowHealth()
    {
        if (_character != CharacterId.X) return false;  // Zero 没有低血量待机帧
        try
        {
            var pdType = System.Type.GetType("PlayerData, Assembly-CSharp");
            if (pdType == null) return false;
            var instance = pdType.GetProperty("instance",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var pd = instance?.GetValue(null);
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

    /// <summary>
    // =====================================================================
    //  事件驱动招式（由 CombatManager 调用，对应 Code Red 的"发信号驱动动画"）
    //  渲染层不读任何输入；伤害与判定由 CombatManager/BusterProjectiles/MeleeCombat 负责。
    // =====================================================================

    /// <summary>由 CombatManager 每帧推送 X 是否蓄力及蓄力等级（用于光芒）。</summary>
    public void SetCharging(bool value, int level = 0)
    {
        // 【2026-12-04 二次纠错】蓄力从 false→true 的边沿锁一次蹲姿，期间即使松开
        // 下键也保留。上一版在 `!value` 时立刻清掉标志，但 CombatManager 的调用顺序是
        //   :366 SetCharging(false)  →  :381 FireChargedShot(level)
        // 所以 FireChargedShot 读到的永远是 false，蹲蓄力专属帧从未被选中。
        // 现在标志改由 FireChargedShot 消费后清零，松手那一刻仍保持 true。
        if (value && !_charging) _chargeStartedCrouched = IsCrouchIdleNow();
        // 不再在这里清：if (!value) _chargeStartedCrouched = false;
        _charging = value;
        _chargeLevel = level;
    }

    /// <summary>
    /// Zero 光剑命中敌人时的斩击火花（照源码 _on_Hitbox_damage_dealt）：
    /// 只在真正命中时生成，位置在剑击盒与目标之间的中点，不是挥剑就无条件放。
    /// </summary>
    public void SaberHitEffect(Vector2 hitPosition)
    {
        // 【2026-12-03 用户反馈】橙黄十字星火花太突兀，tuning 开关默认关闭。
        // 关掉时连 _fxOverridePos 都不设，避免影响其他特效的默认"身前"位置。
        if (TuningConfig.Values.zeroHitFxEnabled == 0) return;
        SpawnEffect("zero_saber_slash.png", 0.28f, 30f);
        // 覆盖 UpdateEffect 里的默认"身前"位置，改到源码指定的中点
        _fxOverridePos = hitPosition;
    }

    /// <summary>一次性特效位置覆盖（命中特效用；null=用默认身前位置）。</summary>
    private Vector2? _fxOverridePos;

    /// <summary>
    /// X 普通射击：按当前移动状态选专属射击帧（源码 Run_shoot/Jump_shoot/
    /// Falling_shoot/Dash_shoot/Idle_shoot），不再所有状态共用 idle_shoot。
    /// 这是用户反馈"移动/跳跃时攻击贴图不对"的根因修复。
    /// </summary>
    public void FireShot()
    {
        // 角色切换保险：Zero 的 Run_slash 帧率标志不能残留到 X 的射击路径。
        _isRunSlashFrames = false;
        _downSlashVisualActive = false;   // 【v74】射击不是下劈，清剑光标志
        // 【2026-12-02 行走/跳跃射击方向反·真正根因】_wallSlashFlipVisual 是攀墙斩
        // 专用的人偶视觉翻转标志，只在下一次近战招式(SetMeleeClip)时才重置。
        // 攀墙斩后直接射击：标志残留 true，射击帧期间 _comboFramesTimer>0，
        // 于是 renderFacingRight=!facingRight → 人物视觉朝右；而炮弹方向走
        // cs.facingRight（日志实证 facingRight=False=朝左，炮口/子弹都朝左），
        // 表现"人物朝右、子弹朝左"。射击路径必须清掉这个残留标志。
        _wallSlashFlipVisual = false;
        // 【2026-12-09 v17 贴墙射击抽搐根治】旧代码这里还清了 _wallContactGrace 和
        // _wallAnchorAnim；连点射击时每次开火都清 → 锚点每帧失效重算 → 每帧读变化的
        // col.bounds 边缘把人偶左右推 = 贴墙射击抽搐。朝向残留由 _wallSlashFlipVisual
        // 单独负责，锚点/宽限无需清；攀墙斩→射击的 visualFlip 变化会在 anchorExpired
        // 里自动触发一次重算。故只保留 flip 清零，不再动锚点。
        // 普通射击不是冲刺招式：清掉上次冲刺遗留的残影/尾焰对象是合理的
        // （注意：yellow 椭圆是 Zero spin 剑光，不在这里，属于正常攻击帧）。
        MegaDashController.Instance?.ClearTransientFx();
        // 与枪口坐标共用状态判定：动画帧和发射点不能来自两套逻辑。
        // 【v21 射击鬼畜根治】这里旧代码调 ChooseShootPose() 每帧重算，绕过了 v18 加的
        // _shootPoseLock（该锁只有 ShootPose() 会读）→ 连点时贴墙 vy 抖动/空中过顶点/
        // 下蹲微动都会让 shootAnim 变化 → shotInProgress=false → RestartPose 回 f0
        // = 用户反复反馈"攀墙/下落/下蹲射击鬼畜、帧偏移"。正解：与 PickAnimation/枪口
        // 一样走 ShootPose()（覆盖帧窗口内读锁），保证一发子弹周期内姿态不重算、不重装帧。
        string shootAnim = ShootPose();
        // 【v18/v29】墙/空/蹲分支在本次射击覆盖帧内锁死，防止贴墙 vy 抖动、
        // 空中过顶点或蹲起微抖让 PickAnimation 每帧换帧源重装（鬼畜根因）。
        // 蹲射纳入锁后，连发不再在 CrouchShoot↔Shoot 之间横跳。
        _shootPoseLock = IsWallShootPose(shootAnim)
                         || shootAnim == Anim.JumpShoot || shootAnim == Anim.FallShoot
                         || shootAnim == Anim.CrouchShoot
            ? shootAnim : null;

        // 【行走连点鬼畜修复】源码 _shooting_or_not_animation() 每物理帧只按当前
        // current_state 换 firing_anim（idle_shoot/Run_shoot/...），绝不主动把
        // frame 拉回 0。旧实现每次按攻击键都走 RestartPose() 把 _frameFloat 归零：
        // 行走连点时 Run_shoot 永远从第 0 帧起手姿势重播 → 实机"走一步鬼畜一次"。
        // 上一枪的射击覆盖帧还在播时，只刷新姿势窗口，帧号/帧源保持连续；
        // 状态变化（跑→跳/落）交给 PosePlayer 里的 shoot→shoot 变体切换 +1 接管。
        // 【2026-12-04 问题5】旧判定只看 timer，空中攻击若上一次站立射击的覆盖帧
        // 尚在（0.42s 窗口），shotInProgress=true 就跳过装帧 → 空中一直播站立攻击帧。
        // 增加「姿态与已装帧一致」条件：起跳/落地/换墙导致 shootAnim 变化时强制重装。
        // 【2026-12-04 五次纠错·对齐裸 X】上一版在这里用 Rigidbody vy 独立判空中态
        // 强制重装 JumpShoot/FallShoot，但那套补丁在甲 X 上始终没生效（用户实测
        // "空中攻击仍是站立帧"没变化）。根因不在状态机——裸 X 与甲 X 共用这段
        // FireShot 代码，裸 X 靠的是 shoot→shoot 变体切换 + 足够长的覆盖窗口
        // （6帧/12fps=0.5s）。上一版把甲 X shoot 改成单帧后窗口只剩 0.12s，
        // 变体切换来不及发生 → 才一直显示站立帧。
        // 正解：删掉这套 vy 补丁，完全回退到裸 X 的判定；窗口已随 shoot 恢复
        // 6 帧而变长，变体切换会自然把站立帧换成空中帧。
        bool shotInProgress = _comboFramesTimer > 0f && IsShootAnim(_comboAnim)
                              && _comboAnim == shootAnim;
        // 【2026-12-09 v10】蓄力释放保护窗口：刚放完蓄力（挥剑/炮）后的 0.42s 内，
        // 快速点射只发子弹（CombatManager 层照常发射），但绝不重装帧覆盖这次释放动作。
        // 影甲蓄力挥剑帧 Charge/ChargeWall/ChargeJump 不在 IsShootAnim 里，旧代码会把它
        // 当成"当前没有射击帧在播"→ 重装 shoot → 挥剑动作/月牙配套节奏被打断。
        bool chargeReleaseGuarded = _character == CharacterId.X
                                    && Time.unscaledTime < _chargeReleaseGuardUntil;
        // 【2026-12-02 攀墙射击修正】X6 源码有 Wallcling_shoot(3帧@24fps) /
        // Wallslide_shoot(1帧@5fps) 专属身体帧（手臂前伸开枪）。ShootPose() 攀墙时
        // 已返回这两个 anim，这里统一走装帧路径即可。旧代码把攀墙当"不换帧只放特效"，
        // 实机截图是悬空站立射击姿势，明显不对——用户截图实证。
        bool wallShot = IsWallShootPose(shootAnim);
        // 【v21 贴墙射击朝向诊断】用户反馈"攀墙攻击帧错+反向"。记录墙侧/facing/姿态，
        // 便于实机日志定位是人偶朝向反还是帧源(wallcling↔wallslide)选错。
        if (wallShot)
        {
            bool fr = HeroController.instance != null && HeroController.instance.cState != null
                      && HeroController.instance.cState.facingRight;
            _log?.LogInfo($"[WALLSHOTdiag] pose={shootAnim} facingR={fr} " +
                          $"shotR={ShotFacingRight(fr)} armor={TuningConfig.Values.xArmorVisual}");
        }
        if (!shotInProgress && !chargeReleaseGuarded)
        {
            // 【2026-12-04 用户实机反馈"不同状态下射击变回普通X"根因】
            // 这里原先直接 BakedSpriteSheet.Get() 绕过了 GetFramesForCurrent()，
            // 所以只要 X 穿了任何外观盔甲，跑/跳/攀墙射击都会掉回裸 X 帧。
            // 统一走 GetFramesForCurrent，保证射击变体与盔甲链路一致。
            var frames = GetFramesForCurrent(_character, shootAnim);
            if (frames != null && frames.Length > 0)
            {
                _comboFrames = frames;
                _comboAnim = shootAnim;   // 帧率跟随实际射击动画（Run_shoot=24 / Shoot=12 ...）
                // 覆盖时长 = 帧序列自然播完一次的时间，避免帧源切回时帧率突变
                _comboFramesTimer = Mathf.Max(0.12f, frames.Length / Anim.Fps(shootAnim));
            }
            RestartPose();
        }
        else if (chargeReleaseGuarded)
        {
            // 蓄力释放保护期内点射：不重装帧、不清帧号、不重播。
            // 子弹与炮口火花照常（CombatManager 层发射 + 下方 SpawnEffect），
            // 只是人偶继续播完这次蓄力挥剑/蓄力炮，不被普通 shoot 顶掉。
        }
        else if (wallShot)
        {
            // 攀墙连点：专属帧已在播，只刷新窗口不重播（避免爬墙时鬼畜）。
            _comboFramesTimer = Mathf.Max(0.12f, _comboFrames.Length / Anim.Fps(_comboAnim));
        }
        else
        {
            // 【2026-12-01 站定连射定格修复】
            // 站立 idle_shoot 源码 loop=False（x6_x.json 实锤），6 帧播完 clamp 末帧。
            // 上一轮为修行走连点鬼畜，连点时只刷新 timer 不重播帧号——这对
            // Run_shoot(14帧循环) 没问题，但站立 Shoot 是 once，帧号早已钉在末帧，
            // 每次连点只是把 timer 拉回 0.5s 而画面永远不变 → 实机"站定连射定格"。
            // 正解：站立(once)每次开火重播一次射击序列；行走/跳跃/冲刺(循环变体)
            // 保持帧号连续不重播。不清 _tickAccumulator，避免丢 tick 引入顿帧。
            if (_character == CharacterId.X && _comboAnim == Anim.Shoot)
            {
                // 【2026-12-05 第十七轮回退】上一版改成"只有末帧才重播"破坏了基础 X：
                // 基础 X 原版语义就是每枪从 idle_shoot 第 0 帧重播（0.12s 间隔只看前
                // 1~2 帧的上身后坐微动），改成连续推进后整段 6 帧都会播出来，观感错误。
                // 甲 X 的"腿固定、上身动"不改这里，而是把烘焙条带的后坐帧放到前 2 帧
                // （见 build_ult_strips_v4.py / build_falcon_strips_v2.py），这样每枪
                // 重播同样能在 0.12s 窗口里看到后坐。
                _frameFloat = 0f;
                _onceTimer = 0f;
            }
            int frameCount = _comboFrames != null && _comboFrames.Length > 0 ? _comboFrames.Length : 1;
            _comboFramesTimer = Mathf.Max(0.12f, frameCount / Anim.Fps(_comboAnim));
        }
        _attackPoseTimer = _comboFramesTimer;
        // 普通弹炮口 = 源码 muzzleflash.play("buster_1")。
        // 锁定发射瞬间的枪口像素偏移：行走时 vx 抖动不再让特效左右跳。
        SpawnEffect("x_buster_intro.png", 5f / 30f, 30f);   // 源码 buster_1 5帧@30fps（末帧 null）
        _fxLockedOffsetPx = SpawnPointPx(shootAnim);
        // 攀墙时子弹背墙飞（源码 BulletDire=-PlayerDirection），炮口火花镜像随子弹方向。
        _fxAgainstFacing = wallShot;
    }

    /// <summary>
    /// 每次攻击事件让"招式覆盖帧"从第 0 帧重播，但绝不碰底层移动相位。
    /// 旧代码把 _frameFloat 归零，行走时每射一枪移动动画都被打断重播 → 鬼畜。
    /// 现在覆盖帧走 _frameFloat；移动相位在 _savedMoveFrame 里独立保存。
    /// </summary>
    private void RestartPose()
    {
        _frameFloat = 0f;
        _tickAccumulator = 0f;
        _onceTimer = 0f;
        // 注意：不清 _savedMoveFrame —— 招式结束后要靠它恢复行走/待机的连续播放
    }

    /// <summary>X 蓄力炮：Lv1/Lv2。站立用 idle_charge_shot 专属帧，
    /// 跑/跳/落/冲刺沿用当前状态的普通射击帧（X6 源码无这些状态的专属蓄力释放帧）。</summary>
    public void FireChargedShot(int level)
    {
        // 同 FireShot：清掉攀墙斩残留的视觉翻转标志，避免蓄力炮人物朝右/子弹朝左。
        _wallSlashFlipVisual = false;
        _downSlashVisualActive = false;   // 【v74】蓄力炮不是下劈，清剑光标志
        // 【v17】同 FireShot：不再清锚点/宽限，避免贴墙蓄力斩连发时每帧重算锚点抽搐。
        MegaDashController.Instance?.ClearTransientFx();
        // 【2026-12-01 蓄力炮重置动作根因】
        // 旧代码无条件装 idle_charge_shot 站立 9 帧 + _comboAnim=Anim.Charge：
        //   ① 跑/跳/落/冲刺发射时强行切回站立姿势 0.42s（用户实机反馈）；
        //   ② Charge 不属于 IsShootAnim，PosePlayer 里的 shoot→shoot 状态变体切换
        //      不生效，期间起跳/落地也无法跟随。
        // X6 源码只有 idle_charge_shot / Crouch_charge_shot 两张专属释放帧，
        // 其余状态沿用 _shooting_or_not_animation() 选出的普通射击帧。
        // 这里与 FireShot 共用 ShootPose() 状态判定，保证帧源和枪口严格同源。
        string shootAnim = ChooseShootPose();
        // 【v18】墙/空分支在本次射击覆盖帧内锁死，防止贴墙 vy 抖动/空中过顶点
        // 让 PickAnimation 每帧换帧源重装（用户实测贴墙/空中射击鬼畜）。
        _shootPoseLock = IsWallShootPose(shootAnim)
                         || shootAnim == Anim.JumpShoot || shootAnim == Anim.FallShoot
            ? shootAnim : null;
        // 【2026-12-02】攀墙蓄力炮也用 X6 攀墙射击专属身体帧（与普通射击同源）。
        bool wallShot = IsWallShootPose(shootAnim);
        bool isIdleCharge = shootAnim == Anim.Shoot;
        // 【2026-12-04 问题7】蹲姿以「蓄力开始时」为准，不看松手瞬间：
        // 松攻击键时玩家往往已松开下键，重新 ShootPose() 会返回站立帧，
        // 导致蹲蓄力炮专属帧（普通X 9帧 / 甲X 6帧）永远放不出来。
        bool isCrouchCharge = shootAnim == Anim.CrouchShoot || _chargeStartedCrouched;
        // 【2026-12-09 X6 影甲】蓄力释放=挥剑（含月牙）：站立 Zero Saber / 跳跃 Jump Zero Saber
        // / 攀墙 Wall Zero Saber。原版影甲蓄力变円月輪（新月剑气），不是蓄力泡。
        bool shadowSaber = TuningConfig.Values.xArmorVisual == 2
                           && TuningConfig.Values.shadowChargeSaber != 0;
        {
            Sprite[] frames = null;
            string comboAnimOverride = null;
            if (shadowSaber && !isCrouchCharge)
            {
                // 攀墙 > 空中（Jump/Fall）> 站立，三姿态各取专属挥剑帧。
                string saberAnim = wallShot ? Anim.ChargeWall
                                 : (!isIdleCharge
                                    ? (shootAnim == Anim.JumpShoot || shootAnim == Anim.FallShoot
                                        ? Anim.ChargeJump : Anim.Charge)
                                    : Anim.Charge);
                frames = GetFramesForCurrent(CharacterId.X, saberAnim);
                if (frames != null && frames.Length > 0) comboAnimOverride = saberAnim;
            }
            if (frames == null || frames.Length == 0)
                frames = isCrouchCharge
                    ? GetFramesForCurrent(CharacterId.X, Anim.CrouchChargeShot)
                    : isIdleCharge
                        ? (IsXArmorVisualActive
                            ? GetFramesForCurrent(CharacterId.X, Anim.Charge)
                            : BakedSpriteSheet.GetXChargeShotFrames())
                        : GetFramesForCurrent(CharacterId.X, shootAnim);
            if (frames == null || frames.Length == 0)
                frames = GetFramesForCurrent(CharacterId.X, shootAnim);
            if (frames != null && frames.Length > 0)
            {
                _comboFrames = frames;
                // 站立保留 Charge(16fps 专属序列)；下蹲用 CrouchChargeShot；
                // 移动/攀墙态设成对应 shoot anim，使途中状态切换能由 shoot→shoot 变体逻辑接管。
                _comboAnim = comboAnimOverride != null ? comboAnimOverride
                           : isCrouchCharge ? Anim.CrouchChargeShot
                           : isIdleCharge ? Anim.Charge : shootAnim;
                // 【2026-12-04 问题7】蹲蓄力 6 帧 @10.7fps ≈ 0.56s，旧固定 0.42s
                // 会在第 5 帧就被切走；按帧序列自然时长给足窗口。
                _comboFramesTimer = wallShot && comboAnimOverride == null
                    ? Mathf.Max(0.12f, frames.Length / Anim.Fps(shootAnim))
                    : isCrouchCharge
                        ? Mathf.Max(0.42f, frames.Length / ArmorAdjustedFps(
                              Anim.CrouchChargeShot, frames.Length, Anim.Fps(Anim.CrouchChargeShot)))
                        : 0.42f;
            }
            RestartPose();
        }
        _attackPoseTimer = wallShot || isCrouchCharge
            ? Mathf.Max(0.12f, _comboFrames.Length / (isCrouchCharge
                ? ArmorAdjustedFps(Anim.CrouchChargeShot, _comboFrames.Length,
                                   Anim.Fps(Anim.CrouchChargeShot))
                : Anim.Fps(_comboAnim)))
            : 0.42f;
        // 【2026-12-01 根因纠错】源码 fire_shot() 的 muzzleflash：
        //   CHARGE_1(Lv1) → muzzle.play("buster_2") = Buster_2_intro.png 39x39 4帧@24fps（仅前层）
        //   CHARGE_2(Lv2) → muzzle.play("buster_3") + muzzle_back.play("buster_3")
        //                 = Buster_3_{front,back}_intro.png 68x75 5帧@22fps（前+后双层）
        //   CHARGE_3      → buster_4 120x82 6帧@20fps（有装甲时；本阶段未启用）
        // 旧实现把 x_buster_charge.png（Charge_4 蓄力光球）当炮口火花，
        // 与用户给的 X4 截图（炮口是环状火花+身后月牙）完全不符。
        // 【2026-12-09 v4】影甲蓄力=挥剑，不该有任何炮口火花（用户实测「不该有蓄力炮出现」）。
        // 月牙剑气已在挥剑身体帧里，下面 SpawnMoon() 的月轮外圈按用户要求保留。
        if (!shadowSaber)
        {
            if (level <= 1)
            {
                SpawnEffect("x_muzzle_l2.png", 4f / 24f, 24f);
                ClearBackEffect();
            }
            else
            {
                SpawnEffect("x_muzzle_l3_front.png", 5f / 22f, 22f);
                SpawnBackEffect("x_muzzle_l3_back.png", 5f / 22f, 22f);
            }
        }
        // 【2026-12-08 X6 影子甲】蓄力释放叠円月輪外圈（9 帧从细弯→满月），
        // 用户确认「月轮蓄力剑光外圈」用法。独立层，不影响炮口 front/back 火花。
        bool shadowCharged = TuningConfig.Values.xArmorVisual == 2
                          && TuningConfig.Values.shadowMoonEnabled != 0;
        // 【2026-12-09 v10 定案】用户确认：月牙只在满蓄力（Lv2，按住>=1s）时生成。
        // v9 曾误做成 level<=1（只有一段有月牙），实机就是"月牙不见了"。
        // Lv1 只播身体挥剑帧 + 剑光；Lv2 才叠月牙视觉 + 原地独立判定盒。
        if (shadowCharged && level >= 2)
            SpawnMoon();
        // 枪口偏移按实际发射状态取：Run=(29,-8)/Jump=(26,-11)/Dash=(36,6)，
        // 旧代码固定用 Idle=(22,-7)，移动态蓄力炮会从身体里冒出来。
        _fxLockedOffsetPx = SpawnPointPx(shootAnim);
        _fxAgainstFacing = wallShot;   // 攀墙蓄力炮同样背墙打
        // 【2026-12-04】蹲姿标志在这里消费完立刻清零（不能在 SetCharging(false) 清，
        // 否则本方法读到的永远是 false）。清零后不影响下一次蓄力边沿重新锁。
        _chargeStartedCrouched = false;
        _chargeResetPending = true;
        _chargeResetAt = Time.unscaledTime + 0.45f;
        // 【2026-12-09 v10】保护窗口：本次释放的挥剑/蓄力帧播完前，快速点射不覆盖帧源。
        // 用本次 _attackPoseTimer 的帧序列时长，确保 6 帧挥剑完整播完（约 0.375~0.42s）。
        _chargeReleaseGuardUntil = Time.unscaledTime + Mathf.Max(0.12f, _attackPoseTimer);
    }

    /// <summary>
    /// 【2026-12-02 攻击接冲刺】冲刺启动时取消仍在播的普通攻击覆盖帧。
    /// 旧实现里先点攻击（Saber_1 站定斩，_comboFramesTimer>0）再点冲刺，
    /// LateUpdate 的帧源选择 `frames=_comboFrames` 让站定斩帧优先于 dash 动画，
    /// 实机就是"人用站定斩的姿势做冲刺平移"。X6 源码冲刺会中断攻击姿势，
    /// 这里把覆盖帧清掉，PickAnimation 随即按 dash 状态机返回 Dash_start/Dash 帧。
    /// Dash_slash 是"冲刺中按攻击"（发生在 StartDash 之后），不会被这里误清。
    /// </summary>
    public void CancelAttackPoseForDash()
    {
        // 攀墙斩视觉翻转标志一并清掉，避免冲刺后朝向残留反向。
        _wallSlashFlipVisual = false;
        _downSlashVisualActive = false;   // 【v74】冲刺打断下劈，清剑光标志
        _shootPoseLock = null;
        _wallContactGrace = 0f;
        _wallAnchorAnim = null;
        // 【v203】冲刺打断 buster 覆盖时一并清 giga 覆盖标志，避免 _gigaPoseActive
        // 残留让 PickAnimation 在冲刺后误判墙家族或挡住新动作组。
        if (_genmuBusterPoseActive)
        {
            _genmuBusterPoseActive = false;
            _genmuBusterGroup = null;
            _gigaPoseActive = false;
        }
        if (_comboFramesTimer <= 0f && _attackPoseTimer <= 0f) return;
        _comboFramesTimer = 0f;
        _attackPoseTimer = 0f;
        _overlayTimer = 0f;
        _isRunSlashFrames = false;
        _comboFrames = null;
        if (_overlayObject != null) _overlayObject.SetActive(false);
    }

    /// <summary>
    /// 【2026-12-06 Zero 必杀】清掉上一段自研必杀（雷神掌 Anim.Special）残留的
    /// 身体覆盖帧/剑光/蓄力特效。Trigger Giga 时无条件调用，避免单按C时
    /// 旧素材与新的 Shin Messenkou 炮弹同屏出现。
    /// </summary>
    public void CancelSpecialPose()
    {
        // 【v19】升龙斩接必杀/圆舞时，状态机已让位，但帧覆盖号若残留会把新招式
        // 每帧钉回 Uppercut 姿势；和上面的 giga 覆盖一起清掉。
        UppercutFrameOverride = -1;
        _specialPoseTimer = 0f;
        _attackPoseTimer = 0f;
        _comboFramesTimer = 0f;
        _shootPoseLock = null;
        _overlayTimer = 0f;
        _fxTimer = 0f;
        _charging = false;
        _comboFrames = null;
        _overlayFrames = null;
        _gigaPoseActive = false;
        _gigaFlashOverlay = false;
        _gigaPoseHoldFrame = -1;
        _gigaPoseLoopStart = -1;
        _gigaPoseLoopCount = 0;
        _gigaPoseIntroFrames = 0;
        _genmuBusterPoseActive = false;
        _genmuBusterGroup = null;
        // 【2026-12-09 v12】蓄力释放保护窗口一并清：否则天星击前乱点的蓄力释放
        // 会把 _chargeReleaseGuardUntil 顶到未来，结束后点射被误判"受保护"而不重装帧。
        _chargeReleaseGuardUntil = 0f;
        ClearBackEffect();   // 炮口后层（x_muzzle_l3_back）同样属于一次性残留。
        if (_overlayObject != null) _overlayObject.SetActive(false);
        if (_fxObject != null) _fxObject.SetActive(false);
    }

    /// <summary>
    /// 【2026-12-09 v12】天星击触发/收尾时清空一切"乱点可能装载的瞬时表现"。
    /// 天星击身体帧走 PickAnimation→Anim.NovaStrike，不依赖 _comboFrames，
    /// 因此这里可以安全地把攻击覆盖帧/炮口火花/蓄力光球/剑光层/视觉翻转全部清掉。
    /// 根治用户反馈：天星击期间乱点其它动作，结束后特效在做某些动作时再次出现。
    /// </summary>
    public void ClearAllTransientFx()
    {
        CancelSpecialPose();
        CancelAttackPoseForDash();
        _moonTimer = 0f;                       // 影甲月牙层（终极甲用不到，防御性清零）
        if (_moonFxObject != null) _moonFxObject.SetActive(false);
        _fxOverridePos = null;
        _fxLockedOffsetPx = null;
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_fxBackObject != null) _fxBackObject.SetActive(false);
    }

    // ---- 【2026-12-06 Zero 必杀真动作】X5 Shin Messenkou body_01~11 ----
    private bool _gigaPoseActive;
    private bool _gigaFlashOverlay;   // flash_13/14 叠到身体第4/5帧
    // 【2026-12-06 猎鹰千兆】前3帧过渡后锁在第4帧；-1=不锁（Zero 必杀走原逻辑）。
    private int _gigaPoseHoldFrame = -1;
    // 【v18】千兆两帧循环（蓄力/释放）：loopStart 为组内首帧，loopCount=2。
    // 与 holdFrame 互斥：hold=钉住单帧，loop=两帧往复。
    private int _gigaPoseLoopStart = -1;
    private int _gigaPoseLoopCount;
    // 【v20】首帧过渡计数：前 introFrames 帧按正常序列播一次，之后才进 loop。
    // 猎鹰千兆蓄力 = f0 起手一次 → f1/f2 循环（空中 f4 → f5/f6）。
    private int _gigaPoseIntroFrames;
    // 【v203】当前覆盖帧是否为 Zero 手炮 buster：只有它需要在覆盖期内随状态切换动作组。
    private bool _genmuBusterPoseActive;
    private string _genmuBusterGroup;

    /// <summary>
    /// 用 X5 Shin Messenkou 的 body_01~11 覆盖人物身体帧（一次性播完停末帧）。
    /// flashFrames = flash_13/14，叠到身体第 4/5 帧（X5 原版逐帧对应）。
    /// 走既有 _comboFrames 覆盖机制，但用专用标志让归零时不走 Zero attack 切回
    /// （那是给 Saber 设计的，会在 giga 收尾时闪回 swing_1）。技能结束调 CancelGigaPose。
    /// </summary>
    public void StartGigaPose(Sprite[] bodyFrames, Sprite[] flashFrames, float fps, float duration)
    {
        CancelSpecialPose();
        if (bodyFrames == null || bodyFrames.Length == 0) return;
        _gigaPoseActive = true;
        _gigaPoseHoldFrame = -1;
        _gigaPoseLoopStart = -1;
        _gigaPoseLoopCount = 0;
        _gigaPoseIntroFrames = 0;
        GigaBodyFrameIndex = -1;
        _comboFrames = bodyFrames;
        _comboAnim = Anim.Attack;         // 只借 fps/once 口径，不触发 Anim.Special
        _gigaPoseFps = Mathf.Max(1f, fps);
        // 【2026-12-06 尾帧停留根治】旧代码把覆盖帧窗口撑满整个技能(1.28s)，
        // 而动作帧 11 帧 @24fps 只需 0.46s 播完，之后 once clamp 在末帧定格 0.82s
        // = 用户所见"放完不起身/尾帧停留太久"。正解：窗口 = 动作自然时长，
        // 播完立即 CancelGigaPose 恢复常规动画（damage/sfx 由技能控制器独立负责）。
        // duration>0 时按技能控制器给定的整套时长（猎鹰千兆=0.6s），否则按自然帧长。
        float poseTime = duration > 0f
            ? Mathf.Max(0.1f, duration)
            : Mathf.Max(0.1f, bodyFrames.Length / _gigaPoseFps);
        _comboFramesTimer = poseTime;
        _attackPoseTimer = poseTime;
        _gigaFlashOverlay = flashFrames != null && flashFrames.Length > 0;
        if (_gigaFlashOverlay)
        {
            _overlayFrames = flashFrames;
            _overlayTimer = poseTime;   // flash 按身体 idx 3/4 显示，窗口与动作同步
        }
        RestartPose();
        _log?.LogInfo($"[GIGA] pose started frames={bodyFrames.Length} fps={_gigaPoseFps:0.0} poseTime={poseTime:0.00} flash={_gigaFlashOverlay}");
    }

    /// <summary>
    /// 【v18】技能内部切换覆盖帧：不 CancelSpecialPose，避免蓄力→释放交界的空档帧。
    /// 只换帧源/帧率/计时器，其他技能状态（无敌、锁位置）继续由控制器掌管。
    /// </summary>
    public void SwitchGigaPoseFrames(Sprite[] frames, float fps, float duration, int holdFrame,
                                     int loopStart, int loopCount)
    {
        if (frames == null || frames.Length == 0) return;
        _gigaPoseActive = true;
        _gigaFlashOverlay = false;
        _comboFrames = frames;
        _comboAnim = Anim.Attack;
        _gigaPoseFps = Mathf.Max(1f, fps);
        _gigaPoseHoldFrame = holdFrame;
        _gigaPoseLoopStart = loopStart;
        _gigaPoseLoopCount = loopCount;
        _gigaPoseIntroFrames = 0;   // 释放段直接整组循环，无起手过渡帧
        _comboFramesTimer = Mathf.Max(0.05f, duration);
        _attackPoseTimer = _comboFramesTimer;
        _overlayTimer = 0f;
        _overlayFrames = null;
        RestartPose();
    }

    /// <summary>
    /// 【v18 X6 影甲円光輪·蓄力】拔剑动作锁空中斩首帧，直到控制器宣布释放。
    /// 用 downslash_body（无光剑素材）f0 停住；duration 给整套技能时长，避免中途清覆盖。
    /// </summary>
    public void StartShadowEnkourinChargePose(Sprite[] airFrames, Sprite[] groundFrames,
                                              float fps, float duration, bool air)
    {
        Sprite[] src = air ? airFrames : groundFrames;
        if (src == null || src.Length == 0) src = groundFrames;
        if (src == null || src.Length == 0) return;
        Sprite[] hold = { src[0] };
        StartGigaPose(hold, null, fps, duration);
        _gigaPoseHoldFrame = 0;
        _log?.LogInfo($"[SHADOW-ENKOURIN] charge pose (draw hold f0) dur={duration:0.00}");
    }

    /// <summary>
    /// 【v18 X6 影甲円光輪·释放】播无光剑下劈前 7 帧，到第 7 帧(f6)停住到技能结束。
    /// </summary>
    public void StartShadowEnkourinReleasePose(Sprite[] airFrames, Sprite[] groundFrames,
                                               float fps, float duration, bool air)
    {
        Sprite[] src = air ? airFrames : groundFrames;
        if (src == null || src.Length == 0) src = groundFrames;
        if (src == null || src.Length == 0) return;
        int count = Mathf.Min(7, src.Length);
        Sprite[] release = new Sprite[count];
        for (int i = 0; i < count; i++) release[i] = src[i];
        SwitchGigaPoseFrames(release, fps, duration, count - 1, -1, 0);
        _log?.LogInfo($"[SHADOW-ENKOURIN] release pose frames={count} hold={count - 1}");
    }

    /// <summary>
    /// 【v28 用户截图定案】猎鹰千兆 = band17 地面 c7-c11(f0-4) / 空中 c12-c16(f5-9) 各 5 帧。
    /// 姿势：1/2/3 举枪蓄力，4* 双臂张开释放，5 收手；* 是官方星号标记（释放起点）。
    /// 此函数保留为"一次性播完整组锁末帧"的备用口径，主链路用 Charge/Release 两段。
    /// </summary>
    public void StartFalconGigaPose(Sprite[] frames, float fps, float duration, bool air)
    {
        if (frames == null || frames.Length < 10) return;
        int start = air ? 5 : 0;
        Sprite[] subset = { frames[start], frames[start + 1], frames[start + 2],
                            frames[start + 3], frames[start + 4] };
        StartGigaPose(subset, null, fps, duration);
        _gigaPoseHoldFrame = 4;
        _log?.LogInfo($"[FALCON-GIGA] v28 pose air={air} frames=5 hold=4 dur={duration:0.00}");
    }

    /// <summary>
    /// 【v28 用户截图定案】蓄力：起步帧1播一次 → 帧2/3 两帧循环。
    /// 地面用 f0=c7(起手) → f1=c8/f2=c9 循环；空中用 f5=c12 → f6=c13/f7=c14 循环。
    /// 全程不重装帧源（_gigaPoseLoopCount>1 时累加器单调递增、取帧在 loop 分支映射），
    /// 避免窗口到期 RestartPose 从起手帧重播的鬼畜。
    /// </summary>
    public void StartFalconGigaChargePose(Sprite[] frames, float fps, float duration, bool air)
    {
        if (frames == null || frames.Length < 10) return;
        int s = air ? 5 : 0;
        Sprite[] subset = { frames[s], frames[s + 1], frames[s + 2] };
        StartGigaPose(subset, null, fps, duration);
        _gigaPoseIntroFrames = 1;   // 帧1 起手一次
        _gigaPoseLoopStart = 1;     // 帧2/3 蓄力循环
        _gigaPoseLoopCount = 2;
        _log?.LogInfo($"[FALCON-GIGA] v28 charge air={air} intro=f{s} loop=f{s + 1}/f{s + 2} dur={duration:0.00}");
    }

    /// <summary>
    /// 【v28 用户截图定案】释放：帧4/5 两帧循环到技能结束（官方星号在第4帧）。
    /// 地面 f3=c10(双臂张开)/f4=c11(收手)；空中 f8=c15/f9=c16。
    /// loopStart=0/loopCount=2 → SwitchGigaPoseFrames 内部 introFrames=0，整组两帧循环。
    /// </summary>
    public void SwitchFalconGigaReleasePose(Sprite[] frames, float fps, float duration, bool air)
    {
        if (frames == null || frames.Length < 10) return;
        int s = air ? 8 : 3;
        Sprite[] subset = { frames[s], frames[s + 1] };
        SwitchGigaPoseFrames(subset, fps, duration, -1, 0, 2);
        _log?.LogInfo($"[FALCON-GIGA] v28 release air={air} loop=f{s}/f{s + 1} dur={duration:0.00}");
    }

    /// <summary>
    /// 【2026-12-09 v8 X6 影甲円光輪】身体动作与猎鹰千兆同口径：一次性播完锁末帧，
    /// 整套时长由技能控制器给定；空中用 Special Attack 1（白甲），地面用 Special Attack 2（黑甲）。
    /// </summary>
    public void StartShadowEnkourinPose(Sprite[] airFrames, Sprite[] groundFrames,
                                        float fps, float duration, bool air)
    {
        Sprite[] frames = air ? airFrames : groundFrames;
        if (frames == null || frames.Length == 0) frames = groundFrames;
        if (frames == null || frames.Length == 0) return;
        StartGigaPose(frames, null, fps, duration);
        _gigaPoseHoldFrame = frames.Length - 1;   // 2 帧序列：末帧锁住直到技能结束
        _log?.LogInfo($"[SHADOW-ENKOURIN] pose started air={air} frames={frames.Length} hold={_gigaPoseHoldFrame}");
    }

    private float _gigaPoseFps = 24f;

    /// <summary>技能结束清理 giga 覆盖帧，恢复常规动画。</summary>
    public void CancelGigaPose()
    {
        if (!_gigaPoseActive) return;
        _gigaPoseActive = false;
        _gigaFlashOverlay = false;
        _gigaPoseHoldFrame = -1;
        _gigaPoseLoopStart = -1;
        _gigaPoseLoopCount = 0;
        _genmuBusterPoseActive = false;
        _genmuBusterGroup = null;
        GigaBodyFrameIndex = -1;
        _comboFramesTimer = 0f;
        _attackPoseTimer = 0f;
        _overlayTimer = 0f;
        _comboFrames = null;
        _overlayFrames = null;
        if (_overlayObject != null) _overlayObject.SetActive(false);
    }

    /// <summary>供 PickAnimation/帧率选择查询：giga 动作期间禁止切回 Saber swing。</summary>
    public bool GigaPoseActive => _gigaPoseActive;

    // ===== 【2026-12-21 幻梦零】MMIF 合成帧姿势（人物+绿剑光已合在一张图，无独立剑光层）=====
    // 复用 _gigaPoseActive 一次性覆盖帧机制：播完自然回到移动/待机，不乱闪 swing_1。
    // 这些帧是 128x128 合成帧（脚底 pivot 0.32），单帧自带剑光，overlay 传 null。

    /// <summary>
    /// 【2026-12-21】上加特效攻击「大光剑剑气」：播 21 帧人物+大光剑蓄力挥剑 pose。
    /// 大剑气由 ZeroGigaController 发独立投射物（与人物分离，飞行距离不受画布限制）。
    /// </summary>
    public void FireGenmuGigaPose()
    {
        var frames = BakedSpriteSheet.GetGenmuGigaPose();
        if (frames == null || frames.Length == 0) return;
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuBodyFps);
        StartGigaPose(frames, null, fps, 0f);
        _log?.LogInfo($"[GENMU] giga pose frames={frames.Length} fps={fps:0.0}");
    }

    /// <summary>幻梦零入场变形：播 13 帧人物蓄力帧（配大光剑由 CombatManager 另发剑气）。</summary>
    public void FireGenmuTransform()
    {
        var frames = BakedSpriteSheet.GetGenmuChar();
        if (frames == null || frames.Length == 0) return;
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuBodyFps);
        StartGigaPose(frames, null, fps, 0f);
        _log?.LogInfo($"[GENMU] transform pose frames={frames.Length} fps={fps:0.0}");
    }

    /// <summary>幻梦零三连斩：40 帧合成帧一次播完（普通攻击换招）。</summary>
    public void FireGenmuTripleSlash()
    {
        var frames = BakedSpriteSheet.GetGenmuTripleSlash();
        if (frames == null || frames.Length == 0) return;
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuBodyFps);
        StartGigaPose(frames, null, fps, 0f);
        _log?.LogInfo($"[GENMU] triple slash pose frames={frames.Length} fps={fps:0.0}");
    }

    /// <summary>幻梦零空圆斩：10 帧合成帧一次播完（空中圆形斩击）。</summary>
    public void FireGenmuEnkouzan()
    {
        var frames = BakedSpriteSheet.GetGenmuEnkouzan();
        if (frames == null || frames.Length == 0) return;
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuBodyFps);
        StartGigaPose(frames, null, fps, 0f);
        _log?.LogInfo($"[GENMU] enkouzan pose frames={frames.Length} fps={fps:0.0}");
    }

    /// <summary>
    /// 【v199 幻梦零 buster 独立动作模组】按当前姿态播 MMIF 338.png「ゼロ動作2」的 shoot 帧。
    /// 与光剑互不干扰：只借用 StartGigaPose 的一次性覆盖帧窗口，播完自然回到移动/待机，
    /// 不碰剑光层、不改任何近战判定。帧率用 genmuBodyFps(30) 对齐原版 frameCount300=10。
    /// </summary>
    public void FireGenmuBuster(string group)
    {
        if (string.IsNullOrEmpty(group)) group = "stand_buster";
        var frames = BakedSpriteSheet.GetGenmuBusterFrames(group);
        if (frames == null || frames.Length == 0)
        {
            _log?.LogWarning($"[GENMU-BUSTER] no frames for group={group}");
            return;
        }
        float fps = Mathf.Max(1f, TuningConfig.Values.genmuBodyFps);
        // 【v201】覆盖窗口至少撑满一次射击间隔（jump_loop 仅 2 帧=0.067s），
        // 一次性动画播完停在末帧伸炮姿势，按住连发期间不再频繁闪回普通动作。
        float hold = Mathf.Max(frames.Length / fps,
                               Mathf.Max(0.12f, TuningConfig.Values.genmuBusterInterval));
        StartGigaPose(frames, null, fps, hold);
        // 【v203】标记为 buster 覆盖：LateUpdate 每帧按当前状态重选动作组，
        // 且覆盖结束续上移动相位，杜绝状态切换时的上一动作帧残留。
        _genmuBusterPoseActive = true;
        _genmuBusterGroup = group;
        _log?.LogDebug($"[GENMU-BUSTER] pose group={group} frames={frames.Length} fps={fps:0.0} hold={hold:0.00}");
    }

    // 【v33】灵丝升腾覆盖帧：sprite 已由 SilkAscentController 旋转好，这里不碰人偶 transform。
    private Sprite _silkAscentSprite;
    private bool _silkAscentActive;
    // 【2026-12-22】到顶贴天花板标志：180° 旋转把脚底 pivot 移到帧顶，
    // 但 dollPos 仍锚在碰撞盒底 → 人物整体悬在天花板下方一个身位（用户说的"浮空"）。
    private bool _silkAscentCeiling;
    /// <summary>每帧喂入灵丝升腾覆盖帧（图像已含旋转）；ceiling=true 时把脚底锚点抬到碰撞盒顶面。</summary>
    public void SetSilkAscentOverride(Sprite sprite, bool active, bool ceiling = false)
    {
        _silkAscentSprite = sprite;
        _silkAscentActive = active;
        _silkAscentCeiling = active && ceiling;
    }

    // 【2026-12-21】飞针挂圈覆盖帧：Zipline Attach 挂索动作，挂住期间替换身体 sprite。
    private Sprite _ziplineSprite;
    private bool _ziplineActive;
    /// <summary>每帧喂入飞针挂圈的 Zipline 覆盖帧；active=false 时停止覆盖。</summary>
    public void SetZiplineOverride(Sprite sprite, bool active)
    {
        _ziplineSprite = sprite;
        _ziplineActive = active;
    }

    /// <summary>
    /// 【v31】当前 giga 覆盖帧的真实身体帧号（0-based）。Zero 必杀第 4 帧 = idx=3
    /// （flash_13 叠加帧）。ZeroGigaController 的 DefaultExecutionOrder=10002 晚于本
    /// 组件的 LateUpdate，因此可在同一帧读到准确帧号，震动不再靠时间估算。
    /// </summary>
    public int GigaBodyFrameIndex { get; private set; } = -1;

    /// <summary>
    /// Zero 挥剑：按状态选招式（源码 saber_manager.gd:68-102）。
    /// 地面 = 三段斩 Saber_1/2/3；空中 = Air_slash；冲刺 = Dash_slash。
    /// 三者各有专属身体帧与剑光叠加层，不能混用（用户反馈攻击动作错/移动攻击贴图错）。
    /// </summary>
    public void FireSaber(int step, string clipName)
    {
        // 【v74】非下劈招式装载：清掉下劈剑光标志，蹲斩/空斩不再误套下劈逐帧偏移。
        _downSlashVisualActive = false;
        // 【v19】升龙斩接任何新招式（尤其是 Aerial_Spin 圆舞）时，
        // 旧 UppercutFrameOverride 仍在的话会每帧把新招式的身体帧钉成升龙帧 = 卡顿。
        // 新招式一进来就解除覆盖并让状态机让位；Uppercut 自己由 CombatManager 随后 Trigger。
        if (clipName != "Uppercut")
        {
            UppercutFrameOverride = -1;
            ZeroUppercutController.Instance?.Cancel();
        }
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;
        bool megaDash = MegaDashController.Instance != null && MegaDashController.Instance.IsDashing;
        bool inAir = cs != null && !cs.onGround;

        // 招式分派完全以 CombatManager 传来的 clipName（源码 saber_manager.gd:68-102）
        // 为准；不再读宿主 cState.dashing/shadowDashing —— 宿主 HeroDash 已被短路，
        // 那些字段会被 PlayMaker 脏读写（上一轮"冲刺读得到但无效"的根因之一）。

        // 姿势/判定/时长全部以 X6 .tscn 的同一个 clipName 为准，不再各猜一套。
        bool isDashClip = clipName == "Dash_slash" || clipName == "Rolling_Slash";
        // 非冲刺斩清掉上次冲刺遗留的残影/尾焰对象是安全的（招式随后会按
        // clipName 重新装载自己的剑光层）。注意 spin/Aerial_Spin 的黄色月牙
        // 是 X6 图集内的正常剑光帧，不属于残留，不受此处影响。
        if (!isDashClip) MegaDashController.Instance?.ClearTransientFx();
        _fxTimer = 0f;
        _fxOverridePos = null;
        _fxLockedOffsetPx = null;
        _fxBackFrames = null;
        _dashSaberBehindFrames = 0;   // 每次新招式重置；仅 Dash_slash 分支下设 3
        _overlayUppercutShift = false;  // 每次新招式重置；仅 Uppercut 分支下设 true
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_fxBackObject != null) _fxBackObject.SetActive(false);
        // 【2026-12-05 X6 原版空中360°旋转斩】Aerial_Spin 有专属身体(spin.png c1..c8)
        // 与剑光(Saber_spin.png)素材、判定盒绕身体一圈（X6Data.Aerial_Spin）。此前它
        // 落进通用空中分支复用了 Air_slash 的身体+剑光，实机只是普通空斩、看不到旋转。
        // 单独提前接专用素材，剑光位置固定 (7,-7) 不位移。
        bool isSpinClip = clipName == "Aerial_Spin";
        bool isAirClip = clipName == "Air_slash" || clipName == "Aerial_Spin"
                      || clipName == "Air_slash_land" || clipName == "Down_Thrust_Loop";
        // 【X6 原版专属招式·2026-12-02 最终版】攀墙斩：
        // X6Data.generated.cs:394 铁证 Wall_slash 是合成帧（saberAnim=""、saberPosition 空），
        // 原版没有独立剑光层。前 7 帧贴墙 idle 混进攻击序列才是实机"鬼畜"根因；
        // 只用后 8 帧挥剑，单层渲染、剑光天然贴合手部，不再叠加分离 Parts 剑光层。
        // 【用户手绘行走斩】地面移动中攻击 = Run_slash（14 帧自带剑光），不叠加层。
        bool isWallSlash = clipName == "Wall_slash";
        bool isRunSlash = clipName == "Run_slash";
        // 【2026-12-03】地面下键 + 攻击 = X6 Crouch_Slash（专属身体 11 帧 + 剑光 9 帧）。
        // 旧实现落入 else 回退 Saber_1 站立斩，按住方向键时还会继续推进行走腿相位，
        // 实机就是"下蹲+走+攻"出现完全错误的贴图。
        bool isCrouchSlash = clipName == "Crouch_Slash";
        // 贴墙时宿主 facingRight 指向墙；攀墙斩合成帧素材朝右挥砍，须视觉翻转背离墙。
        // 该标志只影响人偶 localScale.x，攻击结束（_comboFramesTimer 归零）自动失效。
        _wallSlashFlipVisual = isWallSlash;
        _wallSlashAnchorValid = false;   // 每次新招式重算贴墙锚点
        _wallContactGrace = 0f;
        _wallAnchorAnim = null;
        float poseTime = MeleeCombat.ClipLength(clipName) * TuningConfig.Values.poseTimeMul;

        // 非行走斩一律清标志，避免上一次 Run_slash 的可调帧率污染 Saber/空中斩。
        _isRunSlashFrames = false;
        _runSlashStopBridged = false;   // 每次新招式重置停下衔接闸门

        Sprite[] bodyFrames;
        Sprite[] overlay;
        if (isWallSlash)
        {
            // X6 原版合成帧后 8 帧挥剑（8 帧自带剑光），单层渲染无 overlay。
            bodyFrames = BakedSpriteSheet.GetZeroWallSlashFrames();
            overlay = null;
            _overlayBasePx = Vector2.zero;
            _overlayAirShift = false;
        }
        else if (isCrouchSlash)
        {
            // x6_zero.json animations.Crouch_Slash: bodyFrames=[1..9,9,11]，
            // Saber_Content/AnimatedSprite:position=(19,-7)，visible 从 0.033s 起。
            bodyFrames = BakedSpriteSheet.GetZeroCrouchSlashFrames();
            overlay = BakedSpriteSheet.GetZeroCrouchSaberOverlay();
            _overlayBasePx = new Vector2(19f, -7f);
            _overlayAirShift = false;
        }
        else if (isRunSlash)
        {
            // 【相位表·单层】14(起始腿相位) x 8(挥剑进度) 预合成图，单层渲染不消失。
            // 记录点击瞬间的腿相位作为行号，挥剑从 t=0 顺序播；腿相位同步推进，
            // 结束时切回行走零跳变。既修"第一帧是末帧"，又不破坏腿连续性。
            bodyFrames = BakedSpriteSheet.GetZeroRunSlashPhaseGrid();
            _runSlashStartPhase = Mathf.Clamp(
                Mathf.FloorToInt(_savedMoveFrame), 0, BakedSpriteSheet.RunSlashPhaseCount - 1);
            overlay = null;   // 剑光已画进帧内，不叠加独立剑光层
            _overlayBasePx = Vector2.zero;
            _overlayAirShift = false;
            _isRunSlashFrames = true;
        }
        else if (isDashClip || (megaDash && !isAirClip && !inAir))
        {
            bodyFrames = BakedSpriteSheet.GetZeroDashSlashFrames();
            overlay = BakedSpriteSheet.GetZeroDashSaberOverlay();
            // EntityPlayer_Zero.tscn Dash_slash track10: AnimatedSprite:position=(19,-7)
            _overlayBasePx = new Vector2(19f, -7f);
            _overlayAirShift = false;
            // X5 剑光前 3 帧（极小点/起手月牙）在素材里应被身体挡住，
            // 从第 4 帧起才绕到身前形成完整挥砍弧线。
            // Rolling_Slash 走同一分支但素材不同，不套用此遮挡。
            if (clipName == "Dash_slash") _dashSaberBehindFrames = 3;
        }
        else if (clipName == "Air_slash_land")
        {
            // 源码三段斩收招：Air_slash_land 有专属身体帧（8 帧），
            // 不能借用 Air_slash 的 9 帧（否则第三段接完姿势突变）。
            bodyFrames = BakedSpriteSheet.GetFramesByFile(CharacterId.Zero,
                "zero/Attacks/spr_pla_Zero_air_slash_land.png");
            overlay = BakedSpriteSheet.GetZeroAirSaberOverlay();
            _overlayBasePx = new Vector2(9f, -8f);
            _overlayAirShift = false;
        }
        else if (isSpinClip)
        {
            // X6 原版 Aerial_Spin：身体 spin.png c1..c8（360°旋转），剑光 Saber_spin.png。
            // 剑光 track:position 固定 (7,-7)，不是 Air_slash 的位移，故 _overlayAirShift=false。
            // 【2026-12-21 用户要求】幻梦零状态空圆斩换 MMIF 新空圆斩合成帧（自带剑光→overlay=null）。
            // 空圆斩是纯空中招式(Aerial_Spin)，不受地面行走攻击混帧影响；判定/时序/免上键触发不变，
            // 仅帧源换成新素材。普通 Zero 保持 X6 原版。
            if (GenmuStateController.Active)
            {
                bodyFrames = BakedSpriteSheet.GetGenmuEnkouzan();
                overlay = null;
                _overlayBasePx = Vector2.zero;
                _overlayAirShift = false;
            }
            else
            {
                bodyFrames = BakedSpriteSheet.GetZeroSpinBodyFrames();
                overlay = BakedSpriteSheet.GetZeroSpinSaberOverlay();
                _overlayBasePx = new Vector2(7f, -7f);
                _overlayAirShift = false;
            }
        }
        else if (clipName == "Uppercut")
        {
            // 【2026-12-05 升龙斩取帧缺失根治】地面按下+攻击分派到 Uppercut，
            // 但此前取帧层没有专用分支 → 落到最末 else 用 Saber 三段斩素材，
            // 实机就是"地面打出三段斩第二斩"。X6 原版有完整升龙斩：
            // 身体 uppercut.png c0..c10（起手0-3/上升4-7/收招8-10），剑光 8 帧。
            // 剑光 track:position 起手 (0,2)→(15,-7)→(7,-6)，用专用标志逐段位移。
            // 【v114】属性特效层：0=原版绿色剑光 1=火焰 2=电柱（人物帧不变）。
            // 火/电特效来自 X5 Ryuenjin [X4] 行、镜像+140x130 center pivot，与剑光层同坐标系，
            // 复用同一套 overlay 逐帧位移（_overlayUppercutShift）。
            // 【v117】火焰 8 帧 / 电柱 8 帧（用户实测：电对齐直接用火的数据，故电图集也由
            // fx3 复制一份插到 fx4 后凑齐 8 帧）。对齐：delay=2 → fx0 对人物 c2，fx 索引 Clamp 到 len-1。
            // 逐帧 x/y/rot/behind 由 tuning.uppercutFx* 提供（火电共用同一套，工作台导出）。
            // 【v118 测试开关】uppercutElementFxCycle=1 时每次升龙在 火→电→绿剑光 间轮换，
            // 方便一次连放看三种效果；=0 时固定用 uppercutElementFx。轮换从火(=1)开始。
            int fxMode;
            if (TuningConfig.Values.uppercutElementFxCycle != 0)
            {
                fxMode = _uppercutCycleState;                 // 0=火 1=电 2=绿剑光
                _uppercutCycleState = (_uppercutCycleState + 1) % 3;
                // 映射内部计数(0/1/2)→fxMode(1/2/0)：第一次火、第二次电、第三次绿剑光。
                fxMode = fxMode == 0 ? 1 : (fxMode == 1 ? 2 : 0);
            }
            else
            {
                fxMode = TuningConfig.Values.uppercutElementFx;
            }
            // 【v124】身体帧 pivot 基准随 fxMode 走：
            //   火/电(fxMode!=0)=逐帧脚底 pivot(v123)，配工作台 tune，实机已验证对准；
            //   原版绿剑光(fxMode=0)=统一 pivot(原基准)，其源码 SHIFT 表无 tune 补偿，
            //   若套逐帧脚底版会让身体上移 9~10px、光剑显得下降 → 必须回统一 pivot 版。
            bodyFrames = fxMode == 0
                ? BakedSpriteSheet.GetZeroUppercutBodyFramesUnified()
                : BakedSpriteSheet.GetZeroUppercutBodyFrames();
            if (fxMode == 1)
                overlay = BakedSpriteSheet.GetZeroUppercutFireFx();
            else if (fxMode == 2)
                overlay = BakedSpriteSheet.GetZeroUppercutElectricFx();
            else
                overlay = BakedSpriteSheet.GetZeroUppercutSaberOverlay();
            _uppercutActiveFxMode = fxMode;   // 供逐帧 tune 应用处读取，保证与本次选帧一致
            _log?.LogInfo($"[UPPERCUT] v124 elementFx={fxMode} cycle={TuningConfig.Values.uppercutElementFxCycle} cycleState={_uppercutCycleState} overlayFrames={overlay?.Length ?? 0} loopStep={TuningConfig.Values.uppercutElementFxLoopStep:0.00} fxTune={TuningConfig.HasUppercutFxTune} elecTune={TuningConfig.Values.uppercutFxOffsetXElec?.Length ?? 0} bodyPivot={(fxMode == 0 ? "unified" : "perFoot")}");
            _overlayBasePx = new Vector2(0f, 2f);
            _overlayAirShift = false;
            _overlayUppercutShift = true;
        }
        else if (isAirClip || inAir)
        {
            bodyFrames = BakedSpriteSheet.GetZeroAirSlashFrames();
            overlay = BakedSpriteSheet.GetZeroAirSaberOverlay();
            // 【v95 源码对齐·跳跃攻击光剑没对准手根治】x6_zero.json animations.Air_slash：
            //   Saber_Content/AnimatedSprite:position times=[0,0.0333] values=[[19,-7],[8,-1]]
            //   Saber_Content/AnimatedSprite:visible times=[0,0.0333,0.3] values=[false,true,false]
            //   AnimatedSprite:frame times 从 0.0333 才起（身体帧从 0 起）。
            // 即 (19,-7) 只在 t=0、剑光还 invisible 时存在；剑光可见的每一帧 position 恒为 (8,-1)。
            // 旧实现把 _overlayBasePx 设 (19,-7) 且用 progress>0.15 切 (8,-1)，导致可见的前两帧
            // 停在 (19,-7)（偏右上 11px/6px）+ 剑光比身体早一帧 → 实机"剑光脱手、甩在身外"。
            // 修复：基准直接用 (8,-1)、关闭位移切换，配合下方 delay=1 与源码逐帧对齐。
            // 【v98】用户在工作台 airslash_saber_tune.json 逐帧调出的剑光对齐偏移：
            // 6 帧统一 fdx=+7(右)、fdy=-14(上)。工作台屏幕坐标 → 游戏 px：
            //   px.x += fdx（右为正）；px.y += fdy（游戏 px.y 向下为正，fdy=-14 即上移14）。
            // 即游戏基准 (8,-1)+(7,-14)=(15,-15)。用专用字段，不叠加全局 saberOffsetX/Y，
            // 避免污染三段斩/下劈/升龙斩/旋斩；仅作用于 Air_slash（含在 Air 分支的非旋斩）。
            _overlayBasePx = new Vector2(
                8f + TuningConfig.Values.airSlashSaberOffsetXPx,
                -1f + TuningConfig.Values.airSlashSaberOffsetYPx);
            _overlayAirShift = false;
        }
        else
        {
            // 【2026-12-21 回退】幻梦零 MMIF 三连斩素材替换已撤销：行走攻击（Run_slash 相位表
            // + 停下衔接 X6 Saber_2）会把 X6 效果帧混进 MMIF 合成帧，root cause 在分散出口、
            // 难根治。故普通三段斩恢复 X6 原版身体帧 + 独立剑光层，判定/时序/step 推进一律不动。
            bodyFrames = BakedSpriteSheet.GetSaberBodyFrames(step);
            overlay = BakedSpriteSheet.GetSaberComboOverlay(step);
            // Saber_1/2/3 track10: position=(9,-8)
            _overlayBasePx = new Vector2(9f, -8f);
            _overlayAirShift = false;
        }

        _attackPoseTimer = poseTime;
        // 【相位表】Run_slash 从挥剑 t=0 起播（_frameFloat=0），腿相位固定为 p0。
        // 不能走通用 RestartPose 之外的相位覆盖——相位表已经把 p0 编进帧索引。
        if (!_isRunSlashFrames)
            RestartPose();
        else
        {
            _frameFloat = 0f;
            _savedMoveFrame = _runSlashStartPhase;   // 腿从 p0 出发，与相位表行对齐
        }
        if (bodyFrames != null && bodyFrames.Length > 0)
        {
            _comboFrames = bodyFrames;
            _comboAnim = Anim.Attack;   // Zero 挥剑 30fps
            // 【2026-12-01 末帧停顿根治】X6 的 clip.length（如 Saber_3=0.5s）包含
            // 判定窗 + 收招等待，比身体帧自然播完时间（6 帧 @30fps=0.2s）长。
            // 旧代码把 _comboFramesTimer 设成 clip.length，帧号 clamp 在末帧后
            // 还要空等 0.3s → 实机"第三段末帧停顿"。
            // 正解：覆盖帧计时器 = 帧序列自然时长；判定窗由 MeleeCombat 独立按
            // clip.length 走，两者本就该解耦。
            // 【相位表】行走斩时长按挥剑帧数(8)算，不能用相位表总长(112)。
            _comboFramesTimer = isRunSlash
                ? BakedSpriteSheet.RunSlashSwingCount / Mathf.Max(1f, TuningConfig.Values.runSlashBodyFps)
                : bodyFrames.Length / Anim.Fps(Anim.Attack);
        }
        _overlayFrames = overlay;
        _overlayTimer = overlay != null && overlay.Length > 0
            ? (isCrouchSlash ? _comboFramesTimer : overlay.Length / Anim.Fps(Anim.Attack))
            : poseTime;
        // 姿势窗口必须与覆盖帧同步：否则覆盖帧放完、_currentAnim 仍是 Attack，
        // GetFramesForCurrent(Zero,"attack") 回退 swing_1 末帧 → 末帧卡住。
        _attackPoseTimer = _comboFramesTimer;
        _saberOverlayElapsed = 0f;
        // 【源码轨道】Saber_1 的剑光 frame 从 0.033s 才开始（比身体晚一帧），
        // 且 AnimatedSprite:visible 在 0.033s 才置 true；Saber_2/3 与身体同起点。
        // 只给 Saber_1 加这一帧延迟，避免破坏已验证过的空中斩 / 冲刺斩路径。
        // Crouch_Slash 与 Saber_1 一样 visible 从 0.033s 才开始，延迟一帧更贴源码。
        // 【升龙斩 Uppercut·2026-12-06 用户实证】x6_zero.json animations.Uppercut 铁证：
        //   ../Sprite:frame   times=[0,0.0333,0.1,0.1333] values=[0,1,2,3]
        //   Saber_Content/AnimatedSprite:frame times=[0.1,0.1333] values=[0,1]
        //   visible times=[0,0.1] values=[false,true]
        // 即身体 f2(t=0.1s) 才出剑光 f0，剑光比身体晚 2 帧；身体 f0/f1 无剑光。
        // 【v95】Air_slash 剑光帧从 t=0.033 起、身体帧从 t=0 起（源码 frame 轨道铁证），
        // 剑光需比身体落后 1 帧才对齐；旧实现 delay=0 让剑光早一帧、与手错位。
        // isSpinClip(Aerial_Spin)的剑光是固定(7,-7)旋转素材、帧轨道不同，不在本修正范围。
        bool airSlashAlign = clipName == "Air_slash" && !isSpinClip;
        _saberOverlayDelay = (clipName == "Saber_1" || isCrouchSlash || airSlashAlign) ? 1
                           : (clipName == "Uppercut" ? 2 : 0);
        // 【v116】火/电特效层沿用原版剑光 delay=2：特效 fx0 对人物第三帧 c2，
        // 无特效的是 c0/c1/c10 三帧。v115 误改为 delay=3 已撤销。
        // 剑光粒子（斩击火花）仍只在命中敌人时生成，见 SaberHitEffect()。
    }

    /// <summary>
    /// 【2026-12-03 下劈 Pogo】空中下+攻击的统一表现入口。
    /// - 身体帧：Zero 用 X5 空中攻击素材(spr_pla_Zero_down_slash.png，17帧)；
    ///   X/甲X 用各自现有攻击帧（GetFramesForCurrent 自动处理裸X/终极甲/PS1甲）。
    /// - 剑影层：三套角色通用（shared/down_slash_saber，6帧纯月牙），
    ///   玩家后续会替换这些 PNG，无需改代码。
    /// 走与 FireSaber 相同的 _comboFrames + _overlayFrames 覆盖帧机制。
    /// </summary>
    public void FireDownSlash(CharacterId character)
    {
        var hero = HeroController.instance;
        var cs = hero != null ? hero.cState : null;
        // 【v74】标记当前覆盖帧来自下劈，供剑光层精确套用逐帧 tune。
        _downSlashVisualActive = true;

        // 【v73】升龙斩后快速接下劈只剩最后两帧根治：
        // 升龙进行中 UppercutFrameOverride=8~10 仍生效，FireSaber 开头会清它，但
        // FireDownSlash 漏了同样清理 → 渲染时 (见 ~2505) 把下劈的身体帧号
        // Clamp(override,0,7) 钉成最后一帧，只看到下劈收招两帧。这里补齐互斥清理。
        UppercutFrameOverride = -1;
        ZeroUppercutController.Instance?.Cancel();
        _overlayUppercutShift = false;

        // 清掉上次招式残留的特效/剑光标志（与 FireSaber 开头一致）
        MegaDashController.Instance?.ClearTransientFx();
        _fxTimer = 0f;
        _fxOverridePos = null;
        _fxLockedOffsetPx = null;
        _fxBackFrames = null;
        _dashSaberBehindFrames = 0;
        if (_fxObject != null) _fxObject.SetActive(false);
        if (_fxBackObject != null) _fxBackObject.SetActive(false);
        _wallSlashFlipVisual = false;
        _wallContactGrace = 0f;
        _wallAnchorAnim = null;
        _isRunSlashFrames = false;
        _runSlashStopBridged = false;

        // 【2026-12-04 终极甲下劈接线】终甲用专属 9 帧身体 + 专属 9 帧剑影 + 独立 tune。
        // 终甲工作台（jump_saber_final.html）身体/剑光已朝右定稿（mirror=false），
        // 裸X/Zero 的 downSlashFrame* 是朝左调的（游戏代码取负），两套不能混用。
        bool isUltDownSlash = character == CharacterId.X
                              && TuningConfig.Values.xArmorVisual == 3
                              && TuningConfig.Values.ultimateArmorVisual != 0;
        _isUltDownSlash = isUltDownSlash;
        // 【2026-12-07 猎鹰甲下劈】猎鹰甲走专属 8 帧合成身体 + 独立 falconDownSlash* 剑光调参。
        // xArmorVisual: 0=裸X / 1=猎鹰 / 2=影子 / 3=终极，互斥。
        bool isFalconDownSlash = character == CharacterId.X
                                 && TuningConfig.Values.xArmorVisual == 1
                                 && !isUltDownSlash;
        _isFalconDownSlash = isFalconDownSlash;
        // 【2026-12-09 影甲下劈】影甲走 ARMOR ONLY 区 Jump Zero Saber 纯人物 8 帧。
        // xArmorVisual: 0=裸X / 1=猎鹰 / 2=影子 / 3=终极，互斥。
        bool isShadowDownSlash = character == CharacterId.X
                                 && TuningConfig.Values.xArmorVisual == 2
                                 && !isUltDownSlash && !isFalconDownSlash;
        _isShadowDownSlash = isShadowDownSlash;

        Sprite[] bodyFrames;
        if (character == CharacterId.Zero)
        {
            bodyFrames = BakedSpriteSheet.GetZeroDownSlashFrames();
        }
        else if (isFalconDownSlash)
        {
            // 猎鹰甲专属：裸X b16 ⊕ Falcon b09 R2 盔甲层，8 帧 [0,1,2,3,4,5,5,6]，朝左未镜像。
            bodyFrames = BakedSpriteSheet.GetFalconDownSlashFrames();
            if (bodyFrames == null || bodyFrames.Length == 0)
            {
                bodyFrames = BakedSpriteSheet.GetXDownSlashFrames();
                _isFalconDownSlash = false;
            }
        }
        else if (isShadowDownSlash)
        {
            // 影甲专属：ARMOR ONLY 区 Jump Zero Saber 纯人物 8 帧（无剑光本体）。
            bodyFrames = BakedSpriteSheet.GetShadowDownSlashFrames();
            if (bodyFrames == null || bodyFrames.Length == 0)
            {
                bodyFrames = BakedSpriteSheet.GetXDownSlashFrames();
                _isShadowDownSlash = false;
            }
        }
        else if (isUltDownSlash)
        {
            // 终甲专属：裸X⊕X4 R3 b09 盔甲层合成，Jump Zero Saber 9 帧，已镜像朝右。
            bodyFrames = BakedSpriteSheet.GetUltimateDownSlashFrames();
            if (bodyFrames == null || bodyFrames.Length == 0)
            {
                // 资源缺失时回退裸X下劈（不应发生，但保证人偶不消失）
                bodyFrames = BakedSpriteSheet.GetXDownSlashFrames();
                _isUltDownSlash = false;
            }
        }
        else
        {
            // 裸X / 影子甲：X6 Shadow Armor Jump Zero Saber 8 帧（已翻转朝右）。
            // 猎鹰甲已在上面走专属合成帧，不再借用裸X身体。
            bodyFrames = BakedSpriteSheet.GetXDownSlashFrames();
            if (bodyFrames == null || bodyFrames.Length == 0)
                bodyFrames = GetFramesForCurrent(CharacterId.X, Anim.Attack);
        }

        // 剑影层：终甲专属 9 帧；其余角色共用 8 帧。
        if (_isUltDownSlash)
        {
            _overlayFrames = BakedSpriteSheet.GetUltimateDownSlashSaberFrames();
            if (_overlayFrames == null || _overlayFrames.Length == 0)
            {
                _overlayFrames = BakedSpriteSheet.GetDownSlashSaberFrames();
                _isUltDownSlash = false;
            }
        }
        else if (isFalconDownSlash)
        {
            // 【2026-12-07 第三轮纠错】猎鹰甲专用剑光，保持通用 down_slash_saber 原方向。
            // 身体已镜像成朝右，剑光若再镜像就会反向；位置取负已足以匹配工作台的镜像预览。
            _overlayFrames = BakedSpriteSheet.GetFalconDownSlashSaberFrames();
            if (_overlayFrames == null || _overlayFrames.Length == 0)
                _overlayFrames = BakedSpriteSheet.GetDownSlashSaberFrames();
        }
        else
        {
            _overlayFrames = BakedSpriteSheet.GetDownSlashSaberFrames();
        }
        // 下劈剑影在角色正下方偏前：Godot 坐标 (18,-4) 附近（X5 俯冲挥剑的手部位置）
        // 终甲的逐帧位置由 ultDownSlashSaberX/Y 覆盖，此基准仅作回退。
        _overlayBasePx = new Vector2(18f, -4f);
        _overlayAirShift = false;
        float fps = Mathf.Max(1f, _isUltDownSlash
            ? TuningConfig.Values.ultDownSlashSaberFps
            : (_isFalconDownSlash
                ? TuningConfig.Values.falconDownSlashSaberFps
                : TuningConfig.Values.downSlashSaberFps));
        float bodyTime = bodyFrames != null && bodyFrames.Length > 0
            ? bodyFrames.Length / Anim.Fps(Anim.Attack) : 0.30f;
        float saberTime = _overlayFrames != null && _overlayFrames.Length > 0
            ? _overlayFrames.Length / fps : bodyTime;
        float window = Mathf.Max(bodyTime, saberTime, TuningConfig.Values.downSlashWindow);

        if (bodyFrames != null && bodyFrames.Length > 0)
        {
            _comboFrames = bodyFrames;
            _comboAnim = Anim.Attack;
            _comboFramesTimer = window;
        }
        _attackPoseTimer = window;
        _overlayTimer = window;
        _saberOverlayElapsed = 0f;
        _saberOverlayDelay = 0;
        RestartPose();
        _log?.LogInfo($"[POGOdiag] FireDownSlash char={character} ult={_isUltDownSlash} falcon={_isFalconDownSlash} shadow={_isShadowDownSlash} body={(_comboFrames != null ? _comboFrames.Length : 0)}f " +
                      $"saber={(_overlayFrames != null ? _overlayFrames.Length : 0)}f window={window:0.000}");
    }

    /// <summary>Zero Z 炮（蓄力手炮）：波升剑身体帧 + 剑光层 + 蓄力特效。</summary>
    public void FireZBuster()
    {
        _downSlashVisualActive = false;   // 【v74】Z炮不是下劈，清剑光标志
        RestartPose();
        var frames = BakedSpriteSheet.GetFramesByFile(CharacterId.Zero,
            "zero/Attacks/spr_pla_Zero_hadengeki.png");
        if (frames != null && frames.Length > 0)
        {
            _comboFrames = frames;
            _comboAnim = Anim.Shoot;
            _comboFramesTimer = 0.4f;
        }
        _overlayFrames = BakedSpriteSheet.GetSaberOverlay(CharacterId.Zero, "hadengeki");
        // EntityPlayer_Zero.tscn Hadengeki: Saber_Content/AnimatedSprite:position=(5,-8)
        _overlayBasePx = new Vector2(5f, -8f);
        _overlayAirShift = false;
        _overlayTimer = 0.4f;
        _saberOverlayDelay = 0;
        _saberOverlayElapsed = 0f;
        SpawnEffect("zero_buster_charge.png", 0.32f, 20f);
    }

    /// <summary>特殊攻击：Zero 雷神掌大扇形 或 X 特武占位。</summary>
    public void FireSpecial()
    {
        _downSlashVisualActive = false;   // 【v74】特殊攻击不是下劈，清剑光标志
        _specialPoseTimer = 0.45f;
        RestartPose();
        if (_character == CharacterId.X)
        {
            // 【2026-12-09 X6 影甲】C 键必杀 = 円光輪（Enkourin，双新月绕身）：
            // 身体动作用 PS1 Special Attack 1（空中）/ 2（站立）+ 月轮外圈特效。
            // 原版影甲不能使用特殊武器，故 C 键专属给円光輪。
            bool shadowEnkourin = TuningConfig.Values.xArmorVisual == 2
                                  && TuningConfig.Values.shadowEnkourin != 0;
            if (shadowEnkourin)
            {
                var hero = HeroController.instance;
                bool onGround = hero == null || hero.cState == null || hero.cState.onGround;
                string enkAnim = onGround ? Anim.SpecialAttack2 : Anim.SpecialAttack1;
                var enkBodyFrames = GetFramesForCurrent(CharacterId.X, enkAnim);
                if (enkBodyFrames != null && enkBodyFrames.Length > 0)
                {
                    _comboFrames = enkBodyFrames;
                    _comboAnim = enkAnim;
                    _comboFramesTimer = Mathf.Max(0.30f, enkBodyFrames.Length / Anim.Fps(enkAnim));
                    _attackPoseTimer = _comboFramesTimer;
                }
                if (TuningConfig.Values.shadowMoonEnabled != 0)
                    SpawnMoon();
                return;
            }
            SpawnEffect("x_fire_wave.png", 0.28f, 18f);
            return;
        }
        var bodyFrames = BakedSpriteSheet.Get(CharacterId.Zero, Anim.Special);
        if (bodyFrames != null && bodyFrames.Length > 0)
        {
            _comboFrames = bodyFrames;
            _comboAnim = Anim.Special;
            _comboFramesTimer = 0.45f;
        }
        _overlayFrames = BakedSpriteSheet.GetSaberOverlay(CharacterId.Zero, "raijinshou");
        // EntityPlayer_Zero.tscn Raijinshou track: (0,2)→(15,-7)→(7,-6)
        _overlayBasePx = new Vector2(15f, -7f);
        _overlayAirShift = false;
        _overlayTimer = 0.45f;
        _saberOverlayDelay = 0;
        _saberOverlayElapsed = 0f;
        SpawnEffect("zero_buster_charge.png", 0.32f, 20f);
    }


    // 冲刺三段动画名由 MegaDashController 推送；这里只保留最近一次用于回退。
    private string _dashPhase = Anim.DashStart;

    // 三段斩临时帧覆盖（按下沿时装载，持续一小段时间）
    private Sprite[] _comboFrames;
    private float _comboFramesTimer;
    // 覆盖帧对应的动画名——帧率/一次性判定必须跟随它，而非 _currentAnim（否则行走攻击鬼畜）
    private string _comboAnim = Anim.Shoot;

    // 空中阶段计时器：源码 Zero 的 Jump/Fall 播完转 Jump_Loop/Fall_Loop 并保持
    private float _airPhaseTimer;

    // 剑光叠加层帧（与身体帧按归一化进度同步播放）
    private Sprite[] _overlayFrames;
    private float _overlayTimer;
    // EntityPlayer_Zero.tscn 各攻击动画 track10 的 Saber_Content 位置（34x46 坐标）：
    // Saber_1/2/3=(9,-8)、Dash_slash=(19,-7)、Air_slash=(19,-7)→(8,-1)。
    private Vector2 _overlayBasePx = new Vector2(9f, -8f);
    private bool _overlayAirShift;
    // 【升龙斩 Uppercut】剑光起手位置按源码逐段位移 (0,2)→(15,-7)→(7,-6)。
    private bool _overlayUppercutShift;
    // 【v118 测试】升龙属性轮换：0=火 / 1=电 / 2=绿剑光，每次 FireSaber("Uppercut") 前进一格。
    private int _uppercutCycleState = 0;
    // 本次升龙实际生效的 fxMode（0/1/2），供逐帧 tune 应用处读取；-1=非升龙。
    private int _uppercutActiveFxMode = -1;
    // 【v119】当前升龙属性特效模式（0=绿剑光/1火/2电），只读给升龙状态机判断是否独立推进帧。
    public int ActiveUppercutFxMode => _overlayUppercutShift ? _uppercutActiveFxMode : 0;
    // 【v119】升龙状态机给的特效帧覆盖（-1=不用，走原 body-2 映射）。
    private int _uppercutFxFrameOverride = -1;
    public void SetUppercutFxFrame(int frame) { _uppercutFxFrameOverride = frame; }
    // 【2026-12-06 升龙斩位移】ZeroUppercutController 按四段状态机强制指定身体帧号；
    // -1=不接管（普通攻击帧自然推进）。与 FireSaber 的 11 帧覆盖同源，不换素材。
    public int UppercutFrameOverride = -1;

    /// <summary>升龙斩状态机每帧调用：指定身体帧并撑住覆盖帧计时器，
    /// 防止 11 帧自然播完(0.3667s)后提前切回移动帧（状态机实际约 0.6s）。</summary>
    public void HoldUppercutVisual(int frame)
    {
        UppercutFrameOverride = frame;
        if (_comboFramesTimer < 0.05f) _comboFramesTimer = 0.05f;
        if (_attackPoseTimer < 0.05f) _attackPoseTimer = 0.05f;
        if (_overlayTimer < 0.05f) _overlayTimer = 0.05f;
    }

    /// <summary>升龙斩结束：清覆盖帧与计时器，交还正常移动/下落帧。</summary>
    public void ReleaseUppercutVisual()
    {
        UppercutFrameOverride = -1;
        _uppercutFxFrameOverride = -1;    // 【v119】清特效帧覆盖，避免残留影响下一招
        _downSlashVisualActive = false;   // 【v74】升龙收招，清下劈剑光标志
        _comboFramesTimer = 0f;
        _attackPoseTimer = 0f;
        _overlayTimer = 0f;
        if (_overlayObject != null) _overlayObject.SetActive(false);
    }
    // 【2026-12-04 终极甲下劈】当前下劈是否为终甲专属（9帧身体+9帧剑影+独立坐标，不取负）。
    private bool _isUltDownSlash;
    private bool _isFalconDownSlash;
    private bool _isShadowDownSlash;
    // 【v74·剑影漂移根治】当前装载的覆盖帧是否真的来自 FireDownSlash。
    // 旧判定 isDownSlashNow = NativeDownSlashBridge.Active（持续 0.6s）或 DownSlashController.IsActive，
    // 但下劈视觉窗口只有 0.35s：落地后立刻接蹲斩(Crouch_Slash)时 0.6s 未到，
    // 蹲斩剑光被误判成"仍在下劈"→套用 downSlashFrame* 逐帧偏移 → 剑影漂移。
    // 改用本标志：只在 FireDownSlash 装载帧期间为 true，任何其它招式装载时清零。
    private bool _downSlashVisualActive;
    // 【X6 源码 1:1·第8次纠错】剑光层 frame 轨道并不总是与身体同步：
    //   Saber_1    body [0..6] @ 0.000~0.200s，saber [0..6] @ 0.033~0.233s（晚 1 帧）
    //   Air_slash  body [0..6..] @ 0.000~，saber [0..5] @ 0.033~0.200s（晚 1 帧）
    //   Saber_2/3  body 与 saber 同起点，无延迟
    // 且 AnimatedSprite:visible 在 0.033s 才置 true。
    // 旧实现用 bodyFrameIndex/(count-1) 直接映射到剑光帧，等于让剑光超前 1 帧，
    // 挥剑中段弧线就与手部脱开 —— 实机"Zero 地面攻击贴图偏移"。
    private int _saberOverlayDelay;
    private float _saberOverlayElapsed;
    // 【冲刺斩·2026-12-02】前 N 帧剑光画在身体下层（被身体挡住）。
    // 素材工作台 tune 文件 frameBehind=[T,T,T,F,F,F,F,F] → N=3。
    // 只作用于 Dash_slash，其它招式恒 0（剑光始终在身前，行为不变）。
    // UpdateSaberOverlay 里按 idx<N 切 sortingOrder，帧号与身体序列同源。
    private int _dashSaberBehindFrames;
    // 【2026-12-02 攀墙斩方向】贴墙时宿主的 facingRight 指向墙（X6 源码铁证：
    // bullet.BulletDire = Player.PlayerDirection * -1；ShotFacingRight 攀墙也取反）。
    // 攀墙斩合成帧素材是"朝右挥砍"，必须视觉翻转成背离墙，否则面朝墙砍、左右反了。
    // 只在攀墙斩覆盖帧显示期间生效，攻击结束自动失效。
    private bool _wallSlashFlipVisual;
    // 【贴墙锚点·通用】X6 原版角色节点固定贴墙，帧内位移纯属动画表现。
    // 若每帧用 VisibleXRange 取当前帧可见边缘重算对齐，多帧循环动画会因帧间
    // 边缘差异抖动（实测 Zero WallSlide 右缘 71→72→73、WallCling 70→76→79；
    // X WallSlide 是单帧故不抖）。故贴墙首帧算一次锚点，贴墙期间锁定；
    // 只在【离墙 / 换墙侧 / 视觉翻转状态变化】时重算。锚值存相对墙面偏移，
    // 墙移动时 dollPos = wallX + anchor 自动跟随。
    private bool _wallSlashAnchorValid;
    private float _wallSlashAnchorX;
    private bool _wallAnchorFacingRight;   // 锚点建立时的墙侧
    private bool _wallAnchorFlip;          // 锚点建立时的视觉翻转状态
    // 【2026-12-03 贴墙微抖根治】旧实现只在换墙侧/翻转时重算锚点，
    // WallCling↔WallSlide 换帧组后可见边缘不同却仍用旧锚点 → 身体入墙/离墙几像素。
    // 换动画名时重算；同时给接触丢失留 0.12s 宽限，避免 GetContacts 瞬时抖动
    // 导致锚点反复失效重算。
    private string _wallAnchorAnim;
    private float _wallContactGrace;
    // 【2026-12-06 WALLdiag】攀墙闪烁/换墙进墙诊断：只在锚点重算瞬间打，节流避免刷屏
    private float _wallDiagNextLog;

    /// <summary>
    /// 剑光叠加层：按身体帧的播放进度（0~1）映射到剑光帧，
    /// 因为身体 swing 有 12 帧、剑光 swing 只有 8 帧，帧号不能直接对应。
    /// 剑光层挂在本体 GameObject 下，自动继承翻转和缩放。
    /// </summary>
    private void UpdateSaberOverlay(int bodyFrameIndex, int bodyFrameCount, bool invuln)
    {
        if (_overlayRenderer == null || _overlayObject == null) return;

        // 【2026-12-06 Zero 必杀真特效】X5 Shin Messenkou flash_13/14 直接叠到身体动作
        // 第 4 / 5 帧（0-based idx=3/4）：从 X5 原版逐帧看，这两帧人物身上爆发蓝色能量。
        // 走独立分支，绝不套用 Saber 的 offset/旋转（那是挥剑轨迹专属）。
        if (_gigaFlashOverlay)
        {
            if (_overlayTimer > 0f && bodyFrameIndex == 3 && _overlayFrames.Length > 0)
            {
                _log?.LogDebug($"[GIGAflash] idx=3 flash0 timer={_overlayTimer:0.00}");
                _overlayRenderer.sprite = _overlayFrames[0];
                _overlayRenderer.sortingLayerID = _renderer.sortingLayerID;
                _overlayRenderer.sortingOrder = _renderer.sortingOrder + 1;
                _overlayRenderer.color = Color.white;
                _overlayObject.transform.localScale = Vector3.one;
                _overlayObject.transform.localRotation = Quaternion.identity;
                // flash 是全身爆发，pivot 居中，叠在人偶质心附近（脚底原点上抬半个身高）。
                float h = _overlayFrames[0].rect.height / BakedSpriteSheet.PixelsPerUnit;
                _overlayObject.transform.localPosition = new Vector3(0f, h * 0.5f, -0.001f);
                _overlayObject.SetActive(true);
            }
            else if (_overlayTimer > 0f && bodyFrameIndex == 4 && _overlayFrames.Length > 1)
            {
                _overlayRenderer.sprite = _overlayFrames[1];
                _overlayRenderer.sortingLayerID = _renderer.sortingLayerID;
                _overlayRenderer.sortingOrder = _renderer.sortingOrder + 1;
                _overlayRenderer.color = Color.white;
                _overlayObject.transform.localScale = Vector3.one;
                _overlayObject.transform.localRotation = Quaternion.identity;
                float h = _overlayFrames[1].rect.height / BakedSpriteSheet.PixelsPerUnit;
                _overlayObject.transform.localPosition = new Vector3(0f, h * 0.5f, -0.001f);
                _overlayObject.SetActive(true);
            }
            else
            {
                _overlayObject.SetActive(false);
            }
            return;
        }

        // 【2026-11-30 源码铁证纠错·恢复剑光层】
        // EntityPlayer_Zero.tscn 的 Saber_1/2/3 动画轨道明确设置：
        //   Saber_Content/AnimatedSprite:visible  times=[0,0.033] values=[false,true]
        //   Saber_Content/AnimatedSprite:animation values=["3_hit"]
        // 即攻击开始 0.033s 后剑光层可见并与身体帧同步播放。
        // 上一轮我"grep .gd 找不到 visible=true 就判定剑光层从不显示"是错的——
        // visible 是 AnimationPlayer 轨道设置的，不写 .gd。禁用它直接导致光剑消失。
        if (_overlayTimer > 0f && _overlayFrames != null && _overlayFrames.Length > 0)
        {
            _overlayTimer -= Time.deltaTime;
            _saberOverlayElapsed += Time.deltaTime;
            // 【源码 1:1】Saber_1 剑光层 visible: [0]=false → [0.033]=true，
            // 开窗之前不显示；frame 轨道整体也比身体晚 1 帧。
            // 【2026-12-06 升龙斩】Uppercut 原版 visible 到 t=0.1s(身体 f2) 才 true，
            // 需要藏前 2 帧；旧写法固定 0.0333f 只能藏 1 帧，改为按身体帧号判断，
            // Saber_1/Crouch_Slash(delay=1) 行为等价不变。
            // 【v119】火/电独立帧推进：由状态机给帧号，跳过身体帧的 delay 隐藏/f10 隐藏。
            bool fxOverride = _overlayUppercutShift && _uppercutActiveFxMode != 0
                              && _uppercutFxFrameOverride >= 0;
            if (!fxOverride && _saberOverlayDelay > 0 && bodyFrameIndex < _saberOverlayDelay)
            {
                _overlayObject.SetActive(false);
                return;
            }
            // 【2026-12-06 用户实证·f10 收招无剑光】x6_zero.json animations.Uppercut_End：
            //   ../Sprite:frame      times=[0,0.0417,0.0833] values=[8,9,10]
            //   Saber_Content:frame  times=[0,0.0417,0.1]    values=[6,7,7]
            //   Saber_Content:visible times=[0,0.0833]       values=[true,false]
            // 即身体 f8/f9 对应剑光 f6/f7，f10(t=0.0833) 剑光层已隐藏。
            // 旧 idx=Clamp(bodyFrameIndex-2,0,7) 会把 f10 截到 f7，多播一帧残留剑光。
            if (!fxOverride && _overlayUppercutShift && bodyFrameIndex >= 10)
            {
                _overlayObject.SetActive(false);
                return;
            }
            // 【第9次纠错】身体帧与剑光帧现在都按源码 SpriteFrames region 精确切，
            // 两套帧序列逐帧一一对应（Saber_1/2/3 的 body/saber frame track 同索引），
            // 因此直接用身体帧号索引剑光帧。旧实现按归一化比例重采样，在 Saber_3
            // （身体 6 帧 / 剑光 7 帧）会把轨迹拉伸、中段与手部脱开。
            // 【v119】火/电独立帧：用状态机给的 fxFrame；绿剑光/普通招式仍走 body-2 铁证。
            int idx = fxOverride
                ? Mathf.Clamp(_uppercutFxFrameOverride, 0, _overlayFrames.Length - 1)
                : Mathf.Clamp(bodyFrameIndex - _saberOverlayDelay, 0, _overlayFrames.Length - 1);
            _overlayRenderer.sprite = _overlayFrames[idx];
            float progress = bodyFrameCount > 1 ? (float)bodyFrameIndex / (bodyFrameCount - 1) : 0f;

            _overlayRenderer.sortingLayerID = _renderer.sortingLayerID;
            // 【冲刺斩 X5 8 帧】前 3 帧剑光必须在身体下层（被角色挡住），
            // 其余帧在身前。身体 renderer 的 sortingOrder 就是本帧人偶层，
            // -1=身后、+1=身前；同一 sortingLayer 内比较，稳定生效。
            // 【2026-12-05 第十二轮】原生下劈走 NativeDownSlashBridge，
            // DownSlashController.IsActive 全程 false。若只看自研控制器，
            // 逐帧 downSlashFrame*/ultDownSlash* 对齐参数不会被应用 → 剑光与人物错位。
            // 【v74 剑影漂移根治】旧判定用 NativeDownSlashBridge.Active(0.6s)：
            // 下劈视觉只 0.35s，落地接蹲斩时标志未失效 → 蹲斩剑光误用下劈 tune 而漂移。
            // 改用显式标志：只在 FireDownSlash 装载帧、且覆盖帧计时器仍有效期间为真。
            bool isDownSlashNow = _downSlashVisualActive && _comboFramesTimer > 0f;
            bool ultSlashNow = isDownSlashNow && _isUltDownSlash && TuningConfig.HasUltDownSlashFrameTune;
            bool falconSlashNow = isDownSlashNow && _isFalconDownSlash && TuningConfig.HasFalconDownSlashFrameTune;
            bool behindBody;
            if (ultSlashNow)
                behindBody = TuningConfig.GetUltDownSlashFrameBehind(idx);   // 终甲独立逐帧前后层级
            else if (falconSlashNow)
                behindBody = TuningConfig.GetFalconDownSlashFrameBehind(idx); // 猎鹰独立逐帧前后层级
            else if (isDownSlashNow && TuningConfig.HasDownSlashFrameTune)
                behindBody = TuningConfig.GetDownSlashFrameBehind(idx);   // 裸X/Zero 工作台逐帧前后层级
            else
                behindBody = _dashSaberBehindFrames > 0 && idx < _dashSaberBehindFrames;
            _overlayRenderer.sortingOrder = _renderer.sortingOrder + (behindBody ? -1 : 1);
            _overlayRenderer.color = invuln ? new Color(1f, 1f, 1f, 0.4f) : Color.white;

            // 【X6 源码 1:1·第7次纠错】Z_Saber_Manager/Saber_Content/AnimatedSprite：
            //   centered=true → 帧【矩形中心】就是节点原点；
            //   EntityPlayer_Zero.tscn:5306-5310 另有 offset = Vector2(0,-2)，
            //   在 centered 基础上再平移，故净 Godot Y = 轨道 position.y - 2。
            //   AnimationPlayer 轨道（Saber_1/2/3=(9,-8)、Air_slash=(19,-7)→(8,-1)、
            //   Dash_slash=(19,-7)、Uppercut=(0,2)→(15,-7)→(7,-6)）会覆盖 position。
            // Godot 根节点 = 碰撞盒中心，脚底在 y=+23px；本 mod 人偶原点在脚底，
            // 故 Unity 局部 Y = (23 - godotY)*0.01、X = godotX*0.01。
            // 帧内的挥剑轨迹由恒定中心 pivot 原样保留，绝不再把 pivot 挪到
            // alpha 内容中心（第6次改法把每帧弧线强制拉回同一点，实机即"位置错误"）。
            Vector2 px = _overlayBasePx;
            if (_overlayAirShift && progress > 0.15f) px = new Vector2(8f, -1f);
            // 【升龙斩·2026-12-06 按原版轨道逐帧】x6_zero.json：
            //   Uppercut     track5 times=[0,0.0333,0.099] → (0,2)/(15,-7)/(7,-6)，
            //                body 帧 times=[0,0.0333,0.1,0.1333] → f0/f1/f2/f3；
            //   Uppercut_intro/Loop/End track position 恒 (7,-7)，body f4..f10。
            // 旧写法用 progress 归一化（f4/f5 还在 (15,-7)）与原版不符。
            if (_overlayUppercutShift)
            {
                if (bodyFrameIndex <= 0) px = new Vector2(0f, 2f);
                else if (bodyFrameIndex == 1) px = new Vector2(15f, -7f);
                else if (bodyFrameIndex <= 3) px = new Vector2(7f, -6f);
                else px = new Vector2(7f, -7f);
            }
            // 【实时调参】剑光层像素微调（默认 0，行为不变）
            var st = TuningConfig.Values;
            px.x += st.saberOffsetXPx;
            px.y += st.saberOffsetYPx;
            // 下劈逐帧对齐：工作台 down_slash_tune.json 导出的逐帧 offset/rotation，热重载。
            // 有逐帧参数时优先用它（不再叠加全局 downSlashSaberOffsetX/Y，避免双重偏移）；
            // 没有则回退到旧的全局单一偏移，行为与改动前完全一致。
            float rotDeg = 0f;
            if (ultSlashNow)
            {
                // 【2026-12-04 终极甲下劈】终甲身体/剑光在工作台已朝右定稿（mirror=false），
                // ultDownSlashSaberX/Y 是换算后的游戏 px（相对脚底原点），直接定位，
                // 绝不能套用裸X/Zero 的取负分支（那是配合朝左 tune 的）。
                Vector2 ultPos = TuningConfig.GetUltDownSlashSaberPos(idx);
                px.x = ultPos.x;
                px.y = ultPos.y;
                rotDeg = TuningConfig.GetUltDownSlashFrameRotation(idx);
            }
            else if (isDownSlashNow)
            {
                if (falconSlashNow)
                {
                    // 猎鹰甲：工作台[0,1,2,3,4,5,5,6]调出的 offset（朝左基准）。
                    // 身体与剑光 PNG 已逐帧镜像成朝右，所以这里与其它裸X/Zero一样
                    // 在下方统一取负 px.x / rotDeg，正好等于工作台预览的水平镜像。
                    Vector2 falconOff = TuningConfig.GetFalconDownSlashFrameOffset(idx);
                    px.x += falconOff.x;
                    px.y += falconOff.y;
                    rotDeg = TuningConfig.GetFalconDownSlashFrameRotation(idx);
                }
                else if (TuningConfig.HasDownSlashFrameTune)
                {
                    Vector2 frameOff = TuningConfig.GetDownSlashFrameOffset(idx);
                    px.x += frameOff.x;
                    px.y += frameOff.y;
                    rotDeg = TuningConfig.GetDownSlashFrameRotation(idx);
                }
                else
                {
                    px.x += st.downSlashSaberOffsetXPx;
                    px.y += st.downSlashSaberOffsetYPx;
                }
                // 【2026-12-03 下劈·全员朝右镜像】X 与 Zero 的身体帧、以及共用剑光帧
                // 现在都已烘焙成朝右；而 downSlashFrame* 是配合工作台里「朝左身体 + 朝左剑光」
                // 调出来的。facingRight 时 _doll.scale.x=+1，要让画面 = 工作台预览的水平镜像，
                // 必须把剑光 X 偏移整体取负、旋转符号也取反；facingLeft 时 _doll.scale.x=-1
                // 会自动翻回来，正好等于工作台原样。X/Zero 共用同一套 tune，两者都要镜像。
                // 【2026-12-04】终甲已在上面 ultSlashNow 分支独立处理，不走这里的取负。
                px.x = -px.x;
                rotDeg = -rotDeg;
            }
            // 【v117】升龙属性特效逐帧对齐：工作台 uppercut_align_tune.json 导出的 x/y/rot/behind，
            // 火电共用一套（用户实测电直接用火的数据）。仅在属性特效模式(uppercutElementFx!=0)生效，
            // 原版绿剑光仍走源码铁证。工作台 fx 索引=人物帧-2=游戏 idx；x/y 同号叠加不取负
            // （工作台预览与游戏坐标同向：t.x+→右、t.y+→下、rot+→顺时针），behind=1 画在身体后。
            if (_overlayUppercutShift && _uppercutActiveFxMode != 0
                && TuningConfig.HasUppercutFxTune)
            {
                // 【v120】按本次生效模式取 tune：火(mode1)=旧共用数组，电(mode2)=独立新数组。
                int tuneMode = _uppercutActiveFxMode;
                Vector2 fxOff = TuningConfig.GetUppercutFxOffset(idx, tuneMode);
                px.x += fxOff.x;
                px.y += fxOff.y;
                rotDeg = TuningConfig.GetUppercutFxRotation(idx, tuneMode);
                // sortingOrder 在上方已用 behindBody 设过，这里按 tune 覆盖（后设生效）。
                _overlayRenderer.sortingOrder = _renderer.sortingOrder
                    + (TuningConfig.GetUppercutFxBehind(idx, tuneMode) ? -1 : 1);
            }
            const float SaberSpriteOffsetYPx = -2f;   // AnimatedSprite.offset.y
            // 剑光层始终随人偶朝向（攀墙斩已改单层合成帧，无独立剑光层）。
            _overlayObject.transform.localScale = Vector3.one;
            // 旋转方向：工作台顺时针为正；Unity Z 旋转逆时针为正，取负号。
            // 节点挂在被 localScale.x 翻转的 _doll 下，朝左时旋转自动镜像，符合预期。
            _overlayObject.transform.localRotation = Quaternion.Euler(0f, 0f, -rotDeg);
            _overlayObject.transform.localPosition = new Vector3(
                px.x * 0.01f, (23f - (px.y + SaberSpriteOffsetYPx)) * 0.01f, -0.001f);
            _overlayObject.SetActive(true);
        }
        else
        {
            _overlayObject.SetActive(false);
        }
    }

    /// <summary>装载一次性特效帧序列（逐帧播放，播完隐藏）。</summary>
    private void SpawnEffect(string fileName, float duration, float fps = 16f)
    {
        var frames = BakedSpriteSheet.GetEffectFrames(fileName);
        if (frames == null || frames.Length == 0 || _fxRenderer == null) return;
        _fxFrames = frames;
        _fxFrameFloat = 0f;
        _fxFps = fps;
        _fxTimer = duration;
        _fxOverridePos = null;
        _fxLockedOffsetPx = null;   // 默认不锁；需要锁的调用方在 SpawnEffect 之后设置
        // 【炮口朝左反向修复】X 的 buster/muzzle 火花是朝右开火设计的不对称图，
        // 朝左必须镜像；斩击命中火花与蓄力光球径向对称，保持恒正。
        _fxFlipWithDir = fileName.StartsWith("x_buster")
                      || fileName.StartsWith("x_muzzle")
                      || fileName == "x_fire_wave.png"
                      || fileName == "zero_buster_charge.png";
        _fxAgainstFacing = false;   // 默认按朝向；攀墙射击由调用方在 SpawnEffect 之后改写
        _fxRenderer.sprite = frames[0];
    }

    /// <summary>
    /// 【2026-12-08 X6 影子甲】蓄力円月輪外圈：9 帧从细弯月→满月。
    /// 独立 renderer，z 在人偶之后，跟随朝向镜像；播完隐藏。
    /// </summary>
    private void SpawnMoon()
    {
        if (_moonFrames == null || _moonFrames.Length == 0 || _moonFxRenderer == null) return;
        _moonFrameFloat = 0f;
        _moonTimer = _moonFrames.Length / 24f;   // 24fps，约 0.375s
        _moonFxRenderer.sprite = _moonFrames[0];

        // 【2026-12-09 v7】月牙朝向 + 位置 + 独立判定的唯一真源：
        // 生成这一刻锁定朝向与落点，视觉层每帧读它、判定盒也落在同一点，
        // 不再让 UpdateEffect 每帧按当前朝向重算（否则挥剑转身时视觉/判定会漂）。
        var hero = HeroController.instance;
        bool hostFacing = hero == null || hero.cState == null || hero.cState.facingRight;
        // 【2026-12-09 v17 贴墙斩月牙方向根治】charge_wall 素材是朝左挥
        // （bake_v15_wall_saber.py 里 mirror=False，剑光/人形朝左、背离墙），
        // 而站立/空中 charge/charge_jump 素材朝右（mirror=True）。宿主导墙时
        // facingRight 指向墙（贴右墙=true），若月牙照搬 hostFacing 就朝墙、与剑光相反。
        // 正解：只有攀墙蓄力斩（_comboAnim=ChargeWall）把月牙朝向翻到与剑光同源的
        // 背离墙侧；站立/空中斩保持 hostFacing 不变。视觉(mDir)与判定(SpawnMoonCut)
        // 都读 _moonFacingRight，一起翻转，保持同源。
        bool wallSaber = _comboAnim == Anim.ChargeWall;
        _moonFacingRight = wallSaber ? !hostFacing : hostFacing;
        float dir = _moonFacingRight ? 1f : -1f;
        var col = hero != null ? hero.GetComponent<BoxCollider2D>() : null;
        float bodyW = col != null ? col.bounds.size.x : 1f;
        // 【2026-12-09 v9】用户实测 v8 的 160px 太远。改用实测满月宽度：
        // Saber_1 判定最远中心 29.5px + 半宽 30.1px ≈ 60px；满月帧 alpha 宽 70px（半宽35px），
        // 中心钉在 110px → 近端 75px，刚越过剑外缘并留 15px 间距；不再受 collider 宽度漂移影响。
        float moonOffPx = TuningConfig.Values.shadowMoonOffsetPx;
        float offset = moonOffPx > 0f
            ? moonOffPx / BakedSpriteSheet.PixelsPerUnit * CharacterScale
            : bodyW * Mathf.Max(0f, TuningConfig.Values.shadowMoonOffsetBodyW);
        Vector2 mCenter = DollCenterWorld;
        // 【v18 X6 位置对齐】原图月牙中心略高于人物中心、近端贴身前。
        // 竖直偏移沿用 Godot Y 向下口径：负值=上，Unity 世界 Y 取反。
        float worldPerPx = CharacterBodyHeight / BakedSpriteSheet.PixelsPerUnit;
        float offsetY = -TuningConfig.Values.shadowMoonOffsetYPx * worldPerPx;
        _moonWorldPos = new Vector2(mCenter.x + dir * offset, mCenter.y + offsetY);

        // 【v15 贴墙月牙入墙根治】贴墙挥剑时墙面就是 _wallAnchorWallX，
        // 月牙中心若越过墙面进入墙体就被 tilemap 遮挡看不见。按墙面 + 月牙半宽
        // 把中心夹在可见侧（视觉与判定同源，SpawnMoonCut 用的就是 _moonWorldPos）。
        // 仅在贴墙锚点有效期间生效；离墙/站立/空中完全不影响原有 offset 行为。
        if (_wallSlashAnchorValid)
        {
            float moonHalfW = 35f / BakedSpriteSheet.PixelsPerUnit * Mathf.Max(0.1f, CharacterScale);
            float wallX = _wallAnchorWallX;
            if (_wallAnchorFacingRight)  // 墙在右 → 月牙中心不得越过墙面右侧
                _moonWorldPos.x = Mathf.Min(_moonWorldPos.x, wallX - moonHalfW);
            else                          // 墙在左 → 月牙中心不得越过墙面左侧
                _moonWorldPos.x = Mathf.Max(_moonWorldPos.x, wallX + moonHalfW);
        }

        // 【用户定案·原地独立判定】月牙与光剑是两套判定：
        // 光剑=Saber_1 近身 clip（贴身），月牙=此处生成的静止剑气判定（剑前方带间距）。
        // 两者各自结算，同一敌人可分别被命中。
        // 【v34】光剑=一段蓄力同口径25（CombatManager 已改）；月牙固定 shadowMoonDamage=54。
        if (TuningConfig.Values.shadowMoonEnabled != 0)
            BusterProjectiles.Instance?.SpawnMoonCut(_moonWorldPos, _moonFacingRight,
                                                     TuningConfig.Values.shadowMoonDamage);
    }

    /// <summary>炮口后层（Muzzle_Back）：与 front 同时播，z 在人偶之后。</summary>
    private void SpawnBackEffect(string fileName, float duration, float fps)
    {
        var frames = BakedSpriteSheet.GetEffectFrames(fileName);
        if (frames == null || frames.Length == 0 || _fxBackRenderer == null) return;
        _fxBackFrames = frames;
        _fxBackFrameFloat = 0f;
        _fxTimer = Mathf.Max(_fxTimer, duration);
        _fxBackRenderer.sprite = frames[0];
        _fxBackObject.SetActive(true);
    }

    private void ClearBackEffect()
    {
        _fxBackFrames = null;
        if (_fxBackObject != null) _fxBackObject.SetActive(false);
    }

    /// <summary>
    /// 特效推进：蓄力时显示环绕角色的光芒（X 用 x_charge_fx 粒子行 + 光球行），
    /// 否则播放一次性招式特效帧。绝不再把多帧图集整张显示。
    /// </summary>
    private void UpdateEffect(HeroController hero, string anim, bool facingRight)
    {
        if (_fxRenderer == null) return;

        // 蓄力状态由 CombatManager 每帧推送（渲染层不读输入）
        bool charging = _character == CharacterId.X && _charging;
        var col = hero.GetComponent<BoxCollider2D>();
        Vector3 center = col != null
            ? new Vector3(col.bounds.center.x, col.bounds.center.y, BaseZ - 0.001f)
            : new Vector3(hero.transform.position.x, hero.transform.position.y, BaseZ - 0.001f);
        float bodyW = col != null ? col.bounds.size.x : 1f;
        float bodyH = col != null ? col.bounds.size.y : 1.5f;
        float dir = facingRight ? 1f : -1f;

        _fxRenderer.sortingLayerID = _renderer.sortingLayerID;
        _fxRenderer.sortingOrder = _renderer.sortingOrder + 1;

        // 【2026-12-08 X6 影子甲】蓄力円月輪外圈每帧推进（独立层，与炮口火花并行）。
        if (_moonFxObject != null && _moonFxRenderer != null)
        {
            if (_moonTimer > 0f && _moonFrames != null && _moonFrames.Length > 0)
            {
                _moonTimer -= Time.deltaTime;
                _moonFrameFloat += Time.deltaTime * 24f;
                int mi = Mathf.Clamp(Mathf.FloorToInt(_moonFrameFloat), 0, _moonFrames.Length - 1);
                _moonFxRenderer.sprite = _moonFrames[mi];
                _moonFxRenderer.sortingLayerID = _renderer.sortingLayerID;
                // 【2026-12-09 v6 图层根治】用户实测「月牙放错图层」，素材 shadow_moon.png
                // (PS1 Weapons.png b20 下行橙色月牙)是对的，错的是层级：旧值 -1 把月牙压在
                // 人偶背后=被身体遮住。正解层级由内到外：人物(base) < 剑光(+1) < 月牙(+2)，
                // 月牙必须在挥剑光剑的外侧/前方可见，不能被身体或剑光盖住。
                _moonFxRenderer.sortingOrder = _renderer.sortingOrder + 2;
                // 【v7 朝向+位置+判定同源】位置/朝向在 SpawnMoon() 生成那一刻锁定，
                // 不再每帧用当前 bodyW/dir 重算——挥剑途中转身/贴墙锚点变化会让视觉漂移，
                // 且与独立判定盒落点错位。shadowMoonOffsetBodyW 默认 2.4=剑前方带间距。
                _moonFxObject.transform.position = new Vector3(
                    _moonWorldPos.x, _moonWorldPos.y, BaseZ - 0.002f);
                // 【v11】月牙专用缩放（用户实测要更大），独立于全局 fxScaleMul。
                // 【v53】视觉跟随放大后的人偶；月牙判定半径仍由 CharacterScale 口径算。
                float mScale = VisualScale * Mathf.Max(0.1f, TuningConfig.Values.shadowMoonScale);
                // 素材 shadow_moon.png 本体(厚月牙)在左、开口朝右（像素实测 frame3 left1520/right580）。
                // 用户定案「凸面朝前」：朝右挥剑时厚实凸面须在右(前)、开口朝左(朝人) → 水平镜像。
                // 旧值 dir*mScale 让凸面留在身后=朝向反了；负号后 dir=+1 → scale.x<0 → 镜像朝前。
                float mDir = _moonFacingRight ? 1f : -1f;
                _moonFxObject.transform.localScale = new Vector3(-mDir * mScale, mScale, 1f);
                _moonFxRenderer.color = new Color(1f, 1f, 1f, Mathf.Clamp01(_moonTimer / 0.08f));
                _moonFxObject.SetActive(true);
            }
            else
            {
                _moonFxObject.SetActive(false);
            }
        }

        // 【2026-12-06 尾焰重切 v4】Free Move 飞行：按垂直输入选源图 b17 三组尾焰。
        // 上飞=thruster_up(3帧斜上) / 下飞=thruster_down(3帧斜下) / 平飞=thruster_h(4帧水平)。
        // 用户定案：三组尾焰在烘焙时已全部水平镜像（含斜向），运行时再按朝向整体翻 X，
        // 于是默认朝右时喷射口在身后、尾迹向左；朝左时整组镜像过去。
        var falconFlight = FalconFlightController.Instance;
        if (TuningConfig.Values.falconFlightEnabled != 0
            && falconFlight != null && falconFlight.IsActive)
        {
            // 【2026-12-06 尾焰合成】尾焰已烘焙进 flight_composited.png 的人物帧，
            // 独立 renderer 必须彻底关闭：否则残留的分层尾焰仍会偏移/被建筑挡。
            // 关掉本开关(falconThrusterComposite=0)才走下面旧的独立分层尾焰。
            if (TuningConfig.Values.falconThrusterComposite != 0)
            {
                if (_fxObject != null) _fxObject.SetActive(false);
                return;
            }
            Sprite[] set = _thrusterHFrames;
            if (set == null || set.Length == 0) set = _thrusterFrames;
            var ci = CombatInput.Instance;
            float vy = ci != null ? -ci.VerticalInput : 0f;  // VerticalInput=down-up；飞行上=+1
            Sprite[] chosen = vy > 0.35f ? _thrusterUpFrames
                            : vy < -0.35f ? _thrusterDownFrames : set;
            if (chosen == null || chosen.Length == 0) chosen = set;
            if (chosen != null && chosen.Length > 0)
            {
                int idx = Mathf.FloorToInt(Time.unscaledTime * 20f) % chosen.Length;
                _fxRenderer.sprite = chosen[idx];
                // 【2026-12-06 层级修正】丝之歌角色与建筑共用 sortingLayer，
                // sortingOrder 每降 1 级就掉到建筑层后面（实测尾焰被建筑挡）。
                // 正确做法：sortingOrder 与人物【同级】，靠 Z 深度分前后——
                // 人物 z=BaseZ(0.0039)，尾焰 z=BaseZ-0.001(0.0029) 天然更靠后，
                // 于是被身体盖住、但仍在建筑前。关掉 behindBody 则 +1 强行到身前。
                _fxRenderer.sortingOrder = _renderer.sortingOrder
                    + (TuningConfig.Values.falconThrusterBehindBody != 0 ? 0 : 1);
                // 【2026-12-06 v5 对齐】尾焰 PNG 已把喷口锚在格心、pivot 改中心，
                // 这里直接把喷口放到角色身后的推进器位置（可调，跟随朝向镜像）。
                float back = -dir * Mathf.Max(0f, TuningConfig.Values.falconThrusterOffsetX) * bodyW;
                float down = -Mathf.Max(0f, TuningConfig.Values.falconThrusterOffsetY) * bodyH;
                _fxObject.transform.position = center + new Vector3(back, down, 0f);
                float fxScale = VisualScale * Mathf.Max(0.1f, TuningConfig.Values.falconThrusterScale);
                // 三组尾焰烘焙时已水平镜像（含斜上/斜下），这里统一按朝向翻 X；
                // 上/下飞也跟随朝向，斜向镜像后依旧是斜上/斜下，不会翻转成反向。
                float flipX = dir;
                _fxObject.transform.localScale = new Vector3(flipX * fxScale, fxScale, 1f);
                _fxRenderer.color = Color.white;
                _fxObject.SetActive(true);
                return;
            }
        }

        if (charging)
        {
            // ---- X 蓄力：角色姿势不变，只有周边泛起的光芒 ----
            // 用两个 SpriteRenderer：主体光球在身前 + 环绕粒子脉冲扩散
            // 这里复用单个 renderer，靠时间交替显示光球/粒子帧，模拟"光芒泛起"
            float t = Time.unscaledTime;
            // 【源码铁证】Charge_fxs 下两个独立 AnimatedSprite：
            //   Level_2_charge_fx = 图集第 0 行 7 帧，Level_3_charge_fx = 第 1 行，
            //   两者 speed 均为 36.0（EntityPlayer_X.tscn SubResource 166/181）。
            // 旧代码用 12fps 交替两行、8fps 推进，既串档又慢，颜色还错（已重烘焙）。
            Sprite[] src = _chargeLevel >= 2 ? _chargeOrbFrames : _chargeGlowFrames;
            if (src == null || src.Length == 0) src = _chargeGlowFrames;
            if (src != null && src.Length > 0)
            {
                int frame = Mathf.FloorToInt(t * 36f) % src.Length;
                _fxRenderer.sprite = src[frame];
                // 【源码对齐】Charge_fxs 是挂在 Sprite 节点下的固定 AnimatedSprite：
                // 光球在角色身前（枪口附近）逐渐变亮变大，不绕角色转圈。
                // 旧代码用 Cos/Sin 绕圈 + 固定 0.7 缩放，与演示完全不符。
                float chargePos = CombatInput.Instance != null ? CombatInput.Instance.ChargeSeconds : 0f;
                float grow = Mathf.Clamp01(chargePos / 1.7f);          // 随蓄力 0→1 变大
                float fxScale = VisualScale * (0.55f + 0.45f * grow);
                // 【源码对齐】Charge_fxs 是 Sprite 节点的子节点，Sprite.position=(-1,-3)，
                // 即蓄力特效挂在角色根节点（碰撞盒中心）附近，不是枪口(22,-7)。
                // 旧代码把它放到枪口 → 实机截图里光圈整体偏右/偏上。
                // 这里改为碰撞盒中心 + 极小的 (-1,+3)px 修正，与 source 节点一致。
                // 【2026-12-05 猎鹰蓄力特效左右镜像根治】原实现 localScale.x 恒正、
                // offsetX 恒负，朝左时特效不翻转 → 光球弧线出现在背后（用户实测"特效反了"）。
                // 与飞行/一次性特效一致，scale.x 与 offsetX 都乘 dir，跟随角色朝向镜像。
                float offsetX = dir * (-1f / 34f) * bodyW;
                float offsetY = (3f / 46f) * bodyH;
                _fxObject.transform.position = center + new Vector3(offsetX, offsetY, 0f);
                _fxObject.transform.localScale = new Vector3(dir * fxScale, fxScale, 1f);
                _fxRenderer.color = new Color(1f, 1f, 1f, 0.8f + 0.2f * grow);
                _fxObject.SetActive(true);
            }
            _fxTimer = 0f;  // 蓄力期间一次性特效让位
            return;
        }

        if (_fxTimer > 0f && _fxFrames != null && _fxFrames.Length > 0)
        {
            _fxTimer -= Time.deltaTime;

            // 逐帧推进（一次性动画停在末帧，不循环）
            _fxFrameFloat += Time.deltaTime * _fxFps;
            int idx = Mathf.Clamp(Mathf.FloorToInt(_fxFrameFloat), 0, _fxFrames.Length - 1);
            _fxRenderer.sprite = _fxFrames[idx];
            if (_fxBackFrames != null && _fxBackFrames.Length > 0 && _fxBackRenderer != null)
            {
                _fxBackFrameFloat += Time.deltaTime * _fxFps;
                int bIdx = Mathf.Clamp(Mathf.FloorToInt(_fxBackFrameFloat), 0, _fxBackFrames.Length - 1);
                _fxBackRenderer.sprite = _fxBackFrames[bIdx];
            }

            // 【原版位置】X 炮口 Projectile_Spawn_Point=(22,-7)px / 34x46px 角色 →
            //   身前 0.647*bodyW、上方 0.152*bodyH。
            // Zero 光剑 Saber_hitbox=(38,1.25)px → 身前 1.118*bodyW、略下方。
            // 旧代码两种角色统一用 0.65*bodyW，剑光贴在身体上、子弹从身体里冒出。
            bool isZero = _character == CharacterId.Zero;
            Vector2 spawn;
            if (_fxOverridePos.HasValue)
            {
                // 命中特效：源码指定位置（剑击盒与目标中点）
                spawn = _fxOverridePos.Value;
            }
            else if (_fxLockedOffsetPx.HasValue)
            {
                // 【防抖动】炮口特效用发射瞬间锁定的像素偏移，只跟随角色平移；
                // 不再每帧重算 ShootPose()（vx 在阈值附近抖动会让 pose 横跳 → 炮口抖）。
                // 【v69 蹲下炮口修复】口径必须和子弹 MuzzleWorld 一致用视觉身高：
                // 旧代码用判定身高(1.5)，人偶放大到视觉(≈2.08)后偏移少算 ~28%，
                // 蹲下人偶更矮、误差更明显 → 炮口火花缩进手臂。改 VisualBodyHeight 与子弹同源。
                float wpp = VisualBodyHeight / 46f;
                Vector2 px = _fxLockedOffsetPx.Value;
                // 【实时调参】炮口特效专用偏移（默认 0，行为不变）
                var t = TuningConfig.Values;
                px.x += t.muzzleFxOffsetXPx;
                px.y += t.muzzleFxOffsetYPx;
                // 【2026-12-05 炮口特效偏离根治】基准必须与人偶实际渲染位置同源：
                // 攀墙/下落时人偶被墙锚点推离 transform.position，用 StableCenterWorld
                // 会让特效留在"未对齐"位置 → 炮口火花与枪口分离（用户实机截图）。
                Vector2 stableBase = DollCenterWorld;
                spawn = new Vector2(stableBase.x + px.x * wpp * dir, stableBase.y - px.y * wpp);
            }
            else
            {
                // 剑击火花用 Zero 源码 Saber_hitbox=(38,1.25)。
                // 【2026-12-05】同样改用人偶实际渲染中心，贴墙斩火花不再脱离剑身。
                spawn = isZero
                    ? DollCenterWorld + new Vector2((38f / 46f) * bodyH * dir, -(1.25f / 46f) * bodyH)
                    : MuzzleWorld(facingRight);
            }
            _fxObject.transform.position = new Vector3(spawn.x, spawn.y, BaseZ - 0.001f);
            if (_fxBackObject != null)
            {
                _fxBackObject.transform.position = new Vector3(spawn.x, spawn.y, BaseZ - 0.002f);
                _fxBackRenderer.sortingLayerID = _renderer.sortingLayerID;
                _fxBackRenderer.sortingOrder = _renderer.sortingOrder - 1;  // show_behind_parent
            }
            // 特效与角色同一套像素图集，必须复用角色 scale，否则尺寸与角色脱节。
            // 【2026-12-01 炮口朝左反向修复】上一轮误判"所有特效径向对称"改成恒正，
            // 结果 X 蓄力炮朝左时火花开口仍朝右（实机截图铁证）。正解按特效区分：
            //   有方向性的炮口火花(x_buster/x_muzzle) → 朝左镜像 scale.x *= dir；
            //   径向对称的斩击火花/蓄力光球 → 恒正，避免转向时左右横跳。
            // 位置偏移在 _fxLockedOffsetPx 分支已乘 dir，这里只管图形朝向。
            float fxScale = VisualScale * TuningConfig.Values.fxScaleMul;
            // 【2026-12-02】攀墙开火朝背墙侧（源码 BulletDire=-PlayerDirection），
            // 炮口火花的开口方向必须跟子弹走，不能跟人偶面朝方向走。
            float fxDir = _fxFlipWithDir ? dir * (_fxAgainstFacing ? -1f : 1f) : 1f;
            _fxObject.transform.localScale = new Vector3(fxDir * fxScale, fxScale, 1f);
            _fxOverridePos = null;
            // 尾段淡出
            _fxRenderer.color = new Color(1f, 1f, 1f, Mathf.Clamp01(_fxTimer / 0.06f));
            _fxObject.SetActive(true);
            if (_fxBackRenderer != null)
            {
                _fxBackRenderer.color = _fxRenderer.color;
                _fxBackRenderer.sortingLayerID = _fxRenderer.sortingLayerID;
                _fxBackRenderer.sortingOrder = _fxRenderer.sortingOrder - 1;
                _fxBackObject.transform.localScale = new Vector3(fxDir * fxScale, fxScale, 1f);
                _fxBackObject.SetActive(_fxBackFrames != null && _fxBackFrames.Length > 0);
            }
        }
        else
        {
            _fxObject.SetActive(false);
            ClearBackEffect();
            _fxLockedOffsetPx = null;
        }
    }

    private void ResetAnimation()
    {
        _frameFloat = 0f;
        _tickAccumulator = 0f;
        _onceTimer = 0f;
    }

    private void OnDestroy()
    {
        RestoreCrouchHitbox();
        if (_preCullHooked)
        {
            Camera.onPreCull -= OnPreCullSuppressHornet;
            _preCullHooked = false;
        }
        if (_doll != null)
            Destroy(_doll);
    }
}
