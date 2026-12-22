"""按音效分配器导出的 JSON 配置，批量生成 assets/audio/*.raw。

用法:
  1. 从网页「导出配置」复制 JSON 部分（{...}），存成 _diag/se_picker/config.json
  2. python tools/apply_se_config.py
映射 key -> raw 文件名（对应 AudioManager 常量）：
  XBuster->x_buster, XChargeShot->x_charge_shot, XChargeLoop->x_charge_loop,
  XChargeShot2->x_charge_shot_2, Dash->dash, DashStop->dash_stop,
  ZeroJump->zero_jump, ZeroLand->zero_land,
  ZeroSlash->zero_slash, ZeroWallSlash->zero_wall_slash, ZeroRunSlash->zero_run_slash,
  ZeroVoice->zero_voice（需代码里新增触发点）
"""
import os, json, wave

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIAG = os.path.join(ROOT, "_diag")
CFG = os.path.join(DIAG, "se_picker", "config.json")
AUDIO = os.path.join(ROOT, "assets", "audio")

RAW_NAME = {
    "XBuster": "x_buster", "XChargeShot": "x_charge_shot",
    "XChargeLoop": "x_charge_loop", "XChargeShot2": "x_charge_shot_2",
    "Dash": "dash", "DashStop": "dash_stop",
    "ZeroJump": "zero_jump", "ZeroLand": "zero_land",
    "ZeroSlash": "zero_slash", "ZeroWallSlash": "zero_wall_slash",
    "ZeroRunSlash": "zero_run_slash", "ZeroVoice": "zero_voice",
}

# src 前缀 -> 原始 wav 目录
SRC_ROOT = {
    "pl00": os.path.join(DIAG, "x6_player_se", "pl00"),
    "pl01": os.path.join(DIAG, "x6_player_se", "pl01"),
    "common": os.path.join(DIAG, "x6_player_se", "common"),
    "voice": os.path.join(DIAG, "x6_zero_voice"),
    "weapon": os.path.join(DIAG, "audio_preview"),
}


def to_raw(wav_path, dst):
    w = wave.open(wav_path, "rb")
    ch, sw, sr, n = w.getnchannels(), w.getsampwidth(), w.getframerate(), w.getnframes()
    data = w.readframes(n)
    w.close()
    if ch != 1 or sw != 2 or sr != 44100:
        # 用 ffmpeg 转
        import subprocess, tempfile
        tmp = os.path.join(DIAG, "se_picker", "_tmp.wav")
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", wav_path,
                        "-ar", "44100", "-ac", "1", "-c:a", "pcm_s16le", tmp], check=True)
        w = wave.open(tmp, "rb"); data = w.readframes(w.getnframes()); w.close()
        os.remove(tmp)
    with open(dst, "wb") as f:
        f.write(data)
    return len(data)


cfg = json.load(open(CFG, encoding="utf-8"))
for key, item in cfg.items():
    raw = RAW_NAME.get(key)
    if not raw:
        print("SKIP unknown key", key); continue
    src = item["src"]  # e.g. weapon/weaponSeX6_XC_WP_X6_33.wav
    group, fname = src.split("/", 1)
    wav_path = os.path.join(SRC_ROOT[group], fname)
    if not os.path.exists(wav_path):
        print("MISSING", wav_path); continue
    dst = os.path.join(AUDIO, raw + ".raw")
    size = to_raw(wav_path, dst)
    print(f"{key:16s} -> {raw}.raw  {size}B  ({item.get('code','')})")
print("done. now rebuild the project.")
