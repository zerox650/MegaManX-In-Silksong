using System;
using System.Collections;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 双槽位角色切换服务。
///
/// 设计源自 Code Red 的 Character_Slots / switch_character()：
///  - 两个角色槽位常驻，各自保存 HP 等状态（本 M1 阶段先做状态模型，M2 接真实 HP）
///  - 当前角色由 ActiveIndex 唯一确定，"另一个" = 1 - ActiveIndex
///  - 切换只继承位置与朝向，不复制 HP / 武器
///  - 过渡期用显式状态机锁输入（Unity 不能用 Time.timeScale=0，会冻结动画）
/// </summary>
public sealed class HeroSwitchService
{
    private static readonly Lazy<HeroSwitchService> _lazy = new(() => new HeroSwitchService());
    public static HeroSwitchService Instance => _lazy.Value;

    private ManualLogSource _log;
    private MonoBehaviour _coroutineHost;

    // 槽位：每个角色的独立状态。M2 会接真实 PlayerData HP。
    private readonly CharacterSlot[] _slots =
    {
        new(CharacterId.X),
        new(CharacterId.Zero),
    };

    public int ActiveIndex { get; private set; } = 0;
    public CharacterId ActiveCharacter => _slots[ActiveIndex].Id;
    public SwitchPhase Phase { get; private set; } = SwitchPhase.Idle;
    public bool CanSwitch => Phase == SwitchPhase.Idle && _slots[1 - ActiveIndex].Hp > 0;

    public event Action<CharacterId, CharacterId> OnCharacterSwitch; // (from, to)
    /// <summary>双角色全灭且开关开启：切回大黄蜂（交还渲染）。</summary>
    public event Action OnReturnToHornet;

    // 【2026-12-03 双死切回大黄蜂】接管前的大黄蜂血量快照（-1=尚未捕获）。
    private int _hornetSavedHp = -1;
    public bool HornetHpCaptured => _hornetSavedHp >= 0;
    // 【v85】最近一次可信的大黄蜂血量。丝母抓取 FSM 会在接管/交还瞬间绕过伤害 Prefix
    // 直接写 playerData.health=1/5；若此刻误捕获就会把污染值当成"原始血"，越滚越低直到 1。
    private int _hornetGuardHp = -1;
    private float _nextHpGuardLog;
    /// <summary>双死且开关关闭时，标记要播放阵亡帧的角色（放行原生死亡→回存档点）。</summary>
    public CharacterId? PendingDeathCharacter { get; private set; }

    public CharacterSlot GetSlot(CharacterId id) => _slots[(int)id];

    // 【2026-12-07 切换回洛克人回满血根治】槽位只在首次进入/复活/坐椅子时满血。
    // 根因：MegaManXPlugin 每次按 U 从大黄蜂接管都调 ResetAllHp()，
    // F6 交还再 U 接管就把上次残血刷满。这里加一次性初始化标记，
    // 手动交还→再接管只保留槽位血，不改复活/椅子的满血语义。
    private bool _slotsInitialized;
    public bool SlotsInitialized => _slotsInitialized;

    // 【2026-12-22 全灭出局锁定】双角色全灭交还大黄蜂后，本局洛克人出局，
    // 禁止再按 U 接管（否则 ResetAllHp 刚刷满双槽 → 满血满能量换回，等同无限复活）。
    // 只有真正复活(ReadyForRespawn)/坐椅子/进新游戏才解锁并重置。
    public bool BothDownLockout { get; private set; }
    /// <summary>进新游戏/换存档时清全灭锁定（GameState 从菜单跃迁到游玩）。</summary>
    public void ClearBothDownLockout()
    {
        if (!BothDownLockout) return;
        BothDownLockout = false;
        _log?.LogInfo("[DEATHdiag] both-down lockout cleared (new playthrough)");
    }

    public void EnsureSlotsInitialized(HeroController hero)
    {
        if (_slotsInitialized) return;
        ResetAllHp(hero);
    }

    public void Initialize(ManualLogSource log, MonoBehaviour coroutineHost)
    {
        _log = log;
        _coroutineHost = coroutineHost;
        _log.LogInfo($"HeroSwitchService initialized. Active={ActiveCharacter}");
    }

