using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【开发用·数字 8 开关】运行时碰撞箱可视化。
///
/// 为什么不用现成 mod：本 Mod 的攻击判定盒不是 Unity Collider2D，而是 MeleeCombat
/// 每帧用 OverlapBoxAll 算出来的一个虚拟 AABB。DebugMod 之类只能遍历真实 Collider2D，
/// 根本画不出它。所以必须在本插件里画。
///
/// 颜色：
///   黄=近战判定盒（判定窗开启）/ 灰=判定窗关闭
///   绿=判定盒与敌人碰撞盒的【实际重叠区域】（一眼看出为什么"视觉碰到却没伤害"）
///   红=敌人 HealthManager 的碰撞盒
///   蓝=可破坏物 Breakable 的碰撞盒
///   青=玩家自己的碰撞盒
///   十字=各盒中心点
///
/// 【2026-12-02 图层根治】旧实现用 OnRenderObject + GL 线框 + ZTest=0，
/// 在丝之歌的 2D 渲染管线下，GL 线没有 sortingOrder 概念，会被精灵按层盖住，
/// "数字 8 开了却看不清线框"。改为在 OnGUI 里画：GUI 在所有相机渲染之后执行，
/// 天然处于最上层；世界坐标经 Camera.WorldToScreenPoint 投影到屏幕。
/// </summary>
public sealed class HitboxDebugDraw : MonoBehaviour
{
    private ManualLogSource _log;
    private Texture2D _lineTex;
    private bool _enabled;
    private float _nextScan;
    private HealthManager[] _cachedEnemies = new HealthManager[0];
    private Breakable[] _cachedProps = new Breakable[0];
    // 【2026-12-03】附近场景碰撞盒（门/触发器/平台/透明墙），用于排查"进不去新场景"。
    private Collider2D[] _cachedNearby = new Collider2D[0];
    // 缓存主世界相机（名字不含 UI 的那个），供 OnGUI 投影用。
    private Camera _worldCam;

