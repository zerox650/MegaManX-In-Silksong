using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-03 新增】通用下劈（Down Slash / Pogo）。
///
/// 需求（用户原话）：
///   - 逻辑参考丝之歌或空洞骑士（两套都加，方便后续移植到空洞骑士），
///     触发键 = 下 + 攻击（空中）。
///   - 裸 X / 穿甲 X（含未来 2 套）/ Zero 都要有下劈。
///   - Zero 的下劈身体素材用洛克人 X5 空中攻击素材（注意 X5 ≠ X6）。
///   - 光剑的剑影素材三套角色通用（玩家后续会替换成自改素材）。
///
/// 原版 pogo 机制（WebSearch 实锤）：
///   - 空洞骑士：空中按↓+攻击 → 向下劈；命中敌人/物体 → 固定向上反弹，
///     并刷新全部空中动作（可再次冲刺/二段跳/下劈），可无限连。
///   - 丝之歌：命中 → 反弹 + 恢复高度；每次成功 pogo 刷新全部动作（dash/攻击）。
///
/// 两套逻辑做成 tuning 开关 downSlashMode：
///   0 = Hollow Knight 式（固定反弹速度 + ResetAirMoves，默认）
///   1 = Silksong 式（反弹速度略高 + 刷新全部动作 + 允许连续 pogo）
///
/// 本类只管"状态 + pogo 反弹"，判定盒走 MeleeCombat 的 X6Data 数据
/// （Down_Thrust_Loop：pos=(18.5,31) ext=(5,24.875)，Y 向下=角色下方），
/// 表现走 HeroVisualController 的事件驱动帧。
/// </summary>
public sealed class DownSlashController : MonoBehaviour
{
    private ManualLogSource _log;
    public static DownSlashController Instance { get; private set; }

    // 下劈状态：CombatManager 触发 → MeleeCombat 命中 → OnHit 反弹。
    private bool _active;
    private float _startTime;
    private CharacterId _character;
    private bool _bounced;