    /// <summary>
    /// 请求切换。Code Red 的约束：HasControl 且目标角色存活。
    /// </summary>
    public bool TrySwitch()
    {
        if (!CanSwitch)
        {
            _log?.LogDebug($"Switch blocked. Phase={Phase}, targetHp={_slots[1 - ActiveIndex].Hp}");
            return false;
        }

        int from = ActiveIndex;
        int to = 1 - ActiveIndex;
        var fromHero = GetHeroObject();

        // 继承位置与朝向（Code Red: switch_character 第 968-969 行）
        _slots[to].LastPosition = fromHero != null ? (Vector2)fromHero.transform.position : Vector2.zero;
        _slots[to].LastFacing = fromHero != null ? Mathf.Sign(fromHero.transform.localScale.x) : 1f;

        _log?.LogInfo($"Switch requested: {_slots[from].Id} -> {_slots[to].Id}");
        // 【v32】主动换人瞬间短时停（原生 FreezeMoment，开关默认开；死亡接力走 ForceSwitchRelay 不触发）
        HeroVisualController.Instance?.TriggerSwitchFreeze();
        _coroutineHost.StartCoroutine(SwitchRoutine(from, to));
        return true;
    }

    private IEnumerator SwitchRoutine(int from, int to)
    {
        Phase = SwitchPhase.Switching;
        var fromSlot = _slots[from];
        var toSlot = _slots[to];

        // TODO(M2): 播放 Switch_Out / Switch_In 特效。
        // 过渡锁：以动画时长作为隐式冷却（Code Red: X/Zero 为 0.25s）。
        const float transitionSeconds = 0.25f;

        // 【2026-12-03 双角色独立血】手动切换时把宿主血条切到目标角色保存的 HP，
        // 与 Code Red 的 Character_Slots 各自独立血一致（否则切换后血条不跟着换）。
        var hero = HeroController.instance;
        if (hero != null && hero.playerData != null && toSlot.Hp > 0)
        {
            hero.playerData.health = Mathf.Clamp(toSlot.Hp, 1, Mathf.Max(1, hero.playerData.maxHealth));
        }

        // 应用位置朝向到新角色（M2 接真实 HeroController 时生效）
        ApplyTransformToHero(toSlot.LastPosition, toSlot.LastFacing);

        ActiveIndex = to;
        OnCharacterSwitch?.Invoke(fromSlot.Id, toSlot.Id);
        _log?.LogInfo($"Switch complete. Active={ActiveCharacter} (hp={toSlot.Hp})");

        // 【v33】入场帧已改 unscaledDeltaTime；过渡锁也必须与真实动画同步，
        // 否则 short freeze 期间动画播完了但输入还锁着，手感像"卡顿"。
        yield return new WaitForSecondsRealtime(transitionSeconds);
        Phase = SwitchPhase.Idle;
    }

    /// <summary>
    /// 死亡自动接力（Code Red: EntityPlayer.gd:1014-1025）。
    /// 当前角色 HP 归零且队友存活 → 自动切换并给无敌帧。
    /// </summary>
    public bool TryTagReviveOnDeath()
    {
        var current = _slots[ActiveIndex];
        if (current.Hp > 0) return false;
        var teammate = _slots[1 - ActiveIndex];
        if (teammate.Hp <= 0) return false;

        _log?.LogInfo($"Tag revive: {current.Id} down, switching to {teammate.Id}");
        return TrySwitch();
    }

    // ============================================================================
    // 【2026-12-03 阵亡接力】接真实宿主血量，按 Code Red 的双角色接力语义。
    //   X 死 → 切 Zero；Zero 死 → 切 X；两人都死 → 放行宿主大黄蜂原生死亡。
    //   大黄蜂未接管时阵亡 → 与洛克人无关，直接走原生死亡（不切人）。
    // ============================================================================

    /// <summary>把宿主当前血量同步为「当前角色」的 HP（受伤后由 damage patch 调用）。</summary>
    public void SyncCurrentHp(int hostHp)
    {
        var slot = _slots[ActiveIndex];
        slot.Hp = Mathf.Max(0, hostHp);
        slot.HpMax = Mathf.Max(slot.HpMax, slot.Hp);
    }

