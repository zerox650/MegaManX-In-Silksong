using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v35】影甲(忍者甲)「站在刺上面」支撑器。
///
/// 用户实测反馈：v32 已让影甲免疫尖刺伤害，但角色会「站进刺里面」而不是站在刺尖上。
/// 根因：尖刺的 DamageHero collider 多为触发器/薄碰撞层，原生死亡链被我们短路后，
/// 角色穿过刺的可见尖端、脚底停在刺体内部。
///
/// 正解：在免疫生效期间，每帧检测与角色物理盒重叠的「尖刺类 DamageHero」collider，
/// 取这些刺 collider 的【顶面 Y】(bounds.max.y)，把角色整体抬到刺顶之上，
/// 并清零下落速度 —— 视觉上就是稳稳站在刺尖上，而不是陷进去。
///
/// 只对 hazardType = SPIKES(2) / COAL_SPIKES(12) 生效，蒸汽/熔岩/坑等其它即死地形
/// 不做支撑（那些本就没有「刺尖」可站）。只在影甲外观 + 尖刺免疫开关 + 接管期工作。
/// </summary>
[DefaultExecutionOrder(10007)]
public sealed class ShadowSpikeStandController : MonoBehaviour
{
    public static ShadowSpikeStandController Instance { get; private set; }

    private ManualLogSource _log;
    private HeroController _hero;
    private Rigidbody2D _rb;
    private BoxCollider2D _heroBody;
    private bool _lastLoggedStanding;
    private const float FOOT_CLEARANCE = 0.02f;   // 脚底略高于刺顶，避免逐帧来回抖
    private const float MAX_LIFT = 0.75f;         // 单次最大抬升，防止瞬移到远处刺顶

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[SPIKEstand] ShadowSpikeStandController initialized");
    }

    private bool ActiveNow()
    {
        if (!MegaManXPlugin.ModEnabled || !HeroVisualController.ActiveTakeover) return false;
        if (HeroSwitchService.Instance == null
            || HeroSwitchService.Instance.ActiveCharacter != CharacterId.X) return false;
        if (TuningConfig.Values.xArmorVisual != 2
            || TuningConfig.Values.shadowSpikeImmunity <= 0) return false;
        return true;
    }

    private void LateUpdate()
    {
        if (!ActiveNow())
        {
            if (_lastLoggedStanding) { _lastLoggedStanding = false; }
            return;
        }

        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) return;
        if (_rb == null) _rb = _hero.GetComponent<Rigidbody2D>();
        if (_heroBody == null) _heroBody = _hero.GetComponent<BoxCollider2D>();
        if (_rb == null || _heroBody == null) return;

        // 找与角色物理盒重叠的所有 collider，筛出尖刺类 DamageHero。
        Vector2 center = _heroBody.bounds.center;
        Vector2 size = _heroBody.bounds.size;
        Collider2D[] hits = Physics2D.OverlapBoxAll(center, size, 0f);

        float footY = _heroBody.bounds.min.y;
        float bestTop = float.NegativeInfinity;
        for (int i = 0; i < hits.Length; i++)
        {
            Collider2D c = hits[i];
            if (c == null || c == _heroBody) continue;
            DamageHero dh = c.GetComponent<DamageHero>();
            if (dh == null) dh = c.GetComponentInParent<DamageHero>();
            if (dh == null) continue;
            int hz = (int)dh.hazardType;
            if (hz != 2 /*SPIKES*/ && hz != 12 /*COAL_SPIKES*/) continue;
            float top = c.bounds.max.y;
            // 只考虑位于脚底附近的刺顶：太低已在脚下（不必抬）、太高是头顶的刺（不能站）。
            if (top < footY - 0.05f || top > footY + MAX_LIFT) continue;
            if (top > bestTop) bestTop = top;
        }

        if (float.IsNegativeInfinity(bestTop))
        {
            if (_lastLoggedStanding) _lastLoggedStanding = false;
            return;
        }

        float targetFoot = bestTop + FOOT_CLEARANCE;
        float lift = targetFoot - footY;
        if (lift > 0.005f && lift <= MAX_LIFT)
        {
            Vector3 p = _hero.transform.position;
            _hero.transform.position = new Vector3(p.x, p.y + lift, p.z);
            Vector2 v = _rb.linearVelocity;
            if (v.y < 0f) _rb.linearVelocity = new Vector2(v.x, 0f);
            if (!_lastLoggedStanding)
            {
                _lastLoggedStanding = true;
                _log?.LogInfo($"[SPIKEstand] lifted onto spike top: footY={footY:0.00} -> {targetFoot:0.00} (lift={lift:0.00})");
            }
        }
    }

    private void OnDisable()
    {
        Instance = null;
    }
}
