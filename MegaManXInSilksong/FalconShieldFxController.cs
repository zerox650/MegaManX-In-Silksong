using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// X5 猎鹰甲飞行的环绕能量护盾（用户自制 5 帧素材，2026-12-06 定稿）。
///
/// 【渲染定案】护盾本来就是挡在身体前面的，不做尾焰那种"烘焙进人物帧"的合成：
/// 独立 SpriteRenderer，sortingOrder = 人物 + 1，盖住身体（身前层）。
/// 因为Unlike尾焰需要被身体遮挡，护盾在身前，所以直接独立渲染没有分层遮挡问题。
///
/// 素材：用户自制 5 帧月牙能量带 = shield_base.png（干净素材，不含烘焙偏移）。
/// 三方向共用这张 strip；逐帧偏移（OffFlat/OffUp/OffDown，来自工作台 tune (1).json）
/// 在运行时按工作台同一公式加到位置，且先平移后旋转 → 偏移向量不随倾角旋转。
/// 这是 2026-12-06 所见即所得定案：工作台所见 == 游戏所得，不再有补偿误差。
/// 倾角（rotFlat/rotUp/rotDown）是运行时参数，套到 renderer.rotation.z；缩放 falconShieldScale=1.35。
///
/// 技术要点：
///   · Sprite PPU=100（BakedSpriteSheet.PixelsPerUnit），绝不写 1f。
///   · 朝向镜像用 localScale.x = dir（与工作台 scale(flyH,1) 一致）。
///   · 飞行方向由 CombatInput.VerticalInput 判定：>0.35=上飞 / &lt;-0.35=下飞 / 其余平飞。
///   · 只由 FalconFlightController 驱动显隐，不自己读状态机。
/// </summary>
[DefaultExecutionOrder(10002)]
public sealed class FalconShieldFxController : MonoBehaviour
{
    private const int FrameCount = 5;
    // 工作台 PREVIEW_K=0.22：400 格素材 @PPU100 = 4 世界单位，×0.22×scale 才是目标尺寸
    private const float PreviewK = 0.22f;

    // 工作台 falcon_shield_tune (1).json 的三方向逐帧偏移（400 格画布像素，y 向下）。
    // 所见即所得定案：strip 不烘焙偏移，运行时按工作台公式加到位置（见 LateUpdate）。
    // 数值与 _diag/bake_falcon_shield_dirs.py 的烘焙源完全一致，改这里需同步工作台导出的 off。
    private static readonly Vector2[] OffFlat =
    {
        new Vector2(67f, 7f), new Vector2(5f, 0f), new Vector2(-26f, 7f),
        new Vector2(-65f, 0f), new Vector2(-96f, 2f),
    };
    private static readonly Vector2[] OffUp =
    {
        new Vector2(40f, -49f), new Vector2(-22f, -18f), new Vector2(-47f, -5f),
        new Vector2(-82f, 17f), new Vector2(-105f, 36f),
    };
    private static readonly Vector2[] OffDown =
    {
        new Vector2(73f, 46f), new Vector2(22f, 26f), new Vector2(1f, 9f),
        new Vector2(-42f, -7f), new Vector2(-69f, -18f),
    };

    private ManualLogSource _log;
    private Sprite[][] _framesByDir; // [0]=flat [1]=up [2]=down
    private GameObject _frontObj;
    private SpriteRenderer _frontRenderer;
    private float _clock;
    private bool _shown;
    private int _lastDir = 1;

    public static FalconShieldFxController Instance { get; private set; }

    public void Initialize(ManualLogSource log)
    {
        _log = log;
        Instance = this;
        _framesByDir = new[]
        {
            BakedSpriteSheet.GetFalconShieldFrames(0),
            BakedSpriteSheet.GetFalconShieldFrames(1),
            BakedSpriteSheet.GetFalconShieldFrames(-1),
        };
        _log?.LogInfo($"[FALCONshield] initialized flat={_framesByDir[0].Length} up={_framesByDir[1].Length} down={_framesByDir[2].Length}");
    }