    /// <summary>
    /// 首次接管大黄蜂→洛克人时保存宿主原始血量（双死切回时还原）。
    /// 只在尚未捕获时写入，避免接力切人/复活后误覆盖。
    /// </summary>
    public void CaptureHornetHp(HeroController hero)
    {
        if (_hornetSavedHp >= 0) return;
        if (hero == null || hero.playerData == null) return;
        int max = Mathf.Max(1, hero.playerData.maxHealth);
        int raw = Mathf.Max(0, hero.playerData.health);
        // 【v85 污染兜底】抓投脚本会在接管瞬间把 playerData.health 写成 1/5 这类低值。
        // 若本次读到的血明显低于"上次可信值"或远低于上限（≤1 且上限>1），
        // 视为被抓取脚本污染：用上次可信值，否则按满血，避免把假血存成原始血。
        int captured = raw;
        if (_hornetGuardHp > 0 && raw < _hornetGuardHp)
        {
            captured = _hornetGuardHp;
            _log?.LogWarning($"[HPGUARD] capture polluted HP={raw} (boss grab script) -> use trusted {captured}");
        }
        else if (max > 1 && raw <= 1)
        {
            captured = max;
            _log?.LogWarning($"[HPGUARD] capture suspicious HP={raw} <=1 (max={max}) -> use full {captured}");
        }
        captured = Mathf.Clamp(captured, 1, max);
        _hornetSavedHp = captured;
        _hornetGuardHp = captured;
        _log?.LogInfo($"[DEATHdiag] captured Hornet HP before takeover = {_hornetSavedHp} (raw={raw})");
    }

    /// <summary>
    /// 【v85 根治】接管期每帧调用：丝母抓取 FSM 的脚本 action 会绕过伤害 Prefix，
    /// 直接把宿主 playerData.health 写成 1/5（官方无敌源只挡 TakeDamage 判定，挡不住直写）。
    /// 这里在接管期把宿主血锁回捕获值：boss 抓取脚本写低后下一帧立即还原，
    /// 交还大黄蜂时血仍是接管前的真值，不再一次比一次少。
    /// 注意：只改 playerData.health（HUD 显示值），不碰洛克人槽位血（独立结算）。
    /// </summary>
    public void GuardHornetHp(HeroController hero)
    {
        if (_hornetSavedHp < 0) return;
        if (hero == null || hero.playerData == null) return;
        int cur = hero.playerData.health;
        if (cur == _hornetSavedHp) return;
        hero.playerData.health = _hornetSavedHp;
        if (cur > 0 && cur < _hornetSavedHp && Time.unscaledTime >= _nextHpGuardLog)
        {
            _nextHpGuardLog = Time.unscaledTime + 1.5f;
            _log?.LogWarning($"[HPGUARD] host HP {cur}->{_hornetSavedHp} restored during takeover (boss grab script write)");
        }
    }

    /// <summary>
    /// 【2026-12-07 手动交还扣血根治】手动按 revert 键交还大黄蜂时，恢复她接管前的血量。
    /// 之前只有双死路径（HandleLethalDamage）恢复，手动交还漏了 →
    /// 洛克人槽位受伤同步到共用 playerData.health，交还后大黄蜂带着洛克人的残血
    /// （用户实测"扣血还是会扣到大黄蜂"）。恢复后清标记，下次接管重新捕获。
    /// </summary>
    public void RestoreHornetHpOnRevert(HeroController hero)
    {
        if (_hornetSavedHp < 0) return;
        if (hero == null || hero.playerData == null) return;
        int max = Mathf.Max(1, hero.playerData.maxHealth);
        int before = hero.playerData.health;
        hero.playerData.health = Mathf.Clamp(_hornetSavedHp, 1, max);
        // 【v82】血量显示诊断：交还时打出真值 health/maxHealth，区分"真血少"还是"HUD 没刷新"。
        _log?.LogInfo($"[DEATHdiag] manual revert: restored Hornet HP {_hornetSavedHp}->{hero.playerData.health} (before={before}, maxHealth={hero.playerData.maxHealth})");
        // 【v85】交还后宿主血即真值，刷新可信快照供下次接管兜底比对。
        _hornetGuardHp = hero.playerData.health;
        _hornetSavedHp = -1;
    }