    /// <summary>下劈进行中（供渲染/判定查询）。</summary>
    public bool IsActive => _active;
    /// <summary>本次下劈是否已 pogo 反弹（防止一次下劈多次反弹）。</summary>
    public bool HasBounced => _bounced;
    public CharacterId Character => _character;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log.LogInfo("DownSlashController initialized (down+attack pogo, HK/SS dual logic).");
    }

    /// <summary>触发一次下劈。返回 true 表示成功进入状态。</summary>
    public bool Trigger(CharacterId character)
    {
        var hero = HeroController.instance;
        if (hero == null || hero.cState == null) return false;
        if (hero.cState.onGround || hero.cState.dead) return false;

        // 下劈要接管垂直速度做 pogo，先结束可能残留的冲刺/冲刺跳高速相位，
        // 否则 MegaDashController 的 LateUpdate/FixedUpdate 会覆盖反弹 Y。
        MegaDashController.Instance?.CancelForDownSlash();

        _active = true;
        _bounced = false;
        _startTime = Time.unscaledTime;
        _character = character;
        _log?.LogDebug($"[POGOdiag] trigger char={character} mode={TuningConfig.Values.downSlashMode} " +
                       $"vy={(hero.GetComponent<Rigidbody2D>() != null ? hero.GetComponent<Rigidbody2D>().linearVelocity.y : 0f):0.00}");
        return true;
    }

    /// <summary>命中敌人/物体后由 MeleeCombat 调用，执行 pogo 反弹。</summary>
    public void OnHit()
    {
        if (!_active || _bounced) return;
        var hero = HeroController.instance;
        if (hero == null) return;
        // 【2026-12-05 第八轮】丝之歌原生 HeroDownAttack.OnHitResponded 在每次
        // 成功 pogo 时先 StartDownspikeInvulnerability()，再弹起。这样下劈尖刺/
        // 蒸汽等 HERO_ATTACK 层危险物才不会在反弹瞬间扣血。反射调用避免版本差异。
        try
        {
            var mi = typeof(HeroController).GetMethod("StartDownspikeInvulnerability",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (mi != null) mi.Invoke(hero, null);
        }
        catch { }
        var rb = hero.GetComponent<Rigidbody2D>();
        if (rb == null) return;

        var v = TuningConfig.Values;
        // 两套 pogo 逻辑：命中瞬间把 Y 设为向上的反弹速度（不是叠加），
        // 水平速度保留（允许 pogo 时继续横移，符合原版手感）。
        float bounce = v.downSlashMode == 1 ? v.downSlashBounceSilksong : v.downSlashBounceHollowKnight;
        Vector2 vel = rb.linearVelocity;

        // 【2026-12-03 无弹起根因】旧实现只写一次 rb.linearVelocity=(x,18)。
        // 宿主 HeroController.FixedUpdate() 里 cState.jumping -> Jump()，
        // Jump() 会用 JUMP_SPEED 覆盖 Y；同时 cState.bouncing=false 时不走原生弹跳分支。
        // 原生 BounceHigh() 会设置 cState.bouncing=true + bounceTimer=-0.03 并清二段跳/空冲，
        // 之后 FixedUpdate 走弹跳分支而不再被 Jump() 覆盖。CancelBounce/CancelJump 是 private，
        // 因此直接清公开 cState 标志，再调用 public BounceHigh()。
        if (hero.cState != null)
        {
            hero.cState.jumping = false;
            hero.cState.bouncing = false;
            hero.cState.downSpikeBouncing = false;
            hero.cState.downSpikeBouncingShort = false;
        }
        hero.BounceHigh();
        rb.linearVelocity = new Vector2(vel.x, bounce);

        // 刷新空中动作：BounceHigh 已清 doubleJumped/airDashed，这里再走一次反射兜底，
        // 同时恢复自研空冲机会（pogo 后可再次冲刺/二段跳/下劈）。
        ResetAirMoves(hero);
        _bounced = true;
        _log?.LogDebug($"[POGOdiag] hit -> bounce vy={bounce:0.00} mode={v.downSlashMode} " +
                       $"jumping={hero.cState?.jumping} bouncing={hero.cState?.bouncing} " +
                       $"bounceTimerSet={(hero.cState?.bouncing == true ? 1 : 0)} (air moves refreshed)");
    }

    private void Update()
    {
        if (!_active) return;

        // 冲刺已取消，宿主不会再自动同步朝向；下劈窗口内按方向键持续修正，
        // 避免玩家中途换向时人偶仍朝旧方向（用户反馈"下劈人物朝向有问题"）。
        var input = CombatInput.Instance;
        var hero = HeroController.instance;
        if (input != null && hero != null && hero.cState != null
            && Mathf.Abs(input.HorizontalInput) > 0.05f)
        {
            bool wantRight = input.HorizontalInput > 0f;
            if (hero.cState.facingRight != wantRight)
                hero.cState.facingRight = wantRight;
        }

        // 下劈窗口结束（比判定盒略长，留反弹动画时间）；落地也结束（未命中则普通落地）。
        float window = Mathf.Max(0.12f, TuningConfig.Values.downSlashWindow);
        bool onGround = hero != null && hero.cState != null && hero.cState.onGround;
        if (Time.unscaledTime - _startTime > window || (onGround && _bounced))
        {
            _active = false;
            _log?.LogDebug("[POGOdiag] end (window/landed)");
        }
    }

    private void ResetAirMoves(HeroController hero)
    {
        // 【2026-12-05 下劈敌人不重置冲刺根治】旧实现反射到宿主 ResetAirMoves() 后
        // 直接 return，跳过了 MegaDashController.RefreshAirDash() —— 宿主空冲标志
        // 被清了，但自研 MegaDashController._airDashAvailable 仍为 false，实机表现
        // 就是"下劈命中敌人后冲刺没恢复"。宿主反射和自研刷新必须都执行，不能二选一。
        try
        {
            var mi = typeof(HeroController).GetMethod("ResetAirMoves",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (mi != null) mi.Invoke(hero, null);   // ★不再 return
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[POGOdiag] ResetAirMoves reflect failed: {e.Message}");
        }
        try
        {
            if (hero.cState != null) hero.cState.doubleJumping = false;
            hero.doubleJumped = false;
            hero.airDashed = false;
            // 自研空冲机会：无论宿主反射成功与否都必须刷新（这是本 bug 的关键）。
            MegaDashController.Instance?.RefreshAirDash();
            _log?.LogDebug("[POGOdiag] ResetAirMoves -> RefreshAirDash done (air dash restored after pogo)");
        }
        catch (System.Exception e)
        {
            _log?.LogWarning($"[POGOdiag] manual reset failed: {e.Message}");
        }
    }
}