    /// <summary>由 FalconFlightController 在 Trigger/Cancel 时调用。</summary>
    public void SetVisible(bool on)
    {
        if (!on && TuningConfig.Values.falconShieldEnabled == 0) on = false;
        if (_shown == on) return;
        _shown = on;
        if (on) _clock = 0f;
        if (_frontObj != null) _frontObj.SetActive(on);
        _log?.LogInfo($"[FALCONshield] visible={on}");
    }

    private void EnsureObjects()
    {
        if (_frontObj != null)
        {
            // 【2026-12-06 修首次飞行不出盾】对象已存在但可能被建后 SetActive(false)，
            // 这里按 _shown 状态强制同步（SetVisible 早于对象创建时 _shown 已经是 true）。
            if (_frontObj.activeSelf != _shown) _frontObj.SetActive(_shown);
            return;
        }
        _frontObj = new GameObject("MegaManX Falcon Shield (user art)");
        _frontObj.transform.SetParent(transform, false);
        _frontRenderer = _frontObj.AddComponent<SpriteRenderer>();
        // 首次触发时 _shown 已经是 true，必须按 _shown 激活，不能无条件 false。
        _frontObj.SetActive(_shown);
        _log?.LogInfo($"[FALCONshield] object created, shown={_shown}");
    }

