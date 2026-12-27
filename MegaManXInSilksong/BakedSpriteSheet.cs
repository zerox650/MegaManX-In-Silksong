using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 动画名常量。对应我们烘焙好的 X / Zero 精灵表文件名（不含 spr_pla_ 前缀与扩展名）。
/// </summary>
public static class Anim
{
    public const string Idle = "idle";
    public const string IdleLowHp = "idle_low_hp";  // X 残血待机（原作 spr_pla_X_idle_low_hp）
    public const string Run = "running";
    // 【2026-12-03】下蹲待机：单按下键（无移动/冲刺/跳跃）时播 crouch idle。
    // X6 源码 X Crouch=(108,0) 单帧；Zero Crouch=[0,1,2] 三帧。
    public const string Crouch = "crouch";
    public const string Jump = "jump";
    public const string Fall = "falling";
    public const string Dash = "dash";
    public const string Wall = "walljump";          // 兼容旧调用：整张墙图集（不再用于贴墙状态）
    // 【X6 源码 1:1】WALLCLING/WALLSLIDING 是两个独立状态：
    //   EntityPlayer.gd:594 进入 WALLCLING → ent_sprite.animation_finished(:1102) 转 WALLSLIDING。
    //   X: Wallcling/Walljump 语义组 4帧@30fps 单次（用户 2026-12-05 实证：
    //      Godot/Json 只列 3 帧，漏掉与 Wallslide 共用的第 4 帧）；Wallslide 1帧@5fps 循环。
    //   Zero: Wallcling 3帧@30fps 单次；Wallslide 3帧@16fps 循环。
    public const string WallCling = "wallcling";
    public const string WallSlide = "wallslide";
    // 【X6 攀墙身体/射击帧】用户 2026-12-05 确认这两组都应取 4 帧：
    //   身体 = 蹬墙跳组 [4,1,2,3] / 终极甲 c0-c3；
    //   射击 = 蹬墙跳射击组 [6,10,11,8] / 终极甲 c7-c10。
    // Godot/Json 的 Wallcling_shoot(3帧) / Wallslide_shoot(1帧) 只作参考列，不决定本 mod 帧数。
    public const string WallClingShoot = "wallcling_shoot";
    public const string WallSlideShoot = "wallslide_shoot";
    public const string Attack = "attack";          // 近战挥击（Zero 身体帧 swing_N / X 光剑）
    public const string Shoot = "shoot";            // X 普通射击姿势（idle_shoot 帧）
    public const string Charge = "charge";          // 蓄力中（X 举手聚气 / Zero 蓄气）
    public const string Special = "special";        // 必杀释放（X 集气炮全段 / Zero 雷神掌）
    // 【2026-12-09 X6 影甲】蓄力三姿态挥剑 + 円光輪身体帧（PS1 原图官方条带）。
    // 蓄力释放=挥剑（含月牙）：站立 Zero Saber / 跳跃 Jump Zero Saber / 攀墙 Wall Zero Saber。
    // 円光輪=C 键 Special：空中 Special Attack 1 / 站立 Special Attack 2。
    public const string ChargeJump = "charge_jump";
    public const string ChargeWall = "charge_wall";
    public const string SpecialAttack1 = "special_attack_1";
    public const string SpecialAttack2 = "special_attack_2";
    // 【2026-12-04】终极甲 天星击：X4 PS1 16帧独立条带，走 PS1 盔甲链路 GetArmorFrame。
    public const string NovaStrike = "nova_strike";
    public const string Damage = "damage";
    // 【2026-12-05 X5 猎鹰甲】Free Move 飞行姿势（b17 f0-6）；推进器特效独立层
    public const string Flight = "flight";
    public const string Thruster = "thruster";
    // 【源码分状态攻击帧】Code Red 里跑/跳/落/冲刺各有专属射击帧，不是共用 idle_shoot。
    public const string RunShoot = "run_shoot";
    public const string JumpShoot = "jump_shoot";
    public const string FallShoot = "fall_shoot";
    public const string DashShoot = "dash_shoot";
    // X6 源码 x6_x.json: Crouch_shoot(1帧@20fps) / Crouch_charge_shot(9帧@16fps)。
    // 按下键射击必须用蹲姿帧和 Crouch 枪口(28,6)，不能沿用站立 idle_shoot。
    public const string CrouchShoot = "crouch_shoot";
    public const string CrouchChargeShot = "crouch_charge_shot";
    public const string DashStart = "dash_start";
    public const string DashSkid = "dash_skid";
    // Zero 跳跃用专属帧（源码 Jump/Fall 都在 spr_pla_Zero_Jump.png 的不同行）
    public const string ZeroJump = "zero_jump";
    public const string ZeroFall = "zero_fall";
    public const string ZeroJumpLoop = "zero_jump_loop";
    public const string ZeroFallLoop = "zero_fall_loop";
    // 【Code Red 1:1】换人入场动画 Switch_In 播 Spawn 精灵表的抽样帧。
    public const string Spawn = "spawn";

    /// <summary>
    /// 每种动画的播放帧率。【源码实测】Code Red 的 SpriteFrames 里每个动画都有 speed 字段：
    /// X: Run=24, Dash=16, Jump=20, Falling=20, idle=5, idle_shoot=12, idle_charge_shot=16,
    ///    Damage_light=30, Dash_start=40, Climbing=12
    /// Zero: Run=24, Jump=18, idle=4, Damage_light=18
    /// 旧表 (14/10/8) 是凭手感猜的，导致跑动脚频与画面位移速度不符（用户实机反馈）。
    /// </summary>
    /// <summary>动画帧率；乘 tuning.json 的 animFpsMul（默认 1.0，行为不变）。</summary>
    public static float Fps(string anim) => FpsBase(anim) * TuningConfig.Values.animFpsMul;

    private static float FpsBase(string anim)
    {
        switch (anim)
        {
            case Run: return 24f;
            case Crouch: return 5f;   // 源码 X Crouch speed=5 / Zero Crouch speed=16（待机取慢，避免抖）
            case Dash: return 16f;
            case Attack: return 30f;   // Zero Saber 由代码驱动(speed=0)，10帧约0.33s硬直 ≈30fps
            case Shoot: return 12f;
            case Charge: return 16f;
            case Special: return 18f;
            case ChargeJump: return 24f;   // 影甲 Jump/Wall Zero Saber 挥剑
            case ChargeWall: return 24f;
            case SpecialAttack1: return 20f;  // 影甲 円光輪
            case SpecialAttack2: return 20f;
            case NovaStrike: return 18f;   // 原版 Nova_Strike speed=18
            case Flight: return 18f;       // 猎鹰飞行姿势循环
            case Thruster: return 20f;
            case Jump: return 20f;
            case Fall: return 20f;
            case Damage: return 30f;
            case IdleLowHp: return 6f;
            case Wall: return 12f;
            // SpriteFrames 实测：X Wallcling=30 / Wallslide=5；Zero 同为 30 / 16。
            case WallCling: return 30f;
            case WallSlide: return 16f;
            case WallClingShoot: return 24f;  // 源码 Wallcling_shoot speed=24
            case WallSlideShoot: return 5f;   // 源码 Wallslide_shoot speed=5
            case Idle: return 5f;
            // 源码实测 speed
            case RunShoot: return 24f;
            case JumpShoot: return 20f;
            case FallShoot: return 20f;
            case DashShoot: return 16f;
            case CrouchShoot: return 20f;        // 源码 Crouch_shoot speed=20
            case CrouchChargeShot: return 16f;   // 源码 Crouch_charge_shot speed=16
            case DashStart: return 40f;
            case DashSkid: return 24f;
            case ZeroJump: return 18f;   // 源码 Zero Jump speed=18
            case ZeroFall: return 24f;   // 源码 Zero Fall speed=24
            case ZeroJumpLoop: return 18f;
            case ZeroFallLoop: return 24f;
            case Spawn: return 22f;   // X Spawn speed=22 / Zero=24，实际按抽样帧时间表播放
            default: return 8f;
        }
    }

    public static bool IsOnce(string anim) => anim == Attack || anim == Shoot
        || anim == Charge || anim == Special || anim == NovaStrike || anim == Damage || anim == WallCling
        || anim == CrouchShoot || anim == CrouchChargeShot
        || anim == ChargeJump || anim == ChargeWall || anim == SpecialAttack1 || anim == SpecialAttack2;

    /// <summary>
    /// 一次性动画的最短保持时长。进入后这段时间内即使 cState 已退出攻击/施法，
    /// 也继续播完，避免姿势一闪而过。
    /// 注意：它只用于"保持"，绝不能当作"是否允许进入"的门控——旧代码正是
    /// 把 _onceTimer 当门控，而 _onceTimer 在 idle/run 期间持续累加，
    /// 导致攻击状态出现时恒不满足条件，招式与特效永不触发。
    /// </summary>
    public static float MinDuration(string anim)
    {
        switch (anim)
        {
            case Attack: return 0.32f;
            case Shoot: return 0.30f;
            case Charge: return 0.20f;
            case Special: return 0.45f;
            case ChargeJump: return 0.30f;   // 影甲跳跃/攀墙挥剑
            case ChargeWall: return 0.42f;
            case SpecialAttack1: return 0.20f;
            case SpecialAttack2: return 0.20f;
            case NovaStrike: return 0.72f;   // 【2026-12-04 天星击】4帧起手0.222 + 0.5飞行
            case Damage: return 0.25f;
            default: return 0f;
        }
    }
}

/// <summary>
/// 烘焙精灵表加载器。
///
/// 从程序集嵌入资源读取 RGBA PNG（bake_sprites.py 的产物），按固定帧网格切片并缓存 Sprite。
/// 帧网格：X = 108x108，Zero = 107x107；行优先排列，尾部全透明格自动剔除。
/// Unity 纹理 Y 轴向上、Godot/PIL 向下，切片时必须做行翻转。
/// </summary>
public static class BakedSpriteSheet
{
    /// <summary>像素/世界单位。丝之歌待实测，默认沿用空洞骑士的 100。</summary>
    public const float PixelsPerUnit = 100f;

    private static ManualLogSource _log;
    private static string[] _resourceNames;
    private static readonly Dictionary<string, Sprite[]> SpriteCache = new Dictionary<string, Sprite[]>();
    private static readonly Dictionary<string, Texture2D> TextureCache = new Dictionary<string, Texture2D>();

    public static void Initialize(ManualLogSource log)
    {
        _log = log;
        _resourceNames = typeof(BakedSpriteSheet).Assembly.GetManifestResourceNames();
        _log.LogInfo($"BakedSpriteSheet init: {_resourceNames.Length} embedded resources.");
    }

    /// <summary>每帧的像素边长（身体精灵表都是正方形帧）。</summary>
    public static int FrameSize(CharacterId id) => id == CharacterId.X ? 108 : 107;

    /// <summary>
    /// 按具体文件返回帧尺寸（宽/高）。Code Red 的 Zero 攻击精灵帧尺寸和身体
    /// 完全不同：身体是 107x107，但三段斩是 131x130、空斩 138x130、
    /// 雷神掌/波升剑 146x130。用统一 107 切图会把相邻帧混进来产生乱码贴图。
    /// </summary>
    private static bool TryFrameSizeForFile(string relativePath, out int fw, out int fh)
    {
        fw = fh = 0;
        string name = Path.GetFileName(relativePath);

        // 【2026-12-03 裸X下劈】X6 Shadow Armor Jump Zero Saber 8 帧，
        // 工作台导出的是 107x107 容器（脚底 y=78），不能按 X 默认 108 切，
        // 否则每帧切偏 1px 逐帧累积错位。必须先于通用 "_X_" 规则命中。
        if (name == "spr_pla_X_shadow_downslash.png") { fw = fh = 107; return true; }
        // 【2026-12-04 终极甲下劈】Jump Zero Saber 9 帧，工作台 107x107 容器（脚底 y=78），
        // 同裸X下劈，不能按 X 默认 108 切。必须先于通用 "_X_" 规则命中。
        if (name == "spr_pla_X_ult_downslash.png") { fw = fh = 107; return true; }
        // 【2026-12-07 猎鹰甲下劈】工作台合成 8 帧，107x107 容器（脚底 y=90），
        // 按帧序 [0,1,2,3,4,5,5,6] 烘焙，必须同样先于通用 "_X_" 规则命中。
        if (name == "spr_pla_X_falcon_downslash.png") { fw = fh = 107; return true; }

        // 【v62 普通X天星击方向/截断修复】O3 完整宽 117px，108 帧格必然切两端。
        // 本表单独用 128 宽帧格（高仍 108，FootPivotY 不变），3列×3行=384x324。
        if (name == "spr_pla_X_nova_strike.png") { fw = 128; fh = 108; return true; }
        // X 全部 108x108
        if (name.Contains("_X_")) { fw = fh = 108; return true; }

        // 【X6 原版攀墙斩/行走斩·2026-12-01 切帧错位根治】
        // 从 ROCK_X6.DAT 解出的 X6_Zero.png row23/29 是**变宽帧紧密排列**
        // （实测帧宽 29~92px 不等），旧代码用 66/58 固定宽在 C# 侧硬切，
        // 切线落在角色/大扇形中间 → 实机"矩形里滚动播放的错乱人偶+巨大扇形"。
        // 正解：bake_x6_zero_attacks.py 已按内容段逐帧切出并居中 pad 到
        // 统一 92 宽画布（攀墙 15 帧 / 行走 18 帧），此处按画布宽切片即可。
        // 【2026-12-02 攀墙斩最终版】回归 X6 原版合成帧，只取后 8 帧挥剑
        // （前 7 帧贴墙 idle 混进攻击序列才是"鬼畜"根因）。单层，无剑光叠加层。
        if (name == "spr_pla_Zero_wall_slash.png") { fw = 92; fh = 70; return true; }
        // 【2026-12-01 用户手绘行走斩】base1_quantized：14 帧 107x107，帧内已含剑光，
        // 与跑姿同一坐标系（脚底 y≈77），切帧尺寸必须与 FrameSize(Zero)=107 一致。
        if (name == "spr_pla_Zero_run_slash.png") { fw = 107; fh = 107; return true; }
        // 【相位表】14列(起始腿相位) x 8行(挥剑进度)，每格136x107。
        // 136 宽是为了完整容纳最宽剑光（右缘 125 < 136，不再被切平）；
        // 人偶质心固定在画布正中 x=68，pivot.x=0.5，屏幕位置与旧 107 宽版一致。
        if (name == "spr_pla_Zero_run_slash_phasegrid.png") { fw = 136; fh = 107; return true; }

        // 【2026-12-01 第12次纠错·三段斩贴图错误根因】
        // air_slash_land.png 是 321x321 = 3x3 的 **107x107** 网格（收招 8 帧）；
        // air_slash.png 才是 260x328 的 65x82 网格（4x4）。
        // 旧规则 `name.Contains("air_slash")` 把 air_slash_land 也切成 65x82，
        // 身体帧被切碎 → 用户截图1/2/3 的"巨大月牙+身体竖条"。必须先排除 land。
        if (!name.Contains("Saber_") && name == "spr_pla_Zero_air_slash_land.png")
        { fw = 107; fh = 107; return true; }
        // 【源码铁证】Zero 空斩身体帧是 65x82（EntityPlayer_Zero.tscn
        // SpriteFrames/Air_slash 的 7 个 AtlasTexture region 全是 65x82）。
        if (!name.Contains("Saber_") && name.Contains("air_slash")) { fw = 65; fh = 82; return true; }

        // Zero 身体精灵 + 身体攻击帧（Attacks/ 下非 Saber_ 文件，都是 107x107 网格）
        if (!name.Contains("Saber_")) { fw = fh = 107; return true; }

        // Zero 剑光叠加层（Attacks/Saber/*，按 EntityPlayer_Zero.tscn region 实测）
        // 【2026-11-30 铁证修正】必须先按 Saber_ 目录判断！旧代码让 "Saber_air_slash"
        // 被下面的 `name.Contains("air_slash")` 抢先命中切成 65x82（身体帧尺寸），
        // 而剑光层真实是 138x130 → 切帧错乱，这正是"Zero 跳跃攻击贴图错误"的根因。
        bool isSaber = name.Contains("Saber_");
        if (isSaber)
        {
            if (name.Contains("raijinshou") || name.Contains("hadengeki")) { fw = 146; fh = 130; return true; }
            // 【v114 火/电升龙特效】与现有上冲剑光同 140x130 网格、center pivot，
            // 走同一套 overlay 对齐机制；文件名含 uppercut 已命中本分支，无需额外规则。
            if (name.Contains("uppercut") || name.Contains("spin")) { fw = 140; fh = 130; return true; }
            if (name.Contains("air_slash") || name.Contains("3_hit")) { fw = 138; fh = 130; return true; }
            fw = 131; fh = 130;   // Saber_swing_1/2/3, up_slash, dash_slash, down_thrust, crouch_slash
            return true;
        }
        // 非 Saber 的 air_slash 已在上面优先命中；这里只剩通用身体帧。
        fw = 107; fh = 107;   // 其余身体帧（含 3_hit.png）
        return true;
    }

    /// <summary>
    /// 角色在单帧内的实际像素高度（实测：X≈46px，Zero≈47px），
    /// 帧画布留有大量透明边距，不能用整帧高度当角色高度。
    /// </summary>
    public static float CharacterHeightPx(CharacterId id) => id == CharacterId.X ? 46f : 47f;

    /// <summary>
    /// 角色脚底在帧内的相对高度（从帧底算起，0=帧底，1=帧顶）。
    /// 实测 X 脚底约在帧顶 y=81/108 → 距帧底 27/108 ≈ 0.25；Zero 约 0.26。
    /// </summary>
    public static float FootPivotY(CharacterId id) => id == CharacterId.X ? 0.25f : 0.26f;

    /// <summary>取某角色某动画的全部帧；找不到时返回空数组，调用方应回退到 idle。</summary>
    public static Sprite[] Get(CharacterId id, string anim)
    {
        string key = id + ":" + anim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string fileName;
        if (!TryMapFile(id, anim, out fileName))
        {
            _log?.LogDebug($"No sprite mapping for {key}");
            return Array.Empty<Sprite>();
        }

        string resourceName = ResolveResource(id, fileName);
        if (resourceName == null)
        {
            _log?.LogWarning($"Embedded resource missing: {id}/{fileName}");
            return Array.Empty<Sprite>();
        }

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        int fw, fh;
        if (!TryFrameSizeForFile(fileName, out fw, out fh)) { fw = fh = FrameSize(id); }
        Sprite[] frames = Slice(tex, fw, fh, key, id);
        frames = RemapFrames(frames, id, anim);
        // 【v71 裸X下蹲浮空根治】crouch.png 首格(c0)是起手过渡帧，脚底比正式蹲姿低约2px；
        // Slice 用首格算出统一 pivot(≈0.231) → 显示帧(r0c1/r0c3)渲染时脚底上浮。
        // 改用与 idle 完全相同的脚底基准 FootPivotY(X)=0.25，蹲/蹲射与站立脚底齐平。
        // 仅命中裸X(CharacterId.X)的 crouch 三态，其它角色/装甲不受影响。
        if (id == CharacterId.X
            && (anim == Anim.Crouch || anim == Anim.CrouchShoot || anim == Anim.CrouchChargeShot))
            frames = RebuildPivotY(frames, FootPivotY(CharacterId.X));
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded {key}: {frames.Length} frames from {Path.GetFileName(fileName)} ({fw}x{fh})");
        return frames;
    }

    /// <summary>
    /// 【Code Red 1:1】换人入场 Spawn 帧表，按 Godot SpriteFrames 的原始帧号索引。
    ///
    /// Godot 的 Spawn 动画用 AtlasTexture 引用网格格，含重复尾帧：
    ///   X: Godot 帧 0..16 → grid 0..16；帧 17 → grid13；18 → grid14；19 → grid15；20..28 → grid15。
    ///   Zero: Godot 帧 0..12 → grid 0..12；帧 13..15 → grid12；16 → grid13；17 → grid14。
    /// 烘焙 PNG 只有有效格（X 17 格 / Zero 15 格），这里按上表映射还原 Godot 帧号，
    /// 使 Code Red 的 Switch_In 抽样帧号（X 3/5/18/19、Zero 4/6/8/10/13/15）能直接索引。
    /// 返回数组长度 = Godot Spawn 帧数（X 29 / Zero 18）。
    /// </summary>
    public static Sprite[] GetSpawnFrames(CharacterId id)
    {
        string key = id + ":spawn_godot";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        // 先拿烘焙的原始网格帧（Get 走的切片）
        Sprite[] grid = Get(id, Anim.Spawn);
        if (grid == null || grid.Length == 0) return Array.Empty<Sprite>();

        int[] map;
        if (id == CharacterId.X)
        {
            // Godot 帧 0..28 → grid 索引
            map = new int[29];
            for (int i = 0; i <= 16; i++) map[i] = i;
            map[17] = 13; map[18] = 14; map[19] = 15;
            for (int i = 20; i <= 28; i++) map[i] = 15;
        }
        else
        {
            // Godot 帧 0..17 → grid 索引（SubResource 1..15 = grid0..14，13/14/15 重复 grid12）
            map = new int[18];
            for (int i = 0; i <= 12; i++) map[i] = i;
            map[13] = 12; map[14] = 12; map[15] = 12;
            map[16] = 13; map[17] = 14;
        }

        var result = new Sprite[map.Length];
        for (int i = 0; i < map.Length; i++)
            result[i] = grid[Mathf.Clamp(map[i], 0, grid.Length - 1)];

        // 【2026-12-04 回退】上一版对 result 调用 RebuildWithFootPivot 逐帧重算 pivot，
        // 实机导致「换人特效消失 + 换人时人物一起消失」。根因：Sprite.Create 重建时
        // PixelsPerUnit/scale 改了 ppu、且 pivot.y 用 (bottom+0.5)/h 与 Slice 的
        // FootPivotY 坐标系不一致 → 帧整体位移/缩放失控。这里恢复用 Slice 原始
        // pivot 的帧（与已验证可用的 idle/run 同一坐标基准），不再重建。
        SpriteCache[key] = result;
        _log?.LogInfo($"Built {key}: {result.Length} Godot-mapped frames from {grid.Length} grid frames (native Slice pivot)");
        return result;
    }