    /// <summary>
    /// 致命伤判定：当前角色 HP≤0 时调用。
    /// 返回 true = 已处理（接力切人 或 双死切回大黄蜂），宿主必须拦截本次死亡；
    /// 返回 false = 放行宿主原生死亡（开关关闭的双死 / 无人接替）。
    /// </summary>
    public bool HandleLethalDamage(HeroController hero)
    {
        var current = _slots[ActiveIndex];
        current.Hp = 0;
        var teammate = _slots[1 - ActiveIndex];

        if (teammate.Hp <= 0)
        {
            // 双角色全灭：由开关决定回大黄蜂 或 走洛克人阵亡流程。
            if (TuningConfig.Values.deathReturnHornetOnBothDown > 0)
            {
                // 切回大黄蜂（恢复接管前血量），拦截死亡让大黄蜂继续游戏。
                int restored = _hornetSavedHp >= 0 ? _hornetSavedHp
                    : (hero != null && hero.playerData != null ? hero.playerData.maxHealth : 100);
                restored = Mathf.Clamp(restored, 1,
                    hero != null && hero.playerData != null ? Mathf.Max(1, hero.playerData.maxHealth) : Mathf.Max(1, restored));
                if (hero != null && hero.playerData != null)
                    hero.playerData.health = restored;
                // 双角色血量重置（Code Red: Character_Slots spawn）——必须先调，
                // 因为它会清 BothDownLockout；随后再上锁，保证"全灭本局出局"语义。
                ResetAllHp(hero);
                if (hero != null && hero.playerData != null)
                    hero.playerData.health = restored;   // ResetAllHp 不改宿主血；此处再兜底一次
                PendingDeathCharacter = null;
                _hornetSavedHp = -1;   // 已交还：下次接管重新捕获大黄蜂当前血量
                // 【2026-12-22 全灭出局】洛克人本局出局，禁止再按 U 满状态换回。
                // 解锁只在真正复活/坐椅子(ResetAllHp)/进新游戏(ClearBothDownLockout)。
                BothDownLockout = true;
                OnReturnToHornet?.Invoke();
                _log?.LogInfo($"[DEATHdiag] both down -> return to Hornet with saved HP={restored}, both-down lockout ON");
                return true;   // 拦截宿主死亡
            }

            // 开关关闭：播放当前洛克人角色的阵亡帧，放行原生死亡流程（回上次存档点）。
            PendingDeathCharacter = current.Id;
            _log?.LogInfo($"[DEATHdiag] both down -> {current.Id} death anim + native respawn (no Hornet fallback)");
            return false;
        }

        // --- 队友存活：接力 ---
        // 回血：把队友保存的 HP 注入宿主（Code Red 接力时继承队友剩余血；首次接力队友满血）
        int relayHp = Mathf.Max(1, teammate.Hp);
        if (hero != null && hero.playerData != null)
        {
            hero.playerData.health = Mathf.Clamp(relayHp, 1, Mathf.Max(1, hero.playerData.maxHealth));
        }

        // 无敌帧（Code Red: invulnerable = true + i_frame_timer.start）
        float invuln = Mathf.Max(0f, TuningConfig.Values.deathRelayInvulnSeconds);
        if (hero != null && invuln > 0f)
        {
            try { hero.StartInvulnerable(invuln); }
            catch (System.Exception e) { _log?.LogWarning($"[DEATHdiag] StartInvulnerable failed: {e.Message}"); }
        }
        // 【2026-12-07】接力后重置洛克人自己的受击无敌窗口，
        // 否则新上场角色继承将到期的窗口，会被同一次攻击的残留命中立刻打死。
        _xHurtInvulnUntil = Time.unscaledTime + Mathf.Max(0.1f, TuningConfig.Values.xHurtInvulnSeconds);

        // 强制切人（绕过 Phase 锁：死亡接力必须成功）。直接执行与 TrySwitch 相同的状态转移。
        ForceSwitchRelay(current.Id, teammate.Id, hero);

        _log?.LogInfo($"[DEATHdiag] {current.Id} down -> {teammate.Id} up (hp={relayHp}, invuln={invuln:0.0}s)");
        return true;
    }

    /// <summary>死亡接力的强制切换（不走 CanSwitch 的 Phase/HP 门控）。</summary>
    private void ForceSwitchRelay(CharacterId from, CharacterId to, HeroController hero)
    {
        int fromIdx = ActiveIndex;
        int toIdx = 1 - fromIdx;
        var fromHero = hero != null ? hero.gameObject : GetHeroObject();
        // 继承位置朝向（Code Red switch_character 第 968-969 行）
        _slots[toIdx].LastPosition = fromHero != null ? (Vector2)fromHero.transform.position : Vector2.zero;
        _slots[toIdx].LastFacing = fromHero != null ? Mathf.Sign(fromHero.transform.localScale.x) : 1f;

        ActiveIndex = toIdx;
        Phase = SwitchPhase.Idle;   // 接力不走 0.25s 过渡锁
        OnCharacterSwitch?.Invoke(from, to);   // → MegaManXPlugin.OnCharacterSwitch → 视觉切换 + 入场特效
        ApplyTransformToHero(_slots[toIdx].LastPosition, _slots[toIdx].LastFacing);
    }

