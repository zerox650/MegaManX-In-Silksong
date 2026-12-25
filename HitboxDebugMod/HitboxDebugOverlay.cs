using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace HitboxDebugMod;

/// <summary>运行时碰撞箱可视化 Overlay（独立于主 mod，全部用 OnGUI 画，最上层）。</summary>
public sealed class HitboxDebugOverlay : MonoBehaviour
{
    private ManualLogSource _log;
    private Texture2D _lineTex;
    private bool _enabled;
    private float _nextScan;
    private HealthManager[] _cachedEnemies = new HealthManager[0];
    private Breakable[] _cachedProps = new Breakable[0];
    private Collider2D[] _cachedNearby = new Collider2D[0];
    private Camera _worldCam;

    private Action _onToggle;
    private Func<bool> _drawMelee, _drawEnemies, _drawProps, _drawNearby;

    // ---- 跨程序集反射读主 mod 的 MeleeCombat.Instance / BusterProjectiles.Instance ----
    private static readonly Type MeleeType = FindMeleeType();
    private static object MeleeInstance => GetStaticProp(MeleeType, "Instance");
    private static readonly Type BusterType = FindBusterType();
    private static object BusterInstance => GetStaticProp(BusterType, "Instance");
    private static IReadOnlyList<Vector4> GetBigWaveBoxes()
    {
        var raw = GetProp(BusterInstance, "DebugBigWaveBoxes") as IEnumerable<Vector4>;
        return raw is IReadOnlyList<Vector4> list ? list : raw?.ToList();
    }