    /// <summary>
    /// 【v67】换终极甲专用的完整17帧入场序列：光束 → 能量球 → 蓝X蹲起 → 白闪 → 金甲登场。
    /// 素材 spr_pla_X_ult_entry14.png 整组取自用户提供的完整 X4 终极甲精灵图
    /// (tools/x6_work/sheets_clean/X4_Ultimate.png) 的首行 Intro/Teleport 17 帧
    /// (assets/baked/armors/x4_ultimate_r1/b00/f00..f16)，逐帧按内容脚底对齐到 108 容器 y=95；
    /// 不再混用 X6 spawn / ultimate armor spawn。文件名含 "_X_" → 108x108 切格；
    /// 时序由 HeroVisualController 的专门时间表驱动。
    /// </summary>
    public static Sprite[] GetUltimateEntry14Frames()
    {
        const string src = "x/spr_pla_X_ult_entry14.png";
        string outKey = CharacterId.X + ":file:" + src + ":footpivot";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(outKey, out cached) && cached != null && cached.Length > 0)
            return cached;
        var raw = GetFramesByFile(CharacterId.X, src);
        // 【v75】终极甲悬空根治：Slice 用首帧 f00 的 alpha 内容算统一 pivot.y。
        // 12 帧里 f00 是"球中白影"、f02 是"球中蓝X"，球体 alpha 底比人物脚底低
        // (v70 时代 f00 底=95；v73 为对齐人物脚底把 f00 下移到 106) → Slice 首帧
        // pivot.y 从 ~0.12 掉到 ~0.009，全体 12 帧渲染时人物上浮约 11px(实机严重悬空)。
        // 正解：不改 PNG，改 pivot —— 固定到人物脚底基准(PIL y≈94 → 距帧底14px
        // → 14/108≈0.13)，与 idle 的 FootPivotY 同为"脚底锚到碰撞盒底"口径。
        // RebuildPivotY 保留 rect/ppu，v71 已验证安全(不同于被回退的 RebuildWithFootPivot)。
        var frames = RebuildPivotY(raw, 14f / 108f);
        SpriteCache[outKey] = frames;
        _log?.LogInfo($"UltEntry: fixed foot pivot {14f / 108f:0.000} on {frames.Length} frames");
        return frames;
    }

    /// <summary>
    /// 【v68】旧的 v66 终极甲入场 14 帧（能量球→蓝X→白闪→金甲，X6 spawn 混拼版）。
    /// 供换甲动画开关切回"之前的"动画用；素材从 v67 前的备份恢复为独立文件，
    /// 与新的 17 帧 X4 原版并存。文件名含 "_X_" → 108x108 切格。
    /// </summary>
    public static Sprite[] GetUltimateEntryLegacy14Frames()
        => GetFramesByFile(CharacterId.X, "x/spr_pla_X_ult_entry_legacy14.png");

    /// <summary>
    /// 【PS1 全套盔甲】从 assets/baked/armors/&lt;armor&gt;/&lt;anim&gt;.png 加载帧。
    /// 这些 PNG 来自 Spriters Resource 的 X5/X6 精灵表，逐帧按连通域原 bbox 裁切，
    /// 每帧固定在 96x96 网格、角色脚底对齐网格底边（PIL 坐标顶行为0）。
    /// Unity ImageConversion.LoadImage 把 PNG 顶行放在纹理顶(v=1)，GetPixels 数组从底行开始，
    /// 因此横向条带的第 i 帧 rect = (i*96, 0, 96, 96)，脚底在纹理 y=0 → pivot.y 取小值。
    /// 找不到时返回空数组，调用方回退到 Code Red 原资源。
    /// </summary>
    public static Sprite[] GetArmorFrame(ArmorId kind, string anim)
    {
        string armor = ArmorRegistry.Get(kind).ArmorResource;
        if (string.IsNullOrEmpty(armor)) return Array.Empty<Sprite>();
        string key = "armor:" + armor + ":" + anim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string suffix = ".Assets.armors." + armor + "." + anim + ".png";
        string resourceName = _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName == null)
        {
            _log?.LogDebug($"Armor frame not found: {key} (suffix {suffix})");
            return Array.Empty<Sprite>();
        }

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        // 【2026-12-05 第七轮·天星击 F7 完整光束】PS1 b16 cell7 是 108px 宽长光束，
        // 96px 网格必然切掉尾端。nova_strike 条带改为 128px 格（其它条带仍 96px），
        // 人物固定在格内 x=77，pivot.x=78/128 → 人物相对原点仍是 -1px，与普通帧一致。
        bool novaWide = string.Equals(armor, "ultimate", System.StringComparison.OrdinalIgnoreCase)
                        && anim == Anim.NovaStrike && tex.width % 128 == 0;
        // 【2026-12-09 v4 影甲光剑截断根治】影甲含月牙的挥剑条带 tile 最宽 102px，
        // 96 格按人物中心对齐会把右侧月牙推出边界被裁。这批条带改 128 格烘焙，
        // 人物钉在格内 x≈48（月牙向右完整落在格内），pivot.x=48/128。
        bool shadowSaberWide = string.Equals(armor, "shadow", System.StringComparison.OrdinalIgnoreCase)
                               && (anim == Anim.Charge || anim == Anim.ChargeJump || anim == Anim.ChargeWall
                                   || anim == "charge_jump" || anim == "charge_wall" || anim == "shoot_charged"
                                   || anim == Anim.NovaStrike || anim == "jump_zero_saber" || anim == "wall_zero_saber"
                                   || anim == "magna_blade")
                               && tex.width % 128 == 0;
        // 【2026-12-09 v15 贴墙光剑截断根治】charge_wall/wall_zero_saber 剑光在左、
        // 原图 tile 最宽 99px，128 格 + body_x=48 时左侧仅 48px → 裁掉 51px。
        // v15 用 cell=160 + body_x=104 重烘焙（左侧 104px 容纳完整剑光，朝向不变）。
        bool shadowWallSaber160 = string.Equals(armor, "shadow", System.StringComparison.OrdinalIgnoreCase)
                                  && (anim == Anim.ChargeWall || anim == "charge_wall"
                                      || anim == "wall_zero_saber")
                                  && tex.width % 160 == 0;
        const int CELL = 96;
        int cell = shadowWallSaber160 ? 160 : (novaWide || shadowSaberWide) ? 128 : CELL;
        int cols = tex.width / cell;
        // 【2026-12-04 腿沉地修复】实测 PS1 条带全部帧的脚底像素落在 y=96（网格最底行），
        // Unity 纹理底 y=0，故脚底锚点应为 0（或贴底极小值）。旧值 0.06 让脚底比锚点低
        // 0.06*96≈5.8px，直接表现为「部分腿到地面下面」。
        // 注意：不能改 0 之后又逐帧动态算——PS1 烘焙已统一脚底，固定小值即可。
        // 【2026-12-06 尾焰对齐】尾焰特效按"喷口锚在格心"烘焙，必须用中心 pivot，
        // 否则仍沿用人物脚底 pivot(0.005)，喷口会整体下移约 0.48 世界单位。
        bool thrusterFx = !string.IsNullOrEmpty(anim)
                          && anim.StartsWith("thruster", System.StringComparison.OrdinalIgnoreCase);
        // 128 格 pivot：终甲 nova 人物在 x78→78/128；影甲挥剑人物在 x48→48/128（=普通 0.5*96 的屏幕位置）
        float pivotX = shadowWallSaber160 ? 104f / 160f
                     : novaWide ? 78f / 128f
                     : shadowSaberWide ? 48f / 128f
                     : 0.5f;
        var pivot = thrusterFx
            ? new Vector2(0.5f, 0.5f)
            : new Vector2(pivotX, 0.005f);
        // 【2026-12-05 第七轮·下蹲单点攻击前后移动根治】新增证据：终极甲
        // crouch f1 与 crouch_shoot f1 的「人物本体」alpha 模板 31x56 匹配 score=1.0，
        // 但匹配位置由 x=20 变成 x=16 —— 身体确实整体左移 4px（此前只看整体 bbox
        // 中心 46.5→47.0 被枪口右伸抵消，属于错口径）。这里只对终极甲 crouch_shoot
        // 做 +4px 渲染补偿（pivot.x -= 4/96），使身体回到 crouch 的 x=20；枪口同时
        // 前移 4px，反而与源码 Crouch muzzle=(28,6) 的落点更接近。裸 X 两帧身体
        // 模板位置完全相同（x=20），不做任何补偿。
        if (string.Equals(armor, "ultimate", System.StringComparison.OrdinalIgnoreCase)
            && anim == Anim.CrouchShoot && !novaWide)
            pivot.x -= 4f / CELL;
        // 【v29 蹲/蹲射、贴墙/墙射前后移动根治】逐帧 alpha 模板匹配实测：
        //  · falcon crouch f1 与 crouch_shoot f1 的身体差 4px（射击帧身体整体偏左）
        //  · shadow crouch f0 与 crouch_shoot f1 的身体差 6px
        //  · falcon wallcling f3 与 wallcling_shoot f3 差 4px（射击帧身体偏右）
        //  · shadow wallcling f3 与 wallcling_shoot f3 差 7px
        // 不补偿则每次开枪身体左右跳一下（用户：下蹲攻击前后移动 / 攀墙鬼畜）。
        // 用 pivot.x 平移渲染位置：身体偏左→pivot 减小；身体偏右→pivot 增大。
        if (string.Equals(armor, "falcon", System.StringComparison.OrdinalIgnoreCase))
        {
            if (anim == Anim.CrouchShoot) pivot.x -= 4f / CELL;
            else if (anim == Anim.WallClingShoot) pivot.x += 4f / CELL;
        }
        else if (string.Equals(armor, "shadow", System.StringComparison.OrdinalIgnoreCase))
        {
            if (anim == Anim.CrouchShoot) pivot.x -= 6f / CELL;
            else if (anim == Anim.WallClingShoot) pivot.x += 7f / CELL;
        }
        var list = new List<Sprite>(cols);
        for (int c = 0; c < cols; c++)
        {
            var rect = new Rect(c * cell, 0, cell, CELL);
            var sp = Sprite.Create(tex, rect, pivot, PixelsPerUnit, 0, SpriteMeshType.FullRect);
            list.Add(sp);
        }
        SpriteCache[key] = list.ToArray();
        _log?.LogInfo($"Loaded {key}: {list.Count} frames ({tex.width}x{tex.height})");
        return SpriteCache[key];
    }

    /// <summary>
    /// 【2026-12-04 取帧链路】终极甲 PS1 条带的裸 X 语义重映射。
    ///
    /// PS1 大图每条带是「标签下方整行」：run 含 WalkStart(0-1)+Loop(2-14)，
    /// dash 含 Loop(2-4)+End(5-8)，jump 是起跳→落地完整 8 帧弧线，shoot 前 3 帧只有腿在动。
    /// 裸 X 早期正是靠 RemapFrames 跳过起步/剥收尾/重复保持帧修好同类问题；
    /// 这里只对 Ultimate 补上同一层，其他盔甲条带未经逐帧验收，保持原样。
    ///
    /// 帧号均为「条带内本地索引」（已按 PLAN 切掉相邻标签）：
    ///   shoot      素材层已烘焙 6 帧（2026-12-05）：腰以下恒取 PS1 c0、上半身末两帧取
    ///               c3/c4 原版后坐；本层 return src，不再 [0,0,0,0,3,4] 重复帧。
    ///   run        [2..14]        ← 跳过 WalkStart 0-1（对齐裸 X Run 从 region 2 起）
    ///   run_shoot  [2..14]        ← 同上
    ///   dash       [0,1]          ← 【2026-12-04 二次纠错】f0/f1 像素差仅 30454（同一姿势），
    ///                               f1→f2 差 252720（身体展开宽度 52→56px）才是左右跳变源。
    ///                               取 [0,1] 两帧近同帧循环，彻底去掉宽度跳变。
    ///   jump       [0,1,2,3]      ← 上升段（裸 X Jump 4 帧）
    ///   fall       [4,5,6,7]      ← 下落段（裸 X Fall 4 帧，同一条 jump.png）
    ///   wallcling  [0,1,2,3]      ← 蹬墙跳身体 4 帧 once（2026-12-05 用户实证：
    ///                               第 4 帧 c3 与 Wallslide 同帧，裸 X 对应 idx3，
    ///                               旧代码剥掉它导致普通 X / 甲 X 都缺 1 帧）
    ///   wallslide  [3]            ← 【2026-12-04】下滑是单帧循环（裸 X WallSlide 单帧），
    ///                               旧代码让 WallSlide 复用 wallcling 4 帧 → 攀墙抽搐。
    ///   crouch     [1]            ← 全蹲单帧，剥掉 f0 半蹲过渡帧（裸 X Crouch 单帧）
    ///   crouch_shoot [1]          ← 同上，剥掉过渡帧
    ///   jump_shoot [0..3]         ← 【2026-12-04 本轮】b06 ShootJump 上升 4 帧
    ///   fall_shoot [4..7]         ← 同条带下落 4 帧（不能用 fall_shoot.png 的落地站姿）
    ///   wallslide_shoot [1]       ← 倾斜下滑帧（f0 是竖直站立帧，上一版取错）
    /// </summary>
    private static Sprite[] ArmorRemapUltimate(Sprite[] src, string armorAnim)
    {
        if (src == null || src.Length == 0) return src;

        int[] order;
        switch (armorAnim)
        {
            case "shoot":
                // 【2026-12-09 用户定稿】终极甲射击 = 影甲同款口径：素材层烘焙原版
                // b02 c0-c3 四帧逐帧 + 本体脚底中心对齐（起手→射击→射击→收枪）。
                // 旧版「腿固定 c0 + 上身 c1/c2 循环」合成 6 帧 = 帧逻辑对了但实际帧不对，弃用。
                // 这里 return src 不重复帧；4 帧/12fps，ArmorAdjustedFps 按 reference=6
                // 自动换算保持原版时长，与裸 X、影甲同速。
                return src;
            case "run":
            case "run_shoot":
                if (src.Length <= 2) return src;
                order = new int[src.Length - 2];
                for (int i = 0; i < order.Length; i++) order[i] = i + 2;
                break;
            case "dash":
                // f0/f1 近同帧（diff 30454），f1→f2 才是身体宽度跳变(52→56px)。
                order = new[] { 0, 1 };
                break;
            case "dash_skid":
                // 【2026-12-09 v8】三甲冲刺刹车单独烘焙自 PS1 Dash End 官方段，
                // 不再复用 dash 循环帧。素材层已是完整起身序列，这里原样播。
                return src;
            case "dash_shoot":
                // 【2026-12-05 冲刺射击抽搐根治】X6 原版 Dash_shoot 只有 2 帧
                // (x6_x.json: region 216,216 / 324,216, loop=True, 16fps)；
                // PS1 大图 dash_shoot.png 烘焙了 b05 c11-19 共 9 帧（含起手/伸展/
                // 起身/站立收尾），ArmorAdjustedFps 按 9 帧把 fps 提到 72→clamp60，
                // 9 帧里又有近同帧(f0≈f1/f3≈f4) → 实机"冲刺射击人物抽搐/帧重复"。
                // 取与裸 X region 对应的前 2 帧(c11/c12)循环，reference=2 保持 16fps。
                order = new[] { 0, 1 };
                break;
            case "jump":
                order = new[] { 0, 1, 2, 3 };
                break;
            case "fall":
                order = new[] { 4, 5, 6, 7 };
                break;
            case "wallcling":
                // 2026-12-05：用户确认静止抓墙组实际是蹬墙跳，正常 4 帧；
                // 第 4 帧 c3 与 Wallslide 同姿势，裸 X 对应 idx3，旧代码漏掉。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "wallslide":
                order = new[] { 3 };
                break;
            case "wallcling_shoot":
                // 【2026-12-05 攀墙错帧根治】切帧 PLAN 已按标签白字起点重切：
                // Shoot+Wall Cling = b07 c7-c10（旧 c8-c11 缺开头 c7、末尾 c11 串段）。
                // 4 帧全取：f0/c7 正面贴墙起手 → f1/c8 斜身 → f2/c9、f3/c10 斜身射击。
                // 用户确认"贴墙射击正常 4 帧"，不再剥帧。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "wallslide_shoot":
                // 【2026-12-05 攀墙错帧根治】用户确认下滑射击应取绝对格 c10 那一帧
                // （斜身贴墙射击）。c10 属 Shoot+Wall Cling 条带(c7-c10)的 f3，
                // 故 GetUltimateRemappedFrame 把 wallslide_shoot 重定向到 wallcling_shoot.png，
                // 这里取 f3 = 绝对格 c10。不要再取 c11-c13（Shoot+Wall Kick 段，
                // f0/c11 是正面贴墙站姿 = 用户说的"站立帧"）。
                order = new[] { 3 };
                break;
            case "jump_shoot":
                // 【2026-12-04 本轮纠错】PS1 b06 ShootJump 共 8 帧（cell11-18），
                // 是完整空中射击弧线；裸 X JumpShoot 只有 4 帧（jump.png idx4-7）。
                // 取前 4 帧 = 上升段，后 4 帧交给 fall_shoot，两者都以 20fps 播完，
                // 不再因为 8 帧被 ArmorAdjustedFps 提到 40fps 而早早停在 f7 站姿。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "fall_shoot":
                // 注意：素材源仍是 jump_shoot.png（见 GetUltimateRemappedFrame），
                // 不能直接取 fall_shoot.png——那 3 帧是 b06 ShootLand 落地站姿，
                // 正是用户实机"空中攻击显示站立帧"的来源。
                order = new[] { 4, 5, 6, 7 };
                break;
            case "crouch":
            case "crouch_shoot":
                order = new[] { 1 };
                break;
            default:
                return src;
        }

        var list = new List<Sprite>(order.Length);
        foreach (int idx in order)
            if (idx >= 0 && idx < src.Length) list.Add(src[idx]);
        return list.Count > 0 ? list.ToArray() : src;
    }

    /// <summary>
    /// 终极甲专用取帧入口：先走 PS1 大图 GetArmorFrame，再套 ArmorRemapUltimate。
    /// "fall" 与 "jump" 共用 jump.png；"wallslide" 与 "wallcling" 共用 wallcling.png，
    /// 缓存 key 分开，避免两段互相污染。
    /// </summary>
    public static Sprite[] GetUltimateRemappedFrame(string armorAnim)
    {
        string cacheKey = "armor:ultimate:remapped:" + armorAnim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(cacheKey, out cached) && cached != null && cached.Length > 0)
            return cached;

        // fall_shoot 与 fall 同理：PS1 的 fall_shoot.png 是 ShootLand（落地站姿），
        // 空中下落射击必须复用 jump_shoot.png 的后半段由 remap 切出。
        // 【2026-12-05 攀墙错帧根治】用户确认下滑射击取绝对格 c10（斜身贴墙射击帧），
        // 该帧在重切后的 Shoot+Wall Cling 条带(c7-c10)里 = f3。
        // wallslide_shoot.png 现在是 c11-c13（Shoot+Wall Kick 段，含正面站姿），
        // 故重定向到 wallcling_shoot.png，由 ArmorRemapUltimate 的 wallslide_shoot 分支取 f3。
        string file = armorAnim == "fall" ? "jump"
                    : armorAnim == "fall_shoot" ? "jump_shoot"
                    : armorAnim == "wallslide" ? "wallcling"
                    : armorAnim == "wallslide_shoot" ? "wallcling_shoot"
                    : armorAnim;
        Sprite[] raw = GetArmorFrame(ArmorId.Ultimate, file);
        if (raw == null || raw.Length == 0) return Array.Empty<Sprite>();

        Sprite[] mapped = ArmorRemapUltimate(raw, armorAnim);
        SpriteCache[cacheKey] = mapped;
        _log?.LogInfo($"Remapped ultimate {armorAnim}: {raw.Length} -> {mapped.Length} frames");
        return mapped;
    }

    /// <summary>
    /// 【2026-12-05 猎鹰甲取帧层】X5 Falcon 的裸 X 语义重映射，与终极甲同一层、同一口径。
    ///
    /// v2 条带已按标签白字起点重切（_diag/build_falcon_strips_v2.py），本层负责把 PS1
    /// 帧序重排成裸 X 的"起步/循环/收尾"语义，避免之前重犯的抖动：
    ///   shoot        素材层已合成 6 帧：腿固定 f0、上半身末两帧取 f3 后坐；
    ///                本层不再重复帧（v2 build_shoot_strip）。
    ///   run/run_shoot 剥掉 WalkStart 前 2 帧（对齐裸 X region 2 起）。
    ///   dash         [1,2]         ← f1/f2 像素差仅 1.1 万（近同帧），f0 是起手跳变。
    ///   dash_shoot   [3,4]         ← 同上，只取近同帧循环，避免 5 帧@40fps 鬼畜。
    ///   jump/fall    [0..3]/[3..6] ← 同一条带切上升/下落两段，各 4 帧对齐裸 X。
    ///   jump_shoot/fall_shoot       ← 同一条带 8 帧切前 4 / 后 4。
    ///   wallcling    [0,1,2,2]     ← X5 原生 3 帧，末帧重复一次对齐裸 X 4 帧循环。
    ///   wallslide    [2]           ← 下滑是单帧，不能用 3 帧抓墙循环。
    ///   wallslide_shoot [3]        ← 重定向到 wallcling_shoot.png 的最后一帧（贴墙斜身射击）。
    ///   crouch/crouch_shoot [1]    ← 剥掉半蹲过渡帧，只留全蹲（裸 X 单帧）。
    /// </summary>
    private static Sprite[] ArmorRemapFalcon(Sprite[] src, string armorAnim)
    {
        if (src == null || src.Length == 0) return src;
        int[] order;
        switch (armorAnim)
        {
            case "shoot":
                // 【2026-12-09 用户定稿】猎鹰甲射击 = 影甲同款口径：素材层烘焙原版
                // b02 c0-c3 四帧逐帧 + 本体脚底中心对齐。旧版「腿固定 + 上身 c3 后坐」
                // 合成 6 帧 = 帧逻辑对了但实际帧不对，弃用。这里 return src 不重复帧。
                return src;
            case "run":
                if (src.Length <= 2) return src;
                order = new int[src.Length - 2];
                for (int i = 0; i < order.Length; i++) order[i] = i + 2;
                break;
            case "run_shoot":
                if (src.Length <= 2) return src;
                order = new int[src.Length - 2];
                for (int i = 0; i < order.Length; i++) order[i] = i + 2;
                break;
            case "dash":
                order = new[] { 1, 2 };
                break;
            case "dash_shoot":
                order = new[] { 3, 4 };
                break;
            case "dash_skid":
                // 【2026-12-09 v8】b05 c5-c7 官方 Dash End，原样播一次。
                return src;
            case "jump":
                // jump.png 已按权威帧表烘焙 c0-c7（8 帧）。上升段取前 4 帧。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "fall":
                // 【2026-12-07 用户实测权威帧表】下落段取 c4-c7，once 锁末帧 index7=c7
                // （= _falcon_b06_all.png 的 c7 下落停顿帧）。旧 [3,4,5,6] 末帧 c6 半空张手。
                order = new[] { 4, 5, 6, 7 };
                break;
            case "jump_shoot":
                // jump_shoot.png 已重切为 c11-c17（7 帧）。上升射击取前 4 帧。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "fall_shoot":
                // 【2026-12-07 补回少的一帧】fall_shoot 复用 jump_shoot.png（c11-c17，7 帧）。
                // 旧 remap [4,5,6,7] 在 7 帧条带上 index7 越界 → 实际只 3 帧 = 用户说的"ShootLand 少一帧"。
                // 改取 [3,4,5,6] = c14-c17 四帧完整下落射击段。
                order = new[] { 3, 4, 5, 6 };
                break;
            case "wallcling":
                // 【2026-12-07 全链归位】wallcling.png 烘焙 c0-c3（4 帧），4 帧全取。
                // 旧 [0,1,2,2] 是 3 帧条带重复末帧凑 4 帧，现已真实 4 帧。
                order = new[] { 0, 1, 2, 3 };
                break;
            case "wallslide":
                order = new[] { 2 };
                break;
            case "wallcling_shoot":
                // 【v26 攀墙射击鬼畜根治】wallcling_shoot.png = ShootWall c7-c10（4 帧）。
                // f0=c7 是正面贴墙站姿（手未伸出），f1-f3=c8-c10 是斜身举枪。
                // v25 剥掉 f0 后仍鬼畜：3 帧@24fps 只有 0.125s，连发间隔 0.12s 会在
                // "窗口到期→RestartPose 从 f1 重播" 与 "窗口内保持" 之间反复横跳，
                // 每枪都在 f1/f2 间闪。X6 攀墙开火本就是一次性定格姿势，这里改为
                // 只取末帧 c10（f3）作为唯一射击帧：连发全程不重装、不重播、不闪帧。
                order = new[] { src.Length > 0 ? src.Length - 1 : 0 };
                break;
            case "wallslide_shoot":
                // 【2026-12-07 全链归位】wallslide_shoot.png = ShootWallKick c11-c13（3 帧），
                // 取末帧 index2=c13。旧 4 帧条带取 [3]=c13，条带缩短后 index3 越界 → 改 [2]。
                order = new[] { 2 };
                break;
            case "crouch":
                // 【2026-12-07 权威帧表】crouch.png 烘焙 c14-c15（纯蹲组）。
                // c14=半蹲过渡，c15=完整蹲下待机；裸 X Crouch 是单帧，所以取 f1=c15。
                order = new[] { 1 };
                break;
            case "crouch_shoot":
                // 【2026-12-07 权威帧表】crouch_shoot.png 烘焙 c16-c17（蹲射组）。
                // c16=半蹲射击过渡，c17=完整蹲下射击；单帧语义取 f1=c17。
                order = new[] { 1 };
                break;
            default:
                return src;
        }
        var list = new List<Sprite>(order.Length);
        foreach (int idx in order)
            if (idx >= 0 && idx < src.Length) list.Add(src[idx]);
        return list.Count > 0 ? list.ToArray() : src;
    }

    /// <summary>猎鹰甲专用取帧入口：PS1 v2 条带 + 裸 X 语义 remap。</summary>
    public static Sprite[] GetFalconRemappedFrame(string armorAnim)
    {
        string cacheKey = "armor:falcon:remapped:" + armorAnim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(cacheKey, out cached) && cached != null && cached.Length > 0)
            return cached;

        // 与终极甲同源：fall/fall_shoot 取 jump 条带后半段；
        // wallslide/wallslide_shoot 取抓墙条带的单帧（不取 WallKick 段）。
        // 【2026-12-07 权威帧表·全链归位】猎鹰 wallslide_shoot 不再重定向到 wallcling_shoot.png：
        // 按用户实测 ShootWallKick = c11-c13（已烘焙到 wallslide_shoot.png，3 帧），remap 取 f2=c13。
        // 终极甲仍沿用旧重定向（其 PLAN 不同），不要混改。
        string file = armorAnim == "fall" ? "jump"
                    : armorAnim == "fall_shoot" ? "jump_shoot"
                    : armorAnim == "wallslide" ? "wallcling"
                    : armorAnim;
        Sprite[] raw = GetArmorFrame(ArmorId.Falcon, file);
        if (raw == null || raw.Length == 0) return Array.Empty<Sprite>();
        Sprite[] mapped = ArmorRemapFalcon(raw, armorAnim);
        SpriteCache[cacheKey] = mapped;
        _log?.LogInfo($"Remapped falcon {armorAnim}: {raw.Length} -> {mapped.Length} frames");
        return mapped;
    }

    /// <summary>
    /// 【2026-12-09 v4 影甲鬼畜根治】X6 影甲与终极甲/猎鹰甲同层 remap。
    /// 影甲 PS1 条带是按官方整行切的（run 16f / dash 6f / jump 12f 一整条弧线），
    /// 若像 v3 那样直接 GetArmorFrame 裸播：jump 被 ArmorAdjustedFps 提到 3 倍速
    /// 播完整条弧线再从落地帧跳回起跳帧 = 用户实测「冲刺/跳跃/攀墙鬼畜」。
    /// 这里把长条带按裸 X 语义切成短循环：run 剥起步、jump 前段上升 / fall 后段下落、
    /// wallslide 单帧、crouch 单帧（素材层已是全蹲单帧不再剥）。
    /// </summary>
    private static Sprite[] ArmorRemapShadow(Sprite[] src, string armorAnim)
    {
        if (src == null || src.Length == 0) return src;
        int[] order;
        switch (armorAnim)
        {
            case "run":
            case "run_shoot":
                // 剥 WalkStart 前 2 帧，对齐裸 X 循环段（与终甲/猎鹰同口径）
                if (src.Length <= 2) return src;
                order = new int[src.Length - 2];
                for (int i = 0; i < order.Length; i++) order[i] = i + 2;
                break;
            case "dash":
                // 【2026-12-09 v14 冲刺截断根治】v13 用官方 46px 网格切 dash，
                // 但相邻帧间距<46px，人物跨格时被切成半截（cell2→comp2 右半缺、
                // cell5→comp4 左半缺）→ 实机仍截断+视觉前后微抖。
                // v14 烘焙改为按真实连通域整帧取图（bake_v14_assets.py）：
                // dash.png f0/f1 = 完整 Dash Loop comp2/comp3（w53/53、姿势近同）。
                // 正解仍与裸 X 同口径（reference=2）：只循环 2 帧。
                order = src.Length >= 2 ? new[] { 0, 1 } : new[] { 0 };
                break;
            case "dash_shoot":
                order = src.Length >= 2 ? new[] { 0, 1 } : new[] { 0 };
                break;
            case "dash_skid":
                // 【2026-12-09 v14】dash_skid.png f0-f2 = 完整 Dash End 连通域 5/6/7
                // （v8 官方格 cell6/7/8 会截断跨格人物），单独烘焙；原样播一次。
                return src;
            case "jump":
                // 【2026-12-09 v16 按官方标签分段——用户多次纠正后定案】
                // 烘焙脚本 bake_shadow_v3.py: add('jump','jump',[0..11],'Jump+Land')
                // 官方标签（图片上方文字）：Jump=f0-f7（上升+下落的完整跳跃弧线），
                // Land=f8-f11（着地段）。此前 v6/v11/v14/v15 全靠"看姿势"猜 f 边界，
                // 反复把 Land 段当下落、或按 46px 网格错位，从未按文字标签对齐。
                // 正解与裸 X / 猎鹰甲同口径：Jump 段前 4 帧 c0-c3 = 上升。
                order = src.Length >= 4 ? new[] { 0, 1, 2, 3 }
                                        : new[] { 0 };
                break;
            case "fall":
                // 【v16】按官方标签：Jump 段=f0-f7，下落取其后 4 帧 c4-c7（与裸 X /
                // 猎鹰甲 fall=[4,5,6,7] 完全一致）。Land 段 c8-c11 是着地，绝不进下落。
                // v15 的 [6,7,8,9] 混入 c8/c9 两个 Land 着地帧 = 用户实测「Land 加进下落」。
                order = src.Length >= 8 ? new[] { 4, 5, 6, 7 }
                      : new[] { src.Length - 1 };
                break;
            case "jump_shoot":
                // 【2026-12-10 v24 官方截图定案】用户亲自截图证明 c11 上方白字写的是
                // "Shoot + Jump"（不是 Land），红框 Shoot+Jump = c11-c18 共 8 帧。
                // 旧实现只烘焙 c12-c16 共 5 帧（漏 c11、c17、c18），根上错位。
                // v24 已重烘焙 jump_shoot.png = c11-c18（8 帧）。
                // 上升射击取前 4 帧（c11-c14，仍在上升/翻转前半段）。
                order = src.Length >= 8 ? new[] { 0, 1, 2, 3 }
                      : src.Length >= 3 ? new[] { 0, 1, 2 }
                      : new[] { 0 };
                break;
            case "fall_shoot":
                // 【2026-12-10 v24】复用同一条 jump_shoot.png（=c11-c18 8 帧）。
                // 官方截图：红框 Shoot+Jump 8 帧是空中翻滚射击；红框外第一格 c19
                // 上方标白色 *（星号），c19 起转入 Shoot+Land 落地站姿。
                // 用户："第 8 帧也是锁定帧"——下落射击用整条 8 帧的后半段
                // （c15-c18 = idx4-7），末帧 c18 即星号前的第 8 帧，播到即停。
                order = src.Length >= 8 ? new[] { 4, 5, 6, 7 }
                      : src.Length >= 5 ? new[] { 2, 3, 4 }
                      : new[] { src.Length - 1 };
                break;
            case "wallcling":
                order = new[] { 0, 1, 2, 3 };
                break;
            case "wallslide":
                // 下滑单帧，不循环 4 帧抓墙（历史抽搐根因）
                order = new[] { src.Length - 1 };
                break;
            case "wallcling_shoot":
                // 【v29 鬼畜根治】日志铁证旧版是 4->4 frames：连发每枪 RestartPose 从
                // c7 正面站姿重播 4 帧，和墙射窗口 0.12s 重合 → 每枪闪一下站姿。
                // X6 攀墙开火本就是一次性斜身姿势，只取末帧 c10（f3），全程不重播。
                order = new[] { src.Length - 1 };
                break;
            case "crouch":
                // v4 素材层已只剩全蹲单帧，这里不再剥
                return src;
            case "crouch_shoot":
                // 【v29】crouch_shoot.png = c17/c18 两帧（半蹲过渡 + 全蹲射击）。
                // 旧版 2->2 帧循环，半蹲/全蹲反复跳=用户说的“下蹲攻击鬼畜”。
                // 源码 Crouch_shoot 是一次性姿势，只取末帧 c18。
                order = new[] { src.Length - 1 };
                break;
            default:
                return src;
        }
        var list = new List<Sprite>(order.Length);
        foreach (int idx in order)
            if (idx >= 0 && idx < src.Length) list.Add(src[idx]);
        return list.Count > 0 ? list.ToArray() : src;
    }

    /// <summary>影甲专用取帧入口：PS1 v4 条带 + 裸 X 语义 remap。</summary>
    public static Sprite[] GetShadowRemappedFrame(string armorAnim)
    {
        string cacheKey = "armor:shadow:remapped:" + armorAnim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(cacheKey, out cached) && cached != null && cached.Length > 0)
            return cached;
        string file = armorAnim == "fall" ? "jump"
                    : armorAnim == "wallslide" ? "wallcling"
                    : armorAnim;
        // 【v19 用户铁证】影甲 fall_shoot.png 官方标签是 Shoot+Land（f17-f21）= 落地段，
        // 不是下落过程。下落射击必须复用 jump_shoot.png（Shoot+Jump f12-f16）的后半段。
        // v8 曾以为 fall_shoot.png 是“独立下落段”而取消重定向，实际又把 Land 帧塞回下落。
        if (armorAnim == "fall_shoot") file = "jump_shoot";
        Sprite[] raw = GetArmorFrame(ArmorId.Shadow, file);
        if (raw == null || raw.Length == 0) return Array.Empty<Sprite>();
        Sprite[] mapped = ArmorRemapShadow(raw, armorAnim);
        SpriteCache[cacheKey] = mapped;
        _log?.LogInfo($"Remapped shadow {armorAnim}: {raw.Length} -> {mapped.Length} frames");
        return mapped;
    }

    /// <summary>
    /// 【终极盔甲·Code Red 素材】X5 终极甲的 18 个动作，来自 Godot/Code Red 同一套
    /// 108 网格管线（assets/baked/x/Armor_parts/Ultimate_Armor/），语义已逐帧验收干净。
    /// 与裸 X 完全同坐标系（108 帧网格、脚底 pivot 0.25），复用 Slice() + RemapFrames()
    /// 保证缩放/落地对齐与裸 X 一致。PS1 表那条链路（GetArmorFrame）行号映射错+抠色残留，
    /// 终极甲不走它。
    ///
    /// anim → 文件名映射（Code Red 命名），未列出的 anim 返回空数组，调用方回退裸 X。
    /// </summary>
    // Godot 权威帧表 spr_frame_armor_foot_ult.tres 解析结果：
    // 每个动画 = "文件名|regionX|regionY;文件名|regionX|regionY;..."（region 108x108，Godot Y 向下）。
    // 【2026-12-03 纠错】终极甲图集与裸 X 的列数/顺序不同，Slice 的透明格剔除会让 grid 索引错位，
    // 套用裸 X RemapFrames 会抽错帧（"脸部空的"）+ Attack/Shoot 无 remap 表直接回退裸 X。
    // 正确做法：按此表逐帧用 (file, regionX, regionY) 精确取帧。
    private static readonly Dictionary<string, string> UltFrameTable = new Dictionary<string, string>
    {
            { "Climbing", "spr_pla_X_ultimate_armor_climb.png|108|0;spr_pla_X_ultimate_armor_climb.png|216|0;spr_pla_X_ultimate_armor_climb.png|324|0;spr_pla_X_ultimate_armor_climb.png|0|108;spr_pla_X_ultimate_armor_climb.png|108|108;spr_pla_X_ultimate_armor_climb.png|216|108;spr_pla_X_ultimate_armor_climb.png|324|108;spr_pla_X_ultimate_armor_climb.png|0|216" },
            { "Climbing_End", "spr_pla_X_ultimate_armor_climb.png|0|216;spr_pla_X_ultimate_armor_climb.png|108|216;spr_pla_X_ultimate_armor_climb.png|216|216;spr_pla_X_ultimate_armor_climb.png|324|216" },
            { "Climbing_Enter_Top", "spr_pla_X_ultimate_armor_climb.png|324|216;spr_pla_X_ultimate_armor_climb.png|216|216;spr_pla_X_ultimate_armor_climb.png|108|216" },
            { "Climbing_shoot", "spr_pla_X_ultimate_armor_climb.png|0|324;spr_pla_X_ultimate_armor_climb.png|108|324" },
            { "Crouch", "spr_pla_X_ultimate_armor_crouch.png|108|0" },
            { "Crouch_charge_shot", "spr_pla_X_ultimate_armor_crouch.png|0|108;spr_pla_X_ultimate_armor_crouch.png|216|108;spr_pla_X_ultimate_armor_crouch.png|216|108;spr_pla_X_ultimate_armor_crouch.png|216|108;spr_pla_X_ultimate_armor_crouch.png|216|108;spr_pla_X_ultimate_armor_crouch.png|216|108;spr_pla_X_ultimate_armor_crouch.png|324|108;spr_pla_X_ultimate_armor_crouch.png|0|216;spr_pla_X_ultimate_armor_crouch.png|0|108" },
            { "Crouch_in", "spr_pla_X_ultimate_armor_crouch.png|0|0;spr_pla_X_ultimate_armor_crouch.png|108|0" },
            { "Crouch_in_shoot", "spr_pla_X_ultimate_armor_crouch.png|216|0;spr_pla_X_ultimate_armor_crouch.png|324|0" },
            { "Crouch_shoot", "spr_pla_X_ultimate_armor_crouch.png|324|0" },
            { "Damage_heavy", "spr_pla_X_ultimate_armor_damage.png|108|108;spr_pla_X_ultimate_armor_damage.png|108|108" },
            { "Damage_light", "spr_pla_X_ultimate_armor_damage.png|0|0;spr_pla_X_ultimate_armor_damage.png|108|0;spr_pla_X_ultimate_armor_damage.png|0|108" },
            { "Dash", "spr_pla_X_ultimate_armor_dash.png|216|0;spr_pla_X_ultimate_armor_dash.png|324|0" },
            { "Dash_shoot", "spr_pla_X_ultimate_armor_dash.png|216|216;spr_pla_X_ultimate_armor_dash.png|324|216" },
            { "Dash_skid", "spr_pla_X_ultimate_armor_dash.png|0|108;spr_pla_X_ultimate_armor_dash.png|108|108;spr_pla_X_ultimate_armor_dash.png|324|108;spr_pla_X_ultimate_armor_dash.png|216|108;spr_pla_X_ultimate_armor_dash.png|216|108;spr_pla_X_ultimate_armor_dash.png|216|108;spr_pla_X_ultimate_armor_dash.png|324|108" },
            { "Dash_skid_shoot", "spr_pla_X_ultimate_armor_dash.png|0|324;spr_pla_X_ultimate_armor_dash.png|108|324;spr_pla_X_ultimate_armor_dash.png|324|324;spr_pla_X_ultimate_armor_dash.png|216|324;spr_pla_X_ultimate_armor_dash.png|216|324;spr_pla_X_ultimate_armor_dash.png|216|324;spr_pla_X_ultimate_armor_dash.png|324|324" },
            { "Dash_start", "spr_pla_X_ultimate_armor_dash.png|0|0;spr_pla_X_ultimate_armor_dash.png|108|0;spr_pla_X_ultimate_armor_dash.png|108|0" },
            { "Dash_start_shoot", "spr_pla_X_ultimate_armor_dash.png|0|216;spr_pla_X_ultimate_armor_dash.png|108|216;spr_pla_X_ultimate_armor_dash.png|108|216" },
            { "Dying", "spr_pla_X_ultimate_armor_damage.png|0|0" },
            { "Falling", "spr_pla_X_ultimate_armor_falling.png|0|0;spr_pla_X_ultimate_armor_falling.png|108|0;spr_pla_X_ultimate_armor_falling.png|216|0;spr_pla_X_ultimate_armor_falling.png|0|108" },
            { "Falling_shoot", "spr_pla_X_ultimate_armor_falling.png|108|108;spr_pla_X_ultimate_armor_falling.png|216|108;spr_pla_X_ultimate_armor_falling.png|0|216;spr_pla_X_ultimate_armor_falling.png|108|216" },
            { "Jump", "spr_pla_X_ultimate_armor_jump.png|0|0;spr_pla_X_ultimate_armor_jump.png|108|0;spr_pla_X_ultimate_armor_jump.png|216|0;spr_pla_X_ultimate_armor_jump.png|0|108" },
            { "Jump_shoot", "spr_pla_X_ultimate_armor_jump.png|108|108;spr_pla_X_ultimate_armor_jump.png|216|108;spr_pla_X_ultimate_armor_jump.png|0|216;spr_pla_X_ultimate_armor_jump.png|108|216" },
            { "Land", "spr_pla_X_ultimate_armor_land.png|0|0;spr_pla_X_ultimate_armor_land.png|108|0;spr_pla_X_ultimate_armor_land.png|216|0" },
            { "Land_shoot", "spr_pla_X_ultimate_armor_land.png|0|108;spr_pla_X_ultimate_armor_land.png|108|108;spr_pla_X_ultimate_armor_land.png|216|108" },
            { "Leave", "spr_pla_X_ultimate_armor_leave.png|0|0;spr_pla_X_ultimate_armor_leave.png|108|0" },
            { "Nova_Strike", "spr_pla_X_ultimate_armor_nova_strike.png|108|0;spr_pla_X_ultimate_armor_nova_strike.png|216|0;spr_pla_X_ultimate_armor_nova_strike.png|0|108;spr_pla_X_ultimate_armor_nova_strike.png|0|108;spr_pla_X_ultimate_armor_nova_strike.png|108|108" },
            { "Nova_Strike_Loop", "" },
            { "Run", "spr_pla_X_ultimate_armor_run.png|216|0;spr_pla_X_ultimate_armor_run.png|324|0;spr_pla_X_ultimate_armor_run.png|432|0;spr_pla_X_ultimate_armor_run.png|540|0;spr_pla_X_ultimate_armor_run.png|0|108;spr_pla_X_ultimate_armor_run.png|108|108;spr_pla_X_ultimate_armor_run.png|216|108;spr_pla_X_ultimate_armor_run.png|324|108;spr_pla_X_ultimate_armor_run.png|432|108;spr_pla_X_ultimate_armor_run.png|540|108;spr_pla_X_ultimate_armor_run.png|0|216;spr_pla_X_ultimate_armor_run.png|108|216;spr_pla_X_ultimate_armor_run.png|216|216;spr_pla_X_ultimate_armor_run.png|324|216" },
            { "Run_in", "spr_pla_X_ultimate_armor_run.png|0|0;spr_pla_X_ultimate_armor_run.png|108|0" },
            { "Run_in_shoot", "spr_pla_X_ultimate_armor_run.png|432|216;spr_pla_X_ultimate_armor_run.png|540|216" },
            { "Run_shoot", "spr_pla_X_ultimate_armor_run.png|0|324;spr_pla_X_ultimate_armor_run.png|108|324;spr_pla_X_ultimate_armor_run.png|216|324;spr_pla_X_ultimate_armor_run.png|324|324;spr_pla_X_ultimate_armor_run.png|432|324;spr_pla_X_ultimate_armor_run.png|540|324;spr_pla_X_ultimate_armor_run.png|0|432;spr_pla_X_ultimate_armor_run.png|108|432;spr_pla_X_ultimate_armor_run.png|216|432;spr_pla_X_ultimate_armor_run.png|324|432;spr_pla_X_ultimate_armor_run.png|432|432;spr_pla_X_ultimate_armor_run.png|540|432;spr_pla_X_ultimate_armor_run.png|0|540;spr_pla_X_ultimate_armor_run.png|108|540" },
            { "Saber_1", "spr_pla_X_ultimate_armor_saber.png|0|0;spr_pla_X_ultimate_armor_saber.png|108|0;spr_pla_X_ultimate_armor_saber.png|216|0;spr_pla_X_ultimate_armor_saber.png|324|0;spr_pla_X_ultimate_armor_saber.png|0|108;spr_pla_X_ultimate_armor_saber.png|108|108;spr_pla_X_ultimate_armor_saber.png|216|108" },
            { "Saber_Air", "spr_pla_X_ultimate_armor_saber.png|324|108;spr_pla_X_ultimate_armor_saber.png|0|216;spr_pla_X_ultimate_armor_saber.png|108|216;spr_pla_X_ultimate_armor_saber.png|216|216;spr_pla_X_ultimate_armor_saber.png|324|216;spr_pla_X_ultimate_armor_saber.png|0|324;spr_pla_X_ultimate_armor_saber.png|108|324" },
            { "Saber_Wall", "" },
            { "Spawn", "spr_pla_X_ultimate_armor_spawn.png|0|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0;spr_pla_X_ultimate_armor_spawn.png|108|0" },
            { "Special_attack_1", "spr_pla_X_ultimate_armor_special_attack.png|0|0;spr_pla_X_ultimate_armor_special_attack.png|108|0;spr_pla_X_ultimate_armor_special_attack.png|216|0;spr_pla_X_ultimate_armor_special_attack.png|0|108;spr_pla_X_ultimate_armor_special_attack.png|108|108" },
            { "Stand_in", "" },
            { "Stand_out", "" },
            { "Up_dash", "spr_pla_X_falling.png|216|0;spr_pla_X_skydash.png|0|0;spr_pla_X_skydash.png|108|0;spr_pla_X_skydash.png|216|0" },
            { "Victory", "spr_pla_X_ultimate_armor_victory.png|0|0;spr_pla_X_ultimate_armor_victory.png|108|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|216|0;spr_pla_X_ultimate_armor_victory.png|0|108;spr_pla_X_ultimate_armor_victory.png|108|108;spr_pla_X_ultimate_armor_victory.png|216|108;spr_pla_X_ultimate_armor_victory.png|0|216;spr_pla_X_ultimate_armor_victory.png|108|216;spr_pla_X_ultimate_armor_victory.png|216|216" },
            { "Wallcling", "spr_pla_X_ultimate_armor_walljump.png|0|0;spr_pla_X_ultimate_armor_walljump.png|108|0;spr_pla_X_ultimate_armor_walljump.png|216|0" },
            { "Wallcling_shoot", "spr_pla_X_ultimate_armor_walljump.png|216|108;spr_pla_X_ultimate_armor_walljump.png|108|0;spr_pla_X_ultimate_armor_walljump.png|0|216" },
            { "Walljump", "spr_pla_X_ultimate_armor_walljump.png|0|0;spr_pla_X_ultimate_armor_walljump.png|0|108;spr_pla_X_ultimate_armor_walljump.png|108|108" },
            { "Walljump_shoot", "spr_pla_X_ultimate_armor_walljump.png|216|108;spr_pla_X_ultimate_armor_walljump.png|216|216;spr_pla_X_ultimate_armor_walljump.png|324|216" },
            { "Wallslide", "spr_pla_X_ultimate_armor_walljump.png|324|0" },
            { "Wallslide_shoot", "spr_pla_X_ultimate_armor_walljump.png|108|216" },
            { "idle", "spr_pla_X_ultimate_armor_idle.png|0|0;spr_pla_X_ultimate_armor_idle.png|108|0;spr_pla_X_ultimate_armor_idle.png|0|108;spr_pla_X_ultimate_armor_idle.png|108|0" },
            { "idle_charge_shot", "spr_pla_X_ultimate_armor_shoot_idle.png|216|0;spr_pla_X_ultimate_armor_shoot_idle.png|108|108;spr_pla_X_ultimate_armor_shoot_idle.png|216|108;spr_pla_X_ultimate_armor_shoot_idle.png|216|108;spr_pla_X_ultimate_armor_shoot_idle.png|216|108;spr_pla_X_ultimate_armor_shoot_idle.png|216|108;spr_pla_X_ultimate_armor_shoot_idle.png|0|216;spr_pla_X_ultimate_armor_shoot_idle.png|0|0;spr_pla_X_ultimate_armor_shoot_idle.png|0|108" },
            { "idle_shoot", "spr_pla_X_ultimate_armor_shoot_idle.png|0|0;spr_pla_X_ultimate_armor_shoot_idle.png|108|0;spr_pla_X_ultimate_armor_shoot_idle.png|0|0;spr_pla_X_ultimate_armor_shoot_idle.png|0|0;spr_pla_X_ultimate_armor_shoot_idle.png|216|0;spr_pla_X_ultimate_armor_shoot_idle.png|0|108" },
    };

    // 我们的 Anim 常量 → Godot 终极甲动画名
    private static string UltAnimName(string anim)
    {
        switch (anim)
        {
            case Anim.Idle: return "idle";
            case Anim.IdleLowHp: return "idle";
            case Anim.Run: return "Run";
            case Anim.RunShoot: return "Run_shoot";
            case Anim.Jump: return "Jump";
            case Anim.JumpShoot: return "Jump_shoot";
            case Anim.Fall: return "Falling";
            case Anim.FallShoot: return "Falling_shoot";
            case Anim.Dash: return "Dash";
            case Anim.DashStart: return "Dash_start";
            case Anim.DashSkid: return "Dash_skid";
            case Anim.DashShoot: return "Dash_shoot";
            case Anim.Wall: return "Wallcling";
            case Anim.WallCling: return "Wallcling";
            case Anim.WallSlide: return "Wallslide";
            case Anim.WallClingShoot: return "Wallcling_shoot";
            case Anim.WallSlideShoot: return "Wallslide_shoot";
            case Anim.Attack: return "Saber_1";
            case Anim.Shoot: return "idle_shoot";
            case Anim.Charge: return "idle_charge_shot";
            case Anim.Special: return "Special_attack_1";
            case Anim.NovaStrike: return "Nova_Strike";
            case Anim.Damage: return "Damage_light";
            case Anim.Crouch: return "Crouch";
            case Anim.CrouchShoot: return "Crouch_shoot";
            case Anim.CrouchChargeShot: return "Crouch_charge_shot";
            case Anim.Spawn: return "Spawn";
            default: return null;
        }
    }

    /// <summary>
    /// 终极甲帧：按 Godot 权威帧表 spr_frame_armor_foot_ult.tres 的 (纹理, region) 精确取帧。
    /// 不经过 Slice 的透明格剔除 / 不套裸 X RemapFrames，杜绝抽错帧与回退裸 X。
    /// pivot 用 FootPivotY(X)=0.25（与裸 X 一致），Godot Y 向下 → Unity yBase = tex.height - regionY - 108。
    /// </summary>
    public static Sprite[] GetUltimateArmorFrame(string anim)
    {
        string key = "ultimate3:" + anim;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string godotAnim = UltAnimName(anim);
        if (godotAnim == null || !UltFrameTable.TryGetValue(godotAnim, out var spec))
            return Array.Empty<Sprite>();

        const int F = 108;
        var frames = new List<Sprite>();
        Texture2D lastTex = null;
        string lastFile = null;
        string[] entries = spec.Split(';');
        float pivotY = FootPivotY(CharacterId.X); // 0.25，与裸 X 脚底锚点一致
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry)) continue;
            var parts = entry.Split('|');
            if (parts.Length < 3) continue;
            string file = parts[0];
            int rx = int.Parse(parts[1]), ry = int.Parse(parts[2]);
            string rel = "x/Armor_parts/Ultimate_Armor/" + file;
            if (file != lastFile)
            {
                lastTex = LoadTexture(ResolveResource(CharacterId.X, rel));
                lastFile = file;
            }
            if (lastTex == null) continue;
            int yBase = lastTex.height - ry - F;
            if (yBase < 0) continue;
            var rect = new Rect(rx, yBase, F, F);
            var sp = Sprite.Create(lastTex, rect, new Vector2(0.5f, pivotY),
                PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + frames.Count;
            frames.Add(sp);
        }
        var result = frames.ToArray();
        SpriteCache[key] = result;
        _log?.LogInfo($"[ULTdiag] {key}: {result.Length} frames from Godot frame table ({godotAnim})");
        return result;
    }

    /// <summary>裸 X 动作文件名 → Code Red 终极甲目录对应文件名（相对 assets/baked/x/）。</summary>
    private static string UltimateFileFor(string baseFile)
    {
        // baseFile 形如 "x/spr_pla_X_idle.png"
        string name = Path.GetFileNameWithoutExtension(baseFile); // spr_pla_X_idle
        string action = name.StartsWith("spr_pla_X_") ? name.Substring("spr_pla_X_".Length) : name;
        // 裸 X 命名 → 终极甲命名
        switch (action)
        {
            case "running": action = "run"; break;
            case "idle_shoot": action = "shoot_idle"; break;
            case "landing": action = "land"; break;
            case "special_attack_1": action = "special_attack"; break;
        }
        string ult = "x/Armor_parts/Ultimate_Armor/spr_pla_X_ultimate_armor_" + action + ".png";
        // 必须真存在于嵌入资源里，否则返回 null 让调用方回退裸 X
        return ResolveResource(CharacterId.X, ult) != null ? ult : null;
    }

    /// <summary>
    /// 【2026-12-03 下劈·素材三次纠错 · X5 vs X6 铁证】Zero 下劈身体帧 = **X5** 空中攻击 Air Slash。
    ///
    /// 用户反复强调（原话）：「X6 和 X5 的 airslash 是不一样的！Code Red 的素材就是来自 X6」、
    /// 「这次别找成低分辨率的了」。之前两次都错：
    ///   ① 先用 spr_pla_Zero_down_thrust.png（Quake Blazer，X6 垂直下刺，动作全错）；
    ///   ② 再用 Code Red 的 spr_pla_Zero_air_slash.png（X6 Air Slash，仍是 X6）。
    ///
    /// 正解素材 = 用户下载文件夹的 PlayStation - Mega Man X5 - Playable Characters - Zero.png
    /// （与项目 tools/x6_work/sheets/X5_Zero.png 逐像素相同，1490x4504 X5 原版精灵表）。
    /// X5 Air Slash 在 y≈687..766（红色 Zero 斜向空中挥剑，24 帧）——
    /// 注意旧脚本 extract_x5_airslash_separated.py 用 y=795..898 抓的是 Land Slash 行（错）。
    /// _diag/bake_x5_true_airslash_v3.py 已把 24 帧去蓝底、按 107x107 容器脚底对齐烘焙成
    /// assets/baked/zero/Attacks/spr_pla_Zero_x5_airslash.png。
    /// 文件名含 airslash（无下划线）故 TryFrameSizeForFile 走通用 107x107，ppu/pivot 与
    /// 其它 Zero 动作完全一致，不会缩水；剑影仍用用户手绘 down_slash_saber 6 帧独立层。
    /// </summary>
    /// <summary>
    /// 【2026-12-03 下劈·最终修正】Zero 下劈身体帧 = X5 Air Slash 纯人物 8 帧。
    /// 用户铁证：X5_Zero.png 的 Air Slash 行是 ROW C (y=805..895)，动作名标签写在
    /// 帧的下方（不是上方——之前反复读错行，把 ROW B 的 Dash Start 当成 Air Slash）。
    /// 该行前 9 帧是「人物+光剑」合成，第 10~17 帧（frame_09..16）才是纯人物（无月牙），
    /// 下劈身体只用这 8 帧。原始像素高度不放大（与游戏内 Zero 正常帧像素规格一致，
    /// 自动「原高对齐」），107 容器脚底对齐 y=78。光剑仍用用户手绘 down_slash_saber 6 帧独立叠加。
    /// </summary>
    public static Sprite[] GetZeroDownSlashFrames()
    {
        const string key = "zero:downslash:x5airslash";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        // X5 原版 Air Slash 纯人物 8 帧（frame_09..16，红色 Zero 无月牙）
        var frames = GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_x5_airslash.png");
        SpriteCache[key] = frames;
        _log?.LogInfo($"[POGOdiag] Zero downslash: {frames.Length} frames from **X5** Air Slash pure body (X5_Zero.png ROW C y805..895 frame_09..16, raw px, 107x107)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-03 裸X下劈·最终】X 下劈身体帧 = X6 Shadow Armor Jump Zero Saber 8 帧。
    /// 来源：X6_X.png 第17行 Jump Zero Saber [X6 / Shadow Armor]，7 真实帧 + frame05 重复一次，
    /// 已水平翻转成朝右（烘焙在 assets/baked/x/Attacks/spr_pla_X_shadow_downslash.png，
    /// 107x107x8、脚底 y=78）。裸 X / 甲X 下劈都用它，与 Zero 的 X5 Air Slash 身体分开。
    /// </summary>
    public static Sprite[] GetXDownSlashFrames()
    {
        const string key = "x:downslash:x6shadow";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var frames = GetFramesByFile(CharacterId.X, "x/Attacks/spr_pla_X_shadow_downslash.png");
        SpriteCache[key] = frames;
        _log?.LogInfo($"[POGOdiag] X downslash: {frames.Length} frames from X6 Shadow Armor Jump Zero Saber (mirrored to face right, 107x107)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-09 影甲下劈本体】影子甲下劈身体帧 = X6 影甲原图 ARMOR ONLY 区
    /// Jump Zero Saber 纯人物 8 帧（无剑光、黑甲+橙红面罩+绿晶石、面罩朝右），
    /// 烘焙在 assets/baked/armors/shadow/spr_pla_X_shadow_downslash.png（107x107 容器、脚底 y=78）。
    /// 与裸 X 下劈（x/Attacks 那份蓝色裸 X）分开，语义不同，绝不混用。
    /// 剑光层仍走通用 down_slash_saber，与裸 X/猎鹰一致。
    /// </summary>
    public static Sprite[] GetShadowDownSlashFrames()
    {
        const string key = "x:downslash:shadow:armoronly";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var frames = GetFramesByFile(CharacterId.X, "armors/shadow/spr_pla_X_shadow_downslash.png");
        SpriteCache[key] = frames;
        _log?.LogInfo($"[SHADOWslash] shadow downslash body: {frames.Length} frames (ARMOR ONLY Jump Zero Saber pure body, 107x107, foot y78)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-04 终极甲下劈·接线落地】终甲专属身体帧 = 裸X ⊕ X4 R3 b09 单盔甲层合成，
    /// 9 帧（Jump Zero Saber），已镜像朝右 / 107x107 / 脚底 y=78，用户全程确认定稿。
    /// 产物来自 _diag/jumpsaber_seq/game_norm_mirror/body_f00..08.png，
    /// 由 _diag/land_ult_downslash.py 拼成 assets/baked/armors/ultimate/spr_pla_X_ult_downslash.png。
    /// 裸X spr_pla_X_shadow_downslash.png 是 8 帧 X6 Shadow Armor，语义不同，绝不再借给终甲。
    /// </summary>
    public static Sprite[] GetUltimateDownSlashFrames()
    {
        const string key = "x:downslash:ultimate:js";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var frames = GetFramesByFile(CharacterId.X, "armors/ultimate/spr_pla_X_ult_downslash.png");
        SpriteCache[key] = frames;
        _log?.LogInfo($"[ULTslash] ultimate downslash body: {frames.Length} frames (Jump Zero Saber 9f, mirrored right, 107x107)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-07 猎鹰甲下劈】猎鹰甲专属身体帧 = 裸X b16 ⊕ X5 Falcon b09 R2 盔甲层，
    /// 工作台定稿 8 帧，帧序 [0,1,2,3,4,5,5,6]，107x107 / 脚底 y=90；
    /// 导入游戏时已逐帧水平镜像为朝右（与终甲同基准），朝左由 _doll.scale.x=-1 自动翻回。
    /// 由 _diag/land_falcon_downslash.py 合成
    /// assets/baked/armors/falcon/spr_pla_X_falcon_downslash.png。
    /// 剑光仍用通用 shared/down_slash_saber 8 帧，逐帧参数走 falconDownSlash*。
    /// </summary>
    public static Sprite[] GetFalconDownSlashFrames()
    {
        const string key = "x:downslash:falcon:js";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var frames = GetFramesByFile(CharacterId.X, "armors/falcon/spr_pla_X_falcon_downslash.png");
        SpriteCache[key] = frames;
        _log?.LogInfo($"[FALCONslash] falcon downslash body: {frames.Length} frames (8f, no mirror, 107x107)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-07 猎鹰甲下劈·第三轮纠错】猎鹰专属剑影层：8 帧 140x140，
    /// 从通用 shared/down_slash_saber 原方向复制（该图本身就是游戏朝右基准，
    /// 与终极甲实机剑光逐像素同向；再镜像会反）。仅做文件隔离，不改方向。
    /// assets/baked/armors/falcon/down_slash_saber/frame_00..07.png。
    /// 逐帧位置/前后由 falconDownSlash* 热调；绝不污染裸X/Zero/终甲。
    /// </summary>
    public static Sprite[] GetFalconDownSlashSaberFrames()
    {
        const string key = "downslash:falcon:saber";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var list = new List<Sprite>();
        for (int i = 0; i < 8; i++)
        {
            string suffix = $".Assets.armors.falcon.down_slash_saber.frame_{i:00}.png";
            string resourceName = _resourceNames?.FirstOrDefault(n =>
                n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resourceName == null) continue;
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"[FALCONslash] falcon downslash saber: {frames.Length} frames (shared orientation)");
        return frames;
    }

    /// <summary>
    /// 【2026-12-04 终极甲下劈】终甲专属剑影层：9 帧 140x140 已镜像月牙，
    /// assets/baked/armors/ultimate/down_slash_saber/frame_00..08.png。
    /// 逐帧游戏 px 坐标/旋转/前后由 tuning.json 的 ultDownSlash* 数组热调（终甲朝右，不取负），
    /// 与裸X/Zero 共用的 down_slash_saber/frame_00..07.png 完全分开。
    /// </summary>
    public static Sprite[] GetUltimateDownSlashSaberFrames()
    {
        const string key = "downslash:ultimate:saber";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var list = new List<Sprite>();
        for (int i = 0; i < 9; i++)
        {
            string suffix = $".Assets.armors.ultimate.down_slash_saber.frame_{i:00}.png";
            string resourceName = _resourceNames?.FirstOrDefault(n =>
                n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resourceName == null) continue;
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"[ULTslash] ultimate downslash saber: {frames.Length} frames");
        return frames;
    }

    /// <summary>
    /// 【2026-12-03 下劈】通用剑影层：8 帧纯月牙（6 帧用户改版 + 从原作截图补齐的首尾两帧），
    /// 三套角色（裸X/甲X/Zero）共用。资源为 8 张独立 140x140 PNG：
    /// assets/baked/shared/down_slash_saber/frame_00..07.png。
    /// 逐帧 offset/rotation/behind 由 tuning.json 的 downSlashFrame* 数组热调，不在像素里烘焙；
    /// 帧号与身体帧一一对应（frame_00..07 ↔ 身体 0..7）。
    /// pivot 用帧中心（剑光层惯例，与 GetZeroDashSaberOverlay 一致）。
    /// </summary>
    public static Sprite[] GetDownSlashSaberFrames()
    {
        const string key = "downslash:saber";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var list = new List<Sprite>();
        for (int i = 0; i < 8; i++)
        {
            string suffix = $".Assets.shared.down_slash_saber.frame_{i:00}.png";
            string resourceName = _resourceNames?.FirstOrDefault(n =>
                n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (resourceName == null) continue;
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"[POGOdiag] Loaded downslash saber: {frames.Length} frames");
        return frames;
    }

    /// <summary>
    /// 【源码铁证】Code Red 动画帧序列：直接顺序播整张图集会错位。
    /// 从 EntityPlayer_X.tscn 的 SpriteFrames + AtlasTexture region 解出的真实索引
    /// （图集按 108px 网格，6 列一行，索引 = row*6+col）：
    ///   idle              = [0,1,2,1]                  (speed 5)
    ///   Run               = [2,3,4,5,6,7,8,9,10,11,12,13,14,15]  (speed 24) ← 旧代码从 0 开始播，错位 2 帧
    ///   idle_shoot        = [0,1,0,0,2,6]              (speed 12) ← 旧代码末帧写成 3，错
    ///   idle_charge_shot  = [0,7,8,12,13,13,14,2,6]    (speed 16) ← 旧代码全错
    ///   Jump/Falling      = [0,1,2,6]                  (speed 20)
    ///   Dash              = [2,3]                      (speed 16)
    /// 用户实机反馈"走路和待机动画部分不对"——本表全部按源码重排。
    /// </summary>
    private static Sprite[] RemapFrames(Sprite[] src, CharacterId id, string anim)
    {
        if (src == null || src.Length == 0) return src;

        // Zero 图集 107px 网格、4 列一行（428px 宽），索引 = y/107*4 + x/107。
        // 【源码铁证 2026-11-30】旧代码把 idle 误写成 [0,4,8,8,4,0]——索引 8 是
        // 图集第 2 行的白色残血帧（idle_Low），所以正常待机画面会闪出残血帧（用户实机截图）。
        // parse_tscn_anims.py 解出的真实 frames：
        //   idle     = (0,0)(107,0)(214,0)(214,0)(107,0)(0,0) → [0,1,2,2,1,0]
        //   idle_Low = (107,107)(214,107)(107,214)×2(214,107)(107,107) → [5,6,9,9,6,5]
        if (id == CharacterId.Zero)
        {
            int[] zorder;
            switch (anim)
            {
                case Anim.Idle: zorder = new[] { 0, 1, 2, 2, 1, 0 }; break;
                case Anim.IdleLowHp: zorder = new[] { 5, 6, 9, 9, 6, 5 }; break;
                // 【源码铁证 2026-11-30 二次核对】Zero Run 真实 region 序列按 4 列换算 = [2..15] 连续 14 帧。
                // 上一轮写的 [8,12,1,5,...] 是把 region 当 5 列算出来的错乱序列 →
                // 用户实机视频"Zero 行走动作很有问题"的根因。
                case Anim.Run: zorder = new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }; break;
                // 【2026-12-06 三问题根治②】Zero_Crouch.png 只有 3 格：
                // f0=半蹲过渡(alpha 顶 y41)，f1/f2=完整下蹲(alpha 顶 y46)。
                // 源码 Crouch=[0,1,2] 是"下蹲过程"；但丝之歌没有原生蹲状态，
                // 我们按整段按住↓持续显示 Crouch 待机，3 帧循环会把半蹲 f0
                // 每 0.06s 反复插回 → 用户实测"重复下蹲和半蹲"。
                // 与裸 X 的 Crouch 单帧口径一致，剥掉过渡帧只留全蹲 f1。
                case Anim.Crouch: zorder = new[] { 1 }; break;
                // Zero Dash 图集 5列：Dash_Loop 源码 (321,0)(428,0)(0,107) = 3,4,5
                case Anim.Dash: zorder = new[] { 3, 4, 5 }; break;
                case Anim.DashStart: zorder = new[] { 7, 1, 2 }; break;   // Dash_in
                case Anim.DashSkid: zorder = new[] { 6, 7, 8, 8, 9, 9 }; break;
                // 源码 Zero Jump.png 4列：Jump=[0,1,2,3](row0)、Jump_Loop=[2,3]
                //   Fall=[4,5,6,7,8](row0末+row1，共5帧)、Fall_Loop=[5,6,7,8](row1+row2首)
                case Anim.ZeroJump: zorder = new[] { 0, 1, 2, 3 }; break;
                case Anim.ZeroJumpLoop: zorder = new[] { 2, 3 }; break;
                case Anim.ZeroFall: zorder = new[] { 4, 5, 6, 7, 8 }; break;
                // 源码 Fall_Loop regions = (107,214)(214,214)(321,214)(0,321)。
                // 4 列图集换算应为 [9,10,11,12]，旧代码 [5,6,7,8] 是Fall的前半段，
                // 会把落地循环画成下落初段（用户实机跳跃贴图错）。
                case Anim.ZeroFallLoop: zorder = new[] { 9, 10, 11, 12 }; break;
                // Zero_Wall.png 321px = 3 列。源码 region：
                //   Wallcling (0,0)(107,0)(214,0) = [0,1,2]（一次性，3帧@30fps）
                //   Wallslide (0,107)(107,107)(214,107) = [3,4,5]（循环，16fps）
                //   Walljump  (0,214)(107,214)(214,214) = [6,7,8]
                case Anim.WallCling: zorder = new[] { 0, 1, 2 }; break;
                case Anim.WallSlide: zorder = new[] { 3, 4, 5 }; break;
                default: return src;
            }
            var zlist = new List<Sprite>(zorder.Length);
            foreach (int idx in zorder)
                if (idx >= 0 && idx < src.Length) zlist.Add(src[idx]);
            return zlist.Count > 0 ? zlist.ToArray() : src;
        }

        if (id != CharacterId.X) return src;

        // 【重要】索引必须按每张图集自己的列数算，不能统一按 6 列：
        //   idle.png/idle_shoot.png/jump.png/falling.png = 3 列，running.png = 6 列，dash.png = 4 列。
        // 索引 = y/108 * 图集列数 + x/108（Slice 按纹理实际宽度计算 cols）。
        int[] order;
        switch (anim)
        {
            // idle.png 3列，源码 regions (0,0)(108,0)(216,0)(108,0)
            case Anim.Idle: order = new[] { 0, 1, 2, 1 }; break;
            // running.png 6列，源码从 (216,0) 起 14 帧 → 索引 2..15
            case Anim.Run: order = new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }; break;
            // idle_shoot.png 3列，源码 [0,1,0,0,2,(0,108)=3]
            case Anim.Shoot: order = new[] { 0, 1, 0, 0, 2, 3 }; break;
            // 集气炮 9 帧同样来自 idle_shoot.png（3列），源码 regions:
            // (0,0)=0 (108,108)=4 (216,108)=5 (0,216)=6 (108,216)=7 (108,216)=7
            // (216,216)=8 (216,0)=2 (0,108)=3
            case Anim.Charge: order = new[] { 0, 4, 5, 6, 7, 7, 8, 2, 3 }; break;
            // crouch.png 4列。源码 Crouch=(108,0)=1（下蹲待机单帧）；
            // Crouch_shoot=(324,0)=3；
            // Crouch_charge_shot=(0,108)(216,108)(324,108)(0,216)×3(108,216)(108,108)(0,108)
            // → 4列索引 [4,6,7,8,8,8,9,5,4]。
            case Anim.Crouch: order = new[] { 1 }; break;
            case Anim.CrouchShoot: order = new[] { 3 }; break;
            case Anim.CrouchChargeShot: order = new[] { 4, 6, 7, 8, 8, 8, 9, 5, 4 }; break;
            // jump/falling.png 3列，源码 [0,1,2,(0,108)=3]
            case Anim.Jump: order = new[] { 0, 1, 2, 3 }; break;
            case Anim.Fall: order = new[] { 0, 1, 2, 3 }; break;
            // dash.png 432x432 = 4列。源码 region 换算（idx = row*4+col）：
            //   Dash      (216,0)(324,0) → [2,3]
            //   Dash_start(0,0)(108,0)(108,0) → [0,1,1]
            //   Dash_skid (0,108)(108,108)(324,108)(216,108)×3(324,108) → [4,5,7,6,6,6,7]
            // 【2026-11-30 纠错】旧代码按 6 列算出 [8,9,9]/[12,13,15,14...]，整体错一行 → 冲刺贴图错乱。
            case Anim.Dash: order = new[] { 2, 3 }; break;
            // 【源码分状态射击帧】running.png 6列，Run_shoot = y324行(18..23)+y432行(24..29)+y540行前2(30,31)
            case Anim.RunShoot: order = new[] { 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31 }; break;
            // jump_shoot/falling_shoot 3列：源码 regions (108,108)(216,108)(0,216)(108,216) = 索引 4,5,6,7
            case Anim.JumpShoot: order = new[] { 4, 5, 6, 7 }; break;
            case Anim.FallShoot: order = new[] { 4, 5, 6, 7 }; break;
            // dash_shoot = dash.png row1 再下一行 region (216,216)(324,216) = idx 10,11
            case Anim.DashShoot: order = new[] { 10, 11 }; break;
            case Anim.DashStart: order = new[] { 0, 1, 1 }; break;
            case Anim.DashSkid: order = new[] { 4, 5, 7, 6, 6, 6, 7 }; break;
            // X_walljump.png 432px = 4 列（不是本文件其他图的 3/6 列）。
            // idx = y/108*4 + x/108。2026-12-05 用户实证：Godot/Json 的 3 帧组漏了
            // 与 Wallslide 共用的第 4 帧，真实语义组应为 4 帧，并与终极甲 PS1 c0-c3 对齐：
            //   蹬墙跳身体   = idx 4,1,2,3  ↔ 终极甲 c0,c1,c2,c3
            //   下滑身体     = idx 3         ↔ 终极甲 c3（循环单帧，保持不变）
            //   蹬墙跳射击   = idx 6,10,11,8 ↔ 终极甲 c7,c8,c9,c10
            //   下滑射击     = idx 9         ↔ 终极甲 c10（用户 f2/c10 实证）
            case Anim.WallCling: order = new[] { 4, 1, 2, 3 }; break;
            case Anim.WallSlide: order = new[] { 3 }; break;
            // 不再照搬 x6_x.json 的 Wallcling_shoot=[10,1,8]（3帧且第2帧无枪）。
            // 证据图 _diag/frame_evidence_20261204/walljump_shoot_compare.png：
            // idx6/10/11/8 与终极甲 c7/c8/c9/c10 逐帧姿势一一对应。
            case Anim.WallClingShoot: order = new[] { 6, 10, 11, 8 }; break;
            case Anim.WallSlideShoot: order = new[] { 9 }; break;
            default: return src;
        }

        // 帧索引超出切片数组则跳过（图集尾部透明帧被 Slice 剔除）
        var list = new List<Sprite>(order.Length);
        foreach (int idx in order)
            if (idx >= 0 && idx < src.Length) list.Add(src[idx]);
        return list.Count > 0 ? list.ToArray() : src;
    }

    /// <summary>取 X 集气炮发射的 9 帧（idle_charge_shot 重排），用于蓄力释放覆盖。</summary>
    public static Sprite[] GetXChargeShotFrames()
    {
        const string key = "X:x_charge_shot";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string resourceName = ResolveResource(CharacterId.X, "x/spr_pla_X_idle_shoot.png");
        if (resourceName == null) return Array.Empty<Sprite>();
        var tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        var raw = Slice(tex, 108, 108, key, CharacterId.X);
        if (raw.Length < 9) return raw;

        // idle_shoot.png 是 3 列图集（不是 6 列），源码 regions 换算后：
        // (0,0)=0 (108,108)=4 (216,108)=5 (0,216)=6 (108,216)=7 ×2 (216,216)=8 (216,0)=2 (0,108)=3
        int[] order = { 0, 4, 5, 6, 7, 7, 8, 2, 3 };
        var frames = new Sprite[order.Length];
        for (int i = 0; i < order.Length; i++) frames[i] = raw[order[i]];
        SpriteCache[key] = frames;
        return frames;
    }

    /// <summary>动画名 → 烘焙目录中的文件名（相对 assets/baked，用 / 分隔）。</summary>
    private static bool TryMapFile(CharacterId id, string anim, out string file)
    {
        if (id == CharacterId.X)
        {
            switch (anim)
            {
                case Anim.Idle: file = "x/spr_pla_X_idle.png"; return true;
                case Anim.IdleLowHp: file = "x/spr_pla_X_idle_low_hp.png"; return true;
                case Anim.Run: file = "x/spr_pla_X_running.png"; return true;
                case Anim.Crouch: file = "x/spr_pla_X_crouch.png"; return true;
                case Anim.Jump: file = "x/spr_pla_X_jump.png"; return true;
                case Anim.Fall: file = "x/spr_pla_X_falling.png"; return true;
                case Anim.Dash: file = "x/spr_pla_X_dash.png"; return true;
                case Anim.DashStart: file = "x/spr_pla_X_dash.png"; return true;
                case Anim.DashSkid: file = "x/spr_pla_X_dash.png"; return true;
                case Anim.RunShoot: file = "x/spr_pla_X_running.png"; return true;
                case Anim.JumpShoot: file = "x/spr_pla_X_jump.png"; return true;
                case Anim.FallShoot: file = "x/spr_pla_X_falling.png"; return true;
                case Anim.DashShoot: file = "x/spr_pla_X_dash.png"; return true;
                case Anim.CrouchShoot:
                case Anim.CrouchChargeShot: file = "x/spr_pla_X_crouch.png"; return true;
                case Anim.Wall: file = "x/spr_pla_X_walljump.png"; return true;
                case Anim.WallCling: file = "x/spr_pla_X_walljump.png"; return true;
                case Anim.WallSlide: file = "x/spr_pla_X_walljump.png"; return true;
                case Anim.WallClingShoot: file = "x/spr_pla_X_walljump.png"; return true;
                case Anim.WallSlideShoot: file = "x/spr_pla_X_walljump.png"; return true;
                case Anim.Attack: file = "x/spr_pla_X_saber.png"; return true;             // 近战光剑（X 不用，保险映射）
                case Anim.Shoot: file = "x/spr_pla_X_idle_shoot.png"; return true;        // 普通射击
                case Anim.Charge: file = "x/spr_pla_X_idle_shoot.png"; return true;       // 蓄力举手聚气（当前视觉不用）
                case Anim.Special: file = "x/spr_pla_X_special_attack_1.png"; return true; // 必杀
                // 【v61 普通X天星击】以前裸X没有 NovaStrike 映射，按C只能走旧 FireSpecial。
                // 这张 9 帧表：0-3=蓝色X过渡（原版保留），4-7=X6 完整精灵表 (Air) 段提取的
                // 普通X专属蓝色特效（O0起手/O1光束/O2光束闪电/O3蓝X包裹光束），8=空。
                case Anim.NovaStrike: file = "x/spr_pla_X_nova_strike.png"; return true;
                case Anim.Damage: file = "x/spr_pla_X_damage.png"; return true;
                case Anim.Spawn: file = "x/spr_pla_X_spawn.png"; return true;   // 换人入场
            }
        }
        else
        {
            switch (anim)
            {
                case Anim.Idle: file = "zero/spr_pla_Zero_idle.png"; return true;
                case Anim.IdleLowHp: file = "zero/spr_pla_Zero_idle.png"; return true; // Zero 没有低血量待机，回退
                case Anim.Run: file = "zero/spr_pla_Zero_run.png"; return true;
                case Anim.Crouch: file = "zero/spr_pla_Zero_Crouch.png"; return true;
                case Anim.Jump: file = "zero/spr_pla_Zero_Jump.png"; return true;
                case Anim.Fall: file = "zero/spr_pla_Zero_Doublejump.png"; return true;
                case Anim.ZeroJump: file = "zero/spr_pla_Zero_Jump.png"; return true;
                case Anim.ZeroJumpLoop: file = "zero/spr_pla_Zero_Jump.png"; return true;
                case Anim.ZeroFall: file = "zero/spr_pla_Zero_Jump.png"; return true;  // 源码 Fall/Fall_Loop 都在 Jump.png
                case Anim.ZeroFallLoop: file = "zero/spr_pla_Zero_Jump.png"; return true;
                case Anim.Dash: file = "zero/spr_pla_Zero_Dash.png"; return true;
                // 源码 Dash_in / Dash_skid 与 Dash_Loop 同图集。旧版缺这两个映射，
                // 日志实锤 "No sprite mapping for Zero:dash_start/dash_skid" →
                // 冲刺阶段回退 idle，用户看到"有冲刺指令但冲刺无效/没动作"。
                case Anim.DashStart: file = "zero/spr_pla_Zero_Dash.png"; return true;
                case Anim.DashSkid: file = "zero/spr_pla_Zero_Dash.png"; return true;
                case Anim.Wall: file = "zero/spr_pla_Zero_Wall.png"; return true;
                case Anim.WallCling: file = "zero/spr_pla_Zero_Wall.png"; return true;
                case Anim.WallSlide: file = "zero/spr_pla_Zero_Wall.png"; return true;
                // 关键修复：攻击用「身体帧」(Attacks/ 非 Saber)，不是剑光叠加层
                case Anim.Attack: file = "zero/Attacks/spr_pla_Zero_swing_1.png"; return true;
                case Anim.Shoot: file = "zero/Attacks/spr_pla_Zero_hadengeki.png"; return true; // 波升剑身体帧
                case Anim.Special: file = "zero/Attacks/spr_pla_Zero_raijinshou.png"; return true; // 雷神掌身体帧
                case Anim.Damage: file = "zero/spr_pla_Zero_Damage.png"; return true;
                case Anim.Spawn: file = "zero/spr_pla_Zero_spawn.png"; return true;  // 换人入场
            }
        }
        file = null;
        return false;
    }

    /// <summary>
    /// 嵌入资源名形如 MegaManXInSilksong.Assets.x.spr_pla_X_idle.png
    /// 用相对路径转点分后缀匹配，避免硬编码程序集名。
    /// </summary>
    private static string ResolveResource(CharacterId id, string relativePath)
    {
        string suffix = "." + relativePath.Replace('/', '.');
        return _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>供 HUD 等 UI 读取嵌入 PNG（suffix 形如 ".Assets.x8_hud.1_main_hp.png"）。</summary>
    public static Texture2D GetEmbeddedTexture(string suffix)
    {
        string resourceName = _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return resourceName == null ? null : LoadTexture(resourceName);
    }

    private static Texture2D LoadTexture(string resourceName)
    {
        Texture2D cached;
        if (TextureCache.TryGetValue(resourceName, out cached) && cached != null)
            return cached;

        byte[] data;
        using (var stream = typeof(BakedSpriteSheet).Assembly.GetManifestResourceStream(resourceName))
        {
            if (stream == null) return null;
            data = new byte[stream.Length];
            stream.Read(data, 0, data.Length);
        }

        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
        {
            name = resourceName,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
        };
        if (!ImageConversion.LoadImage(tex, data, false))
        {
            _log?.LogWarning($"Failed to decode PNG: {resourceName}");
            UnityEngine.Object.Destroy(tex);
            return null;
        }
        // 关键：第二个参数 makeNoLongerReadable 必须为 false。
        // 传 true 会释放 CPU 侧像素数据，导致 Slice() 里的 GetPixels() 抛
        // "texture data is either not readable" 异常并中断整个 LateUpdate。
        tex.Apply(false, false);
        TextureCache[resourceName] = tex;
        return tex;
    }

    /// <summary>
    /// 按每帧自身 alpha 重算脚底 pivot（必要时放大过小的身体帧）。
    /// 只改 Y 锚点与 ppu，不改帧序/水平基准：pivot.x 沿用原 Sprite，避免剑光帧把身体推偏。
    /// 用于两类原图集：X Spawn（能量球比首帧光柱低 10~16px → 沉地）与
    /// Zero 下劈（首帧脚底 y=74、后续 y=82，且部分帧可见高度小于正常待机 47px → 显小）。
    /// </summary>
    private static Sprite[] RebuildWithFootPivot(Sprite[] src,
        float targetVisibleHeightPx = 0f,
        float minHeightForScale = 30f,
        float minScale = 0.8f,
        float maxScale = 1.4f)
    {
        if (src == null || src.Length == 0) return src;
        var list = new List<Sprite>(src.Length);
        for (int i = 0; i < src.Length; i++)
        {
            var s = src[i];
            if (s == null) { list.Add(s); continue; }
            var tex = s.texture;
            var rect = s.rect;
            int x = Mathf.RoundToInt(rect.x), y = Mathf.RoundToInt(rect.y);
            int w = Mathf.RoundToInt(rect.width), h = Mathf.RoundToInt(rect.height);
            Color[] px = null;
            try { px = tex.GetPixels(x, y, w, h); }
            catch (System.Exception e)
            {
                _log?.LogDebug($"RebuildWithFootPivot: GetPixels failed on {s.name}: {e.Message}");
            }
            if (px == null || px.Length != w * h || h <= 0) { list.Add(s); continue; }

            int bottom = -1, top = -1;
            for (int yy = 0; yy < h; yy++)
            {
                int row = yy * w;
                for (int xx = 0; xx < w; xx++)
                {
                    if (px[row + xx].a > 0.08f)
                    {
                        if (bottom < 0) bottom = yy;
                        top = yy;
                    }
                }
            }
            if (bottom < 0) { list.Add(s); continue; }

            // rect.y 是纹理底边；GetPixels 第 0 行 = 该底边，故 bottom 直接就是距底行数。
            float pivotY = (bottom + 0.5f) / h;
            float visibleH = top - bottom + 1f;
            // 只放大"比标准身体矮"的帧；含大剑光的帧本来就该更高，不缩。
            float scale = 1f;
            if (targetVisibleHeightPx > 0f && visibleH < targetVisibleHeightPx
                && visibleH >= minHeightForScale)
                scale = Mathf.Clamp(targetVisibleHeightPx / visibleH, minScale, maxScale);

            var rebuilt = Sprite.Create(tex, rect, new Vector2(s.pivot.x, pivotY),
                PixelsPerUnit / scale, 0, SpriteMeshType.FullRect);
            rebuilt.name = s.name + ":foot";
            list.Add(rebuilt);
        }
        return list.ToArray();
    }

    /// <summary>
    /// 【v71】仅重设 pivot.y 到固定归一化高度，保留原 rect / ppu / pivot.x。
    /// 用于修正裸X crouch.png：首格是起手过渡帧，脚底比正式蹲姿低约2px，
    /// Slice 用它算出的统一 pivot 会让正式蹲姿浮空；改用与 idle 相同的脚底基准即可贴地。
    /// </summary>
    private static Sprite[] RebuildPivotY(Sprite[] src, float pivotY)
    {
        if (src == null || src.Length == 0) return src;
        var list = new List<Sprite>(src.Length);
        for (int i = 0; i < src.Length; i++)
        {
            var s = src[i];
            if (s == null) { list.Add(s); continue; }
            float px = s.rect.width > 0f ? s.pivot.x / s.rect.width : 0.5f;
            var ns = Sprite.Create(s.texture, s.rect, new Vector2(px, pivotY),
                PixelsPerUnit, 0, SpriteMeshType.FullRect);
            ns.name = s.name;
            list.Add(ns);
        }
        return list.ToArray();
    }

    /// <summary>
    /// 按行优先切帧。Godot 图第 0 行在图片顶部，Unity 纹理第 0 行在底部，
    /// 所以第 r 行的 rect.y = tex.height - (r + 1) * frame。
    /// 尾部全透明格（Godot 打包时对齐到整数网格留下的空格）直接丢弃。
    /// </summary>
    private static Sprite[] Slice(Texture2D tex, int fw, int fh, string key, CharacterId id,
                                  bool normalizeBody = true, float? fixedPivotX = null,
                                  bool allowHoles = false)
    {
        int cols = tex.width / fw;
        int rows = tex.height / fh;

        Color[] pixels;
        try
        {
            pixels = tex.GetPixels();
        }
        catch (System.Exception e)
        {
            // 纹理不可读时降级：不做空帧剔除，按整张网格切，保证角色仍能显示
            _log?.LogWarning($"GetPixels failed for {key}, falling back to full grid: {e.Message}");
            pixels = null;
        }

        // 【2026-11-30 四次实机纠错·回到源码同一坐标系】
        // Code Red 里身体 Sprite 与剑光 AnimatedSprite 挂在同一个父节点下、共用
        // 同一像素坐标系，ppu 必须完全一致（都是 1 Godot px = 1/100 world），
        // 否则剑光层相对身体层放大/缩小 → 用户实机"巨大绿色月牙 + 身体分裂"。
        // 上一版按每帧 alpha 内容高度改 ppu（107→168），导致：
        //   ① 身体帧逐帧缩放 → 空斩人物鬼畜; ② 剑光层保持 ppu=100 → 相对放大 1.68x;
        //   ③ pivot.y 用 (yBase+fh-maxY)/fh 是"内容顶部到帧顶的距离"，比真实脚底
        //      高出约 (maxY-minY) → 人偶沉进地面（用户实机"人物跑地里面了"）。
        // 正解：ppu 恒定，pivot 固定为脚底 (FootPivotY)，SpriteRenderer 的
        // transform 定位到碰撞盒脚底 —— 与已验证可用的 idle/run/dash 完全一致。
        // 帧内的动作幅度由源码图集本身决定（空斩帧人物本来就画得更大），不做二次归一。
        // 剑光叠加层：Godot AnimatedSprite 默认 centered=true，帧中心就是节点
        // 原点。HeroVisualController 再按 tscn 的 (px.x,23-px.y) 偏移定位。
        // 身体层：pivot 用"第一帧 alpha 内容的脚底"，这样 107/108/65x82 等不同
        // 画布尺寸的动作帧脚底都落在 _doll 原点（碰撞盒底），不会沉地/浮空；
        // ppu 恒定避免逐帧缩放。各帧同 pivot 保证动作帧之间不会上下抖动。
        // 纹理 Y 向上、Godot 图 Y 向下；Slice 已把 Godot 第 0 行放到纹理顶部
        // (yBase=tex.height-fh)。故"角色脚底"= 帧内纹理 Y 最小的不透明行，
        // 从 yBase0 递增扫描第一个命中即脚底。pivot.y=(footY-yBase0)/fh。
        Vector2 pivot;
        if (!normalizeBody)
        {
            // 剑光层：Godot AnimatedSprite centered=true，帧中心 = 节点原点
            pivot = new Vector2(0.5f, 0.5f);
        }
        else
        {
            pivot = new Vector2(0.5f, FootPivotY(id));
            if (pixels != null)
            {
                int yBase0 = tex.height - fh;
                int footY = -1, minX = int.MaxValue, maxX = int.MinValue;
                // 从纹理底部(yBase0)递增 → 第一个不透明行 = 视觉脚底
                for (int y = yBase0; y < yBase0 + fh && footY < 0; y++)
                {
                    int rowOffset = y * tex.width;
                    for (int x = 0; x < fw; x++)
                        if (pixels[rowOffset + x].a > 0.08f) { footY = y; break; }
                }
                for (int y = yBase0; y < yBase0 + fh; y++)
                {
                    int rowOffset = y * tex.width;
                    for (int x = 0; x < fw; x++)
                        if (pixels[rowOffset + x].a > 0.08f)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                        }
                }
                if (footY >= 0 && maxX >= minX)
                    pivot = new Vector2(((minX + maxX) * 0.5f) / fw,
                                        (footY - yBase0) / (float)fh);
            }
        }
        // 【攀墙斩专用·身体锚点 pivot】素材已按身体质心 x=25 烘焙对齐（见
        // bake_x6_zero_attacks.py body_anchor_x），但上面的通用逻辑用"首帧
        // 内容中心"算 pivot.x——首帧内容含剑光、中心在 x=30，比身体偏右 5px，
        // 翻转后表现为整个人偶朝一个方向固定偏移（用户实机反馈）。
        // 攀墙斩强制 pivot.x=25/92 落在身体质心，身体渲染位置即人偶原点，
        // 无论剑光长短都不偏；VisibleXRange 也随 pivot 正确落到身体基准。
        if (fixedPivotX.HasValue)
            pivot = new Vector2(fixedPivotX.Value, pivot.y);

        var list = new List<Sprite>(cols * rows);
        bool hitEmpty = false;

        for (int r = 0; r < rows && !hitEmpty; r++)
        {
            int yBase = tex.height - (r + 1) * fh;
            for (int c = 0; c < cols; c++)
            {
                int xBase = c * fw;

                if (pixels != null)
                {
                    int opaque = 0;
                    for (int y = yBase; y < yBase + fh; y += 3)
                    {
                        int rowOffset = y * tex.width;
                        for (int x = xBase; x < xBase + fw; x += 3)
                        {
                            if (pixels[rowOffset + x].a > 0.08f) opaque++;
                        }
                    }

                    // 全透明格 = 该动画的帧到此为止（默认）。
                    // allowHoles=true 时跳过空格继续切（Code Red 终极甲素材在
                    // 帧序列中间夹空格，如 idle 第2格、run 第3-6格，早停会只切出
                    // 1-2 帧 → 实机只剩边缘线条+错位颜色）。
                    if (opaque < 3)
                    {
                        if (allowHoles) continue;
                        hitEmpty = true;
                        break;
                    }
                }

                var rect = new Rect(xBase, yBase, fw, fh);
                Vector2 framePivot = pivot;
                // 【X6 源码 1:1·第7次纠错·Zero 剑光位置根因】
                // EntityPlayer_Zero.tscn 的 Z_Saber_Manager/Saber_Content/AnimatedSprite
                // 是 Godot AnimatedSprite，centered=true —— 帧【矩形中心】对齐节点原点。
                // 帧内那圈透明边距是美术故意留的：spr_pla_Zero_Saber_3_hit.png 的
                // Saber_1 帧0 弧线只在 x≈31..45（帧左侧/身后），帧2/3 扫到 x≈113
                // （帧右侧/身前），实测 alpha 中心相对帧中心为 -30px → +19px。
                // 这套帧内偏移就是原版的挥剑轨迹。
                // 上一版把 pivot 改成"每帧 alpha 内容中心"，等于强行把每一帧的弧线
                // 都拉回同一个点：① 弧线整体右移约 30px（人偶放大 3.2 倍 ≈ 一个身位）；
                // ② 挥剑轨迹被抹平 → 实机"Zero 普通攻击贴图位置仍然错误"。
                // 正解：pivot 恒为 (0.5,0.5)（上面 normalizeBody=false 分支已设），
                // 与身体层共用同一图集像素坐标系，由 HeroVisualController 按 tscn 的
                // AnimatedSprite:position 轨道摆位，帧内偏移原样保留。
                var sprite = Sprite.Create(tex, rect, framePivot,
                    PixelsPerUnit, 0, SpriteMeshType.FullRect);
                sprite.name = key + "#" + list.Count;
                list.Add(sprite);
            }
        }

        if (list.Count == 0)
            _log?.LogWarning($"Slice produced 0 frames for {key} ({tex.width}x{tex.height})");
        return list.ToArray();
    }

    /// <summary>
    /// 取 Zero 的剑光叠加层帧（Attacks/Saber/*）。这些帧只有剑气/光弧，
    /// 不含人物身体——Code Red 里是叠在身体帧之上的独立 AnimatedSprite。
    /// 渲染时必须与身体帧同时显示，否则攻击时人物会消失（M3 bug）。
    /// </summary>
    public static Sprite[] GetSaberOverlay(CharacterId id, string move)
    {
        string file = "zero/Attacks/Saber/spr_pla_Zero_Saber_" + move + ".png";
        // 剑光层与身体层共用 Godot 图集像素坐标，禁止按内容高度归一化。
        return GetFramesByFile(id, file, normalizeBody: false);
    }

    /// <summary>
    /// 【2026-11-30 源码铁证·重大纠错】Zero 三段斩的身体帧 & 剑光帧。
    ///
    /// EntityPlayer_Zero.tscn 里 Saber_1/2/3 三个攻击动画：
    ///   - 身体 ../Sprite:animation = "3_hit_combo"（spr_pla_Zero_3_hit.png，21帧）
    ///   - 剑光 Saber_Content/AnimatedSprite:animation = "3_hit"（spr_pla_Zero_Saber_3_hit.png，22帧）
    ///   - 两者 visible=true，同时播放，靠 frame track 切段：
    ///       Saber_1: body[0..6]   saber[0..6]
    ///       Saber_2: body[7..14]  saber[7..14]
    ///       Saber_3: body[15..20] saber[15..21]
    /// 上一轮我做成了 swing_1/2/3 三个独立图集 + 禁用剑光层 —— 全错：
    /// swing_N 是 SpriteFrames 里给别的状态用的动画，源码攻击时根本不播。
    /// </summary>
    // 【按 AnimationPlayer 轨道逐帧核对】EntityPlayer_Zero.tscn:
    //   Saber_1 ../Sprite:frame = 0..6  -> 3_hit_combo 的 SpriteFrames regions
    //   Saber_2 ../Sprite:frame = 7..14
    //   Saber_3 ../Sprite:frame = 15..21
    // 3_hit_combo 的 regions 从纹理格 (107,0) 开始，不是 (0,0)。按 5 列换算：
    //   animation frame0..20 => raw grid 1..21。
    // 旧代码直接把 raw 0..20 当成动画帧，整段错一格（用户实机挥剑身体帧错）。
    // 【2026-12-01 纠错·行走攻击"站立平移"根因】
    // tscn AnnotationPlayer track9「../Sprite:frame」的精确关键帧：
    //   Saber_1: [0,1,2,3,4,5,6]              (6.6667fps 相邻帧，见 Saber_1 length 0.333 / step 0.0333)
    //   Saber_2: [7,8,9,10,11,12,13,14]       (Saber_2 track9)
    //   Saber_3: [15,16,17,18,19,20]          (Saber_3 track9)
    // 旧表整体 +1（从 1/8/16 起），第一段永远跳过站立起手帧 0，
    // 于是行走攻击缺少前倾/挥剑过渡，表现为"站立姿态平移"。按源码改为精确区间。
    private static readonly int[][] ComboBodyRanges = new[]
    {
        new[] { 0, 1, 2, 3, 4, 5, 6 },          // Saber_1
        new[] { 7, 8, 9, 10, 11, 12, 13, 14 },  // Saber_2
        new[] { 15, 16, 17, 18, 19, 20 },       // Saber_3
    };
    // 剑光层（Sprite track0）源码区间：Saber_1=[0..6]、Saber_2=[7..14]、Saber_3=[15..21]
    private static readonly int[][] ComboSaberRanges = new[]
    {
        new[] { 0, 1, 2, 3, 4, 5, 6 },        // Saber_1
        new[] { 7, 8, 9, 10, 11, 12, 13, 14 }, // Saber_2
        new[] { 15, 16, 17, 18, 19, 20, 21 },  // Saber_3
    };

    /// <summary>
    /// 【2026-11-30 第9次纠错·Zero 地面攻击错位的真正根因】
    /// 按 X6 源码 SpriteFrames 的 region 网格精确切帧，不走 Slice() 的
    /// 「首格 alpha 反推 pivot + 遇空格提前中止」逻辑。
    ///
    /// Slice() 为常规移动动画设计：它扫整张图集第一格的不透明像素来定 pivot，
    /// 并遇到近似全透明的格子就停止产出。但攻击图集里存在"只有几个像素"的
    /// 合法帧（Saber_3_hit 第 1 行就有），且地面三段斩的剑光层此前误用
    /// normalizeBody=true 走了身体脚底 pivot（pivot.x≈0.2 而非 0.5），
    /// 剑光整体被推偏一个多身位 —— 而空中/冲刺斩走 GetSaberOverlay(false)
    /// 是正确的，所以实机表现为「空中攻击正常、地面攻击错」。
    ///
    /// 这里改为：帧数由源码 SpriteFrames 给定、region 按规则网格推导、
    /// pivot 固定（身体=脚底 / 剑光=Godot centered 帧中心），不再有任何推测。
    /// </summary>
    /// <param name="frameCount">源码 SpriteFrames 的帧数（3_hit_combo=21→22格、3_hit=22）</param>
    /// <param name="saberLayer">true=剑光层(center pivot)，false=身体层(foot pivot)</param>
    public static Sprite[] GetZeroAttackFrames(string relativePath, int frameCount, bool saberLayer)
    {
        string key = "zero:atk:" + relativePath + (saberLayer ? ":raw" : "");
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string resourceName = ResolveResource(CharacterId.Zero, relativePath);
        if (resourceName == null) return Array.Empty<Sprite>();
        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        int fw, fh;
        if (!TryFrameSizeForFile(relativePath, out fw, out fh)) { fw = fh = 107; }
        int cols = Mathf.Max(1, tex.width / fw);
        // Godot region 的 y 从图片顶部算；Unity 纹理 v 向上 → yBase = H-(r+1)*fh
        Vector2 pivot = saberLayer
            ? new Vector2(0.5f, 0.5f)                       // AnimatedSprite centered=true
            : new Vector2(0.5f, FootPivotY(CharacterId.Zero)); // 身体帧脚底锚定

        var list = new List<Sprite>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            int r = i / cols, c = i % cols;
            int yBase = tex.height - (r + 1) * fh;
            if (yBase < 0) break;
            var rect = new Rect(c * fw, yBase, fw, fh);
            var sp = Sprite.Create(tex, rect, pivot, PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded ZERO attack {Path.GetFileName(relativePath)}: {frames.Length} frames ({fw}x{fh}, {(saberLayer ? "center" : "foot")} pivot)");
        return frames;
    }

    /// <summary>三段斩身体帧（spr_pla_Zero_3_hit.png 的 3_hit_combo，22 格）。</summary>
    public static Sprite[] GetSaberBodyFrames(int step)
    {
        var raw = GetZeroAttackFrames("zero/Attacks/spr_pla_Zero_3_hit.png", 22, false);
        return SliceByRange(raw, ComboBodyRanges[Mathf.Clamp(step, 0, 2)]);
    }

    /// <summary>
    /// 三段斩剑光帧（spr_pla_Zero_Saber_3_hit.png 的 3_hit，22 格）。
    /// 必须走剑光层 center pivot；旧实现调 GetFramesByFile 未传 normalizeBody:false，
    /// 用了身体脚底 pivot，这是「地面普攻光剑位置奇怪」的直接原因。
    /// </summary>
    public static Sprite[] GetSaberComboOverlay(int step)
    {
        var raw = GetZeroAttackFrames("zero/Attacks/Saber/spr_pla_Zero_Saber_3_hit.png", 22, true);
        return SliceByRange(raw, ComboSaberRanges[Mathf.Clamp(step, 0, 2)]);
    }

    private static Sprite[] SliceByRange(Sprite[] raw, int[] range)
    {
        if (raw == null || raw.Length == 0) return raw;
        var list = new List<Sprite>(range.Length);
        foreach (int idx in range)
            if (idx >= 0 && idx < raw.Length) list.Add(raw[idx]);
        return list.Count > 0 ? list.ToArray() : raw;
    }

    /// <summary>
    /// Zero 空中挥剑身体帧。源码 Air_slash 的 ../Sprite:frame track =
    /// [0,1,2,3,4,5,6,4,5]（65x82 图集），剑光 = [0,1,2,3,4,5]。
    /// </summary>
    public static Sprite[] GetZeroAirSlashFrames()
    {
        var raw = GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_air_slash.png");
        return SliceByRange(raw, new[] { 0, 1, 2, 3, 4, 5, 6, 4, 5 });
    }

    /// <summary>
    /// 【2026-12-05 X6 原版·空中360°旋转斩 Aerial_Spin】身体层。
    /// x6_zero.json spriteFrames[16].Spin 的 8 帧 region 起点是 [107,0]（图集 c1），
    /// 即 c1..c8，跳过 c0 —— 不能用 GetFramesByFile 默认 0 起，否则错帧。
    /// Aerial_Spin 的 ../Sprite:frame track = [0,1,2,3,4,5,6,7,0,1]，
    /// 映射回图集索引 = [1,2,3,4,5,6,7,8,1,2]（最后 0.6s 的 frame11 超出 clip 时长 0.294s，忽略）。
    /// </summary>
    public static Sprite[] GetZeroSpinBodyFrames()
    {
        var raw = GetZeroAttackFrames("zero/Attacks/spr_pla_Zero_spin.png", 9, saberLayer: false);
        return SliceByRange(raw, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 1, 2 });
    }

    /// <summary>Aerial_Spin 剑光层：spriteFrames[106].Spin 8 帧，center pivot；
    /// track = [0..7,0,1]，按此顺序播放。剑光位置固定在 (7,-7)，无位移。</summary>
    public static Sprite[] GetZeroSpinSaberOverlay()
    {
        var raw = GetZeroAttackFrames(
            "zero/Attacks/Saber/spr_pla_Zero_Saber_spin.png", 8, saberLayer: true);
        return SliceByRange(raw, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 0, 1 });
    }

    /// <summary>
    /// 【X6 原版升龙斩 Uppercut】身体层 11 帧（spriteFrames[16].Uppercut，c0..c10）。
    /// 源码分段：Uppercut 起手 bodyFrames=[0,1,2,3]、Uppercut_intro/Loop=[4,5,6,7]、
    /// Uppercut_End=[8,9,10]，合起来正好是完整 c0..c10 的升龙全过程。
    /// 地面按下+攻击必须用这套，不能回退 Saber 三段斩（那正是"地面打出第二斩"的根因）。
    /// </summary>
    /// <summary>
    /// 【v124】升龙身体帧·统一 pivot 版（原版绿剑光专用）。
    /// 绿剑光走源码 SHIFT 表、无 tune 补偿，那套偏移是按 Slice 的统一 pivot 基准
    /// （c0 算出、距格顶 78px）调好的；必须用统一 pivot 身体帧才对准。
    /// 走 GetFramesByFile 原缓存槽，与 v123 逐帧脚底版（专用槽）互不干扰。
    /// </summary>
    public static Sprite[] GetZeroUppercutBodyFramesUnified()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_uppercut.png");

    public static Sprite[] GetZeroUppercutBodyFrames()
    {
        // 【v123】升龙身体帧逐帧脚底 pivot 重建。
        // 根因：Slice() 对所有 11 帧用【统一 pivot】(由 c0 算出，距格顶 78px)，
        // 但实测 c4~c10 的内容脚底距格顶 87~88px —— 比统一 pivot 低 9~10px，
        // 游戏里这几帧身体沉下去，而特效按原点定位不跟着沉 → 特效相对人物偏高
        // 9~10px（用户实机"电光和人物分离"）。工作台对齐工作台的 BODY_FOOT
        // 逐帧脚底 [79,79,80,79,88,88,...]，所以工作台看着贴合、游戏里偏。
        // 修复：逐帧按 alpha 内容脚底重建 pivot.y，与工作台逐帧脚底基准一致。
        // 只改 Y 锚点，pivot.x 正确从像素坐标换算回归一化（不同于 RebuildWithFootPivot
        // 直接用 s.pivot.x 当归一的隐患），ppu/rect/帧序都不动。
        // 专用缓存槽，不污染 GetFramesByFile 的原缓存，也不影响任何其他动作。
        const string key = "Zero:UppercutBody:footpivot";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;
        var raw = GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_uppercut.png");
        if (raw == null || raw.Length == 0) return raw;
        var rebuilt = RebuildUppercutFootPivot(raw);
        SpriteCache[key] = rebuilt;
        _log?.LogInfo($"UppercutBody: rebuilt {rebuilt.Length} frames with per-frame foot pivot (was unified pivot)");
        return rebuilt;
    }

    /// <summary>
    /// 【v123】升龙身体帧专用：逐帧按自身 alpha 内容脚底重建 pivot.y。
    /// 与 RebuildPivotY 不同——这里每帧独立算脚底（升龙 c4~c10 跳升 9~10px）；
    /// 与 RebuildWithFootPivot 不同——这里 pivot.x 用 s.pivot.x/rect.width 正确换算
    /// 回归一化（Unity Sprite.pivot getter 返回像素坐标，直接当归一化会甩出画面），
    /// 且 ppu 恒定不改、不缩放。只改 pivot.y，帧序/水平基准/rect 全部保留。
    /// </summary>
    private static Sprite[] RebuildUppercutFootPivot(Sprite[] src)
    {
        if (src == null || src.Length == 0) return src;
        var list = new List<Sprite>(src.Length);
        for (int i = 0; i < src.Length; i++)
        {
            var s = src[i];
            if (s == null) { list.Add(s); continue; }
            var tex = s.texture;
            var rect = s.rect;
            int x = Mathf.RoundToInt(rect.x), y = Mathf.RoundToInt(rect.y);
            int w = Mathf.RoundToInt(rect.width), h = Mathf.RoundToInt(rect.height);
            Color[] px = null;
            try { px = tex.GetPixels(x, y, w, h); }
            catch (System.Exception e)
            {
                _log?.LogDebug($"RebuildUppercutFootPivot: GetPixels failed on {s.name}: {e.Message}");
            }
            if (px == null || px.Length != w * h || h <= 0) { list.Add(s); continue; }

            // rect.y 是纹理底边；GetPixels 第 0 行 = 该底边，bottom = 距底行数 = 脚底。
            int bottom = -1;
            for (int yy = 0; yy < h && bottom < 0; yy++)
            {
                int row = yy * w;
                for (int xx = 0; xx < w; xx++)
                    if (px[row + xx].a > 0.08f) { bottom = yy; break; }
            }
            if (bottom < 0) { list.Add(s); continue; }

            float pivotX = w > 0f ? s.pivot.x / s.rect.width : 0.5f;
            float pivotY = (bottom + 0.5f) / h;
            var ns = Sprite.Create(tex, rect, new Vector2(pivotX, pivotY),
                PixelsPerUnit, 0, SpriteMeshType.FullRect);
            ns.name = s.name;
            list.Add(ns);
        }
        return list.ToArray();
    }

    /// <summary>升龙斩剑光层：spriteFrames[106].Uppercut 8 帧，center pivot。</summary>
    public static Sprite[] GetZeroUppercutSaberOverlay()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/Saber/spr_pla_Zero_Saber_uppercut.png",
                           normalizeBody: false);

    /// <summary>
    /// 【v117】升龙斩属性特效层：X5 Ryuenjin [X4] 行的火/电升龙特效，各 8 帧，
    /// 从 sheets_clean 保色源切出、镜像朝右、140x130 center pivot，与现有剑光层同坐标系。
    /// 电图集 v117 由 fx3 复制一份插到 fx4 后凑齐 8 帧（用户实测电对齐直接用火的数据）。
    /// 由 tuning.uppercutElementFx 选择：0=原版绿色剑光 1=火焰 2=电柱。
    /// </summary>
    public static Sprite[] GetZeroUppercutFireFx()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/Saber/spr_pla_Zero_Saber_uppercut_fire.png",
                           normalizeBody: false);

    public static Sprite[] GetZeroUppercutElectricFx()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/Saber/spr_pla_Zero_Saber_uppercut_electric.png",
                           normalizeBody: false);

    /// <summary>
    /// 【X6 原版·蹲斩】ATTACK Crouch_Slash：身体层 11 帧（源码 bodyFrames
    /// [1,2,3,4,5,6,7,8,9,9,11]，素材已按此序列烘焙）。
    /// 地面按下+攻击必须用它，不能回退 Saber_1 站立斩。
    /// </summary>
    public static Sprite[] GetZeroCrouchSlashFrames()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_crouch_slash.png");

    /// <summary>蹲斩剑光层：源码 Saber_Content/AnimatedSprite:frame = 0..8，center pivot。</summary>
    public static Sprite[] GetZeroCrouchSaberOverlay()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/Saber/spr_pla_Zero_Saber_crouch_slash.png",
                           normalizeBody: false);

    /// <summary>
    /// 【X6 原版·攀墙斩·2026-12-02 最终版】PLAYER_ZERO_WALL_SLASH。
    /// X6Data.generated.cs:394 铁证：Wall_slash 是 15 帧合成帧，saberAnim=""、
    /// saberPosition 空 —— 原版没有独立剑光层。前 7 帧是贴墙 idle（"爬墙帧"），
    /// 混进攻击序列才导致实机鬼畜；只用后 8 帧挥剑，帧间连贯、剑光天然贴合手部
    /// （见 _diag/canvas/wall_composite8_check.png）。故回归单层合成帧：
    ///   spr_pla_Zero_wall_slash.png (92x70 x 8)，无独立剑光 overlay。
    /// 素材由 bake_x6_zero_attacks.py 从 X6_Zero.png y1045..1115 后 8 段烘焙。
    /// </summary>
    public static Sprite[] GetZeroWallSlashFrames()
        // 素材按身体质心 x=25 烘焙；pivot.x 固定到 25/92，避免用首帧内容中心
        // （含剑光、x≈30）导致人偶朝单向固定偏移。
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_wall_slash.png",
                           fixedPivotX: 25f / 92f);

    /// <summary>
    /// 【用户手绘·行走斩】地面移动中按攻击触发。14 帧 107x107，帧内已含
    /// 白绿剑光（与跑姿同坐标系、脚底 y≈77），无独立叠加层。
    /// </summary>
    public static Sprite[] GetZeroRunSlashFrames()
        => GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_run_slash.png");

    /// <summary>
    /// 【相位表·行走斩】14列(起始腿相位 p0=0..13) x 8行(挥剑进度 t=0..7)。
    /// 帧索引 = p0*8 + t：每行 = body[t] 叠加 legs[(p0+t)%14]。
    /// 单层渲染即可同时保证「挥剑从起手顺序播」+「腿相位从点击相位连续走」,
    /// 且切回行走零跳变。素材全部来自用户手绘的 body/legs 分层图。
    /// pivot 必须与 Run 帧一致，否则切回行走腿跳。
    /// </summary>
    public const int RunSlashPhaseCount = 14;
    public const int RunSlashSwingCount = 8;

    public static Sprite[] GetZeroRunSlashPhaseGrid()
    {
        const string key = "zero:runslash:phasegrid";
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string resourceName = ResolveResource(CharacterId.Zero,
            "zero/Attacks/spr_pla_Zero_run_slash_phasegrid.png");
        if (resourceName == null) return Array.Empty<Sprite>();
        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        // 【2026-12-01 二次修复】单格扩宽到 136x107：
        //   旧 107 宽画布装不下最宽剑光（右缘 111 > 107 被切平），
        //   上一版用「整帧平移」避开 → 质心逐帧跳变 16px → 人物左右抖动。
        //   现在画布 136 宽、人偶质心统一锚定 x=68（正中央），
        //   剑光最大右缘 125 < 136 完整保留，质心恒定不再抖动。
        //   pivot.x 仍为 0.5（=68/136），角色屏幕位置与旧版完全一致。
        const int cellW = 136;
        const int cellH = 107;
        // 【2026-12-01「挥剑期间人物消失」根因·已实机日志实锤】
        // 旧代码用 runFrames[0].pivot —— 但 Unity 的 Sprite.pivot getter 返回的是
        // 【像素坐标】(约 54 x 29)，而 Sprite.Create 的 pivot 参数要的是【归一化 0~1】。
        // 直接混用 → 实际 pivot = 54*107≈5778, 29*107≈3103 像素，人偶被甩出画面外，
        // 症状正是「挥剑期间完全看不见、挥剑结束切回行走立刻恢复」。
        // 单层版 GetZeroRunSlashFrames 走 Slice，用的就是下面的归一化脚底 pivot，
        // 所以从不消失。这里必须与之一致，绝不能再用 Sprite.pivot。
        Vector2 pivot = new Vector2(0.5f, FootPivotY(CharacterId.Zero));

        var list = new List<Sprite>(RunSlashPhaseCount * RunSlashSwingCount);
        // 【索引体系必须与运行时取帧一致】运行时 frameIndex = p0*8 + t，
        // 故外层 p0、内层 t，list[p0*8+t] 才是格子(列p0, 行t)。
        // 旧代码外层 t、内层 p0 排成 t*14+p0，与运行时错位 → 取到别的格子。
        // 行 t 从图片顶部往下；Unity 纹理 v 向上 → 第 t 行的 yBase = H-(t+1)*cell。
        for (int p0 = 0; p0 < RunSlashPhaseCount; p0++)
        {
            for (int t = 0; t < RunSlashSwingCount; t++)
            {
                int yBase = tex.height - (t + 1) * cellH;
                var rect = new Rect(p0 * cellW, yBase, cellW, cellH);
                var sp = Sprite.Create(tex, rect, pivot, PixelsPerUnit, 0, SpriteMeshType.FullRect);
                sp.name = key + "#p" + p0 + "t" + t;
                list.Add(sp);
            }
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded Zero run-slash phase grid: {frames.Length} frames (14x8)");
        return frames;
    }

    /// <summary>
    /// 【分层行走斩】身体层：原 base 第 3~10 帧（索引 2..9，8 帧有效挥剑），
    /// 只含上半身 + 白绿剑光，腿部透明。与腿层叠加成完整人偶。
    /// </summary>
    public static Sprite[] GetZeroRunSlashBodyFrames()
        => GetZeroRunSlashLayer("zero/Attacks/spr_pla_Zero_run_slash_body.png", 8);

    /// <summary>【分层行走斩】腿层：原版 Run 播放序 seq00..13 共 14 帧纯腿。</summary>
    public static Sprite[] GetZeroRunSlashLegFrames()
        => GetZeroRunSlashLayer("zero/Attacks/spr_pla_Zero_run_slash_legs.png", 14);

    /// <summary>
    /// 分层图层专用加载：两层共享同一 pivot（= Run 帧 pivot），保证逐像素叠加对齐；
    /// 切回行走帧时腿部相位一致、零跳变。不走 Slice 的"首格 alpha 反推 pivot"
    /// （身体层首格是待机姿势、腿层首格是跑步腿，反推值必然不同 → 错位）。
    /// </summary>
    private static Sprite[] GetZeroRunSlashLayer(string relativePath, int frameCount)
    {
        string key = "zero:runslashlayer:" + relativePath;
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string resourceName = ResolveResource(CharacterId.Zero, relativePath);
        if (resourceName == null) return Array.Empty<Sprite>();
        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        int fw, fh;
        if (!TryFrameSizeForFile(relativePath, out fw, out fh)) { fw = fh = 107; }
        // 归一化脚底 pivot（与 Slice 产出的行走帧一致）。切勿用 Sprite.pivot getter
        // ——它返回像素坐标，当归一化 pivot 传给 Sprite.Create 会把人偶甩出画面。
        Vector2 pivot = new Vector2(0.5f, FootPivotY(CharacterId.Zero));

        int cols = Mathf.Max(1, tex.width / fw);
        var list = new List<Sprite>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            int r = i / cols, c = i % cols;
            int yBase = tex.height - (r + 1) * fh;
            if (yBase < 0) break;
            var rect = new Rect(c * fw, yBase, fw, fh);
            var sp = Sprite.Create(tex, rect, pivot, PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded Zero run-slash layer {Path.GetFileName(relativePath)}: {frames.Length} frames ({fw}x{fh})");
        return frames;
    }

    /// <summary>
    /// Zero 冲刺斩身体帧（107网格）。源码 body frame = [0..6] 共 7 帧；
    /// 2026-12-02 用户在素材工作台把 X5 Air Slash 剑光对齐后，剑光为 8 帧。
    /// 身体帧 0 是起手、不与剑光同步（用户："光剑帧0对应身体帧1"），
    /// 末帧 6 重复两次补齐第 8 帧 → 播放序列 [1,2,3,4,5,6,6,6]，
    /// 与 8 帧剑光逐帧一一对应（bodyMap，见 tune/dash_slash_tune_user_final.json）。
    /// </summary>
    public static Sprite[] GetZeroDashSlashFrames()
    {
        var raw = GetFramesByFile(CharacterId.Zero, "zero/Attacks/spr_pla_Zero_dash_slash.png");
        return SliceByRange(raw, new[] { 1, 2, 3, 4, 5, 6, 6, 6 });
    }

    /// <summary>Zero 空斩/冲刺斩剑光叠加层（Attacks/Saber/*，frame track [0..6]/[0..5]）。</summary>
    public static Sprite[] GetZeroAirSaberOverlay()
    {
        var raw = GetSaberOverlay(CharacterId.Zero, "air_slash");
        return SliceByRange(raw, new[] { 0, 1, 2, 3, 4, 5 });
    }
    /// <summary>
    /// Zero 冲刺斩剑光叠加层：X5 Air Slash 完整 8 帧（已烘焙用户逐帧偏移+旋转）。
    /// 【2026-12-02 光剑消失根治】不能走 GetSaberOverlay→GetFramesByFile→Slice：
    /// Slice 用步长3采样判"全透明格"，而烘焙后的剑光第0帧只有 9 个像素（绿点），
    /// 步长3采样命中 0 → 被当空格 hitEmpty break → 整张图集切出 0 帧 → 光剑完全消失。
    /// 改用 GetZeroAttackFrames：按源码帧数(8)精确切、不遇空格中止、剑光层 center pivot，
    /// 与三段斩/空中斩的可靠路径一致。
    /// </summary>
    public static Sprite[] GetZeroDashSaberOverlay()
    {
        var raw = GetZeroAttackFrames(
            "zero/Attacks/Saber/spr_pla_Zero_Saber_dash_slash.png", 8, saberLayer: true);
        return SliceByRange(raw, new[] { 0, 1, 2, 3, 4, 5, 6, 7 });
    }

    /// <summary>按具体文件路径取帧（用于三段斩之类动态切换的招式帧）。</summary>
    public static Sprite[] GetFramesByFile(CharacterId id, string relativePath,
                                           bool normalizeBody = true, float? fixedPivotX = null)
    {
        string key = id + ":file:" + relativePath + (normalizeBody ? "" : ":raw")
                   + (fixedPivotX.HasValue ? ":px" + fixedPivotX.Value.ToString("F3") : "");
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        string resourceName = ResolveResource(id, relativePath);
        if (resourceName == null) return Array.Empty<Sprite>();

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        int fw, fh;
        if (!TryFrameSizeForFile(relativePath, out fw, out fh)) { fw = fh = FrameSize(id); }
        Sprite[] frames = Slice(tex, fw, fh, key, id, normalizeBody, fixedPivotX);
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded {frames.Length} frames from {Path.GetFileName(relativePath)} ({fw}x{fh})");
        return frames;
    }

    // ---------- 真·投射物（严格照 Code Red 的 proj_*.tscn region 定义）----------

    /// <summary>
    /// 原版子弹帧的精确像素 region（x, y, w, h），Y 为 Godot 坐标系（顶部为 0）。
    /// 数据来源（不再靠猜）：
    ///   proj_x_buster_level_1.tscn -> x_buster_level_1.png, 帧序 [7,6,5,4,3]
    ///   proj_x_buster_level_2.tscn -> x_buster_level_2.png, 帧序 [1,4,3,2]（见 tscn）
    ///   proj_x_buster_level_3.tscn -> x_buster_level_3.png, 5 帧
    /// 这些 region 是横向飞行的能量弹本体，绝不能拿蓄力光球代替。
    /// </summary>
    private static readonly Dictionary<string, int[]> ProjectileRegions =
        new Dictionary<string, int[]>
        {
            // x_buster_level_1.png 32x32，5 帧 16x8（源码 region 顺序 [7,6,5,4,3]）
            ["x_buster_l1.png"] = new[]
            {
                0,16,16,8,   16,8,16,8,   0,8,16,8,   16,0,16,8,   0,0,16,8,
            },
            // x_buster_level_2.png 64x36，4 帧 32x18（源码 region 顺序）
            ["x_buster_l2.png"] = new[]
            {
                0,0,32,18,   32,18,32,18,   32,0,32,18,   0,18,32,18,
            },
            // x_buster_level_3.png 192x64，5 帧 64x32（源码 region 顺序）
            ["x_buster_l3.png"] = new[]
            {
                64,32,64,32,  0,32,64,32,  128,0,64,32,  0,0,64,32,  64,0,64,32,
            },
            // Zero 手炮 spr_proj_player_Z_buster.png 120x30，按 30x30 均分 4 帧
            ["z_buster.png"] = new[]
            {
                0,0,30,30,  30,0,30,30,  60,0,30,30,  90,0,30,30,
            },
            // 【2026-12-04 终极甲专属蓄力炮】Code Red 源图 432x116 的 72x58 格：
            // 上排 0-3 = 飞行弹 Plasma Shot；下排 0-3 = 命中残留球（各 4 帧 @20/30fps）。
            // 已烘焙成两条独立 288x58 条带，region y 统一为 0。
            ["x_buster_plasma.png"] = new[]
            {
                0,0,72,58,  72,0,72,58,  144,0,72,58,  216,0,72,58,
            },
            // 【2026-12-05 X5 猎鹰甲专属炮】Spear Charge Shot：X5 武器表 4 帧针状弹，
            // 256x32 条带，4 帧各 64x32。
            ["x_buster_spear.png"] = new[]
            {
                0,0,64,32,  64,0,64,32,  128,0,64,32,  192,0,64,32,
            },
            ["x_buster_plasma_ball.png"] = new[]
            {
                0,0,72,58,  72,0,72,58,  144,0,72,58,  216,0,72,58,
            },
        };

    /// <summary>按源码 region 取真投射物帧。Godot Y 向下，Unity 纹理 Y 向上，故 yBase=tex.height-(y+h)。</summary>
    public static Sprite[] GetProjectileFrames(string fileName)
    {
        string key = "proj:" + fileName;
        Sprite[] cached;
        if (EffectFramesCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        int[] regions;
        if (!ProjectileRegions.TryGetValue(fileName, out regions))
        {
            _log?.LogWarning($"No projectile regions for {fileName}");
            return Array.Empty<Sprite>();
        }

        string suffix = ".Assets.fx." + fileName;
        string resourceName = _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName == null)
        {
            _log?.LogWarning($"Projectile resource missing: {fileName}");
            return Array.Empty<Sprite>();
        }

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        int frameCount = regions.Length / 4;
        var list = new List<Sprite>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            int x = regions[i * 4];
            int y = regions[i * 4 + 1];
            int w = regions[i * 4 + 2];
            int h = regions[i * 4 + 3];
            int yBase = tex.height - (y + h);   // Godot Y 翻转
            var sprite = Sprite.Create(tex, new Rect(x, yBase, w, h),
                new Vector2(0.5f, 0.5f), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sprite.name = key + "#" + i;
            list.Add(sprite);
        }

        var frames = list.ToArray();
        EffectFramesCache[key] = frames;
        _log?.LogInfo($"Loaded projectile {fileName}: {frames.Length} frames (source regions)");
        return frames;
    }

    // ---------- 猎鹰甲能量护盾（用户自制 5 帧 strip，三方向各自烘焙逐帧偏移）----------

    private static readonly Dictionary<int, Sprite[]> FalconShieldCache = new Dictionary<int, Sprite[]>();

    /// <summary>
    /// X5 猎鹰甲能量护盾 5 帧（用户自制素材，2026-12-06 工作台对齐定稿）。
    /// dir: 0=平飞(off) / 1=上飞(offUp) / -1=下飞(offDown)。
    /// 三张 strip 由 _diag/bake_falcon_shield_dirs.py 把工作台逐帧偏移烘焙进 400 格画布；
    /// 中心 pivot，PPU=100，不做额外旋转（倾角由控制器运行时按飞行方向套用）。
    /// </summary>
    public static Sprite[] GetFalconShieldFrames(int dir)
    {
        Sprite[] cached;
        if (FalconShieldCache.TryGetValue(dir, out cached) && cached != null && cached.Length > 0)
            return cached;

        // 【2026-12-06 所见即所得定案】三方向统一用干净素材 shield_base.png（不烘焙逐帧偏移）。
        // 逐帧偏移改由 FalconShieldFxController 在运行时按工作台公式加到位置，避免"烘焙偏移被旋转"。
        string file = "shield_base.png";
        string suffix = ".Assets.armors.falcon." + file;
        string resourceName = _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName == null)
        {
            _log?.LogWarning($"[FALCONshield] resource missing: {file}");
            return Array.Empty<Sprite>();
        }

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        const int cell = 400;
        const int frames = 5;
        var list = new List<Sprite>(frames);
        for (int i = 0; i < frames; i++)
        {
            var rect = new Rect(i * cell, 0, cell, cell);
            var sp = Sprite.Create(tex, rect, new Vector2(0.5f, 0.5f),
                PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = $"FalconShield_{dir}#{i}";
            list.Add(sp);
        }
        var arr = list.ToArray();
        FalconShieldCache[dir] = arr;
        _log?.LogInfo($"[FALCONshield] loaded {file}: {arr.Length} frames");
        return arr;
    }

    // ---------- 特效（横向多帧图集，逐帧播放）----------

    private static readonly Dictionary<string, Sprite[]> EffectFramesCache = new Dictionary<string, Sprite[]>();

    /// <summary>
    /// 特效图集的单帧尺寸（实测自 Code Red 素材，逐帧验证过）。
    /// 这些图都是横向排列的连贯动画帧，绝不能整张当一张 Sprite 显示——
    /// 否则一整排月牙/火花/光球会同时叠在屏幕上（M2 实机 bug）。
    /// x_charge_fx 特殊：504x150 = 7列 x 2行，第 0 行是环绕粒子，第 1 行是聚气光球。
    /// </summary>
    private static bool TryEffectFrameSize(string fileName, out int fw, out int fh)
    {
        fw = fh = 0;
        switch (fileName)
        {
            case "x_buster_intro.png": fw = 27; fh = 26; return true;  // 135x26 = 5 帧（修正旧值 26 导致切帧错位）
            case "x_fire_wave.png": fw = 25; fh = 25; return true;
            case "zero_saber_slash.png": fw = 49; fh = 64; return true;
            case "zero_buster_charge.png": fw = 63; fh = 30; return true;
            case "x_charge_fx.png": fw = 72; fh = 75; return true;
            case "x_wind_cutter.png": fw = 70; fh = 78; return true;
            case "x_buster_charge.png": fw = 21; fh = 40; return true;
            // 【炮口 muzzleflash】EntityPlayer_X.tscn SubResource 418/432 的 region 原尺寸：
            //   Lv1 buster_2: 39x39（156x39=4帧）
            //   Lv2 buster_3 front/back: 68x75（340x75=5帧）
            //   Lv3 buster_4 front/back: 120x82（720x82=6帧）
            case "x_muzzle_l2.png": fw = 39; fh = 39; return true;
            case "x_muzzle_l3_front.png":
            case "x_muzzle_l3_back.png": fw = 68; fh = 75; return true;
            case "x_muzzle_l4_front.png":
            case "x_muzzle_l4_back.png": fw = 120; fh = 82; return true;
            // EntityPlayer_X.tscn Dash_jet_effect: 7 帧 45x30 @26fps，第 7 帧 null。
            case "dash_jet.png": fw = 45; fh = 30; return true;
            // EntityPlayer_Zero.tscn Dash_jet_effect: 7 帧 43x31 @26fps（spr_par_play_dash_z.png 301x31）。
            case "dash_jet_z.png": fw = 43; fh = 31; return true;
            // 【2026-12-08 X6 影子甲(忍者甲)】手里剑 12 帧 24x24（PS1 Weapons.png b20 上行，
            // 用户权威指认；蓝底已去、居中于 24x24 格）、蓄力円月輪外圈 9 帧 80x76（b20 下行）。
            case "shadow_shuriken.png": fw = 24; fh = 24; return true;
            case "shadow_moon.png": fw = 80; fh = 76; return true;
            // 【v64 终极甲入场特效】丝之歌原生的三个单帧特效（整张图当一帧，帧尺寸=图尺寸）。
            //   4=ult_entry_core —— v65 起换成 flower_ring_burst(272x272 中心发光)，
            //     旧版是 Roar_wave_white_full 252x246 中心爆闪。
            //   3=ult_entry_ripple (roar_wave_wraith 同心涟漪) 512x512
            //   2=ult_entry_spike (Roar_wave_white 放射尖刺环) 502x493
            case "ult_entry_core.png": fw = 272; fh = 272; return true;
            case "ult_entry_ripple.png": fw = 512; fh = 512; return true;
            case "ult_entry_spike.png": fw = 502; fh = 493; return true;
            // 【v65 换大黄蜂入场特效】发光 + 三张符文帧（丝之歌原生，单帧整图）。
            case "hornet_entry_glow.png": fw = 272; fh = 272; return true;
            case "hornet_entry_silk_bomb.png": fw = 210; fh = 246; return true;
            case "hornet_entry_rune_rage.png": fw = 470; fh = 531; return true;
            case "hornet_entry_silk_sphere.png": fw = 424; fh = 422; return true;
            // 【v67】大黄蜂白闪遮罩：不透明实心圆盘 192x192（中心90%全白），放大后完整盖住人物。
            case "hornet_entry_cover.png": fw = 192; fh = 192; return true;
            default: return false;
        }
    }

    /// <summary>
    /// 取特效的逐帧 Sprite 数组。默认取第 0 行；x_charge_fx 可用 row=1 取光球行。
    /// 帧按 Godot 原始顺序（图左→右），Unity 纹理 Y 向上需翻转行索引。
    /// </summary>
    public static Sprite[] GetEffectFrames(string fileName, int row = 0)
    {
        string key = "fx:" + fileName + ":r" + row;
        Sprite[] cached;
        if (EffectFramesCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        int fw, fh;
        if (!TryEffectFrameSize(fileName, out fw, out fh))
        {
            _log?.LogWarning($"No frame size for effect {fileName}");
            return Array.Empty<Sprite>();
        }

        string suffix = ".Assets.fx." + fileName;
        string resourceName = _resourceNames?.FirstOrDefault(n =>
            n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName == null)
        {
            _log?.LogDebug($"Effect resource missing: {fileName}");
            return Array.Empty<Sprite>();
        }

        Texture2D tex = LoadTexture(resourceName);
        if (tex == null) return Array.Empty<Sprite>();

        // 特效起点 X 一般有透明留白，按帧宽均分即可（透明边属于动画的一部分）
        int cols = tex.width / fw;
        int totalRows = tex.height / fh;
        if (row < 0 || row >= totalRows) row = 0;

        var list = new List<Sprite>(cols);
        for (int c = 0; c < cols; c++)
        {
            // Unity 纹理底部 y=0；Godot 第 0 行在顶部 → yBase = height - (row+1)*fh
            int yBase = tex.height - (row + 1) * fh;
            var sprite = Sprite.Create(tex, new Rect(c * fw, yBase, fw, fh),
                new Vector2(0.5f, 0.5f), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sprite.name = key + "#" + c;
            list.Add(sprite);
        }

        var frames = list.ToArray();
        EffectFramesCache[key] = frames;
        _log?.LogInfo($"Loaded effect {fileName} row{row}: {frames.Length} frames ({fw}x{fh})");
        return frames;
    }

    /// <summary>兼容旧调用：返回特效第 0 帧（单帧图)x_wind_cutter 等可直接用。</summary>
    public static Sprite GetEffect(string fileName)
    {
        var frames = GetEffectFrames(fileName);
        return frames != null && frames.Length > 0 ? frames[0] : null;
    }

    /// <summary>
    /// 【2026-12-06 X5 Shin Messenkou 真素材】真灭闪光 / 落凤破共用的炮弹帧 shot_20~23。
    /// 源：PlayStation - Mega Man X5 - Playable Characters - Zero.png，文字 "Shin Messenkou" 下方帧行，
    /// 已烘焙成 4 张独立 PNG（26x60/28x62/30x52/28x62，蓝色上射弹，pivot 居中）。
    /// 这些是单帧图（不是图集切片），按原尺寸+PixelsPerUnit 建 Sprite，绝不拉伸变形。
    /// </summary>
    public static Sprite[] GetZeroGigaShotFrames()
        => GetShinMessenkouFrames("shot", 20, 23, "zero:giga:shin_messenkou_shot", 0.5f);

    /// <summary>
    /// 【v32 灵丝升腾通用模板】裸X Victory 帧（PS1 X6 官方 Victory 白字段，b21）。
    /// 帧 0=站立握拳蓄力 / 1,2=过渡 / 3=举头等待骨钉命中屋顶 / 4=离地过渡 / 5=能量包裹升空。
    /// 每帧是紧裁剪独立 PNG(约45x81)，按 alpha 底边算脚底 pivot，ppu 恒定 100，不拉伸。
    /// </summary>
    public static Sprite[] GetSuperJumpVictoryFrames()
        => GetBareXStateFrames("b21", 0, 5, "x:superjump:victory");

    /// <summary>
    /// 【2026-12-21】飞针挂圈（Harpoon Dash / 挂住期间）复用的 Zipline Attach 挂索帧。
    /// 原版用作攀杆（Zipline）动作，现复用到丝之歌飞针挂圈姿势。
    /// 第一版：裸X 用已 baked 的 Code Red spr_pla_X_zipline.png（3帧 108x108）。
    /// 其余角色/装甲暂共用这套；后续从 X5_Falcon(r15 ZiplineAttach) / X6_Shadow / X5_Zero(r20 ZiplineAttack)
    /// 保色源切出对应帧后，按 character/armor 分派替换。
    /// </summary>
    public static Sprite[] GetZiplineFrames(CharacterId character = CharacterId.X, int armor = 0)
    {
        // 当前只有裸X 3帧已 baked；所有角色先用这套跑通链路。
        return GetFramesByFile(CharacterId.X, "spr_pla_X_zipline.png");
    }

    /// <summary>
    /// 【v111 甲X准备动作】三套装甲 Victory 起步帧（f00-f05，同裸X b21 索引语义）。
    /// 来源：从 tools/x6_work/sheets_clean 保色原图，按官方标签 "Victory" 正下方帧重新切分
    /// （Falcon=PS1 X6 r19 / Shadow=PS1 X6 r19 / Ultimate=PS1 X4 r20），人物完整、有脸、
    /// 青绿装甲保色、f05 能量场齐全；透明底、脚底对齐、ppu=100，与裸X b21 完全同坐标系。
    /// f0-f4=胜利姿势人物帧 / f05=能量包裹过渡帧（用户 v111 确认保留）。
    /// v110 旧注释指向的 x5_falcon_r1/b19（隔离区）已不存在，v111 起统一走本目录。
    /// </summary>
    public static Sprite[] GetFalconSuperJumpVictoryFrames()
        => GetArmorVictoryFrames("armors/falcon/victory", "x:superjump:victory:falcon");

    public static Sprite[] GetShadowSuperJumpVictoryFrames()
        => GetArmorVictoryFrames("armors/shadow/victory", "x:superjump:victory:shadow");

    public static Sprite[] GetUltimateSuperJumpVictoryFrames()
        => GetArmorVictoryFrames("armors/ultimate/victory", "x:superjump:victory:ultimate");

    private static Sprite[] GetArmorVictoryFrames(string relDir, string key)
    {
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;
        var list = new List<Sprite>();
        for (int i = 0; i <= 5; i++)
        {
            string rel = $"{relDir}/f{i:00}.png";
            string resourceName = ResolveResource(CharacterId.X, rel);
            if (resourceName == null) { _log?.LogWarning($"[SUPERJUMP] armor frame missing: {rel}"); continue; }
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            float pivotY = 0f;
            try
            {
                var px = tex.GetPixels();
                for (int y = 0; y < tex.height; y++)
                {
                    bool any = false;
                    int row = y * tex.width;
                    for (int x = 0; x < tex.width; x++)
                        if (px[row + x].a > 0.08f) { any = true; break; }
                    if (any) { pivotY = (float)y / tex.height; break; }
                }
            }
            catch { pivotY = 0.05f; }
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, pivotY), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + i;
            list.Add(sp);
        }
        SpriteCache[key] = list.ToArray();
        _log?.LogInfo($"[SUPERJUMP] loaded {list.Count} {key} frames ({relDir})");
        return SpriteCache[key];
    }

    /// <summary>
    /// 【v33 用户定案】只旋转"帧内容"，不旋转人偶 transform。
    /// 正角度 = Unity  customary CCW（与 transform.localEulerAngles.z 正向一致）；
    /// 支持 90 / 180 / 270，pivot 按 Sprite.pivot（像素坐标）同步换算后重建 Sprite，
    /// 保证旋转前后脚底/身体锚点仍是同一个物理点。
    /// </summary>
    public static Sprite RotateSpriteContent(Sprite src, float degrees)
    {
        if (src == null) return null;
        int angle = ((Mathf.RoundToInt(degrees) % 360) + 360) % 360;
        if (angle == 0) return src;
        if (angle != 90 && angle != 180 && angle != 270) return src;

        Rect r = src.rect;
        int w = Mathf.Max(1, Mathf.RoundToInt(r.width));
        int h = Mathf.Max(1, Mathf.RoundToInt(r.height));
        Color[] srcPx;
        try { srcPx = src.texture.GetPixels(Mathf.RoundToInt(r.x), Mathf.RoundToInt(r.y), w, h); }
        catch { return src; }
        if (srcPx == null || srcPx.Length != w * h) return src;

        bool swap = angle == 90 || angle == 270;
        int nw = swap ? h : w;
        int nh = swap ? w : h;
        var dst = new Color[nw * nh];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx, dy;
                if (angle == 90) { dx = h - 1 - y; dy = x; }              // CCW 90
                else if (angle == 270) { dx = y; dy = w - 1 - x; }        // CW 90
                else { dx = w - 1 - x; dy = h - 1 - y; }                  // 180
                dst[dy * nw + dx] = srcPx[y * w + x];
            }
        }

        var tex = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
        tex.filterMode = src.texture.filterMode;
        tex.wrapMode = src.texture.wrapMode;
        tex.anisoLevel = src.texture.anisoLevel;
        tex.SetPixels(dst);
        tex.Apply(false, true);

        // Sprite.pivot 返回的是【像素坐标】，Sprite.Create 的 pivot 要【归一化 0~1】。
        float px = Mathf.Clamp01(src.pivot.x / w);
        float py = Mathf.Clamp01(src.pivot.y / h);
        Vector2 np;
        if (angle == 90) np = new Vector2(1f - py, px);
        else if (angle == 270) np = new Vector2(py, 1f - px);
        else np = new Vector2(1f - px, 1f - py);

        var rotated = Sprite.Create(tex, new Rect(0, 0, nw, nh), np,
            src.pixelsPerUnit, 0, SpriteMeshType.FullRect);
        rotated.name = src.name + ":rot" + angle;
        return rotated;
    }

    private static Sprite[] GetBareXStateFrames(string band, int from, int to, string key)
    {
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;
        var list = new List<Sprite>();
        for (int i = from; i <= to; i++)
        {
            // 【v107 根治】旧写法 $"f{i:02d}.png" 是错的：.NET 自定义数值格式里
            // 只有 '0' 是补位占位符，'2'/'d' 会被当字面量 → i=0 生成 f02d.png（非 f00.png），
            // 导致 b21 Victory 帧 1285+ 次全部加载 0 帧、准备动作露出宿主原生下蹲。
            // 正确补零两位格式是 {i:00}（或 {i:D2}）。资源实际名为 f00.png~f08.png。
            string rel = $"x6_barex_states/{band}/f{i:00}.png";
            string resourceName = ResolveResource(CharacterId.X, rel);
            if (resourceName == null) { _log?.LogWarning($"[SUPERJUMP] frame missing: {rel} (i={i})"); continue; }
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            // 脚底 pivot：从纹理底部向上找第一个不透明行（这些帧顶部有留白、底部留4px）。
            float pivotY = 0f;
            try
            {
                var px = tex.GetPixels();
                for (int y = 0; y < tex.height; y++)
                {
                    bool any = false;
                    int row = y * tex.width;
                    for (int x = 0; x < tex.width; x++)
                        if (px[row + x].a > 0.08f) { any = true; break; }
                    if (any) { pivotY = (float)y / tex.height; break; }
                }
            }
            catch { pivotY = 0.05f; }
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, pivotY), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + (i - from);
            list.Add(sp);
        }
        SpriteCache[key] = list.ToArray();
        _log?.LogInfo($"[SUPERJUMP] loaded {list.Count} {key} frames ({band})");
        return SpriteCache[key];
    }

    /// <summary>
    /// Shin Messenkou 身体动作帧 body_01~11（人物放技能时的真姿势）。
    /// 【2026-12-06 用户实证】body_12 是多余尾帧，去掉后放完能及时起身。
    /// 【下沉根治】这些帧是紧裁剪（alpha 铺满整图，脚底就在图最底行 bottomGap=0），
    /// 不是 107 容器帧。pivot 必须用 0.0（图底=脚底锚点）；用 0.26 会让脚底
    /// 低于原点 0.26 身高 → 整个人沉到地面下。上一轮改 0.26 仍未修好即此因。
    /// </summary>
    public static Sprite[] GetZeroGigaBodyFrames()
        => GetShinMessenkouFrames("body", 1, 11, "zero:giga:shin_messenkou_body", 0.0f);

    /// <summary>Shin Messenkou 地面特效帧 ground_15~19（炮弹升起处播放一次）。</summary>
    public static Sprite[] GetZeroGigaGroundFrames()
        => GetShinMessenkouFrames("ground", 15, 19, "zero:giga:shin_messenkou_ground", 0.5f);

    /// <summary>Shin Messenkou 爆发特效帧 flash_13~14（叠到身体第4/5帧）。</summary>
    public static Sprite[] GetZeroGigaFlashFrames()
        => GetShinMessenkouFrames("flash", 13, 14, "zero:giga:shin_messenkou_flash", 0.5f);

    // ===== 【2026-12-21 幻梦零】MMIF 独立帧序列加载 =====

    /// <summary>
    /// 从 assets/baked/zero/mmif/&lt;dir&gt; 加载 f00.png、f01.png... 编号独立帧序列。
    /// 每帧按原尺寸 + PixelsPerUnit 建 Sprite（不拉伸）；从 f00 连续读到缺帧为止。
    /// pivotY：身体合成帧用脚底锚点(实测 ~0.32)，剑气/大光剑用居中(0.5)。
    /// pivotX：默认 0.5（居中特效）；身体帧可传角色躯干中心以对齐现有 Zero 帧口径。
    /// </summary>
    public static Sprite[] GetGenmuFrames(string dir, string key, float pivotY, float pivotX = 0.5f)
    {
        string cacheKey = "zero:genmu:" + key + (Mathf.Abs(pivotX - 0.5f) > 0.0001f
            ? ":px" + pivotX.ToString("F3") : "");
        Sprite[] cached;
        if (SpriteCache.TryGetValue(cacheKey, out cached) && cached != null && cached.Length > 0)
            return cached;

        var list = new List<Sprite>();
        for (int i = 0; i < 512; i++)
        {
            string rel = $"zero/mmif/{dir}/f{i:00}.png";
            string resourceName = ResolveResource(CharacterId.Zero, rel);
            if (resourceName == null) break;   // 连续编号到缺帧停
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) break;
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(pivotX, pivotY), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = cacheKey + "#" + i;
            list.Add(sp);
        }
        var frames = list.ToArray();
        SpriteCache[cacheKey] = frames;
        _log?.LogInfo($"Loaded Genmu frames {dir}: {frames.Length}");
        return frames;
    }

    /// <summary>
    /// 【v203】buster 帧组加载时使用的 pivotY，必须与对应常规 Zero 帧完全同源。
    /// Slice() 对每张图集用 r0c0 内容脚底算"整图集统一 pivot"，并非固定 FootPivotY=0.26：
    /// 实测 Wall=0.1682 / Jump=0.2430 / Dash=0.2617 / idle=0.2617 / run=0.2710。
    /// v201 把 buster 帧全钉成 0.26，而 wall_loop 帧内容与常规 WallSlide 逐像素一致
    /// （脚底距帧底 23px），导致切到攀墙射击帧时整个人比墙帧下移 0.26*107-18=9.82px
    /// ≈ 0.43 世界单位 —— 用户所见「攀墙射击帧轻微向下位移」。各 buster 组之间
    /// 也因 pivot 口径不同而纵向跳变。直接从常规帧读 pivot.y 即可零位移衔接。
    /// </summary>
    public static float GetGenmuBusterPivotY(string group)
    {
        string refAnim;
        float fallback;
        switch (group)
        {
            case "walk_start": case "walk_loop": case "walk_end":
                refAnim = Anim.Run; fallback = 0.2710f; break;
            case "jump_start": case "jump_loop":
                refAnim = Anim.ZeroJump; fallback = 0.2430f; break;
            case "fall_start": case "fall_loop": case "land":
                refAnim = Anim.ZeroFall; fallback = 0.2430f; break;
            case "dash_start": case "dash_loop": case "dash_end":
                refAnim = Anim.Dash; fallback = 0.2617f; break;
            case "wall_start": case "wall_loop": case "wall_end":
                refAnim = Anim.WallCling; fallback = 0.1682f; break;
            default:
                refAnim = Anim.Idle; fallback = 0.2617f; break; // stand_buster / sheath
        }
        var refFrames = Get(CharacterId.Zero, refAnim);
        // 【v204 消失根治】Unity 的 Sprite.pivot getter 返回【像素坐标】(Zero 各图集约 18~29px)，
        // 而 Sprite.Create 的 pivot 参数是【归一化 0~1】。v203 直传 pivot.y 会把 buster
        // 精灵甩出画面 18~29 倍帧高 → 按射击瞬间人物消失、射击结束回常规帧又恢复。
        // 必须除以 rect.height 归一化后才能传给 GetGenmuFrames/Sprite.Create。
        if (refFrames != null && refFrames.Length > 0 && refFrames[0] != null
            && refFrames[0].rect.height > 0f)
            return Mathf.Clamp01(refFrames[0].pivot.y / refFrames[0].rect.height);
        return fallback;
    }

    /// <summary>
    /// 【v201 零位移根治 / v203 同源 pivot】MMIF 338.png Zero buster 身体帧。
    /// v200 只调 pivotX=0.348 仍位移，根因是 MMIF 各 motion 在 128x128 tile 内的
    /// 绘制位置各不相同（dx 5~21、dy -1~-10，逐帧配准 Godot 常规 Zero 帧 IoU=1.000）。
    /// tools/bake_zero_buster_aligned.py 已按逐帧 (dx,dy) 把 338 帧平移烘焙到
    /// Godot 常规 Zero 帧的 107x107 坐标系；v203 进一步对齐各图集的统一 pivot.y。
    /// </summary>
    public static Sprite[] GetGenmuBusterFrames(string group)
    {
        if (string.IsNullOrEmpty(group)) group = "stand_buster";
        return GetGenmuFrames("buster/" + group, "buster_" + group,
                              GetGenmuBusterPivotY(group), 0.5f);
    }

    /// <summary>
    /// 【v201 / v202】buster 炮口在 107x107 帧内相对 pivot 的像素偏移，
    /// 数值由 tools/bake_zero_buster_aligned.py 从 338-337 枪管差异像素测量并写入
    /// assets/baked/zero/mmif/buster/muzzle.json（站立组取原版 timeline バスターR(66,57)-中心(43,85)）。
    /// 【v202 统一口径】pxX 一律表示「沿射击方向（背墙/朝向）到枪口尖端的正距离」，
    /// 运行时由 GenmuBusterController 乘 dirSign（ShotFacingRight）。
    /// v201 的 wall_* 组错沿用了贴图内坐标（墙组贴图本来就是背墙朝左，pxX 为负），
    /// 再乘右墙 dirSign=-1 变正 → 炮口与子弹生成点落进墙里。v202 对 wall_* 取反修正。
    /// </summary>
    public static Vector2 GetGenmuBusterMuzzlePx(string group)
    {
        Vector2 basePx = GetGenmuBusterMuzzlePxBase(group);
        // 【v203】muzzle.json 的 py 以固定 pivotY=0.26 测得；实际帧 pivot 已改为
        // 对应常规 Zero 图集的统一 pivot.y，枪口尖端相对实际 pivot 的 y 必须同步补偿
        // (0.26 - actualPivotY)*107，否则攀墙组会产生 9.82px 的炮口/人物错位。
        float pivotDeltaPx = (FootPivotY(CharacterId.Zero) - GetGenmuBusterPivotY(group)) * 107f;
        return new Vector2(basePx.x, basePx.y + pivotDeltaPx);
    }

    private static Vector2 GetGenmuBusterMuzzlePxBase(string group)
    {
        switch (group)
        {
            case "walk_start":  return new Vector2(30.5f, 30.18f);
            case "walk_loop":   return new Vector2(31.0f, 31.18f);
            case "walk_end":    return new Vector2(26.5f, 29.68f);
            case "jump_start":  return new Vector2(29.5f, 29.68f);
            case "jump_loop":   return new Vector2(28.5f, 30.68f);
            case "fall_start":  return new Vector2(27.5f, 29.68f);
            case "fall_loop":   return new Vector2(28.5f, 28.68f);
            case "land":        return new Vector2(27.0f, 27.68f);
            case "dash_start":  return new Vector2(30.5f, 28.18f);
            case "dash_loop":   return new Vector2(33.5f, 17.68f);
            case "dash_end":    return new Vector2(27.0f, 27.68f);
            case "sheath":      return new Vector2(20.5f, 1.18f);
            case "wall_start":  return new Vector2(23.5f, 30.68f);
            case "wall_loop":   return new Vector2(20.5f, 32.68f);
            case "wall_end":    return new Vector2(-2.5f, 32.18f);
            default:            return new Vector2(23.0f, 28.0f); // stand_buster
        }
    }

    /// <summary>幻梦零觉醒气焰：站立4帧（Awakened Aura 上行，品红火团，中心锚点）。</summary>
    public static Sprite[] GetGenmuAuraStand() => GetGenmuFrames("genmu_aura_stand", "aura_stand", 0.5f);
    /// <summary>幻梦零觉醒气焰：冲刺4帧（Awakened Aura 下行，横向火团，中心锚点）。</summary>
    public static Sprite[] GetGenmuAuraDash() => GetGenmuFrames("genmu_aura_dash", "aura_dash", 0.5f);

    /// <summary>幻梦零三连斩（40 帧合成帧，脚底锚点 0.32）。</summary>
    public static Sprite[] GetGenmuTripleSlash() => GetGenmuFrames("triple", "triple", 0.32f);
    /// <summary>
    /// 【2026-12-21】幻梦零三连斩按段取帧：斬1=13帧(f00-12)/斬2=12帧(f13-24)/斬3=15帧(f25-39)。
    /// 直接对应现有 Saber_1/2/3 三段斩的 step 0/1/2；收招 step>=3 沿用第三段末段。
    /// 只换素材、不改现有 FireSaber 的装载/判定/时序。
    /// </summary>
    public static Sprite[] GetGenmuTripleSlashSegment(int step)
    {
        var all = GetGenmuFrames("triple", "triple", 0.32f);
        if (all == null || all.Length == 0) return all;
        int start, count;
        if (step <= 0) { start = 0; count = 13; }
        else if (step == 1) { start = 13; count = 12; }
        else { start = 25; count = 15; }
        if (start >= all.Length) return all;
        count = Mathf.Min(count, all.Length - start);
        var seg = new Sprite[count];
        for (int i = 0; i < count; i++) seg[i] = all[start + i];
        return seg;
    }
    /// <summary>幻梦零空圆斩（10 帧合成帧，脚底锚点 0.32）。</summary>
    public static Sprite[] GetGenmuEnkouzan() => GetGenmuFrames("enkouzan", "enkouzan", 0.32f);
    /// <summary>幻梦零人物入场帧（13 帧，脚底锚点 0.32）。</summary>
    public static Sprite[] GetGenmuChar() => GetGenmuFrames("genmu_char", "char", 0.32f);
    /// <summary>幻梦零蓄力大光剑（7 帧，居中）。</summary>
    public static Sprite[] GetGenmuSaber() => GetGenmuFrames("genmu_saber", "saber", 0.5f);
    /// <summary>幻梦零绿剑气（普通攻击释放的小月牙，4 帧快速循环，居中）。</summary>
    public static Sprite[] GetGenmuWave() => GetGenmuFrames("genmu_wave", "wave", 0.5f);
    /// <summary>幻梦零组合入场帧（21 帧 460x240，居中）。</summary>
    public static Sprite[] GetGenmuCombo() => GetGenmuFrames("genmu_combo", "combo", 0.5f);
    /// <summary>
    /// 【2026-12-21】上加特效攻击「大光剑剑气」：人物+大光剑蓄力挥剑 pose（21 帧 460x240，居中）。
    /// 从 preview_组合.gif 的三层源重新渲染，只保留人物+大光剑、去掉画进去的剑气；
    /// 大剑气由独立投射物发射（见 GetGenmuBigWave），飞行距离不受画布限制。
    /// </summary>
    // 帧已把角色脚底对齐到 x≈230(画布中心) / y≈184(自顶)；pivot=(0.5, (240-184)/240) 让人偶脚底落在角色碰撞盒脚底。
    public static Sprite[] GetGenmuGigaPose() => GetGenmuFrames("genmu_giga_pose", "giga_pose", 0.2333f);
    /// <summary>【2026-12-21】上加特效攻击的独立大剑气（64x144 大月牙，单帧，居中）。</summary>
    public static Sprite[] GetGenmuBigWave() => GetGenmuFrames("genmu_bigwave", "bigwave", 0.5f);

    /// <summary>
    /// 【2026-12-06】Shin Messenkou 通用单帧加载：按前缀与起止帧号读独立 PNG，
    /// 每帧按原尺寸 + PixelsPerUnit 建 Sprite（绝不拉伸变形）。
    /// pivotY 由调用方指定：身体帧用脚底锚点(0.26)，特效/炮弹用居中(0.5)。
    /// </summary>
    private static Sprite[] GetShinMessenkouFrames(string prefix, int from, int to, string key, float pivotY)
    {
        Sprite[] cached;
        if (SpriteCache.TryGetValue(key, out cached) && cached != null && cached.Length > 0)
            return cached;

        var list = new List<Sprite>();
        for (int i = from; i <= to; i++)
        {
            string rel = $"zero/Attacks/ShinMessenkou/{prefix}_{i:00}.png";
            string resourceName = ResolveResource(CharacterId.Zero, rel);
            if (resourceName == null) { _log?.LogWarning($"Giga frame resource missing: {rel}"); continue; }
            Texture2D tex = LoadTexture(resourceName);
            if (tex == null) continue;
            var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, pivotY), PixelsPerUnit, 0, SpriteMeshType.FullRect);
            sp.name = key + "#" + (i - from);
            list.Add(sp);
        }

        var frames = list.ToArray();
        SpriteCache[key] = frames;
        _log?.LogInfo($"Loaded Shin Messenkou {prefix} frames: {frames.Length}");
        return frames;
    }

    /// <summary>
    /// 【2026-12-03 阵亡帧】取 Code Red 的 Dying 单帧（死亡姿势）。
    /// X: spr_pla_X_damage.png 第 0 格 (0,0) 108x108；
    /// Zero: spr_pla_Zero_Damage.png 第 8 格 region(321,107) 107x107 —— 位于第 1 行，
    /// 因 Slice() 遇第 0 行末尾透明格提前 break 拿不到，需单独按固定网格取。
    /// 返回 null 时调用方应回退到普通受伤帧。
    /// </summary>
    public static Sprite GetDyingFrame(CharacterId id)
    {
        string rel = id == CharacterId.X
            ? "x/spr_pla_X_damage.png" : "zero/spr_pla_Zero_Damage.png";
        string res = ResolveResource(id, rel);
        if (res == null) return null;
        var tex = LoadTexture(res);
        if (tex == null) return null;

        int fw = id == CharacterId.X ? 108 : 107;
        int fh = fw;
        int col = 0, row = 0;
        if (id == CharacterId.Zero) { col = 3; row = 1; }   // region(321,107) = col3 row1

        int cols = tex.width / fw;
        int rows = tex.height / fh;
        if (col >= cols || row >= rows) return null;

        // 纹理 Y 向上；Godot 第 0 行在顶部 → yBase = tex.height - (row+1)*fh
        int xBase = col * fw;
        int yBase = tex.height - (row + 1) * fh;
        var rect = new Rect(xBase, yBase, fw, fh);
        var pivot = new Vector2(0.5f, FootPivotY(id));
        var sprite = Sprite.Create(tex, rect, pivot, PixelsPerUnit, 0, SpriteMeshType.FullRect);
        sprite.name = "dying_" + id;
        return sprite;
    }
}
