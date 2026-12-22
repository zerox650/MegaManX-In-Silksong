using System;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-05】最终潜跃（Last Dive）实机信息采集器 v2（扩大捕获）。
///
/// v1 只过滤 controller 名含 hornet_last_dive 或 GO 名含 Dive Animator，
/// 且只在 abyss_05/Last_Dive 采样，结果只抓到浅潜 Dive 段（约 2.2s），
/// 真正的最终潜跃没被覆盖。v2：
///   1) 每次场景切换都记录（全局，不再漏掉真正播放潜跃的场景）；
///   2) 采样所有 Animator / 相关 SpriteRenderer，不过滤控制器名；
///   3) 写入独立追加文件 BepInEx/finaldive_diag.log，避免主 LogOutput.log 被重启覆盖。
/// 仍然只读，不修改任何游戏对象。
/// </summary>
public sealed class FinalDiveDiag : MonoBehaviour
{
    private float _next;
    private string _lastScene = "";

    private static string LogPath
    {
        get
        {
            // Application.dataPath = <game>/Hollow Knight Silksong_Data
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "BepInEx", "finaldive_diag.log"));
        }
    }

    private static void Write(string line, bool console = true)
    {
        string full = $"[{DateTime.Now:HH:mm:ss.fff}] u={Time.unscaledTime:0.00} {line}";
        try
        {
            File.AppendAllText(LogPath, full + Environment.NewLine);
        }
        catch
        {
            // 日志写失败不影响游戏
        }
        if (console)
            MegaManXPlugin.Log?.LogInfo("[FINALDIVEdiag] " + line);
    }

    private void Update()
    {
        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + 0.05f; // 20Hz，提高时间分辨率

        string scene = SceneManager.GetActiveScene().name;
        if (!string.Equals(scene, _lastScene, StringComparison.Ordinal))
        {
            _lastScene = scene;
            Write($"scene={scene}");
        }

        bool relevant = scene.IndexOf("dive", StringComparison.OrdinalIgnoreCase) >= 0
                        || scene.IndexOf("abyss", StringComparison.OrdinalIgnoreCase) >= 0
                        || scene.IndexOf("lace", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!relevant) return;

        try
        {
            // 所有 Animator：记录真实 clip 名 / shortNameHash / normalizedTime，不再按控制器名过滤
            var animators = FindObjectsOfType<Animator>(false);
            foreach (var a in animators)
            {
                if (a == null || !a.isActiveAndEnabled) continue;
                string ctrl = a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "-";
                string state = "-";
                float norm = -1f;
                int hash = 0;
                if (a.layerCount > 0)
                {
                    var info = a.GetCurrentAnimatorStateInfo(0);
                    norm = info.normalizedTime;
                    hash = info.shortNameHash;
                    var clips = a.GetCurrentAnimatorClipInfo(0);
                    if (clips.Length > 0)
                    {
                        state = clips[0].clip != null ? clips[0].clip.name : "-";
                        for (int i = 1; i < clips.Length; i++)
                            if (clips[i].clip != null) state += "|" + clips[i].clip.name;
                    }
                }
                Write($"anim go={(a.gameObject != null ? a.gameObject.name : "?")} ctrl={ctrl} " +
                      $"state={state} hash={hash} t={norm:0.000} speed={a.speed:0.00} layers={a.layerCount}",
                      console: false);
            }

            // 所有可能与潜跃有关的 SpriteRenderer
            var sprites = FindObjectsOfType<SpriteRenderer>(false);
            foreach (var s in sprites)
            {
                if (s == null) continue;
                string n = s.gameObject != null ? s.gameObject.name : "";
                if (n.IndexOf("hornet", StringComparison.OrdinalIgnoreCase) < 0
                    && n.IndexOf("dive", StringComparison.OrdinalIgnoreCase) < 0
                    && n.IndexOf("lace", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                Write($"sprite go={n} enabled={s.enabled} sort={s.sortingOrder} layer={s.sortingLayerName} " +
                      $"spr={(s.sprite != null ? s.sprite.name : "-")}", console: false);
            }
        }
        catch (Exception e)
        {
            Write($"error: {e.Message}");
        }
    }
}