    private static Type FindBusterType()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("MegaManXInSilksong.BusterProjectiles", false);
            if (t != null) return t;
        }
        return null;
    }

    // 【v78】受击盒 HeroBox.box —— 敌人攻击/抓取判定真正用的盒。
    // 青色物理盒 GetComponent<BoxCollider2D>() 只是物理碰撞，本 overlay 从没画过受击盒，
    // 用户"看不到"的就是它。反射拿 HeroController.heroBox.box（自定义 HeroBox 组件私有字段）。
    private static FieldInfo _heroBoxField;
    private static FieldInfo _heroBoxColliderField;
    private static bool _hurtResolveTried;
    private static bool _hurtTypeLogged;
    private static bool _hurtBoundsLogged;

    // 【v79】返回 Collider2D（不再强转 BoxCollider2D）：跨程序集下 box 字段的实际
    // 类型未必是 BoxCollider2D，as BoxCollider2D 会静默失败返回 null → 洋红框画不出。
    // bounds 只需 Collider2D 即可读取，放宽类型 + 一次性实测日志定位真因。
    private static Collider2D GetHurtbox()
    {
        var hero = HeroController.instance;
        if (hero == null) return null;
        if (!_hurtResolveTried)
        {
            _hurtResolveTried = true;
            var bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _heroBoxField = typeof(HeroController).GetField("heroBox", bf);
            if (_heroBoxField != null)
            {
                var obj = _heroBoxField.GetValue(hero);
                if (obj != null)
                    _heroBoxColliderField = obj.GetType().GetField("box", bf);
            }
            bool ok = _heroBoxField != null && _heroBoxColliderField != null;
            HitboxDebugPlugin.Log?.LogInfo($"[HITdiag] HURTBOX resolve={ok} " +
                $"(heroField={_heroBoxField != null} boxField={_heroBoxColliderField != null})");
        }
        if (_heroBoxField == null || _heroBoxColliderField == null) return null;
        var inst = _heroBoxField.GetValue(hero);
        var raw = inst != null ? _heroBoxColliderField.GetValue(inst) : null;
        var col = raw as Collider2D;
        if (raw != null && col == null && !_hurtTypeLogged)
        {
            _hurtTypeLogged = true;
            HitboxDebugPlugin.Log?.LogWarning($"[HITdiag] box field type={raw.GetType().FullName} NOT a Collider2D");
        }
        if (col != null && !_hurtBoundsLogged)
        {
            _hurtBoundsLogged = true;
            HitboxDebugPlugin.Log?.LogInfo($"[HITdiag] hurtbox type={col.GetType().Name} enabled={col.enabled} " +
                $"bounds c=({col.bounds.center.x:0.00},{col.bounds.center.y:0.00}) " +
                $"size=({col.bounds.size.x:0.00},{col.bounds.size.y:0.00})");
        }
        return col;
    }

    private static Type FindMeleeType()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("MegaManXInSilksong.MeleeCombat", false);
            if (t != null) return t;
        }
        return null;
    }

    private static object GetStaticProp(Type t, string name)
    {
        if (t == null) return null;
        try { return t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null); }
        catch { return null; }
    }

    private static object GetProp(object obj, string name)
    {
        if (obj == null) return null;
        try { return obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj); }
        catch { return null; }
    }

    public void Initialize(ManualLogSource log, Action onToggle,
                           Func<bool> drawMelee, Func<bool> drawEnemies,
                           Func<bool> drawProps, Func<bool> drawNearby)
    {
        _log = log;
        _onToggle = onToggle;
        _drawMelee = drawMelee;
        _drawEnemies = drawEnemies;
        _drawProps = drawProps;
        _drawNearby = drawNearby;
        _lineTex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        _lineTex.SetPixel(0, 0, Color.white);
        _lineTex.Apply();
        _log?.LogInfo($"[HITdiag] overlay ready. melee={(MeleeType != null ? "reflected" : "main mod not loaded")}");
    }

    public void Toggle() => SetEnabled(!_enabled, "toggle key");

    public void SetEnabled(bool on, string reason)
    {
        _enabled = on;
        if (on) _nextScan = 0f;
        _log?.LogInfo($"[HITdiag] hitbox overlay {(on ? "ON" : "OFF")} ({reason})");
    }

    private void Update()
    {
        if (!_enabled || Time.unscaledTime < _nextScan) return;
        _nextScan = Time.unscaledTime + 0.4f;
        _cachedEnemies = FindObjectsOfType<HealthManager>();
        _cachedProps = FindObjectsOfType<Breakable>();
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
        _worldCam = PickWorldCamera();
        if (_worldCam == null)
            _log?.LogWarning("[HITdiag] no world camera found");
    }

    private Camera PickWorldCamera()
    {
        var hero = HeroController.instance;
        var hc = hero != null ? hero.GetComponent<BoxCollider2D>() : null;
        if (hc == null) return Camera.main;
        Vector3 pw = hc.bounds.center;
        if (Camera.main != null && ProjectionOnScreen(Camera.main, pw)) return Camera.main;
        Camera best = null;
        float bestScore = float.MaxValue;
        foreach (var c in Camera.allCameras)
        {
            if (c == null || c.name == null) continue;
            if (c.name.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (!c.orthographic) continue;
            Vector3 s = c.WorldToScreenPoint(pw);
            float nx = (s.x / Mathf.Max(1f, Screen.width)) - 0.5f;
            float ny = (s.y / Mathf.Max(1f, Screen.height)) - 0.5f;
            float score = new Vector2(nx, ny).magnitude;
            if (s.z < 0f) score += 10f;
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
        if (!_enabled)
        {
            GUI.color = Color.white;
            GUILayout.BeginArea(new Rect(10f, Screen.height - 44f, 320f, 36f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("开启判定框 [8]", GUILayout.Width(140f))) SetEnabled(true, "GUI button");
            GUILayout.Label("键盘数字 8 也可开/关");
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            return;
        }

        if (Event.current.type == EventType.Repaint && _worldCam != null)
            DrawWireWorld();

        GUI.color = Color.white;
        GUILayout.BeginArea(new Rect(10f, Screen.height - 310f, 780f, 300f));
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("关闭判定框 [8] (点这里)", GUILayout.Width(190f))) SetEnabled(false, "GUI button");
        GUILayout.Label("键盘数字 8（主键盘/小键盘）开/关");
        GUILayout.EndHorizontal();
        GUILayout.Label("[HITBOX DEBUG·独立 Mod] 黄=判定盒 灰=窗关 绿=重叠 红=敌人盒 青=物理盒 洋红=受击盒(HeroBox) 橙=触发器 灰蓝=场景");

        // 反射读主 mod 判定盒快照
        object melee = MeleeInstance;
        bool meleeActive = false;
        if (_drawMelee?.Invoke() == true && melee != null)
        {
            meleeActive = GetProp(melee, "DebugActive") is bool b && b;
            bool windowOpen = GetProp(melee, "DebugWindowOpen") is bool w && w;
            string clip = GetProp(melee, "ActiveClipName") as string;
            float t = GetProp(melee, "ActiveClipTime") is float f ? f : 0f;
            Vector2 center = GetProp(melee, "DebugCenter") is Vector2 c ? c : Vector2.zero;
            Vector2 size = GetProp(melee, "DebugSize") is Vector2 s ? s : Vector2.zero;
            GUILayout.Label($"clip={clip ?? "-"} t={t:0.000} window={(windowOpen ? "OPEN" : "closed")}");
            GUILayout.Label($"判定盒 center=({center.x:0.00},{center.y:0.00}) size=({size.x:0.00},{size.y:0.00})");
            var bigWaves = GetBigWaveBoxes();
            if (bigWaves != null && bigWaves.Count > 0)
            {
                var b4 = bigWaves[0];
                GUILayout.Label($"大剑气判定盒 x{bigWaves.Count} c=({b4.x:0.00},{b4.y:0.00}) size=({b4.z:0.00},{b4.w:0.00}) [紫框]");
            }
        }
        else if (_drawMelee?.Invoke() == true && melee == null)
        {
            GUILayout.Label("melee: 主 mod 未加载 (只显示场景/敌人碰撞盒)");
        }

        GUILayout.Label($"敌人={_cachedEnemies.Length} 可破坏物={_cachedProps.Length}");
        var hero = HeroController.instance;
        var hc = hero != null ? hero.GetComponent<BoxCollider2D>() : null;
        // 【v78】受击盒 vs 物理盒数值对照 —— 敌人攻击/抓取判定只看受击盒（洋红）。
        var hurt = GetHurtbox();
        if (hurt != null)
        {
            var hb = hurt.bounds;
            GUILayout.Label($"洋红受击盒 c=({hb.center.x:0.00},{hb.center.y:0.00}) " +
                            $"size=({hb.size.x:0.00},{hb.size.y:0.00}) top={hb.max.y:0.00} bot={hb.min.y:0.00}");
        }
        else GUILayout.Label("洋红受击盒: NULL (反射未取到 HeroBox.box)");
        if (hc != null)
        {
            var pb = hc.bounds;
            GUILayout.Label($"青色物理盒 c=({pb.center.x:0.00},{pb.center.y:0.00}) " +
                            $"size=({pb.size.x:0.00},{pb.size.y:0.00}) top={pb.max.y:0.00} bot={pb.min.y:0.00}");
        }
        if (_worldCam != null && hc != null)
        {
            Vector2 heroScr = ToScreen(hc.bounds.center);
            GUILayout.Label($"cam={_worldCam.name} 玩家盒中心→屏幕=({heroScr.x:0},{heroScr.y:0}) 屏幕=({Screen.width},{Screen.height})");
        }
        GUILayout.EndArea();
    }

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

            // 【v78】受击盒 HeroBox.box —— 敌人攻击/抓取判定真正用的盒。
            // 洋红实线 + 大十字，与青色物理盒区分；两盒不重合一眼可见（下蹲缩小只缩受击盒时尤其明显）。
            var hurt = GetHurtbox();
            if (hurt != null)
            {
                Color hurtColor = new Color(1f, 0.15f, 0.85f);
                BoxScreen(hurt.bounds.center, hurt.bounds.size, hurtColor);
                CrossScreen(hurt.bounds.center, 0.16f, hurtColor);
            }
        }

        // 反射取主 mod 判定盒
        Vector2 boxCenter = Vector2.zero, boxSize = Vector2.zero;
        bool hasHitbox = false, windowOpen = false;
        object melee = MeleeInstance;
        if (_drawMelee?.Invoke() == true && melee != null)
        {
            hasHitbox = GetProp(melee, "DebugActive") is bool a && a;
            windowOpen = GetProp(melee, "DebugWindowOpen") is bool w && w;
            if (hasHitbox)
            {
                boxCenter = GetProp(melee, "DebugCenter") is Vector2 bc ? bc : Vector2.zero;
                boxSize = GetProp(melee, "DebugSize") is Vector2 bs ? bs : Vector2.zero;
                Color boxColor = windowOpen ? new Color(1f, 0.82f, 0.1f) : new Color(0.38f, 0.38f, 0.38f);
                BoxScreen(boxCenter, boxSize, boxColor);
                CrossScreen(boxCenter, 0.10f, boxColor);
            }
        }

        if (_drawEnemies?.Invoke() != false)
            foreach (var hm in _cachedEnemies)
            {
                if (hm == null || hm.isDead) continue;
                foreach (var col in hm.GetComponentsInChildren<Collider2D>())
                    DrawTarget(col, hasHitbox ? boxCenter : Vector2.zero, hasHitbox ? boxSize : Vector2.zero,
                               new Color(1f, 0.25f, 0.25f), heroPos);
            }
        if (_drawProps?.Invoke() != false)
            foreach (var br in _cachedProps)
            {
                if (br == null || br.IsBroken) continue;
                foreach (var col in br.GetComponentsInChildren<Collider2D>())
                    DrawTarget(col, hasHitbox ? boxCenter : Vector2.zero, hasHitbox ? boxSize : Vector2.zero,
                               new Color(0.3f, 0.5f, 1f), heroPos);
            }

        // 【v160】大剑气虚拟判定盒（亮紫色）：投射物不是 Collider2D，按 8 后由反射快照绘制
        if (_drawMelee?.Invoke() != false)
        {
            var boxes = GetBigWaveBoxes();
            if (boxes != null)
                foreach (var b4 in boxes)
                {
                    var center = new Vector2(b4.x, b4.y);
                    var size = new Vector2(b4.z, b4.w);
                    Color c = new Color(0.86f, 0.25f, 1f);
                    BoxScreen(center, size, c);
                    CrossScreen(center, 0.25f, c);
                }
        }

        if (_drawNearby?.Invoke() != false)
        {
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
                if (b.size.x > 22f || b.size.y > 16f) continue;
                Color c = col.isTrigger ? new Color(1f, 0.55f, 0.15f) : new Color(0.45f, 0.55f, 0.72f);
                BoxScreen(b.center, b.size, c);
            }
        }
    }

    private void DrawTarget(Collider2D col, Vector2 boxCenter, Vector2 boxSize,
                            Color colColor, Vector2 heroPos)
    {
        if (col == null) return;
        var b = col.bounds;
        if (Mathf.Abs(b.center.x - heroPos.x) > 9f || Mathf.Abs(b.center.y - heroPos.y) > 7f) return;
        Vector2 c = b.center, s = b.size;
        BoxScreen(c, s, colColor);
        CrossScreen(c, 0.08f, colColor);
        if (heroPos != Vector2.zero)
            LineScreen(heroPos, c, new Color(0.7f, 0.7f, 0.7f), 1f);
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

    private Vector2 ToScreen(Vector2 world)
    {
        Vector3 s = _worldCam.WorldToScreenPoint(new Vector3(world.x, world.y, 0f));
        return new Vector2(s.x, Screen.height - s.y);
    }

    private void BoxScreen(Vector2 center, Vector2 size, Color color)
    {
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
