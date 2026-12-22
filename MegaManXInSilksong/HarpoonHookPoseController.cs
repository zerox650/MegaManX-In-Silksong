using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-21 用户定案】飞针挂圈（Harpoon Dash 挂住期间）复用 Zipline Attach 动作。
///
/// 原版 Zipline Attach 是攀杆（挂索）动作；用户要求把它复用到丝之歌的
/// "飞针挂在圈圈上"姿势：仅【挂住期间】(飞针已勾住环、人物被吊住)显示 Zipline 帧，
/// 抛出/飞行/松开都保持原样。
///
/// 原生判据：cState.isHarpoonDashing（HeroBouncer 亦用它判"挂圈被吊"状态）。
/// 只做视觉覆盖，不改物理/输入；与 SilkAscentController 同一套 override 链路
/// （HeroVisualController.SetZiplineOverride → 最终绘制处替换身体 sprite）。
/// </summary>
[DefaultExecutionOrder(10006)]
public sealed class HarpoonHookPoseController : MonoBehaviour
{
    public static HarpoonHookPoseController Instance { get; private set; }

    private ManualLogSource _log;
    private HeroController _hero;
    private System.Reflection.FieldInfo _isHarpoonDashingField;
    private bool _reflectTried;

    private Sprite[] _frames;
    private int _cachedCharacter = -1;
    private int _cachedArmor = -1;
    private float _frameFloat;
    private bool _wasActive;
    private bool _prevHooked;

    private const System.Reflection.BindingFlags RefFlags =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
        | System.Reflection.BindingFlags.Instance;

    private static readonly System.Reflection.BindingFlags BF =
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
        | System.Reflection.BindingFlags.Instance;

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _log?.LogInfo("[HARPOONpose] HarpoonHookPoseController initialized");
    }

    private void Update()
    {
        var visual = HeroVisualController.Instance;
        if (visual == null) return;

        bool takeover = MegaManXPlugin.ModEnabled && MegaManXPlugin.InGameplay()
                        && HeroVisualController.ActiveTakeover;
        var chSvc = HeroSwitchService.Instance;
        CharacterId character = chSvc != null ? chSvc.ActiveCharacter : CharacterId.X;
        bool isPlayable = character == CharacterId.X || character == CharacterId.Zero;
        bool enabled = TuningConfig.Values.harpoonZiplineEnabled > 0;

        if (!takeover || !isPlayable || !enabled)
        {
            if (_wasActive) { visual.SetZiplineOverride(null, false); _wasActive = false; _prevHooked = false; }
            return;
        }

        if (_hero == null) _hero = HeroController.instance;
        if (_hero == null) return;

        bool hooked = ReadHooked();
        if (hooked != _prevHooked)
        {
            // 【2026-12-22】朝向诊断：确认飞针方向(读宿主 localScale.x)与人偶朝向(cState)已对齐。
            var cs = _hero.cState;
            bool faceR = cs != null && cs.facingRight;
            float hostSx = _hero.transform.localScale.x;
            _log?.LogInfo($"[HARPOONpose] hooked={hooked} char={character} armor={TuningConfig.Values.xArmorVisual} " +
                          $"faceR={faceR} hostSx={hostSx:0.0} (want {(faceR ? -1f : 1f):0.0})");
            _prevHooked = hooked;
        }

        if (!hooked)
        {
            if (_wasActive) { visual.SetZiplineOverride(null, false); _wasActive = false; _frameFloat = 0f; }
            return;
        }

        EnsureFrames(character, TuningConfig.Values.xArmorVisual);
        if (_frames == null || _frames.Length == 0)
        {
            if (_wasActive) { visual.SetZiplineOverride(null, false); _wasActive = false; }
            return;
        }

        // 挂住期间循环播放 Zipline 帧；帧速可调。
        float fps = Mathf.Max(1f, TuningConfig.Values.harpoonZiplineFps);
        _frameFloat += Time.unscaledDeltaTime * fps;
        int idx = Mathf.FloorToInt(_frameFloat) % _frames.Length;
        if (!_wasActive) { _frameFloat = 0f; idx = 0; }

        visual.SetZiplineOverride(_frames[idx], true);
        _wasActive = true;
    }

    private bool ReadHooked()
    {
        try
        {
            var cs = _hero.cState;
            if (cs == null) return false;
            if (!_reflectTried)
            {
                _reflectTried = true;
                _isHarpoonDashingField = cs.GetType().GetField("isHarpoonDashing", RefFlags);
                _log?.LogInfo($"[HARPOONpose] reflect isHarpoonDashing={_isHarpoonDashingField != null}");
            }
            return _isHarpoonDashingField != null && (bool)_isHarpoonDashingField.GetValue(cs);
        }
        catch { return false; }
    }

    private void EnsureFrames(CharacterId character, int armor)
    {
        int ch = (int)character;
        if (_frames != null && _frames.Length > 0 && ch == _cachedCharacter && armor == _cachedArmor) return;
        _cachedCharacter = ch;
        _cachedArmor = armor;
        _frameFloat = 0f;
        _frames = BakedSpriteSheet.GetZiplineFrames(character, armor);
        _log?.LogInfo($"[HARPOONpose] frames char={character} armor={armor} count={(_frames != null ? _frames.Length : 0)}");
    }

    private void OnDisable()
    {
        HeroVisualController.Instance?.SetZiplineOverride(null, false);
        _wasActive = false;
        _prevHooked = false;
    }
}
