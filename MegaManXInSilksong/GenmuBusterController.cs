using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v199】幻梦零 buster（Zero 炮）独立动作模组 —— 用户定案 2026-12-27。
///
/// 与光剑互不干扰：光剑仍走 CombatManager/HeroVisualController.FireSaber；
/// 幻梦零状态下按丝之歌原生「缚丝」(HeroActions.Cast) 时，走本模组：
///   ① 人物帧 = MMIF 338.png「ゼロ動作2」对应姿态的 shoot 帧（16 组 / 62 帧）；
///   ② 炮弹 = MMIF 064.png「渦弾」飞行 3 帧（animation 242 / object 320），
///      由 BusterProjectiles.ShootGenmuBuster 发射；
///   ③ 期间由 Patch_SuppressBindWhileGenmuBuster 短路原生缚丝，避免双重触发。
/// </summary>
public sealed class GenmuBusterController : MonoBehaviour
{
    private ManualLogSource _log;
    private float _nextFireTime;
    // 【v202】只认「缚丝」上升沿：按住不连射，松开再按才发下一发。
    private bool _castWasPressed;

    public static GenmuBusterController Instance { get; private set; }

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("[GENMU-BUSTER] initialized (338.png shoot frames + 064.png 渦弾 bullet, key=Cast/缚丝)");
    }

    private void Update()
    {
        // 只在幻梦零 + Zero 前台 + 游玩态响应，菜单/对话/暂停一律不读输入。
        var cfg = TuningConfig.Values;
        bool allowed = cfg != null
                       && cfg.genmuBusterEnabled > 0
                       && GenmuStateController.Active
                       && HeroVisualController.ActiveTakeover
                       && HeroSwitchService.Instance != null
                       && HeroSwitchService.Instance.ActiveCharacter == CharacterId.Zero
                       && MegaManXPlugin.InGameplay()
                       && !MegaManXPlugin.MenuBlocksGameplay();
        var actions = allowed ? NativeControlsIntegration.Actions : null;
        bool cast = actions != null && actions.Cast.IsPressed;
        // 【v202 用户定案】不要长按连射：只认上升沿，按住仅发一发；
        // 不允许时清锁存，避免菜单/对话/换人返回瞬间误射。
        bool castPressed = cast && !_castWasPressed;
        _castWasPressed = cast;
        if (!allowed || !castPressed || Time.time < _nextFireTime) return;
        Fire();
    }

    /// <summary>供输入/测试直接调用的一次射击；返回是否成功发射。</summary>
    public bool Fire()
    {
        var cfg = TuningConfig.Values;
        if (cfg == null || cfg.genmuBusterEnabled <= 0) return false;
        if (!GenmuStateController.Active) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.Zero) return false;

        var hero = HeroController.instance;
        if (hero == null || hero.cState == null) return false;
        var cs = hero.cState;
        var visual = HeroVisualController.Instance;

        string group = PickBusterGroup(hero, hero.GetComponent<BoxCollider2D>());
        // 【v201 炮口对齐】按对齐后 107x107 buster 帧实测枪口尖端相对人偶原点的像素偏移，
        // 乘 VisualScale/100 换算世界坐标。人偶原点 = (hero.x, hero.y + StableFootOffsetY)，
        // 与 HeroVisualController 的 dollPos 完全同源；_doll.localScale.x 的符号决定左右。
        bool facingRight = visual != null ? visual.ShotFacingRight(cs.facingRight) : cs.facingRight;
        float dirSign = facingRight ? 1f : -1f;
        float scale = visual != null ? visual.VisualScale : 1f;
        Vector2 muzzlePx = BakedSpriteSheet.GetGenmuBusterMuzzlePx(group);
        float footY = hero.transform.position.y + (visual != null ? visual.StableFootOffsetY : 0f);
        Vector2 muzzle = new Vector2(
            hero.transform.position.x + dirSign * muzzlePx.x / BakedSpriteSheet.PixelsPerUnit * scale,
            footY + muzzlePx.y / BakedSpriteSheet.PixelsPerUnit * scale);

        int damage = Mathf.Max(1, cfg.genmuBusterDamage);
        float speed = Mathf.Max(1f, cfg.genmuBusterSpeed);
        _nextFireTime = Time.time + Mathf.Max(0.05f, cfg.genmuBusterInterval);

        visual?.FireGenmuBuster(group);
        BusterProjectiles.Instance?.ShootGenmuBuster(muzzle, facingRight, damage, speed);
        // 【v202】Zero 手炮专属音效：X6 pl01 的 PG01_ID00（0.56s），不再借用 X 的 x_buster。
        AudioManager.Play(AudioManager.ZeroBuster);
        _log?.LogDebug($"[GENMU-BUSTER] fire group={group} right={facingRight} dmg={damage} from={muzzle}");
        return true;
    }

    /// <summary>
    /// 按原版 buster 动作 takeOverMotion 语义：沿用当前姿态，只换 338 图集。
    /// 【v203】公开给 HeroVisualController 每帧重选：射击覆盖期间状态一变（走↔站↔冲刺↔墙）
    /// 立刻切到新组帧，避免上一个动作的腿/姿势残留。
    /// </summary>
    public static string PickBusterGroup(HeroController hero, BoxCollider2D col)
    {
        var cs = hero.cState;
        if (cs == null) return "stand_buster";
        var rb = hero.GetComponent<Rigidbody2D>();
        float vx = rb != null ? rb.velocity.x : 0f;
        float vy = rb != null ? rb.velocity.y : 0f;
        bool facingRight = cs.facingRight;

        if (!cs.onGround && CombatManager.IsOnWallNow(col, facingRight))
            return "wall_loop";
        if (MegaDashController.Instance != null && MegaDashController.Instance.IsDashing)
            return "dash_loop";
        if (!cs.onGround)
            return vy > 0f ? "jump_loop" : "fall_loop";
        if (Mathf.Abs(vx) > 0.5f)
            return "walk_loop";
        return "stand_buster";
    }
}
