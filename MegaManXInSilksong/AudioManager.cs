using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MegaManXInSilksong;

/// <summary>
/// 【2026-12-02】X/Zero 音效管理。
/// 素材来自 X Legacy Collection 解出的官方武器音（X6，见 assets/legacy_audio/），
/// 由 tools 预转成 44100Hz/单声道/16-bit PCM 裸数据（assets/audio/*.raw），
/// 以 EmbeddedResource 编入 DLL，运行时直接 AudioClip.SetData 载入，不依赖外部文件。
///
/// 用法：AudioManager.Initialize(Log, host) 后在动作触发点调用
///       AudioManager.Play(AudioManager.XBuster) 等。
/// 映射表集中在本文件顶部常量，试听后调整源素材只需重烘焙 + 改常量对应关系。
/// </summary>
public static class AudioManager
{
    // ---- 音效名常量（对应 assets/audio/<name>.raw）----
    public const string XBuster       = "x_buster";        // X 普通 buster 射击
    public const string XChargeShot   = "x_charge_shot";   // X 一段蓄力炮释放（X6 STD-33）
    // 【2026-12-02】PG00_ID07 = X 蓄力持续音（pl00 LOOP，2.71s），蓄力期间循环播放；
    //               PG00_ID09 = X 二段蓄力发射音（pl00）。
    // 【2026-12-02】蓄力音用完整单段 + 官方 smpl loop 点（1.941~2.606s）原地跳转，
    // 避免双音源切换的接缝 / pitch 突变 / 音量差。start/loop 两个切片保留作对照，不再播。
    public const string XChargeFull   = "x_charge_full";   // X 蓄力完整音（含爬升+满蓄力）
    public const string XChargeShot2  = "x_charge_shot_2"; // X 二段蓄力炮释放
    public const string ZeroSlash     = "zero_slash";      // Zero 普通三段斩
    public const string ZeroWallSlash = "zero_wall_slash"; // Zero 攀墙斩
    public const string ZeroRunSlash  = "zero_run_slash";  // Zero 行走斩
    public const string Dash          = "dash";            // 冲刺（X/Zero 共用）
    // 【2026-12-02 遗产合集原版角色音】pl01 = Zero 专属（用户实听确认）
    public const string ZeroJump      = "zero_jump";       // pl01 PG00 ID01 跳跃
    public const string ZeroLand      = "zero_land";       // pl01 PG00 ID03 落地
    public const string DashStop      = "dash_stop";       // pl01 PG00 ID07 急停/冲刺停止
    // 【2026-12-02 原版喊招人声】vo_pl01/wav/zero_01_01.xsew；
    // X6 源码里由 if (random_byte() & 4) 控制（约 1/8），低血量时不播。
    public const string ZeroVoice01   = "zero_voice_01";   // Zero 挥剑随机叠加人声（vo_pl01 zero_01_01）
    public const string ZeroVoiceJump = "zero_voice_jump"; // Zero 跳跃随机叠加人声（vo_pl01 zero_02_01）
    // 【2026-12-03 换人入场】Code Red snd_player_teleport_in.wav，Switch_In 入场时播。
    public const string TeleportIn = "teleport_in";
    // 【2026-12-07 用户实测确认】X5 猎鹰甲飞行循环音（两个版本都确认，可调 variant 切换）。
    public const string FalconFlightLoop    = "falcon_flight_loop";     // XC_COM_31_LOOP
    public const string FalconFlightLoopNew = "falcon_flight_loop_new"; // XC_NEW_COM_1031_LOOP
    // 【2026-12-27 v197】猎鹰甲千兆攻击音：X6 se_pl01_PG02_ID09（pl01/Zero，2.215s）
    public const string FalconGiga = "falcon_giga";
    // 【2026-12-27 v202 用户实听确认】Zero 手炮音效：X6 pl01 的 PG01_ID00（0.56s）；
    // 幻梦零 buster 用本条，不再借用 X 的 x_buster。
    public const string ZeroBuster = "zero_buster";
    // 【2026-12-07 用户实测确认】PL_OUT=人物阵亡；x_05_01/04=X 受击；
    // voice_char_x4 VO_PL01 ID00/01=Zero 受击，ID10=Zero 特殊攻击角色语音；
    // boss_z_PG08_ID03=Zero 特殊武器音（MMXL2 X5 boss_zero）。
    public const string PlayerOut        = "player_out";
    public const string XHurt01          = "x_hurt_01";
    public const string XHurt04          = "x_hurt_04";
    public const string ZeroHurt00       = "zero_hurt_00";
    public const string ZeroHurt01       = "zero_hurt_01";
    public const string ZeroSpecialVoice = "zero_special_voice";
    public const string ZeroSpecialWeapon = "zero_special_weapon";
    // 【2026-12-14 v59】秘籍彩蛋(↑↑↓↓←→←→)触发音：X6 PG01_ID10。
    // 默认 X6 原生 se_com_PG01_ID10(0.58s)；energy_cheat_x5 = X5 版 SE_COM_PG01_ID10_X5(1.74s)，
    // 通过 tuning.json 的 energyCheatSound 切换（两个都已烘焙进 DLL）。
    public const string EnergyCheat = "energy_cheat";
    public const string EnergyCheatX5 = "energy_cheat_x5";
    // 【2026-12-14 v70】阿特拉织巢电梯到达音(weaver_lift_arrive_2d)：
    // 换终极甲时与原生 TeleportIn 叠加，换回大黄蜂时单独播。音量走 entryArriveSfxVolume。
    public const string WeaverLiftArrive = "weaver_lift_arrive";
    // 【2026-12-15 v71】阿特拉织巢电梯离站音(weaver_lift_off_2d, 2.26s)：
    // 用户要求 Zero 特殊攻击音效统一换成这个。音量走 zeroSpecialLiftOffVolume。
    public const string WeaverLiftOff = "weaver_lift_off";

