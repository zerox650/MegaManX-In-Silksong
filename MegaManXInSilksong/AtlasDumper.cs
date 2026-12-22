using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 运行时图集导出工具（开发期）。
/// 把游戏里 Hornet 的 tk2d sprite collection atlas 存成 PNG，
/// 用于获取精确的帧布局，作为 X/Zero 图集对齐的模板。
///
/// 用法：游戏内按 F9（可在配置改），导出到 BepInEx/atlas_dump/。
/// </summary>
public static class AtlasDumper
{
    private static ManualLogSource _log;

    public static void Initialize(ManualLogSource log) => _log = log;

    /// <summary>
    /// 导出场景中所有 tk2dSpriteCollectionData 的纹理。
    /// 用反射避免编译期强类型依赖，兼容不同 tk2d 版本。
    /// </summary>
    public static int DumpAll()
    {
        var outDir = Path.Combine(Paths.BepInExRootPath, "atlas_dump");
        Directory.CreateDirectory(outDir);

        int count = 0;
        // 遍历所有已加载对象，找 tk2dSpriteCollectionData
        var allObjects = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
        foreach (var mb in allObjects)
        {
            if (mb == null) continue;
            var type = mb.GetType();
            if (type.Name != "tk2dSpriteCollectionData") continue;

            // 取 texture 字段/属性
            var texture = GetMemberValue<Texture2D>(mb, "textures") ?? GetMemberValue<Texture2D>(mb, "texture");
            if (texture == null) continue;

            var safeName = Sanitize(mb.name);
            var path = Path.Combine(outDir, safeName + ".png");
            File.WriteAllBytes(path, texture.EncodeToPNG());
            count++;
            _log?.LogInfo($"Dumped atlas: {mb.name} -> {path} ({texture.width}x{texture.height})");
        }

        _log?.LogInfo($"Atlas dump complete: {count} textures -> {outDir}");
        return count;
    }

    private static T GetMemberValue<T>(object obj, string name) where T : class
    {
        var type = obj.GetType();
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (field != null)
        {
            var val = field.GetValue(obj);
            if (val is T[] arr && arr.Length > 0) return arr[0] as T;
            return val as T;
        }
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop != null)
        {
            var val = prop.GetValue(obj);
            if (val is T[] arr2 && arr2.Length > 0) return arr2[0] as T;
            return val as T;
        }
        return null;
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Replace(" ", "_").Replace("(", "").Replace(")", "");
    }
}