    private void LateUpdate()
    {
        if (!_shown) return;
        if (TuningConfig.Values.falconShieldEnabled == 0) { SetVisible(false); return; }
        EnsureObjects();
        var hv = HeroVisualController.Instance;
        var hero = HeroController.instance;
        if (hv == null || hero == null) { SetVisible(false); return; }
        if (_framesByDir == null || _framesByDir[0].Length == 0) { SetVisible(false); return; }

        _clock += Time.unscaledTime > 0f ? Time.deltaTime : 0f;
        float fps = Mathf.Max(1f, TuningConfig.Values.falconShieldFps);
        int idx = Mathf.FloorToInt(_clock * fps) % FrameCount;

        // 【2026-12-07 朝向反根治】护盾朝向必须与人物渲染朝向同源：cState.facingRight。
        // 旧代码读 CombatInput.HorizontalInput 缓存：冲刺时 MegaDash 直接锁 cState.facingRight
        // 并不更新该缓存 → 冲刺回正后切回猎鹰甲，护盾=旧输入方向、人物=冲刺朝向 → 相反。
        // 冲刺/切人/攀墙等任何改朝向的路径都写 cState，护盾跟着它就不会脱节。
        var heroCs = hero.cState;
        if (heroCs != null)
            _lastDir = heroCs.facingRight ? 1 : -1;
        float dir = _lastDir;

        // 飞行方向：上/下/平 → 选 strip + 倾角（此变量飞行上/下判定仍需要，朝向修复时勿删）
        var input = CombatInput.Instance;
        float v = input != null ? input.VerticalInput : 0f;
        int dirSlot = v > 0.35f ? 1 : v < -0.35f ? 2 : 0;
        // 【2026-12-07 用户实测】上飞素材/参数能对准下飞、下飞素材/参数能对准上飞，
        // 即游戏里上/下整组反了。这里把取素材用的 slot 对调，平飞不动。
        // 旋钮 falconShieldSwapUpDown=1 默认对调；设 0 可回退到旧映射。
        int fxSlot = dirSlot;
        if (TuningConfig.Values.falconShieldSwapUpDown != 0)
        {
            if (dirSlot == 1) fxSlot = 2;
            else if (dirSlot == 2) fxSlot = 1;
        }
        float tilt = fxSlot == 1 ? TuningConfig.Values.falconShieldRotUp
                   : fxSlot == 2 ? TuningConfig.Values.falconShieldRotDown
                   : TuningConfig.Values.falconShieldRotFlat;

        Sprite[] frames = _framesByDir[fxSlot];
        if (frames.Length == 0) { SetVisible(false); return; }
        _frontRenderer.sprite = frames[idx % frames.Length];

        // 缩放：工作台 shieldW = 400 × zoom × scale × PREVIEW_K；
        // 游戏里 400px @PPU100 = 4 世界单位，乘 CharacterScale × PreviewK × scale。
        // 【v53】护盾视觉跟随放大后的人偶（判定半径独立于本缩放）。
        float scale = hv.VisualScale * PreviewK * Mathf.Max(0.1f, TuningConfig.Values.falconShieldScale);
        Vector3 scl = new Vector3(dir * scale, scale, 1f);

        // 位置：碰撞盒中心 + (朝向×offX, offY)
        // 工作台公式 tx=bodyCx+flyH*offX*BODY_W*zoom（BODY_W=34px / BODY_H=46px），
        // PPU=100 → offX 世界换算 = offX*0.34，offY = offY*0.46。所见即所得。
        var col = hero.GetComponent<BoxCollider2D>();
        Vector3 center = col != null
            ? new Vector3(col.bounds.center.x, col.bounds.center.y, 0f)
            : hero.transform.position;
        float offX = fxSlot == 1 ? TuningConfig.Values.falconShieldOffsetUpX
                   : fxSlot == 2 ? TuningConfig.Values.falconShieldOffsetDownX
                   : TuningConfig.Values.falconShieldOffsetX;
        float offY = fxSlot == 1 ? TuningConfig.Values.falconShieldOffsetUpY
                   : fxSlot == 2 ? TuningConfig.Values.falconShieldOffsetDownY
                   : TuningConfig.Values.falconShieldOffsetY;
        Vector3 pos = center + new Vector3(dir * offX * 0.34f, offY * 0.46f, 0f);

        // 【2026-12-06 所见即所得定案】strip 已改成干净素材（不烘焙逐帧偏移），
        // 逐帧偏移按工作台同一公式在运行时加到位置：先平移、后旋转，偏移向量不随 tilt 旋转。
        // 工作台屏幕像素 o*zoom*K*scale → 世界 = o*scale/100（PPU100，zoom 消去）；
        // 工作台 o.y 屏幕向下为正 → Unity y 向上取负；o.x 随朝向镜像。
        // 这样工作台调的 off 与游戏逐像素一致，不再需要任何补偿。
        Vector2[] offArr = fxSlot == 1 ? OffUp : fxSlot == 2 ? OffDown : OffFlat;
        Vector2 offPx = offArr[idx % offArr.Length];
        pos += new Vector3(dir * scale * offPx.x / 100f, -scale * offPx.y / 100f, 0f);

        // 身前层：sortingOrder = 人物 + 1，盖住身体（护盾本来就是挡身体的）
        var body = hv.BodyRenderer;
        _frontRenderer.sortingLayerID = body != null ? body.sortingLayerID : 0;
        _frontRenderer.sortingOrder = (body != null ? body.sortingOrder : 0) + 1;

        // alpha 呼吸（工作台同款 pulse 曲线）
        float pulse = 0.88f + 0.12f * Mathf.Sin(_clock * Mathf.Max(0.1f, TuningConfig.Values.falconShieldPulseHz) * 6.28318f);
        _frontRenderer.color = new Color(1f, 1f, 1f,
            Mathf.Clamp01(TuningConfig.Values.falconShieldFrontAlpha) * pulse);

        _frontObj.transform.position = pos;
        _frontObj.transform.localScale = scl;
        // 【2026-12-06 所见即所得严格等价】工作台是 Canvas：y 向下，rotate(+角)=顺时针；
        // 游戏是 Unity：y 向上，Euler z(+角)=逆时针。要让游戏视觉 == 工作台，
        // Unity z 角必须 = -tilt*dir（朝左随 dir 镜像）。旧代码 tilt*dir 在上/下飞正好反了，
        // 平飞 tilt=0 才看不出来。falconShieldRotSign=-1 为严格等价；若实测方向仍反，
        // 改 tuning.json 的 falconShieldRotSign=1 即可切回旧行为，不必改代码重编译。
        float rotSign = TuningConfig.Values.falconShieldRotSign;
        if (rotSign == 0f) rotSign = -1f; // 防御：0 会让旋转全失效
        _frontObj.transform.localRotation = Quaternion.Euler(0f, 0f, tilt * dir * rotSign);
    }

    private void OnDisable()
    {
        SetVisible(false);
    }
}