    private const int SampleRate = 44100;
    private const float DefaultVolume = 0.55f;

    private static ManualLogSource _log;
    private static AudioSource _source;
    // 蓄力持续音专用通道：与主 PlayOneShot 分离，避免互相打断；支持续播位置。
    private static AudioSource _loopSource;
    private static string _loopName;
    // 循环区间（采样点）。>=0 表示只在该区间内循环；-1 表示整段循环。
    private static int _loopStartSample = -1;
    private static int _loopEndSample = -1;
    private static readonly Dictionary<string, AudioClip> Clips =
        new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    // 【v201】每个 clip 的响度最高点时刻（10ms RMS 窗，秒），用于把音效波峰对齐动作释放帧。
    private static readonly Dictionary<string, float> PeakOffsets =
        new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

    /// <summary>总音量倍率（0~1），运行时可调。</summary>
    public static float Volume = DefaultVolume;
    /// <summary>主开关。</summary>
    public static bool Enabled = true;

    public static void Initialize(ManualLogSource log, GameObject host)
    {
        _log = log;
        if (_source == null && host != null)
        {
            _source = host.GetComponent<AudioSource>();
            if (_source == null) _source = host.AddComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.loop = false;
            _source.spatialBlend = 0f;   // 2D，不随距离衰减
        }
        if (_loopSource == null && host != null)
        {
            _loopSource = host.AddComponent<AudioSource>();
            _loopSource.playOnAwake = false;
            _loopSource.loop = true;        // 蓄力音持续循环
            _loopSource.spatialBlend = 0f;
        }

        var asm = typeof(AudioManager).Assembly;
        string[] names = asm.GetManifestResourceNames();
        int loaded = 0;
        foreach (string res in names)
        {
            // 嵌入名形如 MegaManXInSilksong.Assets.audio.x_buster.raw → key = x_buster
            if (!res.EndsWith(".raw", StringComparison.OrdinalIgnoreCase)) continue;
            string withoutExt = res.Substring(0, res.Length - 4);
            string key = withoutExt.Substring(withoutExt.LastIndexOf('.') + 1);

            byte[] pcm;
            using (var stream = asm.GetManifestResourceStream(res))
            {
                if (stream == null) continue;
                pcm = new byte[stream.Length];
                int read = 0;
                while (read < pcm.Length)
                {
                    int n = stream.Read(pcm, read, pcm.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            if (pcm.Length < 2 || (pcm.Length & 1) != 0) continue;

            int samples = pcm.Length / 2;
            var data = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                data[i] = s / 32768f;
            }

            var clip = AudioClip.Create(key, samples, 1, SampleRate, false);
            clip.SetData(data, 0);
            Clips[key] = clip;
            PeakOffsets[key] = ComputePeakOffset(data, SampleRate);
            loaded++;
        }
        float gigaPeak = PeakOffsets.TryGetValue(FalconGiga, out var gp) ? gp : -1f;
        _log?.LogInfo($"AudioManager init: {loaded} clips loaded (embedded PCM). {FalconGiga} peak={gigaPeak:0.000}s");
    }

    /// <summary>10ms RMS 窗求音效响度最高点时刻；空/静音返回 0。</summary>
    private static float ComputePeakOffset(float[] data, int rate)
    {
        if (data == null || data.Length == 0) return 0f;
        int win = Mathf.Max(1, rate / 100); // 10ms
        float best = -1f;
        int bestIdx = 0;
        for (int i = 0; i + win <= data.Length; i += win)
        {
            float sum = 0f;
            for (int k = i; k < i + win; k++) sum += data[k] * data[k];
            if (sum > best) { best = sum; bestIdx = i; }
        }
        return bestIdx / (float)rate;
    }

    /// <summary>【v201】返回指定音效的响度峰值时刻（秒），未知音效回退 0。</summary>
    public static float ClipPeakOffsetSeconds(string name)
    {
        float v;
        return PeakOffsets.TryGetValue(name, out v) ? v : 0f;
    }

    /// <summary>播放音效；name 不存在时静默忽略（不影响游戏逻辑）。</summary>
    public static void Play(string name, float volumeScale = 1f, float pitch = 1f)
    {
        if (!Enabled || Volume <= 0f || _source == null) return;
        AudioClip clip;
        if (!Clips.TryGetValue(name, out clip) || clip == null) return;

        float oldPitch = _source.pitch;
        _source.pitch = pitch;
        _source.PlayOneShot(clip, Mathf.Clamp01(Volume * volumeScale));
        _source.pitch = oldPitch;
    }

    /// <summary>
    /// 播放/续播持续音（如 X 蓄力 ID07_LOOP）。
    /// 【关键】同一个音效重复调用时不从头开始，而是接着上一次的播放位置继续，
    /// 这正是 X6 原版蓄力音"重复会播放后面一段"的行为；只有切换到不同音效
    /// 或之前已停止时才从头播。
    /// loopStartSec/loopEndSec >= 0 时启用区间循环：首次从头播一遍（爬升段），
    /// 到 loopEnd 后由 Tick() 把播放头拨回 loopStart，只循环后半段——对应 .xsew
    /// 官方 smpl loop 点。区间循环时用手动跳转而非 AudioSource.loop，避免回到 0。
    /// </summary>
    public static void StartLoop(string name, float volumeScale = 1f, float pitch = 1f,
                                 float loopStartSec = -1f, float loopEndSec = -1f)
    {
        if (!Enabled || Volume <= 0f || _loopSource == null) return;
        AudioClip clip;
        if (!Clips.TryGetValue(name, out clip) || clip == null) return;

        bool sameClip = _loopName == name && _loopSource.clip == clip;
        if (!sameClip)
        {
            _loopSource.clip = clip;
            _loopSource.time = 0f;          // 新音效从头开始
            _loopName = name;
        }
        bool hasRegion = loopStartSec >= 0f && loopEndSec > loopStartSec;
        if (hasRegion)
        {
            int freq = clip.frequency > 0 ? clip.frequency : SampleRate;
            _loopStartSample = Mathf.Clamp((int)(loopStartSec * freq), 0, clip.samples - 1);
            _loopEndSample = Mathf.Clamp((int)(loopEndSec * freq), 0, clip.samples - 1);
        }
        else
        {
            _loopStartSample = -1;
            _loopEndSample = -1;
        }
        // 区间循环时关掉 Unity 自带的整段 loop，改由 Tick() 精确拨回 loop 起点。
        _loopSource.loop = !hasRegion;
        _loopSource.pitch = pitch;
        _loopSource.volume = Mathf.Clamp01(Volume * volumeScale);
        if (!_loopSource.isPlaying) _loopSource.Play();
    }

    /// <summary>
    /// 每帧调用：区间循环时把播放头从 loopEnd 拨回 loopStart，实现无缝接缝。
    /// 必须在播放同一 AudioClip 的主线程 Update 中调用。
    /// </summary>
    public static void Tick()
    {
        if (_loopSource == null || !_loopSource.isPlaying || _loopEndSample < 0) return;
        if (_loopSource.clip == null) return;
        if (_loopSource.timeSamples >= _loopEndSample)
            _loopSource.timeSamples = _loopStartSample;
    }

    /// <summary>停止持续音并复位播放位置（下次从头开始）。</summary>
    public static void StopLoop()
    {
        if (_loopSource == null) return;
        _loopSource.Stop();
        _loopName = null;
        _loopStartSample = -1;
        _loopEndSample = -1;
    }

    /// <summary>X 受击：x_05_01 / x_05_04 随机一条。</summary>
    public static void PlayXHurt()
    {
        // 【2026-12-07 受击音太小根治】旧固定 0.85 × 全局Volume 0.55 = 0.47 太小。
        // 改用 xHurtVolume 旋钮（默认 2.0 → Play 内 Clamp01 到满音量 1.0）。
        Play(UnityEngine.Random.value < 0.5f ? XHurt01 : XHurt04, TuningConfig.Values.xHurtVolume);
    }

    /// <summary>Zero 受击：VO_PL01 ID00 / ID01 随机一条。</summary>
    public static void PlayZeroHurt()
    {
        Play(UnityEngine.Random.value < 0.5f ? ZeroHurt00 : ZeroHurt01, TuningConfig.Values.xHurtVolume);
    }

    /// <summary>
    /// Zero 特殊武器音必播；特殊攻击角色语音 ID10 按 tuning 概率随机叠加。
    /// 概率默认 1/8（沿用 X6喊招人声的 random_byte()&4 语义），可用 tuning 改。
    /// 【v71】武器音由 boss_z_PG08_ID03 改为阿特拉织巢电梯离站音 weaver_lift_off_2d（用户指定统一替换）。
    /// 音量走 zeroSpecialLiftOffVolume（绝对音量口径，默认1.0=满音量）。
    /// </summary>
    public static void PlayZeroSpecial()
    {
        float v = Mathf.Clamp01(TuningConfig.Values.zeroSpecialLiftOffVolume);
        // 旋钮是"绝对音量"(0~1)，Play() 内部会再乘全局 Volume(0.55)，这里先除回去补偿。
        Play(WeaverLiftOff, v / Mathf.Max(0.01f, Volume));
        if (UnityEngine.Random.value < TuningConfig.Values.zeroSpecialVoiceChance)
            Play(ZeroSpecialVoice, 0.65f);
    }

    /// <summary>
    /// 【v70】换甲/换回大黄蜂叠加的电梯到达音。音量由 entryArriveSfxVolume 决定，0=关闭。
    /// 与 Play(TeleportIn) 分开调用，PlayOneShot 互不打断 → 天然叠加。
    /// </summary>
    public static void PlayArriveSfx()
    {
        float v = Mathf.Clamp01(TuningConfig.Values.entryArriveSfxVolume);
        if (v <= 0f) return;
        // 【v70b】旋钮是"绝对音量"(0~1)。Play() 内部会再乘全局 Volume(0.55)，
        // 这里先除回去补偿，让 1.0=满音量、0.5=半音量；否则原 0.9 被双重衰减到 0.495 几乎听不见。
        Play(WeaverLiftArrive, v / Mathf.Max(0.01f, Volume));
    }

    /// <summary>调试用：列出已加载的音效名。</summary>
    public static string DebugList()
    {
        return string.Join(", ", Clips.Keys);
    }
}
