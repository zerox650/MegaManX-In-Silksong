using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【v180 只读诊断】定位「人物移动时（含大黄蜂）画面定时抽动」。
///
/// 不修改任何游戏状态、不写文件，只记录帧级异常事件：
///   1) 帧时间尖峰（unscaledDeltaTime 超阈值且明显高于近期均值）
///   2) 角色位置反向跳变 / 异常大跳变
///   3) 主相机位置反向跳变 / 异常大跳变
/// 每 10 秒打一条低频摘要（帧数 / 尖峰数 / 跳变数），方便与用户主观感受对齐时间点。
/// 热路径仅几个 float/Vector3 运算；相机与场景名每 1 秒刷新一次缓存。
/// </summary>
public static class JitterDiag
{
    private static ManualLogSource _log;
    private static float _lastT;
    private static float _avgDt = 1f / 60f;
    private static float _lastPrint = -100f;
    private static float _lastSummary;
    private static float _camScanAt;

    private static Vector3 _lastHero, _heroDelta1, _lastCam, _camDelta1;
    private static bool _hasHero, _hasCam;
    private static Camera _cam;
    private static string _scene = "";

    private static int _frames, _spikes, _heroJumps, _camJumps;

    public static void Install(ManualLogSource log)
    {
        _log = log;
        _lastT = Time.unscaledTime;
        _lastSummary = _lastT;
    }

    public static void Tick()
    {
        float now = Time.unscaledTime;
        float dt = now - _lastT;
        _lastT = now;
        if (dt <= 0f || dt > 0.5f)
        {
            _hasHero = false;
            _hasCam = false;
            return;
        }

        _frames++;
        _avgDt = _avgDt * 0.94f + dt * 0.06f;

        if (now >= _camScanAt)
        {
            _camScanAt = now + 1f;
            _scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            _cam = PickWorldCamera();
            if (_cam == null) _hasCam = false;
        }
        if (string.IsNullOrEmpty(_scene)) return;
        // 跳过标题/加载等菜单场景，避免无关噪声
        if (MegaManXPlugin.InMenuOrInit()) return;

        var hero = HeroController.instance;
        Vector3 hp = hero != null ? hero.transform.position : Vector3.zero;
        bool heroJump = false;
        if (hero != null)
        {
            if (_hasHero)
            {
                Vector3 d = hp - _lastHero;
                float mag = d.magnitude;
                // 与上一帧位移方向相反且幅度超阈值 = 画面/人物回跳
                bool reverse = mag > 0.04f && Vector3.Dot(d, _heroDelta1) < -0.002f;
                bool big = mag > 0.60f;
                if (reverse || big)
                {
                    heroJump = true;
                    _heroJumps++;
                }
                _heroDelta1 = d;
            }
            _lastHero = hp;
            _hasHero = true;
        }
        else
        {
            _hasHero = false;
        }

        bool camJump = false;
        if (_cam != null)
        {
            Vector3 cp = _cam.transform.position;
            if (_hasCam)
            {
                Vector3 d = cp - _lastCam;
                float mag = d.magnitude;
                bool reverse = mag > 0.04f && Vector3.Dot(d, _camDelta1) < -0.002f;
                bool big = mag > 0.60f;
                if (reverse || big)
                {
                    camJump = true;
                    _camJumps++;
                }
                _camDelta1 = d;
            }
            _lastCam = cp;
            _hasCam = true;
        }
        else
        {
            _hasCam = false;
        }

        bool spike = dt > 0.028f && dt > _avgDt * 1.6f;
        if (spike) _spikes++;

        if ((spike || heroJump || camJump) && now - _lastPrint >= 0.20f && _log != null)
        {
            _lastPrint = now;
            var rb = hero != null ? hero.GetComponent<Rigidbody2D>() : null;
            Vector2 vel = rb != null ? rb.linearVelocity : Vector2.zero;
            string flags = (spike ? "SPIKE " : "") + (heroJump ? "HEROJUMP " : "") + (camJump ? "CAMJUMP " : "");
            _log.LogInfo($"[JITTERdiag] {flags}scene={_scene} f={Time.frameCount} " +
                         $"dt={dt * 1000f:0.0}ms avg={_avgDt * 1000f:0.0}ms tScale={Time.timeScale:0.000} " +
                         $"takeover={HeroVisualController.ActiveTakeover} " +
                         $"hero=({hp.x:0.000},{hp.y:0.000}) vel=({vel.x:0.00},{vel.y:0.00}) " +
                         $"cam={(_cam != null ? $"({_lastCam.x:0.000},{_lastCam.y:0.000})" : "<null>")}");
        }

        if (now - _lastSummary >= 10f && _log != null)
        {
            _lastSummary = now;
            _log.LogInfo($"[JITTERdiag] summary scene={_scene} frames={_frames} " +
                         $"avgDt={_avgDt * 1000f:0.0}ms spikes={_spikes} " +
                         $"heroJumps={_heroJumps} camJumps={_camJumps}");
            _frames = 0;
            _spikes = 0;
            _heroJumps = 0;
            _camJumps = 0;
        }
    }

    private static Camera PickWorldCamera()
    {
        var hero = HeroController.instance;
        if (hero == null) return null;
        Vector3 hp = hero.transform.position;
        Camera best = null;
        float bestDist = float.MaxValue;
        var cams = Camera.allCameras;
        for (int i = 0; i < cams.Length; i++)
        {
            var c = cams[i];
            if (c == null || c.name.IndexOf("UI", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
            float d = (c.transform.position - hp).magnitude;
            if (d < bestDist)
            {
                bestDist = d;
                best = c;
            }
        }
        return best;
    }
}