    /// <summary>复活/坐椅子时重置双角色 HP（Code Red: Global.Character_Slots 各自满血重生）。</summary>
    public void ResetAllHp(HeroController hero)
    {
        // 【2026-12-07】用洛克人独立上限（30），不再跟宿主 maxHealth=7。
        int max = MaxHp;
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Hp = max;
            _slots[i].HpMax = max;
        }
        Phase = SwitchPhase.Idle;
        _xHurtInvulnUntil = 0f;
        _zeroBackgroundHealTimer = 0f;   // 【v96】复活/坐椅子清后台回血计时
        _slotsInitialized = true;
        BothDownLockout = false;   // 【2026-12-22】真正复活/坐椅子才解除全灭出局锁定
        _log?.LogInfo($"[DEATHdiag] respawn/bench: both HP reset to {max}");
    }

    public int GetHp(CharacterId id) => _slots[(int)id].Hp;

    // 【v96】Zero 后台回血计时器：Zero 不在前台、关卡内、且未阵亡时按间隔回血。
    private float _zeroBackgroundHealTimer;
    private float _nextBgHealLog;

    /// <summary>
    /// 【v96】每帧驱动 Zero 后台回血。由主插件 Update 在游玩态调用。
    /// 条件：开关开、双槽已初始化、当前角色不是 Zero（即 Zero 在后台）、
    ///      接管进行中（真正在关卡里操控洛克人）、Zero 槽 Hp>0（阵亡除外）。
    /// 只改 Zero 槽内存血，不碰宿主 playerData.health（那是当前前台角色的 HUD 值）。
    /// </summary>
    public void TickBackgroundHeal(float deltaTime)
    {
        var v = TuningConfig.Values;
        if (v == null || v.zeroBackgroundHealEnabled <= 0) return;
        if (!_slotsInitialized) return;
        if (ActiveCharacter == CharacterId.Zero) return;      // Zero 在前台，不算后台
        if (!HeroVisualController.ActiveTakeover) return;     // 大黄蜂游玩态不触发
        if (deltaTime <= 0f) return;

        var zeroSlot = _slots[(int)CharacterId.Zero];
        int maxHp = Mathf.Max(1, zeroSlot.HpMax > 0 ? Mathf.Max(zeroSlot.HpMax, MaxHp) : MaxHp);
        if (zeroSlot.Hp <= 0 || zeroSlot.Hp >= maxHp)
        {
            _zeroBackgroundHealTimer = 0f;   // 阵亡或满血：不累积
            return;
        }

        float interval = Mathf.Max(0.5f, v.zeroBackgroundHealInterval);
        _zeroBackgroundHealTimer += deltaTime;
        if (_zeroBackgroundHealTimer < interval) return;
        // 支持一次 tick 跨过多个间隔（掉帧时最多补一格，避免瞬间回满）
        _zeroBackgroundHealTimer -= interval;

        int amount = Mathf.Max(1, v.zeroBackgroundHealAmount);
        int before = zeroSlot.Hp;
        zeroSlot.Hp = Mathf.Clamp(before + amount, 0, maxHp);
        int gained = zeroSlot.Hp - before;
        if (gained > 0 && Time.unscaledTime >= _nextBgHealLog)
        {
            _log?.LogInfo($"[BGHEAL] Zero background +{gained} HP -> {zeroSlot.Hp}/{maxHp} (interval={interval:0.0}s)");
            _nextBgHealLog = Time.unscaledTime + 3f;
        }
    }

    /// <summary>
    /// 【v96】拼刀成功后刷新洛克人独立受击无敌窗口。
    /// 拼刀的原生 parryInvulnTimer 只作用于宿主大黄蜂的 TakeDamage 判定，
    /// 而接管期伤害走我们的独立链 ApplyXDamage，只看 _xHurtInvulnUntil。
    /// 这里同步刷该窗口，让拼刀无敌窗口内同一次/残留伤害真正被吞掉。
    /// </summary>
    public void RefreshHurtInvuln(float seconds)
    {
        if (seconds <= 0f) return;
        _xHurtInvulnUntil = Mathf.Max(_xHurtInvulnUntil, Time.unscaledTime + seconds);
    }

    /// <summary>
    /// 【v99】接管期"是否处于受击无敌窗口"查询：给 CanTakeDamage / CanBeGrabbed 的
    /// patch 用，模拟原版 TakeDamage→StartInvulnerable 的"扣完血就停止被抓"刹车。
    /// 原版：扣血后 cState.invulnerable=true 约 INVUL_TIME(1.2s)，boss 抓取判定含
    /// !Invulnerable → 停抓；接管期原生链被 short-circuit，这里用洛克人独立窗口代偿。
    /// </summary>
    public bool IsHurtInvulnActive()
    {
        return Time.unscaledTime < _xHurtInvulnUntil;
    }

    /// <summary>
    /// 【v59】给当前角色回血（换终极甲奖励）。封顶独立上限 MaxHp(默认30)，
    /// 并同步宿主 playerData.health（与手动切换同口径，避免交还大黄蜂时血量错乱）。
    /// 返回实际回复量。
    /// </summary>
    public int HealCurrent(int amount)
    {
        if (amount <= 0) return 0;
        var slot = _slots[ActiveIndex];
        int before = slot.Hp;
        int max = Mathf.Max(1, slot.HpMax > 0 ? Mathf.Max(slot.HpMax, MaxHp) : MaxHp);
        slot.Hp = Mathf.Clamp(before + amount, 0, max);
        slot.HpMax = Mathf.Max(slot.HpMax, slot.Hp);
        int gained = slot.Hp - before;

        var hero = HeroController.instance;
        if (gained > 0 && hero != null && hero.playerData != null)
            hero.playerData.health = Mathf.Clamp(slot.Hp, 1, Mathf.Max(1, hero.playerData.maxHealth));

        _log?.LogInfo($"[HEAL] {slot.Id} +{gained} HP -> {slot.Hp}/{max} (requested {amount})");
        return gained;
    }

    /// <summary>
    /// 【2026-12-07 7次清空根治】洛克人独立血上限。
    /// 旧代码用宿主 playerData.maxHealth(=7) 当槽位满血，但 X8 HUD 画 30 格 →
    /// 7 次攻击(每次-1)就清空，与 30 格严重不符。改为独立 xMaxHp=30 完全解耦宿主。
    /// </summary>
    public static int MaxHp => Mathf.Max(1, TuningConfig.Values.xMaxHp);

    // ============================================================================
    // 【2026-12-07 受伤逻辑分离】参考小骑士 mod：洛克人扣血与大黄蜂彻底分开。
    // 接管期间宿主 playerData.health 冻结在接管前的值（由官方无敌源 HeroInvincibilitySource
    // 保证宿主不受伤、不触发大黄蜂受击特效/语音）；敌人/hazard 伤害由 TakeDamage Prefix
    // 转发到这里，只扣洛克人槽位血 + 播 X/Zero 自己的受击音，血空走死亡接力。
    // 这样大黄蜂的受击特效、语音、扣血全部与洛克人无关（不再"套外衣"）。
    // ============================================================================
    /// <summary>
    /// 洛克人独立扣血入口。返回 true=已消费本次伤害（宿主必须短路原生 TakeDamage）。
    /// </summary>
    // 【2026-12-07 一击清血根治】洛克人自己的受击无敌帧。
    // 根因（日志 5981-5997 铁证）：同一次怪物攻击会在多个入口/多帧重复结算
    // （Zero 10->8->6->4->2->0 在几帧内连扣 5 次），宿主原生 TakeDamage 内部有
    // CanTakeDamage()/Invulnerable 去重，但我们的 Prefix 在宿主检查之前就把伤害
    // 转发给槽位血，绕过了这套去重 → 一击清空血条 → 双死 → 直接变回大黄蜂。
    // 这里照宿主语义给洛克人独立无敌窗口：一次结算后窗口内所有重复伤害全吞。
    private float _xHurtInvulnUntil;

    // 【v36】lethalHazard=true 表示即死地形（蒸汽/尖刺/岩浆...）：只扣血+重生，
    // 不叠加受击顿帧/击退/受击音（那套是给普通敌人攻击的体感，即死重生时被
    // FreezeMoment targetSpeed=0.0001 拖住 scaled 协程 = 用户实测"蒸汽打中动不了"）。
    public bool ApplyXDamage(int amount, HeroController hero, bool fromRight = false, bool lethalHazard = false)
    {
        if (amount <= 0) return true;   // 0 伤也吞掉，避免宿主空转

        // ===== 【2026-12-21 幻梦零状态】伤害规则 =====
        // 环境伤害(即死地形)除外；免疫全部 1 血伤害；2 血伤害变 1 血。
        // 受击不进硬直/不播受击帧/直接进无敌帧。
        var gstate = GenmuStateController.Instance;
        bool genmu = gstate != null && gstate.IsActive;
        if (genmu)
        {
            int modified = amount;
            bool immune = gstate.ModifyIncomingDamage(amount, lethalHazard, out modified);
            if (immune)
            {
                // 完全免疫：仍刷新无敌窗口防止同源多帧重复结算，但绝不扣血/不播受击。
                float ifr = Mathf.Max(0.1f, TuningConfig.Values.xHurtInvulnSeconds);
                _xHurtInvulnUntil = Time.unscaledTime + ifr;
                _log?.LogInfo($"[GENMU] damage IMMUNE dmg={amount} (lethal={lethalHazard}), iframe={ifr:0.00}s");
                return true;
            }
            amount = modified;
            if (amount <= 0) return true;
        }

        // 受击无敌期内忽略重复结算（接力切人后 ForceSwitchRelay 会重置窗口）
        if (Time.unscaledTime < _xHurtInvulnUntil)
        {
            _log?.LogDebug($"[DMGsep] ignored (X hurt iframe) dmg={amount}");
            return true;
        }
        // 【v81】受击伤害口径二选一：
        //   xHurtDamageSyncNative=1(默认)：与丝之歌同步——原生 damageAmount 扣几就扣几
        //     （大黄蜂该场景扣1血→扣1，该场景扣2血→扣2）。原生 __args[2] 已是宿主校验过的伤害值，
        //     即死地形另经 LethalDamageFor 校准（STEAM/LAVA=2，其余=1）。最小1，绝不0伤。
        //   xHurtDamageSyncNative=0：保留旧逻辑——amount×xHurtDamageScale(0.5) 缩放，一次只掉1格，
        //     对应"高科技护甲不该被虫子重伤"的设定。
        int scaled;
        bool nativeDmg = TuningConfig.Values.xHurtDamageSyncNative > 0;
        if (nativeDmg)
            scaled = Mathf.Max(1, amount);
        else
            scaled = Mathf.Max(1, Mathf.RoundToInt(amount * TuningConfig.Values.xHurtDamageScale));
        var cur = _slots[ActiveIndex];
        int hpBefore = cur.Hp;
        cur.Hp = Mathf.Max(0, cur.Hp - scaled);
        cur.HpMax = Mathf.Max(cur.HpMax, hpBefore);
        // 受击无敌帧用独立旋钮 xHurtInvulnSeconds（默认 0.6s），不再复用接力 1.0s
        float iframe = Mathf.Max(0.1f, TuningConfig.Values.xHurtInvulnSeconds);
        _xHurtInvulnUntil = Time.unscaledTime + iframe;
        _log?.LogInfo($"[DMGsep] {cur.Id} {hpBefore}->{cur.Hp} (-{scaled}, raw={amount}, mode={(nativeDmg ? "NATIVE" : "SCALED")}), iframe={iframe:0.00}s, HornetHP untouched");

        // 【2026-12-21 幻梦零】受击不进硬直/不播受击帧/直接进无敌帧：
        // 上面已把 _xHurtInvulnUntil = now + iframe（原生受击无敌窗口），
        // 这里跳过受击帧、击退、顿帧与受击音。无敌帧已生效，后续同源伤害自动被吞。
        bool genmuNoReact = genmu && gstate != null && gstate.NoHitReact;
        if (genmuNoReact)
        {
            _log?.LogInfo($"[GENMU] hurt NO-REACT dmg={amount} -> {cur.Hp}/{cur.HpMax}, iframe={iframe:0.00}s (no hurt-frame/knockback/stun/sfx)");
            // 槽位空仍需走死亡接力（幻梦零只是免硬直，不是免死亡）。
            if (cur.Hp <= 0) HandleLethalDamage(hero);
            return true;
        }

        // 【2026-12-07 受击反馈】mod 自己的受击帧+闪烁（不碰宿主 cState，绝不卡死）。
        // 原生 TakeDamage 被 Prefix 短路 → cs.recoiling/invulnerable 永不置位 →
        // HeroVisualController 既不出 damage 帧也不闪。这里显式通知视觉层。
        // 【v49 用户定案·推翻 v36】即死地形（蒸汽/尖刺/岩浆）也播受击帧。
        // v36 为根治"动不了"跳过它，但那个根因后来证明是原生链自锁(v44)+死亡演出对象(v48)，
        // 都已解决；现按用户要求恢复受击动画。受击帧在黑屏前先触发，能短暂显示。
        if (TuningConfig.Values.xHurtVisualEnabled > 0)
            HeroVisualController.Instance?.TriggerHurtVisual(TuningConfig.Values.xHurtVisualSeconds);
        // 【2026-12-07 体感】击退+顿帧（参考小骑士/丝之歌 StartRecoil，不碰宿主 cState）
        // 【v36】即死地形不做击退/顿帧：FreezeMoment 会把 timeScale 压到 0.0001，
        // 与解耦重生协程叠加就是"被蒸汽打中动不了"；且重生马上传送，击退毫无意义。
        if (!lethalHazard)
            HeroVisualController.Instance?.ApplyHurtImpulse(fromRight);

        if (cur.Hp > 0)
        {
            // 【v49 用户定案·推翻 v37】即死地形也播洛克人受击音（用户明确要恢复受击动画+音效）。
            // 保留 hp<=0 才走死亡接力的正确口径（v37 修的"动不了+血不对"不再复发）：
            // 死亡接力仍只由 hp<=0 决定，这里只管有血时的受击音，不碰切人/交还逻辑。
            if (cur.Id == CharacterId.X) AudioManager.PlayXHurt();
            else AudioManager.PlayZeroHurt();
        }
        else
        {
            // 槽位空 → 死亡接力（X↔Zero 切人 或 双死交还大黄蜂）
            HandleLethalDamage(hero);
        }
        return true;
    }

    /// <summary>复活/交还后清掉"双死阵亡帧"标记，避免下次死亡时残留旧姿势。</summary>
    public void ClearPendingDeath()
    {
        PendingDeathCharacter = null;
    }

    // ---- Hero 对象访问（M2 接真实游戏对象时扩展）----

    private GameObject GetHeroObject()
    {
        // 用 FindGameObjectWithTag 是临时方案；M2 会换成 HeroController.instance
        return GameObject.FindWithTag("Player");
    }

    private void ApplyTransformToHero(Vector2 pos, float facing)
    {
        var hero = GetHeroObject();
        if (hero == null) return;
        hero.transform.position = new Vector3(pos.x, pos.y, hero.transform.position.z);
        var scale = hero.transform.localScale;
        float newX = Mathf.Abs(scale.x) * Mathf.Sign(facing == 0f ? 1f : facing);
        scale.x = newX;
        hero.transform.localScale = scale;

        // 【2026-12-03 朝向反根因】宿主 HeroController.FaceRight/FaceLeft IL 实锤：
        //   FaceRight(): cState.facingRight=true; if (localScale.x>=0) return; localScale.x=-1
        //   FaceLeft() : cState.facingRight=false; if (localScale.x<=0) return; localScale.x=+1
        // 两个方法都有 early-return 保护。旧代码只写 localScale.x 不改 cState.facingRight，
        // 两者一旦脱节（切人继承朝向时），宿主后续按输入调 FaceLeft/FaceRight 会因
        // 符号"看起来已经对"直接 return，朝向永久反着 —— 表现：大黄蜂左右移动人物
        // 朝向与前进方向相反、进不去门；冲刺重写 localScale.x 后回正即能进。
        // 宿主符号基准：localScale.x<0 = 面朝右；>=0 = 面朝左。
        var heroCtrl = HeroController.instance;
        if (heroCtrl != null && heroCtrl.cState != null)
            heroCtrl.cState.facingRight = newX < 0f;
    }
}

/// <summary>
/// 一个角色槽位的独立状态。对应 Code Red 的 Character_Slots 元素。
/// </summary>
public sealed class CharacterSlot
{
    public CharacterId Id { get; }
    public int Hp { get; set; } = 100;
    public int HpMax { get; set; } = 100;
    public Vector2 LastPosition { get; set; }
    public float LastFacing { get; set; } = 1f;

    public CharacterSlot(CharacterId id) => Id = id;
}