    public bool DrawEnabled => _enabled;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        // 1x1 纯白纹理，GUI 画线用（GUI.color 着色）。
        _lineTex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        _lineTex.SetPixel(0, 0, Color.white);
        _lineTex.Apply();
        _log.LogInfo("HitboxDebugDraw ready. Press number 8 (top row or numpad) to toggle hitbox overlay ON/OFF.");
    }

    public void Toggle()
    {
        SetEnabled(!_enabled, "toggle key");
    }

    public void SetEnabled(bool on, string reason)
    {
        _enabled = on;
        // 重新打开时立刻刷新相机/碰撞盒缓存，不要等 0.4s 节流到期。
        if (on) _nextScan = 0f;
        _log?.LogInfo($"[HITdiag] hitbox overlay {(on ? "ON" : "OFF")} ({reason})");
    }

    private void Update()
    {
        if (!_enabled || Time.unscaledTime < _nextScan) return;
        _nextScan = Time.unscaledTime + 0.4f;
        _cachedEnemies = FindObjectsOfType<HealthManager>();
        _cachedProps = FindObjectsOfType<Breakable>();
        // 只取角色附近（半径 11 世界单位）的碰撞盒，避免全场扫描刷屏。
        var hero = HeroController.instance;
        if (hero != null)
        {
            var hc = hero.GetComponent<Collider2D>();
            if (hc != null)
                _cachedNearby = FindObjectsOfType<Collider2D>()
                    .Where(c => c != null && c.enabled
                        && Vector2.Distance(c.bounds.center, hc.bounds.center) < 11f)
                    .ToArray();
        }
        if (_cachedNearby == null) _cachedNearby = new Collider2D[0];

        // 【2026-12-02 判定框偏到屏幕外·真正根因】旧逻辑取"第一个名字不含 UI 的相机"。
        // 丝之歌有背景/视差/光照等多个相机，第一个往往不是跟随玩家的主相机，
        // WorldToScreenPoint 用的相机.transform.position 与角色差一个视差偏移 →
        // 整个判定框/十字被投影到屏幕右上角虚空中（实机截图铁证）。
        // 改为：选【正交 + 名字不含 UI + transform.position 最接近角色】的相机 —— 
        // 跟随玩家的主相机必然紧贴角色，背景/视差相机都不会比它更近。
        _worldCam = PickWorldCamera();
        if (_worldCam == null)
            _log?.LogWarning("[HITdiag] 未找到可用的世界相机，判定框无法投影");
    }

    /// <summary>
    /// 选出跟随玩家的世界相机，供 OnGUI 投影用。
    /// 判据：玩家在屏幕上是可见的，所以【把玩家碰撞盒中心投影后落在屏幕内】的
    /// 相机才是主相机；背景/视差相机投出来会偏到屏幕外（正是这次 bug 的表现）。
    /// Camera.main 命中则直接采用（Unity 标准主相机标签）。
    /// </summary>
    private Camera PickWorldCamera()
    {
        var hero = HeroController.instance;
        var hc = hero != null ? hero.GetComponent<BoxCollider2D>() : null;
        if (hc == null) return Camera.main;

        Vector3 pw = hc.bounds.center;
        // Camera.main 优先：它就是跟随玩家的主相机（若投影落屏幕内）。
        if (Camera.main != null && ProjectionOnScreen(Camera.main, pw)) return Camera.main;

        Camera best = null;
        float bestScore = float.MaxValue;
        foreach (var c in Camera.allCameras)
        {
            if (c == null || c.name == null) continue;
            if (c.name.IndexOf("UI", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (!c.orthographic) continue;   // 丝之歌 2D 主相机必为正交
            Vector3 s = c.WorldToScreenPoint(pw);
            // 归一化到屏幕中心的距离：越小越可能是"跟着玩家"的相机。
            float nx = (s.x / Mathf.Max(1f, Screen.width)) - 0.5f;
            float ny = (s.y / Mathf.Max(1f, Screen.height)) - 0.5f;
            float score = new Vector2(nx, ny).magnitude;
            if (s.z < 0f) score += 10f;      // 点在相机背后，排除
            if (score < bestScore) { bestScore = score; best = c; }
        }
        return best ?? Camera.main;
    }

    private bool ProjectionOnScreen(Camera cam, Vector3 world)
    {
        if (cam == null) return false;
        Vector3 s = cam.WorldToScreenPoint(world);
        return s.z >= 0f && s.x >= 0f && s.x <= Screen.width && s.y >= 0f && s.y <= Screen.height;
    }

    private void OnGUI()
    {
        if (_lineTex == null) return;

        // 【2026-12-03】关闭态也必须留一个鼠标开启入口 —— 之前关掉后 HUD 整块消失，
        // 只剩键盘 F8（按不到），结果就再也开不回来了。
        if (!_enabled)
        {
            GUI.color = Color.white;
            GUILayout.BeginArea(new Rect(10f, Screen.height - 44f, 320f, 36f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("开启判定框 [8]", GUILayout.Width(140f)))
                SetEnabled(true, "GUI button (turn back on)");
            GUILayout.Label("键盘数字 8 也可开/关");
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            return;
        }

        // ---- 1. 线框（GUI 层，永远在最上层）----
        if (Event.current.type == EventType.Repaint && _worldCam != null)
        {
            DrawWireWorld();
        }

        // ---- 2. 文字 HUD ----
        var melee = MeleeCombat.Instance;
        GUI.color = Color.white;
        GUILayout.BeginArea(new Rect(10f, Screen.height - 250f, 700f, 240f));
        // 【2026-12-03】开/关都走数字 8；按钮再给一份鼠标兜底（关掉后角落仍有开启按钮）。
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("关闭判定框 [8] (点这里)", GUILayout.Width(190f)))
            SetEnabled(false, "GUI button");
        GUILayout.Label("键盘数字 8（主键盘/小键盘）开/关");
        GUILayout.EndHorizontal();
        GUILayout.Label("[HITBOX DEBUG] 黄=判定盒 灰=窗关 绿=实际重叠 红=敌人盒 青=玩家盒 橙=触发器/门 灰蓝=场景碰撞");
        if (melee != null)
        {
            GUILayout.Label($"clip={melee.ActiveClipName ?? "-"} t={melee.ActiveClipTime:0.000} " +
                            $"window={(melee.DebugWindowOpen ? "OPEN" : "closed")}");
            GUILayout.Label($"判定盒 center=({melee.DebugCenter.x:0.00},{melee.DebugCenter.y:0.00}) " +
                            $"size=({melee.DebugSize.x:0.00},{melee.DebugSize.y:0.00})");
        }
        GUILayout.Label($"敌人={_cachedEnemies.Length} 可破坏物={_cachedProps.Length} " +
                        $"| 绿框必须足够大才会判定命中(minOv=4px)");
        // 【投影诊断】相机 + 角色碰撞盒中心的投影坐标，直接验证判定框是否跟随角色。
        var hero = HeroController.instance;
        var hc = hero != null ? hero.GetComponent<BoxCollider2D>() : null;
        if (_worldCam != null && hc != null)
        {
            Vector2 heroScr = ToScreen(hc.bounds.center);
            GUILayout.Label($"cam={_worldCam.name} pos=({_worldCam.transform.position.x:0.0}," +
                            $"{_worldCam.transform.position.y:0.0}) ortho={_worldCam.orthographicSize:0.0}");
            GUILayout.Label($"玩家盒中心 world=({hc.bounds.center.x:0.0},{hc.bounds.center.y:0.0}) " +
                            $"→ 屏幕=({heroScr.x:0},{heroScr.y:0}) 屏幕尺寸=({Screen.width},{Screen.height})");
        }
        else
        {
            GUILayout.Label($"投影诊断: worldCam={( _worldCam != null ? _worldCam.name : "NULL" )} hc={(hc != null ? "ok" : "NULL")}");
        }
        GUILayout.EndArea();
    }

    /// <summary>把所有碰撞盒投影到屏幕，用 GUI 画线（不受 sprite sortingOrder 影响）。</summary>
    private void DrawWireWorld()
    {
        Vector2 heroPos = Vector2.zero;
        var hero = HeroController.instance;
        if (hero != null)
        {
            var hc = hero.GetComponent<BoxCollider2D>();
            if (hc != null)
            {
                heroPos = hc.bounds.center;
                BoxScreen(hc.bounds.center, hc.bounds.size, new Color(0.15f, 1f, 1f));
                CrossScreen(hc.bounds.center, 0.10f, new Color(0.15f, 1f, 1f));
            }
        }

        var melee = MeleeCombat.Instance;
        bool hasHitbox = melee != null && melee.DebugActive;
        if (hasHitbox)
        {
            Color c = melee.DebugWindowOpen ? new Color(1f, 0.82f, 0.1f) : new Color(0.38f, 0.38f, 0.38f);
            BoxScreen(melee.DebugCenter, melee.DebugSize, c);
            CrossScreen(melee.DebugCenter, 0.10f, c);
        }

        foreach (var hm in _cachedEnemies)
        {
            if (hm == null || hm.isDead) continue;
            foreach (var col in hm.GetComponentsInChildren<Collider2D>())
                DrawTarget(col, hasHitbox ? melee.DebugCenter : Vector2.zero,
                           hasHitbox ? melee.DebugSize : Vector2.zero,
                           new Color(1f, 0.25f, 0.25f), heroPos);
        }
        foreach (var br in _cachedProps)
        {
            if (br == null || br.IsBroken) continue;
            foreach (var col in br.GetComponentsInChildren<Collider2D>())
                DrawTarget(col, hasHitbox ? melee.DebugCenter : Vector2.zero,
                           hasHitbox ? melee.DebugSize : Vector2.zero,
                           new Color(0.3f, 0.5f, 1f), heroPos);
        }

        // 【2026-12-03】附近场景碰撞盒（门/触发器/平台/透明墙）——
        // 排查"进不去新场景"：橙色=isTrigger（过渡门多为触发器），灰蓝=实体碰撞。
        var seen = new HashSet<Collider2D>();
        var hcSelf = hero != null ? hero.GetComponent<Collider2D>() : null;
        if (hcSelf != null) seen.Add(hcSelf);
        foreach (var hm in _cachedEnemies)
            if (hm != null) foreach (var c2 in hm.GetComponentsInChildren<Collider2D>()) seen.Add(c2);
        foreach (var br in _cachedProps)
            if (br != null) foreach (var c2 in br.GetComponentsInChildren<Collider2D>()) seen.Add(c2);

        foreach (var col in _cachedNearby)
        {
            if (col == null || seen.Contains(col)) continue;
            var b = col.bounds;
            // 跳过超大碰撞盒（整块地形 TilemapCollider，画出来只是一屏大框，无意义）
            float w = b.size.x, h = b.size.y;
            if (w > 22f || h > 16f) continue;
            Color c = col.isTrigger ? new Color(1f, 0.55f, 0.15f) : new Color(0.45f, 0.55f, 0.72f);
            BoxScreen(b.center, b.size, c);
        }
    }

    private void DrawTarget(Collider2D col, Vector2 boxCenter, Vector2 boxSize,
                            Color colColor, Vector2 heroPos)
    {
        if (col == null) return;
        var b = col.bounds;
        if (Mathf.Abs(b.center.x - heroPos.x) > 9f || Mathf.Abs(b.center.y - heroPos.y) > 7f) return;

        Vector2 c = b.center;
        Vector2 s = b.size;
        BoxScreen(c, s, colColor);
        CrossScreen(c, 0.08f, colColor);

        // 连线：角色中心 → 敌人盒中心
        if (heroPos != Vector2.zero)
            LineScreen(heroPos, c, new Color(0.7f, 0.7f, 0.7f), 1f);

        // 判定盒 ∩ 敌人盒 的真实重叠区域（绿色）
        if (boxSize.x <= 0f || boxSize.y <= 0f) return;
        float l = Mathf.Max(boxCenter.x - boxSize.x * 0.5f, b.min.x);
        float r = Mathf.Min(boxCenter.x + boxSize.x * 0.5f, b.max.x);
        float bot = Mathf.Max(boxCenter.y - boxSize.y * 0.5f, b.min.y);
        float top = Mathf.Min(boxCenter.y + boxSize.y * 0.5f, b.max.y);
        if (r <= l || top <= bot) return;
        var ovCenter = new Vector2((l + r) * 0.5f, (bot + top) * 0.5f);
        var ovSize = new Vector2(r - l, top - bot);
        BoxScreen(ovCenter, ovSize, new Color(0.2f, 1f, 0.25f));
        CrossScreen(ovCenter, 0.06f, new Color(0.2f, 1f, 0.25f));
    }

    // ---- 屏幕坐标绘制（GUI 层）----
    private Vector2 ToScreen(Vector2 world)
    {
        Vector3 s = _worldCam.WorldToScreenPoint(new Vector3(world.x, world.y, 0f));
        // GUI 的 y 从顶部算，Screen 的 y 从底部算
        return new Vector2(s.x, Screen.height - s.y);
    }

    private void BoxScreen(Vector2 center, Vector2 size, Color color)
    {
        // 【2026-12-03 判定框不可见根治】旧实现在这里先把四角 ToScreen 成屏幕坐标，
        // 再传给 LineScreen —— 而 LineScreen 内部【又】调用 ToScreen 一次 → 二次投影，
        // 方框被投到屏幕外，只剩 DrawTarget 里直接传世界坐标的灰线("丝线")可见。
        // 正解：BoxScreen 只算世界坐标角点，投影交给 LineScreen 统一做一次。
        Vector2 a = new Vector2(center.x - size.x * 0.5f, center.y - size.y * 0.5f);
        Vector2 b = new Vector2(center.x + size.x * 0.5f, center.y - size.y * 0.5f);
        Vector2 c = new Vector2(center.x + size.x * 0.5f, center.y + size.y * 0.5f);
        Vector2 d = new Vector2(center.x - size.x * 0.5f, center.y + size.y * 0.5f);
        LineScreen(a, b, color, 2f);
        LineScreen(b, c, color, 2f);
        LineScreen(c, d, color, 2f);
        LineScreen(d, a, color, 2f);
    }

    private void CrossScreen(Vector2 p, float k, Color color)
    {
        LineScreen(new Vector2(p.x - k, p.y), new Vector2(p.x + k, p.y), color, 2f);
        LineScreen(new Vector2(p.x, p.y - k), new Vector2(p.x, p.y + k), color, 2f);
    }

    private void LineScreen(Vector2 worldA, Vector2 worldB, Color color, float thickness)
    {
        Vector2 a = ToScreen(worldA);
        Vector2 b = ToScreen(worldB);
        Vector2 delta = b - a;
        float len = delta.magnitude;
        if (len < 0.01f) return;

        float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;
        var matrix = GUI.matrix;
        GUI.color = color;
        GUIUtility.RotateAroundPivot(angle, a);
        GUI.DrawTexture(new Rect(a.x, a.y - thickness * 0.5f, len, thickness), _lineTex);
        GUI.matrix = matrix;
        GUI.color = Color.white;
    }
}
