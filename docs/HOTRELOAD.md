# 实时调参 / 热重载工作流

目的：避免"改一个数 → 重编译 → 关游戏 → 开游戏"的循环。

---

## 方式 A：数值热重载（推荐，日常调参用这个）

**不用重启，不用重编译，不用动 DLL。**

游戏插件目录下有一份 `tuning.json`（首次启动自动生成）：

```
F:/steam/steamapps/common/Hollow Knight Silksong/BepInEx/plugins/megamanx-insilksong/tuning.json
```

用记事本改数值并保存，游戏内 **每 0.5 秒自动检测** 并生效；也可以按 **F7** 立即重载并在日志打印当前生效值。

### 可调项

| 字段 | 作用 | 默认 |
|---|---|---|
| `busterSpeed` | X 普通子弹速度 | 36 |
| `busterLife` | 子弹存活秒数 | 1.2 |
| `chargedSpeedMul` | 蓄力弹速度倍率 | 1.0 |
| `dashSpeedMul` | 冲刺速度整体倍率 | 1.0 |
| `airDashSpeedMul` | 空中冲刺速度倍率 | 1.0 |
| `ghostLifetime` | 冲刺残影生存秒数 | 0.15 |
| `muzzleOffsetXPx` / `muzzleOffsetYPx` | 枪口发射点微调（Godot px） | 0 |
| `muzzleFxOffsetXPx` / `muzzleFxOffsetYPx` | 炮口特效位置微调 | 0 |
| `saberOffsetXPx` / `saberOffsetYPx` | Zero 剑光层位置微调 | 0 |
| `meleeHitboxScale` | 近战判定盒缩放 | 1.0 |
| `meleeHitboxOffsetXPx` / `meleeHitboxOffsetYPx` | 近战判定盒位置微调 | 0 |
| `projectileHitboxScale` | 子弹判定盒缩放 | 1.0 |
| `animFpsMul` | 全局动画帧率倍率 | 1.0 |
| `poseTimeMul` | 招式姿势时长倍率 | 1.0 |
| `fxScaleMul` | 特效尺寸倍率 | 1.0 |

**坐标系**：偏移用 Godot 像素（角色身高 46px），X 正=右、Y 正=下；朝向由代码处理，不用管左右。

**安全保证**：所有默认值 = 当前源码硬编码值。文件不存在、写错格式、字段缺失都保留旧值，不会把游戏改坏。

### 典型用法

- 子弹打不到怪 → 调大 `projectileHitboxScale`（如 1.3）
- 剑光和身体错位 → 调 `saberOffsetXPx` / `saberOffsetYPx`
- 冲刺太快/太慢 → 调 `dashSpeedMul`
- 攻击动作拖沓 → 调小 `poseTimeMul` 或调大 `animFpsMul`

---

## 方式 B：ScriptEngine 代码热重载（改 C# 逻辑用这个）

已安装 `BepInEx/plugins/ScriptEngine.dll`（v0.1.0，丝之歌专用版）。
它从 `BepInEx/scripts/` 目录加载插件，游戏内按 **F6** 重新加载。

### 首次切换（只需一次）

1. **关闭游戏**
2. 把 `BepInEx/plugins/megamanx-insilksong/MegaManXInSilksong.dll`
   移动（不是复制）到 `BepInEx/scripts/MegaManXInSilksong.dll`
3. 启动游戏。ScriptEngine 会从 scripts 目录加载本插件
4. 确认 U 切换键、攻击等功能正常后，即切换完成

### 日常流程

1. 改 C# 代码
2. `dotnet build -c Release -p:SkipCopyMod=true`
3. 把新 DLL 复制到 `BepInEx/scripts/`（覆盖，**游戏不用关**）
4. 游戏内按 **F6** → 自动卸载旧插件、加载新代码

插件的 `OnDestroy()` 已经清理 Harmony 补丁和自绘宿主 GameObject，
重载后不会出现双重人偶/双重判定。

### 注意

- 首次切换后，本插件不再从 plugins 目录加载，两边都放会**重复加载**，务必只留 scripts 一份
- F6 是 ScriptEngine 全局热键，会影响其它 scripts 插件
- 如果热重载后状态异常（如卡在某个动画），退出重进游戏即可恢复

---

## 方式 C：完整重启（兜底）

改了资源图集、结构性代码、或热重载出现异常时使用：

1. 关闭游戏
2. 双击 `tools/sync_dll.bat`（会先检查游戏是否已退出）
3. 启动游戏

---

## 常见问题

**Q: 改了 tuning.json 没反应？**
A: 看日志有没有 `[Tuning] 已热重载`。没有说明文件不在这两个路径之一，或 JSON 格式错误（缺逗号/引号）。格式错会在日志打 warning 并保留旧值。

**Q: F7 / F6 键冲突？**
A: F7 在 `io.github.zerox.megamanx-insilksong.cfg` 里改 `ReloadTuningKey`；F6 在 ScriptEngine 配置里改。

**Q: 想恢复默认？**
A: 把 tuning.json 里对应字段改回上表默认值，或直接删掉该文件（下次启动会重新生成）。
