# Mega Man X / Zero in Silksong — 设计与实施文档

## 1. 目标

在《空洞骑士：丝之歌》中，以**可切换的双角色**形式加入洛克人 X5 的 X 与 Zero：

- 参考 **Mega Man X Code Red** 的双槽位切换机制（不是小骑士 Mod 的 F5 单实例开关）
- 参考 **KnightInSilkSong** 的 Unity/BepInEx 侧实现套路
- 招式保留"合适的机制"，不追求 1:1 复刻 X5 全部系统
- 个人非商用 fan mod，不分发牟利

## 2. 四个参考源的分工

| 参考 | 用途 | 关键结论 |
|---|---|---|
| `refs/KnightInSilkSong` | **实现骨架**：Unity 侧角色切换、状态同步、Harmony patch 清单 | `ToggleKnight()`（KnightInSilksong.cs:143）给出运行时切换的可行范式；`SyncManager.cs` 给出属性同步表设计；确认 Hornet 用 `GetComponent<MeshRenderer>()` 渲染 |
| `refs/Mega-Man-X-Code-Red` | **切换机制设计 + 美术素材** | `switch_character()`（EntityPlayer.gd:961-985）是双槽位交接式切换的完整实现；`sprites/character/Player/X|Zero/` 有全套 X/Zero 精灵图 |
| `refs/TerraKnight` | **角色渲染接管（新）** | 隐藏原角色 + 自绘 SpriteRenderer 拼装角色，绕开图集对齐；见第 10 节 |
| Silksong Customizer | **可选的外观注入** | 仅做静态贴图替换（sceneLoaded 时），不支持运行时切换；可作皮肤的备用方案，但主方案不用它做切换 |

## 3. Code Red 切换机制的核心（要移植的设计）

### 3.1 状态模型
- `Global.Character_Slots = [null, null]` — 两个常驻角色实例（关卡加载时一次性创建）
- `Global.Player` — 指向当前可控角色的唯一真相源
- `get_active_player()` — 遍历槽位反算当前索引；"另一个角色" = `1 - active`

### 3.2 切换流程（EntityPlayer.gd:961-985）
1. 广播 `CharactersSwitched` 事件
2. 把旧角色的 `global_position` 与 `PlayerDirection` 复制给新角色
3. 旧角色：全局暂停 + 关碰撞/受击盒 + 播 `Switch_Out` + `HasControl=false`
4. 新角色 `switch_in()`：显示 + 播 `Switch_In` + 接管 `Global.Player` + 刷新 HUD
5. `Switch_In` 动画结束时解除暂停、恢复控制（隐式冷却 = 动画时长，X/Zero 为 0.25s）

### 3.3 死亡接力（EntityPlayer.gd:1014-1025）
当前角色 HP 归零且另一角色存活、伤害非即死级 → 自动切换 + 给切入者无敌帧。

### 3.4 关键设计取舍
- **只继承位置与朝向**，HP / 武器 / 弹药 / 护甲各角色独立保留
- 只有 2 个槽位（写死）；X + Zero 正好对应 `Characters_To_Spawn = [0, 1]`
- 触发键 U / 手柄按钮 3（`switch_player` action）

## 4. 移植到 Unity/C# 的适配点（必须改写，不能照搬）

| Godot 机制 | 丝之歌 C# 实现 |
|---|---|
| autoload 单例 `Global` / `EventBus` | C# 静态服务类 `HeroSwitchService` + `event Action<T>` |
| `PackedScene.instance()` | `Object.Instantiate(prefab)` 或预置体 `SetActive` 复用 |
| `get_tree().paused = true`（还能播动画） | **不能**用 `Time.timeScale = 0`（会停 Animator）；改用显式状态机 + 输入锁 |
| `yield(physics_frame)` / `animation_finished` | Unity 协程 `IEnumerator` + AnimationEvent / `WaitForSeconds` |
| `InputMap` action | Harmony patch 到游戏输入处理，或 `Input.GetKeyDown`（可配置键位） |
| 信号刷新 HUD | C# event 订阅，Mod 卸载时反订阅 |

## 5. 素材处理（已验证）

Code Red 的精灵图是**索引色 PNG**（P 模式），真实颜色来自独立的调色板 PNG + Godot canvas shader：

```
uv = vec2(r, g) / (frame_count + 1) + frame_coordinate
color = texture(palette, uv); color.a = sprite.a
```

- `tools/bake_sprites.py` 已在本地跑通，把索引色离线烘焙成 RGBA
- X：`frame_coordinate = (0.007, 0.054)`（标准蓝装甲；`(0.004, 0.707)` 是终极装甲紫色，不要用）
- 已烘焙：X 43 张、Zero 39 张 → `assets/baked/`
- 报告：`assets/baked/bake_report.json`

### 帧尺寸（原始，需再对齐丝之歌图集）
- X idle: 324×216（约 5 帧横排）
- X run: 648×648
- X dash: 432×432
- Zero idle: 428×321
- Zero run: 428×428
- Zero saber swing: 393×390

## 6. 编译环境（已验证）

- 游戏路径：`F:\steam\steamapps\common\Hollow Knight Silksong`
- **游戏版本 1.0.30000，Unity 6000.0.50f1，Mono 构建**（有 `MonoBleedingEdge/` 与 `Managed/`，**无** `GameAssembly.dll`，非 IL2CPP）
- BepInEx **5.4.23.3**（HarmonyX 2.9.0，MonoMod 22.1.29）
- 本机已装小骑士 Mod（`BepInEx/plugins/xiaoqishimod/` = KIS.dll + Knight.dll）与健康条 Mod
- .NET SDK 10.0.402、git 2.55 均可用
- 我们的工程 `MegaManXInSilksong.sln` 用 Debug 配置 + `SilksongPath.props` 指向本地 `Managed/`，**编译通过：0 错误 0 警告**
- 编译产物自动复制到 `BepInEx/plugins/megamanx-insilksong/`
- 注：参考工程 `KnightInSilkSong.sln` 的Release编译因 DebugMod 兼容层 API 不匹配剩 1 错误，与我们无关

## 7. 实施里程碑

### M0 前置（已完成）
- [x] 获取丝之歌安装路径
- [x] 确认游戏版本 1.0.30000 / BepInEx 5.4.23.3 / Mono 构建

### M1 最小可玩闭环（进行中）
- [x] 建 C# BepInEx 工程骨架
- [x] 实现 `HeroSwitchService` 双槽位状态模型 + U 键切换 + 显式状态机输入锁
- [x] 实现 `AtlasDumper`（F9 运行时导出游戏图集，用于对帧布局）
- [ ] **游戏内验证**：按 U 切换不崩、按 F9 导出图集到 `BepInEx/atlas_dump/`（需用户操作）
- [ ] 拿到导出图集后，把烘焙好的 X/Zero 精灵对齐到 Hornet 图集并做运行时替换

### M2 机制完善
- [ ] 各角色独立 HP + 死亡自动接力 + 无敌帧
- [ ] HUD 双血条
- [ ] X buster / Zero saber 的招式映射（Hook 攻击方法，复用丝之歌判定）

### M3 打磨
- [ ] 补齐边缘帧、过场、特殊技能
- [ ] 版权声明与非商用标注

## 8. 版权边界

- Code Red 仓库是 MIT（Dr-Doofus-The 2024），但 **MIT 不覆盖 Capcom 角色美术**；精灵图版权归 Capcom / Sprite-Inc
- 仅作个人、非商用、注明来源的 fan mod
- 发布时标注 "fan-made, not affiliated with Capcom / Team Cherry"
- 不收费、不上付费平台、不打包进商业作品

## 10. TerraKnight 的角色渲染接管（关键新发现，待决策）

> 参考仓库：`refs/TerraKnight`（haoawake/TerraKnight，空洞骑士 1.5 / Unity 6 Mono / BepInEx 5）。它把泰拉瑞亚角色整个搬进圣巢，正是我们要做的"换主角"同类问题。

### 10.1 它的核心手法（源码级）

**① 隐藏原角色，但保留游戏逻辑** —— `TerraMod.cs:2731-2742` `PosePlayer()`，每帧在 `LateUpdate()`（`:584-592`）调用：
```csharp
var knight = hero.GetComponent<MeshRenderer>();
if (knight != null && !knight.forceRenderingOff) knight.forceRenderingOff = true;
```
- 用 `forceRenderingOff`（而不是 `enabled=false` 或 `SetActive(false)`）让原角色不可见
- **关键**：**刻意保留 `enabled` 不动**——`hero.enabled`、Playmaker FSM、碰撞盒、刚体全部照常运行，游戏以为小骑士还在
- 反过来把 `knight.enabled` 当作"游戏是否想让玩家可见"的信号（`:2742`）：开场坠落、梦境门、过场里游戏自己会切 `enabled`，自绘角色据此同步隐藏。即"渲染器级强制关闭 + 游戏可见性双向门控"双层技巧，避免和游戏脚本争夺 `enabled`

**② 自绘角色挂在玩家 transform 下** —— `TerraMod.cs:134` 建 `DontDestroyOnLoad` 宿主，`TerraPlayerSprite.cs:359-366` 建人偶：
```csharp
var go = new GameObject("Terra Player");
go.transform.SetParent(parent, false);   // parent = 常驻宿主的 transform
```
`Build()`（`:368-507`）按泰拉瑞亚绘制顺序建**约 60 个 SpriteRenderer 图层**（后发/皮肤/后臂/裤/鞋/躯干/头/眼/盔甲/glowmask/前臂/手持物…）。层级顺序用**极小 z 偏移**而非 `sortingOrder`：`SetZ` = `-order * 0.00002f`（`:569-570`），`BaseZ=0.0039f`。还预实例化 10 个残影 + 5 个轮廓 + 1 个金色副本供每帧复用。

每帧 `Pose()`（`:580`）读 `cState.onGround/facingRight`、BoxCollider.bounds（脚底锚点）、Rigidbody 速度，把人偶对齐到脚底上方 24px：`transform.position = new Vector3(feet.x, feet.y + 24f/Ppu, BaseZ)`，翻转用 `body.localScale.x = direction`（`:621-622`）。

**③ 帧选择由自维护状态机驱动，不碰游戏动画** —— `Pose()` 内用 **60Hz tick 累加器**（`:624-687`）推进 `legFrame`/`bodyFrame`：站立=0、跑动=7..19、空中=5、滑墙 bodyOverride=3、挥武器按 swingProgress 分三段。帧→贴图由 `GetSprite()`（`:1682-1746`）按 40×56 网格 `Sprite.Create` 切片并缓存。

**④ 过场动画：读原生 clip 名做映射** —— `HeroSpecialAnimations.cs`：读 `tk2dSpriteAnimator.CurrentClip.name`（如 `"Collect Magical 1"`、`"Focus"`），查表映射到自绘序列帧范围，`FrameOf()` 用 `CurrentFrame`/`ClipTimeSeconds*fps`/`wrapMode` 对齐帧号。**这让过场交给原版计时、只替换画面**——正是我们"边缘动画"难题的解法，但 clip 名表是空洞骑士专有的，丝之歌要重新录一张。

**⑤ 素材运行时从外部游戏目录读取，mod 不打包素材** —— `Plugin.cs:50,137-141` 用 `Config.Bind("Paths","TerrariaDir","")`；`TerrariaAssets.cs` 把 `.xnb` 解码为 RGBA（`FlipRows` 做 XNA→Unity 行序翻转，`Texture()` 缓存 + 每帧 2ms 预算后台加载）。自研 XNB 解析器只支持 v5 + LZX（`XnbFile.cs`）。我们的素材是现成 RGBA PNG，用 `ImageConversion.LoadImage` 即可，比它更简单。

### 10.2 为什么这对我们重要

我们卡在"把 X/Zero 精灵对齐到 Hornet 图集几百帧"这个最难的坑。TerraKnight 证明有一条**根本不需要对齐图集**的路：

- 隐藏 Hornet 的 MeshRenderer， gameplay逻辑完全不动
- 我们的 X/Zero 精灵本来就是独立 RGBA 图（已烘焙好），用 SpriteRenderer 按 idle/run/jump/attack 状态播帧即可
- 双槽位切换逻辑（Code Red 那套）依然适用：切换时只是换"当前绘制哪个角色 + 哪个状态在驱动"
- 招式：仍可 Hook 攻击方法，判定沿用丝之歌原生，只改视觉与特效

### 10.3 已验证的移植前提

- 丝之歌 Hornet 渲染组件 = `HeroController.instance.GetComponent<MeshRenderer>()`（KIS.cs:157/170 已实证）——与 TerraKnight 假设一致，`forceRenderingOff` 可用
- 引擎栈一致：Unity 6 Mono + tk2d + PlayMaker + HeroController + cState，字段名相同（onGround / facingRight / dashing...）
- 我们的素材是已烘焙 RGBA PNG，`ImageConversion.LoadImage` 直接可读，比 xnb 解析还简单

### 10.4 移植坑点清单（子代理深挖，动手前必读）

1. **渲染组件要实测确认**：TerraKnight 读 `GetComponent<MeshRenderer>()` 是因为空洞骑士 Knight 走 tk2d 的 MeshRenderer；丝之歌 KIS 源码也用 `GetComponent<MeshRenderer>()`，`forceRenderingOff` 大概率可用，但**务必在游戏里验证是否唯一渲染器、是否还有额外 SpriteRenderer 层**。
2. **HeroController API 差异**：TerraKnight 硬编码 `SilentInstance`、`cState.wallSliding/transitioning`、`Rigidbody2D.linearVelocity` 等；丝之歌字段名/可见性可能不同，需要逐个对照（我们已确认 `instance`、`cState.onGround/facingRight/dashing/dead` 存在）。它还有个 `GameVersionOk()` 版本闸门（检测 `SendHeroInPosition` + Unity 6000），移植时直接删掉。
3. **过场 clip 名表完全不通用**：`"Collect Magical 1"`、`"Focus"` 等是空洞骑士专有；丝之歌要重新录一张 clip 名→帧范围表，且 `heroanim_*.png`（96×96）要换成 Hornet 素材。
4. **过场替身识别靠物体命名**：`HeroCutsceneDouble.IsDouble()` 检查 `"Knight Get "`/`"Knight Dummy"` 前缀并 patch `tk2dSpriteAnimator.OnEnable`；丝之歌命名不同，需重写或删掉。
5. **深度/排序参数要重调**：`BaseZ=0.0039`、`SetZ` 的 `-order*0.00002`、`FxBatch` 的 sortingOrder 31000/32000 都是按空洞骑士相机距离约 38 单位调的，丝之歌场景/排序层不同会导致层叠错乱或被遮挡。
6. **"何时显示"的判定全是空洞骑士语境**：`GameHooks.IsGameplay`、`GameManager.UnsafeInstance`、`PlayerData.instance.atBench`、`TerrainSystem.Current`、`OpeningPortal.HideHero`、`CharmEffects.HidePlayer` 等要重建丝之歌等价条件，否则菜单/过场会画出幽灵角色。
7. **`LateUpdate` 时序**：TerraKnight 的 `FxBatch` 用 `[DefaultExecutionOrder(10000)]` 保证在 `PosePlayer()` 之后画。丝之歌若有自己的相机后处理，要重新验证顺序，避免"先隐藏后又被显示"的闪烁。
8. **合规**：TerraKnight 的 Nexus 页明确禁止他人修改/转换/使用其素材。我们**只借鉴技术方案，不碰它任何代码或美术资源**。

### 10.5 决策已定：M1 切换到渲染接管自绘（2026-11-30）

**用户决策**：走 TerraKnight 式渲染接管。理由——小骑士 Mod 实现方便是因为空洞骑士 1 与丝之歌共用大量代码可直接移植 HeroController；X/Zero 没有这种同源条件，照搬小骑士路线成本极高，参考 TerraKnight 的"隐藏原角色 + 自绘"才是正解。

**已实施（编译通过，0 错误 0 警告）**：

| 新文件 | 职责 |
|---|---|
| `BakedSpriteSheet.cs` | 从嵌入资源读 RGBA PNG，按 X=108px / Zero=107px 帧网格切片并缓存；Y 轴翻转修正 Godot→Unity 坐标；按 alpha 剔除尾部空帧；轴心对齐角色真实脚底（距帧底 25%）|
| `HeroVisualController.cs` | `forceRenderingOff` 隐藏 Hornet；常驻人偶跟随碰撞盒脚底；读 `cState` 选 idle/run/jump/fall/dash/wall/attack/damage；60Hz tick 累加器推进帧；继承 Hornet 排序层；按碰撞盒高度动态缩放；受伤闪烁 |

`MegaManXPlugin.cs` 已接入：常驻宿主 `DontDestroyOnLoad` + 订阅切换事件同步绘制角色。

**M1 实测要点（进游戏后验证）**：
1. Hornet 是否真的消失（是否只剩一个 MeshRenderer；若还有独立披风/面具层需追加隐藏）
2. X/Zero 是否出现在角色位置、身高是否与碰撞盒匹配、脚底是否贴地
3. 按 U 切换后外观是否即时变化
4. 过场/传送时人偶是否跟着隐藏（依赖 `mesh.enabled` 信号）
5. **兼容性**：本机同时装了小骑士 Mod（F5），它也操作 Hornet 的 MeshRenderer.enabled。测试时建议先禁用小骑士 Mod，避免两套 Mod 抢夺渲染控制权

### M1 实测反馈与修复（2026-11-30）

**进游戏实测结果**：
- ✅ Hornet 已成功隐藏，自绘人偶正常出现（渲染接管路线验证通过）
- ❌ Zero 贴图显示为红/绿/黄杂色噪点 —— **已修复**
- ⚠️ 当前只有外观，没有 X/Zero 的专属招式（属 M1 预期，见下方 M2 规划）

**Zero 贴图错误根因与修复**：
- 根因：`bake_sprites.py` 里 Zero 的 shader 参数是猜测值 `(frame_count=(4,1), origin=(0,0))`，采到调色板错误区域
- 正确参数（从 `EntityPlayer_Zero.tscn:78-79` 读出）：`frame_count=(5,0)`, `frame_coordinate=(0.01,0.01)`, palette=`color_palette_zero.png`(20×4)
- 另两组参数（`:1379` x_fx / `:1503` saber palette）是特效/光剑变色，不用于身体精灵
- 修复后已重新烘焙全部 39 张 Zero 素材，视觉验证为经典红白配色，无杂色
- 同时修复过 `tex.Apply(false,true)` 释放 CPU 像素导致 `GetPixels` 抛异常的 bug（见前次）

**仍待决策**：素材分发。TerraKnight 靠读用户本机另一款游戏规避再分发；我们目前把烘焙图作为嵌入资源随 DLL 分发（非商用 fan mod，版权风险自担）。若要更保守，可改成首次运行从用户指定的 Code Red 素材目录导入。

## 11. M2 招式映射（已实现，视觉招式版）

用户拍板：**视觉招式深度 + 两个角色一起做**。M2 已编码完成、编译通过（0 错误 0 警告）、DLL 已安装。核心原则：**判定/伤害仍走丝之歌原生，只替换视觉表现（动作帧 + 特效）**。

### 11.0 已实现的映射（2026-11-30）

| 丝之歌状态 | X 表现 | Zero 表现 | 代码位置 |
|---|---|---|---|
| `cState.attacking` 按下沿 | 集气炮射击姿势 `idle_shoot` + 炮击特效 `x_buster_intro` | 光剑三段斩 `swing_1→2→3` 轮转 + 剑气特效 `zero_saber_slash` | `PickAnimation` / `HandleMoveInput` |
| `cState.casting / spellQuake` | 特殊攻击帧 + 火浪特效 `x_fire_wave` | 雷神掌帧 + 蓄力炮特效 `zero_buster_charge` | 同上 |
| `cState.nailCharging` | 必杀姿势 | 必杀姿势 | `PickAnimation` |
| `recoiling / castRecoiling` | 受伤帧（两角色共用） | 同左 | `PickAnimation` |

**三段斩实现**：`HandleMoveInput` 在攻击按下沿用 `Time.unscaledTime` 判断 0.6 秒内连击，`_comboStep=(step+1)%3` 轮转，通过 `BakedSpriteSheet.GetFramesByFile()` 装载对应 swing 帧并用 `_comboFramesTimer=0.35f` 临时覆盖常规动画。

**特效层**：独立 GameObject "MegaManX FX"（SpriteRenderer），不挂人偶下，攻击/法术按下沿时 `SpawnEffect` 设 sprite + 计时，每帧定位到角色碰撞盒前方约 0.7 身位，按朝向翻转，尾段淡出。特效素材是现成 RGBA（无需调色板烘焙），由 `bake_sprites.py --char fx` 从 Code Red 复制到 `assets/baked/fx/`。

**新增动画常量**：`Anim.Shoot`、`Anim.Special`；`Anim.IsOnce` 已包含它们（播完停末帧）。

### 11.1 素材可用性（已盘点，全部烘焙完成）

M2 规划与边界声明保留如下（供后续 M3 参考）：

### 11.1 素材可用性（已盘点，全部烘焙完成）
- **X**：`idle_shoot`（集气/射击）、`saber`（光剑）、`special_attack_1/2`、`nova_strike`（新星敲击）、`bounce_shot` —— 远程炮 + 必杀都有现成帧
- **Zero**：`Attacks/` 下 swing_1/2/3（三段斩）、air_slash、dash_slash、down_thrust、uppercut、spin、hadengeki（波升剑）、raijinshou（雷神掌）—— 光剑招式非常完整

### 11.2 映射方案（推荐）
| 丝之歌原生输入 | X 的表现 | Zero 的表现 | 实现方式 |
|---|---|---|---|
| 普通攻击（骨钉） | 集气炮射击帧 | 光剑三段斩 swing_1→2→3 | `PickAnimation` 已读 `cState.attacking`，接入具体招式帧；特效用独立 SpriteRenderer 池 |
| 法术（Area/直击） | special_attack_1/2 | hadengeki / raijinshou | Harmony patch 法术触发方法，叠加特效帧 |
| 冲刺 | dash（已有） | dash_slash | 冲刺时叠加斩击帧 |
| 下劈 | — | down_thrust | 空中下劈时替换帧 |
| 蓄力技 | nova_strike | spin / uppercut | Hook 蓄力完成事件 |

### 11.3 技术挂载点
- `HeroVisualController.PickAnimation()` 已能读 `cState.attacking / dashing / wallSliding / onGround` —— 这是招式帧的第一挂载点
- 更精确的"第几段攻击 / 是否蓄力"需要 Harmony patch `HeroController` 的攻击方法或读 PlayMaker FSM 变量（TerraKnight 的 `SwingProgress` 就是这么来的）
- 特效（剑气/炮击弹）用池化 SpriteRenderer，参考 TerraKnight `Effects/FxBatch.cs`

### 11.4 边界声明
- 招式**判定/伤害/无敌帧仍用丝之歌原生**，X 的炮不会真的变成远程判定（除非额外 hook 碰撞）——首版是"视觉招式"，手感接近但判定沿用大黄蜂
- 若要"真远程判定"（X 的 buster 打远处），需要新增投射物 GameObject + 碰撞，属 M3 深度改造

## 9. 目录结构

```
MegaManX-In-Silksong/
├── docs/DESIGN.md                    本文档
├── SilksongPath.props                游戏路径配置（指向 F:\steam\...）
├── MegaManXInSilksong.sln
├── MegaManXInSilksong/                插件工程（已编译，DLL 自动安装到游戏）
│   ├── MegaManXPlugin.cs             入口、配置、常驻宿主、切换事件接线
│   ├── HeroSwitchService.cs          Code Red 式双槽位切换状态机
│   ├── BakedSpriteSheet.cs           [新] 嵌入 PNG → 切片 Sprite 缓存
│   ├── HeroVisualController.cs       [新] TerraKnight 式渲染接管核心
│   ├── AtlasDumper.cs                F9 图集导出（开发调试用）
│   └── CharacterId.cs                角色枚举 + 切换相位
├── tools/bake_sprites.py             索引色→RGBA 烘焙工具（已验证）
├── assets/baked/{x,zero}/            烘焙后的 RGBA 精灵图（已嵌入 DLL）
│   └── bake_report.json              烘焙报告
└── refs/  (在上级工作区)             三个克隆的参考仓库
    ├── KnightInSilkSong/             小骑士 Mod（Unity 侧参考）
    ├── Mega-Man-X-Code-Red/          X/Zero 素材 + 双槽位切换设计
    └── TerraKnight/                  渲染接管自绘样板（本次主参考）
```

## 12. M2 实机修复记录（2026-11-30）

用户实机反馈三个问题，逐一定位并修复：

### 12.1 Zero 攻击贴图红绿乱码 —— 两个独立根因
1. **调色板错**：`bake_sprites.py` 对 Zero 全部精灵用了身体调色板
   `color_palette_zero.png`。但 Code Red 场景里攻击精灵（`Z_Saber_Manager`）
   用的是独立材质 `color_palette_zero_saber.png`，参数 `(1,0)/(-0.041,0.041)`。
   用身体调色板烘焙攻击帧会映射出红/绿/黄乱色。
   - 修复：脚本新增 `overrides` 机制，`Attacks/Saber/` 前缀按剑调色板烘焙。
2. **帧尺寸错**：身体帧 107x107，但攻击帧是 131x130（swing）、138x130（air_slash）、
   140x130（uppercut/spin）、146x130（raijinshou/hadengeki）。旧代码一律用 107 切图，
   把相邻帧混进当前帧产生撕裂乱码。
   - 修复：`TryFrameSizeForFile()` 按文件名返回正确帧宽高，`Slice()` 支持非正方形帧。

### 12.2 招式/特效完全不触发 —— 一个逻辑门控 bug
`PickAnimation()` 用 `_onceTimer < 0.35f` 作为进入攻击动画的前提，但 `_onceTimer`
只在切入 once 动画后 `ResetAnimation()` 才归零；在 idle/run 期间它持续累加，
导致 `cs.attacking` 出现时门控恒为 false —— 攻击动画和特效从未触发，表现和 M1 一样。
- 修复：去掉这个错误的"进入门控"，`_onceTimer` 只用于"最短保持时长"
  （`Anim.MinDuration()`），即招式触发后保证播完，不再反过来阻止触发。

### 12.3 X 蓄力动画错误 —— 帧序列没按 Code Red 重排
Code Red 中 X 的射击帧不是顺序播 3x3 表，而是按动画挑选重排：
- `idle_shoot` = `[0,1,0,0,2,3]`
- `idle_charge_shot`（蓄力释放）= `[0,4,5,6,7,7,8,2,3]`
- 蓄力中举手帧 = `[0,4,5,6,7]`
旧代码把 `nailCharging` 直接映射到 `special_attack_1`（nova strike 姿势），显然错误。
- 修复：新增 `Anim.Charge`，`RemapFrames()` 实现帧重排，`GetXChargeShotFrames()`
  提供蓄力释放的 9 帧覆盖；蓄力中持续显示烘焙好的 `x_charge_fx.png` 单帧光球。

### 12.4 验证状态
- 重烘焙：Zero 39 张（剑调色板）、FX 7 张（含蓄力光球），颜色分布已核对
- 编译：0 错误 0 警告，DLL 自动同步到游戏目录，SHA256 一致
- 待用户实机确认：Zero 攻击贴图、三段斩轮转、X 蓄力/释放特效

## 13. 官方《Mega Man X Legacy Collection》(2018) 素材评估

路径：`E:/43159/Mega.Man.X.Legacy.Collection.Build.20180905`（Capcom 官方 PC 版，非模拟 ROM）

### 13.1 容器格式（已完全破解，工具已落地）
- 全部资源打包在 Capcom MT Framework **ARC v7**（magic `ARC\0`）。
- 头部：`ARC\0` + `u16 version=7` + `u16 entryCount`；每条 0x50 字节：
  `char name[0x40]` + `u32 hash` + `u32 packedSize` + `u32 flags` + `u32 dataOffset`；
  `flags` 低 24 位 = 解压后大小，高 8 位非 0 = 压缩；数据块 = 标准 zlib。
- 已写解包器 `tools/legacy_extract/arc_extract.py`，对
  `XCPlayerX4/X5/X6.arc`、`weaponSeX5.arc`、`X4/romPC/pl00~pl02.arc` 全部
  **138/138 + 288/288 条目 100% 解包成功**。

### 13.2 能直接用的：音效（高价值）
- `weaponSeX5.arc` 解出 28 个标准 RIFF WAV：X5 武器音效（14~27 号），
  48kHz 立体声，可直接作为 X 的 buster / 蓄力 / 必杀音效。
- `X4/romPC/pl00~pl02.arc` 解出 100+ 个角色语音 WAV（`VO_PL00/PL01_*`），
  是 X4 时代 X/Zero 的语音，可用于切换/攻击/受击语音。
- `X4/romPC/sound/voice/x4_voice*.arc` 另有剧情语音。

### 13.3 需要用但需二次转换的：角色像素
- 角色图形是 MT Framework 私有格式：`PAT\0`（动画帧序列，如 X5 `pl02` = 62KB）
  + `CTEX`（纹理 hash 引用表）+ `COF\0`（cell/帧偏移）+ `COL\0`（碰撞盒）。
- **像素本体不在这些 arc 里**：CTEX 只存 32 位 hash（例 `0x2609378f` = "pl02"），
  纹理在别处以 hash 命名的 `.tex` 中；全盘 8856 个 ARC 条目 + 双字节序 hash 匹配均为 0。
  X4 的 `pl*.arc` 里同样只有 CTEX/COF，没有裸 `.tex`。
- 因此**拿不到现成 PNG**：要画出 X5 原版像素需要
  ①求 MT 字符串 hash 算法 → ②在全部 arc 中定位 tex → ③用 Scarlet/KnuxLib 之类解 tex →
  ④按 COF 帧偏移重组精灵表。投入明显大于沿用现有 Code Red 烘焙素材。

### 13.4 结论与取舍
- **采纳**：官方音效（X5 武器音 + X4 角色语音）——正好补上当前招式"只有视觉没声音"的短板。
- **暂不采纳**：官方角色像素——现有 Code Red 素材已经烘焙好、对齐且实机可用，
  官方像素链路长且涉及 Capcom 版权素材直接提取，fan mod 里风险/成本都更高。

## 14. M3 实机修复（2026-11-30）：特效图集 / X 蓄力 / 默认大黄蜂

用户反馈：X 蓄力姿势错误（应角色不变、只周边泛光）；Zero/X 攻击特效异常（截图显示整排月牙+火花+绿色半圆叠在一起）；要求默认大黄蜂、按键才切洛克人。

### 14.1 特效异常根因 —— 多帧图集被整张显示
`GetEffect()` 把整张特效图当一个 Sprite 渲染。但这些图都是**横向多帧图集**：
- `zero_saber_slash.png` 245x64 = 5 帧 x 49（细线→双线→爆炸→月牙）
- `x_buster_intro.png` 135x26 = 5 帧 x 26
- `x_fire_wave.png` 125x25 = 5 帧 x 25
- `zero_buster_charge.png` 441x30 = 7 帧 x 63
- `x_charge_fx.png` 504x150 = 7列x2行 x 72x75（行0=环绕粒子，行1=聚气光球）
整张显示 = 所有帧同时叠出 → 截图里一整排月牙/火花/绿色半圆。
- 修复：`GetEffectFrames()` 按实测帧宽切片，`SpawnEffect()` 装载帧数组，
  `UpdateEffect()` 按 fps 逐帧推进（一次性动画停末帧）。

### 14.2 X 蓄力错误根因 —— 姿势被改成举手帧
`PickAnimation()` 里 `cs.nailCharging -> Anim.Charge` 让 X 摆出举手聚气姿势，
但用户要的是"角色没有区别，只是周边泛起蓄力的光芒"。
- 修复：蓄力时不再切动画，角色保持 idle/run/jump 原姿势；
  `UpdateEffect()` 蓄力分支用 `x_charge_fx` 行0粒子 + 行1光球，以角色为中心
  做小半径圆周运动 + 脉冲明暗，模拟"光芒泛起"。释放时只放炮口特效，不改姿势。

### 14.3 默认大黄蜂
新增 `HeroVisualController.Takeover` 开关：false 时不再 `forceRenderingOff`，
Hornet 正常显示；`StartAsHornet` 配置（默认 true）控制初始值。
- `U`（SwitchKey）：首次按下接管为 X，之后 X<->Zero 交接切换
- `F6`（RevertToHornetKey）：交还渲染给 Hornet（不改游戏状态，方便测试对照）

## 15. 移植阶段启动（2026-11-30 上午）

用户要求从"视觉映射"进入真正移植：修贴图、核对原版动画、加伤害系统、预留盔甲。

### 15.1 Zero 挥剑人物消失 —— 根因与修复（关键）
Code Red 的攻击素材分**两层**：
- 身体帧：`Attacks/spr_pla_Zero_swing_1.png`（428x321=4x3 帧 x107，**含完整人物挥剑姿势**）
- 剑光层：`Attacks/Saber/spr_pla_Zero_Saber_swing_1.png`（131x130，**只有绿色半圆剑气，无身体**）
旧代码用剑光层替换整个人偶 → 攻击时人物消失、只剩剑光（用户实机截图确认）。
- 修复：`HeroVisualController` 加第二层 `SpriteRenderer`（_overlayObject，挂在人偶下），
  身体帧 + 剑光层同步播放。因两者帧数不同（swing 身体12帧/剑光8帧），
  按归一化进度映射帧号。缩放补偿 `107/131`。
- 波升剑/雷神掌（Special/Shoot）同样改为身体帧 + 剑光层。

### 15.2 原版动画逻辑核对
从 EntityPlayer_X.tscn 的 SpriteFrames 精确读取帧序列（3x3 图集）：
- `idle` = [0,1,2,1]（有回摆，非顺序播 5 帧）——已修正 RemapFrames
- `idle_shoot` = [0,1,0,0,2,3]（此前正确）
- `idle_charge_shot` = [0,4,5,6,7,7,8,2,3]（此前正确）
- 新增 X 残血待机 `spr_pla_X_idle_low_hp.png`，通过反射读 PlayerData.health/maxHealth，
  血量 <= 50% 且静止时播放（Zero 无此帧，回退 idle）。

### 15.3 盔甲系统预留（先做裸 X）
新增 `ArmorProfile.cs`：`ArmorId` 枚举（None/Falcon/Ultimate）+ `ArmorProfile` 配置
（外观前缀、普通/蓄力倍率、特武开关）+ `ArmorRegistry` 注册表。
当前只用 `None`（裸 X，buster=1x，charge1=2x，charge2=3x），
新增盔甲只需加 profile，不改渲染/伤害代码。

### 15.4 伤害系统（Mono.Cecil 反编译游戏 DLL 得到确切 API）
`Assembly-CSharp.dll` 的 `DamageEnemies` 提供公开注入点：
- `public bool useNailDamage` / `public float nailDamageMultiplier` / `public int damageDealt`
- `public void SetNailDamageMultiplier(float)` / `public int GetDamageDealt()`
攻击组件链：`NailSlash` → `travel`(NailSlashTravel) → `damager`(DamageEnemies)。
新增 `DamageService.cs` + Harmony patch `NailSlash.StartSlash` 后应用伤害：
- X 普通 = SilkBoltDamage(默认6) x3（三连射丝弹）x 盔甲倍率
- X 蓄力 Lv1/Lv2 = 普通 x2/x3（按住 0.4s/0.9s 分级，延迟清零保证判定读到）
- Zero 光剑 = 骨钉 x2（`useNailDamage=true, nailDamageMultiplier=2`）
- Zero 手炮 = 单发丝弹（damageDealt=SilkBoltDamage）
- Zero 特武 = 骨钉 x3；X 特武暂不做（用户要求等盔甲系统）
- 配置项 `Damage:SilkBoltDamage` 可调基准值。

### 15.5 验证状态
- 编译 0 错误 0 警告，DLL 已同步游戏目录（SHA256 一致）
- 新增反编译辅助工具 `tools/InspectGameApi/`（Mono.Cecil，读类型字段/方法）
- 待用户实机验证：Zero 挥剑人物是否还在、X 残血待机、伤害数值是否符合预期

### 15.6 伤害 patch 注入点修正（IL 验证）
反编译 `DamageEnemies.DoDamage` IL 确认伤害管线：
- `useNailDamage=true` → `PlayerData.nailDamage(计算属性) × nailDamageMultiplier`
- `useNailDamage=false` → `damageDealt`
`GetDamageDealt()` 只返回 `damageDealt` 原值。字段方案正确。
但 `NailSlash.StartSlash` Postfix 可能被 PlayMaker FSM 中途重置，
改为 patch `DamageEnemies.TryDoDamage` **Prefix**——每次伤害判定前注入，
只处理 `isHeroDamage=true` 的组件，不影响敌人伤害玩家。
辅助工具 `tools/InspectGameApi/` 支持列类型字段 + dump 方法 IL。

## 16. 重大方向修正：TerraKnight 的真实架构（2026-11-30）

用户指出我对 TerraKnight 的理解太浅。重新深读源码后确认：**之前"视觉映射+数值 patch"的方向是错的**。

### 16.1 TerraKnight 原理（docs/DEVELOPMENT.md 原文）
"只运行空洞骑士一个游戏，通过 BepInEx 插件把泰拉瑞亚的系统**用原生代码实现进去**。"
即：在宿主引擎里重新实现整套游戏系统，宿主只提供场景/地形碰撞/一个被 patch 的 HeroController 载体/HitTaker 扣血通道。
仓库规模佐证：TerraProjectiles.cs 197KB、MeleeHits.cs、TerraMovement.cs 121KB、Items.cs 249KB、LiveWorld.cs 96KB。

### 16.2 它的分层架构（逐层证据）
1. **渲染层**：TerraMod.cs:2736-2740 — Hornet `forceRenderingOff=true`，enabled 留给游戏（与我当前做法相同）。
2. **输入层**：TerraMod.cs:308 `TerraControls.Apply(GameHooks.Input,...)` — 完全劫持宿主 Input，
   宿主攻击键永不触发；攻击由 mod 自己的 TerraKeys/Inventory 驱动。
3. **移动层**：TerraMovement.cs — 泰拉物理常量（JumpSpeed=5.01/JumpHeight=15），patch HeroController 重力/后坐力。
4. **攻击判定层（核心）**：TerraProjectiles.cs — 自研 `Proj` 数据结构 + Spawn/Shoot +
   `Physics2D.OverlapBox` 命中 + 自己的伤害/暴击/穿透/击退，**直接对 HealthManager 扣血，完全不碰宿主 DamageEnemies**。
5. **近战层**：MeleeHits.cs:430 `HitWith()` — 自己算伤害(护甲穿透/暴击/变异)，
   自己构造 `HitInstance` 调 `HitTaker.Hit()`，`Deal()` 处理护甲/击退/无敌帧。全套伤害管线自研。
6. **世界交互桥接**：NailAttackProxy.cs — 造假的 GameObject(tag="Nail Attack", layer=17,
   带 damages_enemy FSM)，让原版罐子/杠杆/吉欧堆能被泰拉武器打中。连道具交互都复刻。

### 16.3 对我项目的结论
当前实现（视觉映射 + patch DamageEnemies.TryDoDamage 改数值）只是最轻量的"套壳"。
正确路线应照 TerraKnight：实现独立战斗系统——X 的 buster 是真投射物、Zero 三段斩有独立判定框、
自己的伤害计算，只在最终扣血处借宿主 HealthManager/HitTaker。
待用户确认后按此方向重构（见后续章节）。

## 17. TerraKnight 式战斗系统落地（2026-11-30 下午）

第 16 节确定方向后，本轮完成从"视觉映射 + 数值 patch"到"自研战斗系统"的实际改造。

### 17.1 新增文件与职责

| 文件 | 职责 |
| --- | --- |
| `DamageService.cs` | 中央伤害解析器：X/Zero 各招式数值 + `Hit()` 构造 `HitInstance` 经 `HitTaker.Hit()` 落地 |
| `BusterProjectiles.cs` | X buster / Zero 手炮的真投射物：纯 C# `Proj` 对象、60Hz tick、OverlapBox 命中、免疫表 |
| `MeleeCombat.cs` | Zero 三段斩独立扇形判定：OverlapBox 粗筛 + 角度精判 + 每段去重 |
| `CombatPatches.cs` | patch `DamageEnemies.TryDoDamage`，接管期间屏蔽宿主原生伤害，避免双重结算 |

### 17.2 关键 API 验证（Mono.Cecil 反编译丝之歌 1.0.30000 DLL）

- `DamageEnemies.TryDoDamage(Collider2D, bool)` 确实存在；`isHeroDamage` 是 **private** 字段 → patch 反射必须带 `NonPublic | Instance`。
- `HitTaker.Hit(GameObject, HitInstance, int recursionDepth)` 存在，第三参数有默认值，两参数调用合法。
- `HitInstance` 含 `IsHeroDamage` / `IsNailTag` / `MagnitudeMultiplier` / `StunDamage` 等字段。
- `HealthManager.evasionByHitRemaining` 为 private **Single** → 命中前反射清零，防止连射/连斩被宿主无敌吞刀。

### 17.3 层号适配（本轮重要修正）

空洞骑士的攻击层号 17 不适用于丝之歌。两处判定系统均改为：
`HitMask = ~0`（全层扫描）+ `GetComponentInParent<HealthManager>()` 组件过滤；
子弹地形碰撞改为"撞到非敌人、非玩家的实体碰撞体即消失"。
这样命中不再依赖任何硬编码层号——玩家自身没有 HealthManager，不会被误伤。

### 17.4 招式映射（最终接线）

| 输入 | X | Zero |
| --- | --- | --- |
| 普通攻击 | buster 投射物，伤害 = 丝弹 × 3 | 三段斩扇形，伤害 = 骨钉 × 2 |
| 蓄力释放 | 蓄力炮投射物，Lv1 ×2 / Lv2 ×3 | 手炮投射物，伤害 = 单发丝弹 |
| 法术键 | 仅特效（特武待盔甲系统完成后做） | 雷神掌大扇形，伤害 = 骨钉 × 3 |

**修复的关键缺口**：此前 X/Zero 蓄力释放只播特效、没有任何伤害判定；本轮补上真投射物发射，
蓄力等级通过 `DamageService.ChargeLevel` 传递，命中后延迟 0.35s 清零以留出读取窗口。

### 17.5 接线与验证状态

- 插件入口在同一常驻宿主上创建 `BusterProjectiles` / `MeleeCombat` 并 `Initialize()`；此前两个单例为 null，攻击不会落地。
- `CombatPatches` 补 `[HarmonyPrefix]`，`TargetMethod()` 明确参数签名，确保 `PatchAll()` 正确识别。
- 编译：0 错误 0 警告；DLL 已同步至 `BepInEx/plugins/megamanx-insilksong/`（SHA256 一致）。
- **待实机验证**：投射物命中扣血、三段斩扇形命中、无双重伤害/完全不扣血、连击不被无敌吞刀。

## 18. 正本清源：从"换皮"彻底重做攻击接管（2026-11-30 下午）

用户实机截图指出：画面里的大月牙是大黄蜂自己的攻击特效，当前效果本质仍是"换皮"。
复盘确认上一轮判断失误：攻击触发仍寄生在宿主 `cState.attacking`，宿主原生攻击照常播放，
自研系统只是叠加特效，且子弹用的是炮口火花帧，看起来根本不是飞行弹体。

### 18.1 宿主攻击链（Mono.Cecil 反编译确认）

```
InputHandler.inputActions.Attack (InControl PlayerAction.IsPressed)
  → HeroController.LookForInput()          ← 读按键，也在这里读 IsPressed
      → HeroController.DoAttack()          ← 攻击总入口
          → HeroController.Attack(dir)
              → NailSlash.StartSlash()
                  → NailSlash.PlaySlash()
                      → tk2dSpriteAnimator.Play(animName)  ← 大月牙就是这里画的
```

### 18.2 本轮重构（TerraKnight 式架空宿主攻击）

1. **新增 `CombatInput.cs`（自研输入层）**：直接读 `InputHandler.Instance.inputActions.Attack/Cast`，
   自己算按下沿/松开沿/按住时长，不依赖宿主 `cState.attacking`（那条路等于跟着大黄蜂画皮）。
   蓄力分级也改由按住时长计算：`>=0.4s=Lv1`、`>=0.9s=Lv2`。
2. **`CombatPatches.cs` 三层屏蔽**（未接管时全部放行）：
   - `[HarmonyPrefix] HeroController.DoAttack` → 接管期间直接短路，宿主不产生攻击状态/月牙/原生伤害；
   - `[HarmonyPrefix] NailSlash.PlaySlash` → 兜底，且把 `mesh.enabled=false`，禁止任何来源的月牙绘制；
   - `[HarmonyPrefix] DamageEnemies.TryDoDamage` → 兜底，屏蔽漏网的宿主玩家伤害。
3. **`HeroVisualController`**：攻击/法术/蓄力全部改读 `CombatInput`；新增 `_attackPoseTimer` /
   `_specialPoseTimer` 自行维持攻击姿势（宿主 cState 已不再亮）；蓄力光芒也改读 `CombatInput.AttackHeld`。
4. **`BusterProjectiles`**：弹体贴图和飞行表现彻底改正 —— 从 `x_buster_intro` 首帧（月牙火花）
   改为 `x_charge_fx` 第 1 行的**独立圆形光球帧**，飞行中逐帧放大（小→大），肉眼可见是一颗能量弹。

### 18.3 状态

编译 0 错误 0 警告；DLL 已同步（SHA256 一致）。
**待实机验证**：月牙是否消失、X 是否发射可见圆形能量弹并扣血、Zero 三段斩判定与伤害、是否出现双重伤害或完全不扣血。

## 19. 攻击输入丢失的根因与修复（2026-11-30 12:15）

用户录屏复测反馈："X 攻击时完全没有任何东西；看到的光球是丝之歌自己的蓄力特效。"
逐帧分析录屏确认：X 的攻击边沿从未触发，只有宿主的 nailCharging 蓄力光球。

### 19.1 根因（输入采样时序）

`CombatInput` 原本在自己的 `MonoBehaviour.Update()` 里采样按键。
但宿主 `HeroController.LookForInput()` 读到攻击后会调用 `ClearActionsInputState()`
→ `PlayerActionSet.ClearInputState()` 清掉所有按键状态。MonoBehaviour.Update 执行顺序
在宿主之后，导致**按下沿（仅一帧）被清掉，永远读不到**；而蓄力是持续按住跨多帧，
`IsPressed` 仍能读到 —— 正好解释"蓄力有、攻击没有"。

### 19.2 修复

1. 采样改由两个 Harmony patch 驱动，抢在宿主清状态之前：
   - `Patch_CombatInputSampling`：`InputHandler.Update` 的 Postfix；
   - `Patch_CombatInputSamplingLookForInput`：`HeroController.LookForInput` 的 Prefix（双保险，宿主每次读攻击必经此处）。
   - `SampleInternal` 用 `_prevAttack/_prevCast` 去重，重复采样不产生重复边沿。
2. 新增屏幕诊断 HUD（`CombatInput.OnGUI`）：实时显示 `sample / atkHold / atkDown 次数 / castDown 次数 / charge 时长`，
   实机一眼确认输入层是否接通。配置 `ShowDebugHud=false` 可关闭。
3. 对照参考视频 BV1Sr421g7FJ（Code Red X7 演示 3:29-4:09）：X 发射**清晰可见的圆形能量弹**、
   命中产生橙色爆炸。确认"真投射物 + 命中特效"方向正确；本 mod 弹体用 `x_charge_fx` 光球帧飞行逐帧放大。

### 19.3 状态

编译 0 错误 0 警告，DLL 已同步（SHA256 一致）。
**待实机验证**：看诊断 HUD 的 `atkDown` 是否随按键递增；X 攻击是否发射可见弹体；月牙是否消失。

## 20. 双采样点互相覆盖边沿的修复（2026-11-30 12:20）

用户复测：`atkDown` 递增、`sample=True`，但 X/Zero 连攻击姿势都没有了。
这说明输入采样已接通，问题在边沿信号的传递。

### 20.1 根因

上一轮加了两个采样点（InputHandler.Update Postfix + LookForInput Prefix）。
`SampleInternal` 用覆盖式赋值 `AttackPressed = attackDown`：
- 第一个采样点检测到按下沿 → `AttackPressed=true`、`_prevAttack=true`；
- 第二个采样点同一帧再跑，`attackDown = attack && !_prevAttack = false`
  → 把 `AttackPressed` 覆盖回 false。
- `atkDown` 计数在第一次已 +1（所以递增），但 LateUpdate 消费时边沿已被清掉 → 无攻击姿势。

### 20.2 修复

1. **粘滞边沿**：`AttackPressed/AttackReleased/CastPressed` 只在检测到沿的那一帧置 true，
   平时不写回 false；持续状态 `AttackHeld/CastHeld` 仍直接覆盖。
2. **显式清除**：新增 `CombatInput.ClearEdges()`，由 `HeroVisualController.LateUpdate`
   的 `finally` 块在处理完输入后统一清零，进入下一帧。
3. 诊断 HUD 的累计计数不受清除影响，仍可判断输入是否接通。

### 20.3 状态

编译 0 错误 0 警告，DLL 已同步（SHA256 一致）。动画映射已核对无误
（X Shoot→idle_shoot.png、Zero Attack→swing_1.png 素材齐全）。
**待实机验证**：攻击姿势是否恢复、弹体是否发射、月牙是否消失。

## 21. 回归源码：Code Red 攻击架构的完整真相（2026-11-30 12:25）

用户反馈"没有任何进展，去看原项目代码，不要猜"。完整通读 Code Red 源码后，
确认我之前的实现方向与真实架构存在**结构性偏差**。此节为对照基准，后续按此对齐。

### 21.1 Code Red 的攻击系统（源码逐条）

**这是 Godot 项目，不是 Unity mod。** 三个角色是三个独立场景/节点，各自带完整的状态机、
动画播放器、武器管理器、Hitbox。攻击不是"读状态模拟"，而是：

1. **输入层**：武器管理器自己的 `_unhandled_input(event)` / `_physics_process` 直接响应
   `Input.is_action_pressed("fire")` / `is_action_just_pressed("fire")`（Entity_Player_X_Weapon_manager.gd:60-134、
   Entity_Player_Zero_saber_manager.gd:32-112）。**与角色状态机并行，不寄生于 cState**。
2. **X 开火**（X_Weapon_manager.gd:217-290 `fire_shot`）：
   - `Assets.PROJ_X_BUSTER_1/2/3.instance()` 实例化真正的投射物节点；
   - 设 `bullet.BulletDire = PlayerDirection`，位置 = `projectile_spawn_point`；
   - `weapons[0].projectile_spawner.add_child(bullet)`；
   - `emit_signal("fire_shot")` → 动画脚本 `idle_shoot`（Entity_Player_X_animation.gd:182）；
   - 同时启动 muzzleflash 动画、音效、voice。
3. **投射物**（ProjectileBase.gd）：Area2D + 自带 Hitbox，`_physics_process` 里按
   `projectile_speed * delta * 66 * BulletDire` 自主飞行；命中由 Godot 碰撞信号
   `damage_dealt` 扣血（`EntityBase.gd:73-110`）；有 impact FX / 爆炸 / 穿透 / lifetime。
4. **Zero 挥剑**（Zero_saber_manager.gd:187-260 `_do_attack`）：
   `saber_animator.play("Saber_1/2/3")` + **启用一个真实的 Hitbox 节点**（`set_deferred("disabled",false)`），
   每段设置不同 `damage`（4/6/4）、`hitbox_name`、`linger_frames`、`combo_value`；
   连段靠 `current_attack` 状态机推进（Saber_1→2→3）。
5. **伤害落地**：`Hitbox`（hitbox.gd, Area2D）碰撞到敌人 Hurtbox → emit `damage_dealt`
   → `EntityBase._on_Hurtbox_area_entered` → `receive_damage()` 扣 hp。
   **没有"构造 HitInstance 调宿主 HitTaker"这种事——那是空洞骑士侧的做法。**

### 21.2 我当前实现的结构性偏差

| 维度 | Code Red（正确） | 我当前（偏差） |
| --- | --- | --- |
| 输入 | 独立输入管理器直接响应 fire 键 | 读宿主 `InputHandler.inputActions` + Harmony 抢时序（复杂且脆弱） |
| 投射物 | 独立节点，自带 Hitbox，自主飞行+碰撞 | 纯 C# 对象 + OverlapBox + 借宿主 HitTaker 扣血 |
| 攻击动画 | 开火发信号 → 动画脚本切帧 | 自己维护 `_attackPoseTimer` 计时器模拟 |
| 命中特效 | 投射物 prefab 带 impact FX / 爆炸 | 无 |
| 连段 | `current_attack` 状态机 | `_comboStep` 时间戳判断 |

### 21.3 实机录屏复核（mm2 视频）

- f19-f24：红色 Zero 头顶有白/绿色月牙，但**没有任何人物挥剑姿势、没有能量弹**；
- 左上角仍有绿色诊断 HUD；
- 说明：攻击特效是 `SpawnEffect` 自己播的，但**攻击动作与投射物仍未真正联动**。

### 21.4 下一步方向

放弃在宿主 FSM 缝隙里"读状态模拟"，改为 Code Red 式：
**独立输入 → 独立攻击对象（投射物/Hitbox）→ 自主飞行与碰撞 → 伤害落地 → 发信号驱动动画**。
在 Unity 侧对应：单独的攻击组件直接读按键、生成带碰撞的投射物 GameObject、
用 `HitTaker.Hit` 落地伤害、用事件驱动人偶切攻击帧；不依赖宿主 `cState.attacking`。

## 22. 推倒重来：按 Code Red 架构重写（2026-11-30 12:35）

用户选择"推倒重来，照源码重写"。彻底删除脆弱的宿主输入时序逻辑，改为分层架构。

### 22.1 删除的东西

- `CombatPatches` 删掉两个输入采样 patch（`Patch_CombatInputSampling` /
  `Patch_CombatInputSamplingLookForInput`）——不再抢宿主清输入时序。
- `HeroVisualController.HandleMoveInput` 整个删除——渲染层不再每帧读输入模拟攻击。
- `CombatInput` 不再读 InControl，改用 Unity `Input.GetKey(J/K)` 直读。

### 22.2 新的分层（严格对齐 Code Red）

| Code Red | 本项目 Unity 对应 |
| --- | --- |
| `_unhandled_input` 读 fire 键 | `CombatInput.Update()` 读 J/K（独立，不碰宿主） |
| 武器管理器决定招式、生成投射物 | `CombatManager.Update()`： AttackPressed→fire_shot / 蓄力→各级炮 / Zero→三段斩 |
| `emit_signal("fire_shot")` 驱动动画 | `HeroVisualController.FireShot/FireSaber/FireChargedShot/FireSpecial` 事件方法 |
| ProjectileBase（Area2D+Hitbox 自主飞行） | `BusterProjectiles`（纯 C# 投射物 + OverlapBox + DamageService） |
| Hitbox → damage_dealt → receive_damage | `MeleeCombat` 扇形判定 → `DamageService.Hit()` → `HitTaker.Hit()` |
| saber_animator.play("Saber_1/2/3") | `FireSaber(step)` 装载身体帧 + 剑光层 |

### 22.3 宿主攻击屏蔽（保留 3 个 patch）

- `Patch_SuppressVanillaAttack`：短路 `HeroController.DoAttack` —— 宿主不攻击、无月牙；
- `Patch_SuppressNailSlashVisual`：短路 `NailSlash.PlaySlash` + mesh.enabled=false —— 月牙不显示；
- `Patch_SuppressVanillaDamage`：屏蔽漏网宿主伤害 —— 防双重结算。

### 22.4 按键

- **J** = 攻击（X buster / Zero 三段斩）；**K** = 特殊（Zero 雷神掌 / X 特武占位）；
- U = 接管/X↔Zero 切换；F6 = 交还 Hornet。按键可在 CombatInput 字段改。

### 22.5 状态

编译 0 错误 0 警告，DLL 已同步（SHA256 一致）。
**待实机验证**：J 攻击是否触发 X 射击/Zero 挥剑姿势、是否发射可见弹体、月牙是否消失、敌人是否扣血。

---

## 23. 日志铁证 + 录屏逐帧：不是换皮，是三个具体故障（2026-11-30）

用户反馈"完全没变化、还键位冲突、重新开始"。本轮不再猜架构，先用三方证据对齐。

### 23.1 BepInEx 日志铁证（逻辑确实在跑）

```
DamageService initialized. SilkBolt=6
CombatInput initialized. Attack=J, Special=K
BusterProjectiles initialized. boltFrames=7
[MMX] Attack DOWN count=1..18
Buster shot: from=(102.38, 39.26) dmg=18 dir=-1   （×18）
Switch complete. Active=Zero
Saber cut: r=1.5 arc=[-20,70] dmg=26 facing=-1
[MMX] Zero saber step=0/1/2
```

结论：mod 加载正常、X 开火 18 次、Zero 三段斩全触发、切换成功、**0 报错**。
但**没有任何 `Hit:` 日志** → 命中从未落地。架构与逻辑没问题，故障在可见性/命中/键位。

### 23.2 反编译核对：patch 目标签名全部正确

用 `InspectGameApi`（Mono.Cecil）核对丝之歌 1.0.30000：
- `HeroController.DoAttack()` — private, 无参 ✓
- `NailSlash.PlaySlash()` — private, 无参 ✓
- `DamageEnemies.TryDoDamage(Collider2D, bool)` — ✓

三个 patch 目标存在且签名匹配，屏蔽是生效的 → "月牙还在"不是 patch 没打上。

### 23.3 录屏逐帧（PixPin_2026-11-30_12-25-10.mp4）

抽帧确认：角色贴图**正确切换**了（蓝 X / 红 Zero），但：
- X 攻击**画面上从没出现子弹**；
- 全程没有伤害数字/命中反馈；
- 出现的白绿色月牙实为 Zero 的 `zero_saber_slash` 特效或攻击瞬间残影。

### 23.4 宿主默认键位真相（InControl.Key 枚举反解）

```
Z=跳  X=攻击  C=冲刺  A=法术  D=梦钉  S=超冲
F=快速施法  V=嘲讽  I=地图  M=地图页  J=日志  Q=工具  T=任务  Tab=快速地图
方向键=移动
```

旧版默认 `U`=切换（U 在部分改键里被占）、`J/K`=攻击/特殊 → J 撞"日志"、K 常被人改键占用。
**这就是"键位冲突"的根因。**

### 23.5 本轮精准修复

1. **键位全部改为 BepInEx 可配置**（Combat 组）：
   - 攻击=**G**、特殊=**H**、切换=**B**、交还 Hornet=**N**（宿主默认完全不占用，笔记本也有）。
   - HUD 显示当前键位，不再写死 J/K/U/F6。
2. **子弹不可见** → `BusterProjectiles.Shoot` 不再写死 `sortingLayerName="Player"`：
   改为继承宿主 `MeshRenderer.sortingLayerID`，`sortingOrder=mesh+5`；`color=Color.white` 确保非透明。
3. **子弹瞬间判死** → 命中检测前的"地形 OverlapBox 全层扫描"在生成点（角色碰撞盒内）几乎必然误杀：
   加 `KillOnTerrain=false` 调试开关默认关闭，子弹保证飞完整个生命周期。
4. **命中诊断**：Buster 每 20 tick / 命中时打印 overlaps 数与 HealthManager 名；
   Melee sweep 扫到碰撞体时打印 HM 数；`DamageService.Hit` 前后有 `Hit:` 日志。

### 23.6 状态

编译 0 错误 0 警告；DLL 已同步，SHA256=`2508b1ab...`（两端一致）。
**待实机验证**：G 攻击是否出现可见弹体、B 切换、日志是否出现 `Buster tick=... overlaps=N` 与 `Hit:`。
下一步若 overlaps 一直为 0 但场景里有敌人 → 查 HealthManager 所在层与 ContactFilter layerMask。

---

## 24. 用户批评"素材是自己猜的"——用源码逐项核实（2026-11-30）

用户指出：我没真正看过洛克人原版，素材是猜的。**这个批评成立**，本轮停止辩护，逐项对照 Code Red 源码与官方 demo。

### 24.1 看了用户给的 B 站 demo（BV1Sr421g7FJ 3:25-4:12）

用 yt-dlp 下载 720p 片段抽帧确认：原版 X 是蓝色装甲、Zero 红色；
X 普通弹是**橙黄色横向能量弹**，蓄力是**绿色光球**在角色周边变大；
说明板原文："The X-buster can be charged... let go to release a powerful shot"。

### 24.2 从源码挖出的硬事实（不再是猜）

| 项 | 源码位置 | 真相 | 我之前的错误 |
| --- | --- | --- | --- |
| X 一级弹 | `proj_x_buster_level_1.tscn` | `sprites/projectile/x_buster_level_1.png`，16x8×5帧，速度7，橙黄横向弹 | **用 x_charge_fx 绿光球冒充子弹** |
| X 二/三级弹 | `proj_x_buster_level_{2,3}.tscn` | level_2 32x18×4帧 / level_3 64x32×5帧 | 完全没实现分级弹 |
| Zero 手炮 | `proj_z_buster.tscn` | `Player/Zero/spr_proj_player_Z_buster.png` 120x30 | 复用 X 弹 |
| 蓄力阈值 | `Entity_Player_X_Weapon_manager.gd:45` | `charge_threshold=[0.5, 1.7, 3]` 秒 | 自拍 0.4/0.9 |
| 蓄力视觉 | 同上 + 动画脚本 | `Charge_fxs` 节点 Level_2/3 光球，角色姿势不变 | 方向对（光球环绕），但阈值错 |
| X 待机帧 | `EntityPlayer_X.tscn` SpriteFrames | idle=[261,262,263,262], idle_shoot=[306,307,306,306,308,309] 等 | RemapFrames 已照此写，正确 |
| X 调色板 | 主角 Sprite material=SubResource(598) | standard+(0.004,0.707)；但索引图 g={0,80,170,255} 正好映射标准四行，我用的 (0.007,0.054) 也能落入正确行 | 曾误判为错误，核实后不改 |

### 24.3 本轮修正

1. `bake_sprites.py` FX_FILES 增加 x_buster_l1/l2/l3、z_buster 四个**原版弹体素材**。
2. `BakedSpriteSheet.GetProjectileFrames()`：按源码 tscn 的 region 精确取帧（Godot Y 翻转），
   不再用整图均分的错误切法。
3. `BusterProjectiles`：改为加载三级真弹 + Z 弹，`Shoot(level)` 按等级选素材，
   删除 `_boltFrames` 绿光球；`ShootZ()` 用 Zero 真弹。
4. `CombatInput.LevelFromSeconds`：阈值改 0.5/1.7（对齐原版）。
5. 验证：按源码 region 切出的 5 帧均有效，avgRGB≈(236~242, 191~220, 114~155) 橙黄色，
   确认是原版弹体而非光球。

### 24.4 状态

编译 0 错 0 警；DLL 同步 SHA256=`059ba026...` 两端一致。
**待实机**：G 攻击应出现橙黄横向弹（不是绿球），蓄力 0.5s/1.7s 分级。

### 24.5 动画帧表核对结论

- X：RemapFrames 的 idle=[0,1,2,1]、shoot=[0,1,0,0,2,3]、charge_shot=[0,4,5,6,7,7,8,2,3]
  与 EntityPlayer_X.tscn SpriteFrames 的 SubResource region 逐一对照**一致**，非猜测。
- Zero：Raijinshou 14 帧、三段斩身体帧/剑光层分离，GetFramesByFile 顺序切片与源码帧序一致。
- 结论：动画帧表本身没问题；真正错的是**子弹素材用了蓄力光球**（已修）与**蓄力阈值**（已修）。

---

## 25. 第二轮原版对齐：位置 / 动画速度 / 连按定格（2026-11-30）

用户实机反馈三个问题，本轮全部从 Code Red 源码挖参数后精准修，不再拍脑袋。

### 25.1 子弹/光剑相对位置错误

源码铁证（Godot 像素，X 角色碰撞盒 34x46px，extents=17,23）：
- X 枪口 `Projectile_Spawn_Point = (22, -7)` → 身前 22/34、上方 7/46。
- Zero 光剑 `Saber_hitbox/CollisionShape2D.position = (38, 1.25)`，
  shape extents=(15.5,22.5) → 身前 38/34、略下方。

旧代码把两者都放在碰撞盒正中 → 子弹从身体里冒出、剑光贴身。修正：
- `CombatManager`：hand/saberPivot 按原版比例换算 + 按朝向翻转。
- `MeleeCombat.BeginComboStep/BeginSpecial` 半径按角色宽度 bodyW 缩放。
- `HeroVisualController.UpdateEffect`：特效位置按角色选原版偏移（0.647 vs 1.118 身位）。

### 25.2 蓄力炮颜色错误

源码铁证：`EntityPlayer_X.tscn` Charge_fxs 节点 `material = SubResource(612)`：
```
frame_count=(9,3), frame_coordinate=(0.007, 0.054), palette=color_pallete_x_fx.png
```
`bake_sprites.py` 旧写 `(0.92, 0.056)` → 烘焙成橙色 (232,176,72)；
源码值 → 蓝色 (48,88,200)。已改并重烘焙；从 DLL 里抠出 504x150 资源验色确认为蓝色。
同时蓄力两档 FX 按源码改成 Level_2=第0行 / Level_3=第1行、speed=36fps。

### 25.3 行动动画与移动速度视觉不一致

源码实测 SpriteFrames 的 speed（之前是拍的）：
| 动画 | 源码 X | 源码 Zero | 旧值 |
| --- | --- | --- | --- |
| Run | 24 | 24 | 14 |
| Jump | 20 | 18 | 10 |
| Falling | 20 | 20 | 8 |
| Dash | 16 | 16 | 18 |
| idle | 5 | 4 | 8 |
| idle_shoot | 12 | — | 14 |
| idle_charge_shot | 16 | — | 10 |
| Damage_light | 30 | 18 | 8 |

`Anim.Fps` 全部改为源码值。

### 25.4 快速连按帧定格

根因：`IsOnce` 动画的 `_frameFloat` 被 clamp 在末帧；`_currentAnim` 不变时
`ResetAnimation()` 不触发 → 连按几次后人物卡在最后一张姿势帧。
修正：新增 `RestartPose()`，在 FireShot/FireChargedShot/FireSaber/FireZBuster/FireSpecial 里重置帧号。

### 25.5 状态

编译 0 错 0 警；DLL 同步 SHA256=`6a4741bb...` 两端一致。
待实机：子弹从枪口出、剑光在身前、蓄力蓝光、跑动脚频匹配、连按不卡帧。

---

## 26. 第三轮：截图逐项对齐 + 帧表索引纠错（2026-11-30）

用户三张实机截图 + 新 demo BV1RA41127HT。本轮从源码逐项核对，并纠正上轮我犯的索引错误。

### 26.1 子弹/剑光尺寸位置（截图1、2）

- 子弹缩放旧代码硬编码 1.8/2.0/2.2，与角色实际渲染尺寸完全脱节 →
  改为复用 `HeroVisualController.CharacterScale`（同一套像素图集，弹体 16px / 角色 46px）。
- 枪口偏移按源码 `(22,-7)px / 34x46px` 角色碰撞盒换算（上轮已做，本轮配套 scale）。
- Zero 剑光：源码 `_on_Hitbox_damage_dealt` 证明 `PAR_SLASH_STANDARD` 只在**命中敌人时**
  生成，位置=剑击盒与敌人中点。旧代码挥剑就无条件放 → 改为 `SaberHitEffect()` 命中回调。
- 特效缩放同样复用 CharacterScale。

### 26.2 二段蓄力颜色（截图3）

- 截图3 黄绿粉球 = `x_buster_l3.png` 原色（P模式调色板含 155,28,114 粉紫）——是发射后的三段弹，
  不是蓝色蓄力光球。源码确认 charge1→BUSTER_2(绿)、charge2→BUSTER_3(黄绿)，映射本就正确。
- 真正错的是蓄力**过程**特效：旧代码让光球绕角色转圈 + 固定 0.7 缩放，
  源码 `Charge_fxs` 是挂在 Sprite 下的固定 AnimatedSprite。
  → 改为固定在枪口位置、随蓄力 0→1.7s 由小变大、按等级选 Lv2/Lv3 帧行、36fps。

### 26.3 走路/待机动画（截图反馈4）——含上轮索引错误纠正

从 EntityPlayer_{X,Zero}.tscn 的 SpriteFrames + AtlasTexture region 解出真实帧序列。
**关键**：索引必须按每张图集自己的列数算（Slice 用 tex.width/fw）：
- X: idle.png=3列、idle_shoot.png=3列、running.png=6列、jump/falling=3列、dash.png=4列
- Zero: 图集=4列

| 动画 | 真实帧索引 | 上轮我写的（错） |
| --- | --- | --- |
| X Run | [2..15]（6列） | ✓ 对 |
| X idle_shoot | [0,1,0,0,2,3]（3列） | [0,1,0,0,2,6] ✗ |
| X jump/fall | [0,1,2,3]（3列） | [0,1,2,6] ✗ |
| X charge_shot | [0,4,5,6,7,7,8,2,3]（3列） | [0,7,8,12,13...] ✗ |
| Zero idle | [0,4,8,8,4,0]（4列） | [0,1,2,2,1,0] ✗ |
| Zero Run | [8,12,1,5,9,13,2,6,10,14,3,7,11,15] | [2..13] ✗ |

已全部改正。验证各图集 last-non-empty 索引均覆盖所用最大值，Slice 剔除尾部空帧不影响。

### 26.4 走路抖动/模糊（反馈5）

根因：每帧用 `col.bounds.size.y` 重算 scale，碰撞盒在跑动动画里周期性微小伸缩 →
人偶 scale 逐帧抖动。改为 `_stableScale` 首次采样后缓存（切换角色时重置），
脚底位置也改用 `transform.position - stableBodyH*0.5` 避免 bounds.min.y 抖动。
纹理过滤本就是 FilterMode.Point，排除模糊源。

### 26.5 状态

编译 0 错 0 警；DLL 同步 SHA256=`ea19c85a...` 两端一致。

---

## 27. 第七轮修正——源码硬解析纠错（2026-11-30 15:30）

用户反馈：X 子弹/蓄力位置偏、Zero 攻击特效错、待机混入残血帧、角色浮空、
移动攻击特效错、键位要换回早期。本轮不再靠肉眼推算帧索引，写了
`tools/parse_tscn_anims.py` 直接解析 Code Red 的 .tscn SpriteFrames → AtlasTexture region。

### 27.1 上一轮的关键纠错（重要）

`parse_tscn_anims.py` 输出证明 **26.3 节的 Zero idle 结论写反了**：
- Zero `idle` 真实 region = (0,0)(107,0)(214,0)(214,0)(107,0)(0,0)
  → 4 列图集索引 = **[0,1,2,2,1,0]**
- 26.3 写的 `[0,4,8,8,4,0]` 中索引 8 = 图集第 2 行 = **idle_Low 白色残血帧**，
  正是用户截图"待机画面把残血动画帧加进去了"的根因。
- Zero `idle_Low` 真实 = [5,6,9,9,6,5]（已一并实现 IsLowHealth 路径）。
- 已修正 `RemapFrames`，并新增 `GetSaberBodyFrames()` 按源码取三段斩身体帧
  （Saber_1=[1..10] 跳过索引 0 收剑帧，Saber_2=[0..9]，Saber_3=[0..9,10,12]）。

### 27.2 Zero 剑光层错位

源码里身体帧(107px)与剑光层(131px)挂在同一个 Sprite 坐标系、无额外缩放节点。
旧代码用 107/131=0.817 缩小剑光层 → 剑光比身体小一圈且与挥砍错位。
改为 localScale=Vector3.one，按身体帧进度映射到剑光帧同步播放。

### 27.3 浮空根因

`HeroController.transform.position` 不是碰撞盒中心。旧代码
`脚底 = transform.position.y - bodyH/2` 把人偶整体抬高 → 浮空（用户截图3）。
改为首次缓存 `col.bounds.min.y - transform.position.y` 的真实偏移，
每帧 `脚底 = transform.position.y + 缓存偏移`，既贴地又不引入 bounds 逐帧抖动。
切角色时重置缓存。

### 27.4 位置基准统一

- 蓄力特效：源码 `Charge_fxs` 挂在 Sprite 节点下（Sprite.position=(-1,-3)），
  即碰撞盒中心附近，**不是枪口**。旧代码放枪口(22,-7)导致光圈偏右偏上 → 改为中心+(-1,3)px。
- 子弹枪口(22,-7)：相对角色根节点=碰撞盒中心，当前 CombatManager 换算保持不变，
  加诊断日志打印 from/center/bodyW/bodyH/facingRight 供实机核对。
- 移动攻击特效：炮口火花旧代码用 dir*fxScale 水平镜像，转向时特效横跳 →
  改为恒正 scale，位置已含 dir 偏移即可指向前方。

### 27.5 键位与功能

按用户习惯改回早期键位：**J=攻击 / K=特殊(暂时禁用) / U=切换 / F6=交还 Hornet**。
按用户要求先禁用 H/K 特殊功能，专注普通攻击（CombatManager 特殊键分支注释）。

### 27.6 状态

编译 0 错 0 警；DLL 同步 SHA256=`c5bea99c7478fb300c0bb2737112532ddf7b5c5742ff4332cec1cf97f75d43c9` 两端一致。

---

## 28. 第八轮——视频实机核对 + 键位冲突根因（2026-11-30 15:46）

用户提供测试视频（前 X / 后 Zero）+ 截图，反馈 5 点。用 ffmpeg 抽帧 +
PIL 颜色定位角色，逐帧核对，不再猜。

### 28.1 键位冲突的真正答案（用户提问：为何 TerraKnight/小骑士mod 不冲突）

读本地 refs/KnightInSilkSong/KIS/KnightInSilksong.cs:81,325 与
Patches/PatchKnight/PatchHeroController.cs:30-40：
- 小骑士mod 只有 1 个 F5 切换键；攻击/跳/冲刺**全部复用宿主原生输入**。
- 它 Harmony Patch 宿主 `HeroController.Attack()`，在 Prefix 里接管逻辑，
  玩家按丝之歌原生键 → 宿主调用 Attack() → mod 接管。零冲突。
- 我之前方向反了：短路 DoAttack 却另起 J 键 → 必然与宿主习惯割裂。

修正：攻击键改回丝之歌原生 **X**（CombatInput 另默认支持鼠标左键）。
宿主 DoAttack 已短路，X 不会再触发大黄蜂攻击 → 与小骑士mod同理零冲突。
切换 U / 交还 F6 仍是 mod 特有键（丝之歌无对应动作，无法复用）。

### 28.2 视频铁证逐项

- 子弹：角色朝右时子弹从胸口冒出。根因是子弹用 `col.bounds.center`、
  人偶用 `transform.position + footOffset`，两个基准不重合。
  → 新增 `HeroVisualController.CharacterCenterWorld`，子弹/特效统一用它。
  炮口比例按实测手套像素(x=69/108)改为 16/34（原 22/34 偏前）。
- 子弹叠成一串：连按时每帧刷弹 + 速度偏慢。→ 加 0.18s 射击冷却，速度 11→18。
- 蓄力动作丢失：FireChargedShot 只放特效不设姿势；PickAnimation 刻意跳过 charge。
  → 蓄力 Lv1+ 切 idle_charge_shot 帧；释放时装 9 帧集气炮 + 保持 0.42s。
- Zero 行走错乱：源码 Run region 按 4 列换算 = [2..15] 连续 14 帧，
  上一轮写的 [8,12,1,5,...] 是错乱序列 → 已改。
- Zero 剑光飘头顶：攻击帧 pivot=0.18 与身体帧 0.26 不同，叠加错位。
  源码两者挂同一 Sprite 坐标系 → 统一 FootPivotY。

### 28.3 状态

编译 0 错 0 警；DLL 同步 SHA256=`a66f7b052194e8f16c346050af5e9a0b0f6497310c1230fcfdb398c7bcdfa506` 两端一致。

---

## 29. 第九轮——分状态动画 + 源码剑光层真相（2026-11-30 16:20）

用户反馈 5 点：①子弹位置仍错 ②Zero 高速连点鬼畜/不流畅 ③跳跃鬼畜（要求看源码）
④移动/跳跃攻击贴图错 ⑤冲刺效果错（要求看源码）。给测试视频 PixPin_16-07-36.mp4。

### 29.1 源码动画全景（parse_tscn_anims.py 全量导出）
Code Red 的 SpriteFrames 每个动作都有**按状态区分的专属帧**，我们之前全用 idle 一套：
- X: Run_shoot(14,fy324-540)/Jump_shoot(4)/Falling_shoot(4)/Dash_shoot(2)/Dash_start(3)/Dash_skid(7)
- Zero: Air_slash(7)/Dash_Slash(7)/Dash_in(3)/Dash_Loop(3)/Dash_skid(6)/3_hit_combo(21)
按 region 精确换算索引（每张图集列数不同：running=6列、jump/falling=3列、dash=4列、
Zero dash=5列、Zero air_slash=65x82），全部写入 RemapFrames + TryMapFile。

### 29.2 剑光双重叠加根因（重大纠错）
生成身体帧/剑光层对照拼图证明：Zero 身体帧 swing_N **自带金色剑气**。
再 grep 源码 saber_manager.gd + 全仓库：`saber_sprite.visible = true` **从未出现**——
独立剑光层 Saber_Content/AnimatedSprite 是隐藏的遗留节点，真正可见的是
saber_animator 驱动的身体帧。我们叠加 Saber overlay → 金色+绿色双重月牙、飘头顶
（用户多轮反馈）。已用 `#if SABER_OVERLAY_ENABLED` 彻底禁用独立剑光层。

### 29.3 子弹位置根因
旧代码用碰撞盒宽度比例 bodyW 换算枪口，但丝之歌碰撞盒单位 ≠ Godot 34px，
且人偶用 transform+脚底偏移基准 → 两者不重合。新增 HeroVisualController.MuzzleWorld()，
用精灵实测像素偏移（X 手套 x=69/108，中心 54，枪口 = +15px）、CharacterScale 换算，
与人偶渲染完全同一坐标系。CombatManager 改用它。

### 29.4 连击鬼畜根因
源码 Can_Combo（saber_manager.gd:19/195）：出招即 false，播到取消帧才 true。
我们缺此门控，高速连点每次 RestartPose → 从头播 → 鬼畜。新增 _comboLockUntil（0.26s）
模拟门控，窗口内点下一次推进下一段 Saber_2/3，超时从头。

### 29.5 跳跃鬼畜根因
vel.y 在顶点附近正负抖动，旧阈值 0.05 导致 Jump/Fall 每帧横跳。加迟滞：
上升 >0.5 才 Jump、下落 <-0.5 才 Fall，中间保持当前动画。

### 29.6 冲刺三段
源码 X Dash_start(40fps)→Dash(16fps)→Dash_skid(24fps)、Zero 对应 Dash_in/Loop/skid。
新增 _dashPhase 状态机（起手/持续/收尾），落 dashing 时播完 skid 收尾帧。

### 29.7 状态
编译 0 错 0 警；DLL 同步 SHA256=`b8da1fa8707dbd942ab9d8fe5e2da93a23e86dda68b9d87b7488040dd15b78ae` 两端一致。

### 29.8 补充纠错——Zero 跳跃帧表（16:28）
核对源码发现 Zero 跳跃也错：旧代码 Fall 用 Doublejump.png、Jump 未 remap（播整张16帧）。
源码 Zero Jump = Jump.png row0 [0,1,2,3](speed18)、Fall = Jump.png row1 [4,5,6,7](speed24)。
新增 Anim.ZeroJump/ZeroFall 常量 + 专属映射，PickAnimation 按角色选用。
最终 SHA256=`4ac3a77f3c5c2131f2d15cf861bd68dd190bf7237beeed9d580393551be9f9e8`。

---

## 30. 第十轮——源码动画系统完整纠错（2026-11-30 16:40）

用户反馈"大量错误"：①子弹位置仍错+Zero光剑消失 ②行走攻击鬼畜/冲刺/跳跃 ③Zero跳跃攻击贴图错 ④键位非丝之歌原生。新视频 Hollow Knight Silksong 16-30-08.mp4。

### 30.1 上一轮的四个根本性错误（本轮全部推翻）

本轮完整读了 saber_manager.gd(484行)、Zero_animation.gd、Weapon_manager 的 tscn 动画轨道，
不再靠部分 grep 下结论：

1. **剑光层根本不是死代码**：EntityPlayer_Zero.tscn 的 Saber_1/2/3 动画轨道明确有
   `Saber_Content/AnimatedSprite:visible` times=[0,0.033] values=[false,true]，
   `...:animation` values=["3_hit"]。visible 由 AnimationPlayer 轨道设置，不写在 .gd 里——
   上一轮"grep visible=true 全仓库无结果→判定隐藏"是错的。用 #if 禁用直接导致光剑消失。
2. **三段斩素材全错**：源码 Saber_1/2/3 身体动画都是 `3_hit_combo`(spr_pla_Zero_3_hit.png,21帧)，
   剑光都是 `3_hit`(spr_pla_Zero_Saber_3_hit.png,22帧)，靠 frame track 分段：
   Saber_1=[0..6]/[0..6]、Saber_2=[7..14]/[7..14]、Saber_3=[15..20]/[15..21]。
   上一轮拆成 swing_1/2/3 三个独立图集——源码攻击时根本不播 swing_N。已改：
   新增 GetSaberComboOverlay(step) + ComboBodyRanges/ComboSaberRanges。
3. **X dash 图集列数错**：dash.png 是 4列(432/108)，上一轮按 6 列算出 DashStart=[8,9,9]、
   DashSkid=[12,13,15,14...]，整体错一行。源码真实：DashStart=[0,1,1]、DashSkid=[4,5,7,6,6,6,7]。
4. **Zero 跳跃帧错**：Fall 是 5帧[4,5,6,7,8]（上一轮写成4帧[4,5,6,7]）；
   且源码 Jump/Fall 播完转 Jump_Loop[2,3]/Fall_Loop[5,6,7,8]（EntityPlayer_Zero_animation.gd:62-67），
   上一轮完全没有 loop 收尾。已加 Anim.ZeroJumpLoop/ZeroFallLoop + _airPhaseTimer 转场。

### 30.2 行走攻击鬼畜根因

frames 用 _comboFrames（射击帧），但 fps 用 _currentAnim（Run=24），帧序列被 2 倍速播放；
且 _attackPoseTimer(0.30s) 与 _comboFramesTimer 时长不同，一个归零另一个还在→帧源/帧率错配。
已加 `_comboAnim` 字段，覆盖期间 fps 与 IsOnce 都跟随实际覆盖动画，两个计时器统一时长。

### 30.3 Zero 跳跃攻击贴图错根因

TryFrameSizeForFile 里 `name.Contains("air_slash")` 先于 Saber 判断命中，
把剑光层 Saber_air_slash.png 错切成 65x82（身体帧尺寸，真实 138x130）。
已把 Saber_ 目录判断提前。另 Air_slash body frame track=[0,1,2,3,4,5,6,4,5]（非[0..6]）。

### 30.4 子弹位置根治

根因：CharacterCenterWorld = 脚底+bodyH/2，但精灵几何中心 = 脚底+(0.5-FootPivotY)*帧高*scale，
两者不重合，用比例推算必漂。改用 `_renderer.bounds.center`（Unity 按 sprite+pivot+scale 算的
真实世界包围盒）+ 帧内实测炮口偏移(X +15px/+7px)。与画面像素严格对齐。

### 30.5 键位

游戏目录 BepInEx 配置文件缓存了 AttackKey=G/SpecialKey=H，覆盖代码默认 X/K。
直接改 cfg：AttackKey=X、SpecialKey=K（与丝之歌原生攻击键 X 一致）。

### 30.6 状态
编译 0 错 0 警；DLL 同步 SHA256=`ccc4a872c93b905e6c947de1df65a89d2a0486942f840d03b44578e11e4321ac` 两端一致。

---

## 31. 第十一轮——三处"改了没效果"的真正根因（2026-11-30 17:05）

用户第 11 次实机反馈（录像 `Hollow Knight Silksong 2026-11-30 16-53-10.mp4`）：
①子弹发射位置依旧错 ②Zero 跳跃攻击贴图依旧错 ③冲刺只是 Hornet 换皮。

### 31.1 子弹位置：基准坐标系错了 45px，之前几轮改的都是偏移

上一轮把枪口基准从"碰撞盒中心"改成 `_renderer.bounds.center`（108px 画布几何中心，
脚上方 27px），再叠加帧内偏移 (15,7)px。实机日志实测：
`from=(232.16,7.55) center=(232.51,7.05)` → 枪口在角色中心上方 0.5 世界单位；
源码 `Projectile_Spawn_Point=(22,-7)`（Godot Y 向下）换算到 Unity 是中心上方
7 个 34×46 像素 ≈ 0.316 世界单位。静态误差其实只有 4px×scale≈0.18 单位——
真正的问题是 `_renderer.bounds.center` 在 `CombatManager.Update` 里读到的是
**上一帧**的 sprite 与位置，且 108px 画布随动作切帧尺寸（dash/空斩不同），
跑动、跳跃、转向时枪口随帧几何漂移。只调固定偏移当然"改了没效果"。

本轮改为严格照 `EntityPlayer_X.tscn` 的 `Projectile_Spawn_Point_Sync` 轨道逐状态取值：
Idle=(22,-7)、Run≈(30,-8)、Jump=(25,-11)、Falling=(23,-10)、Dash=(36,6)、Dash_skid=(31,-4)。
基准 = 碰撞盒中心（= Godot 角色根节点），换算只用 `bodyH/46`（**不能用 bodyW**，
丝之歌碰撞盒宽高比与 34×46 不同）。`FireShot()` 与 `MuzzleWorld()` 共用 `ShootPose()`，
动画帧与枪口严格同源；炮口火花也复用同一坐标。

### 31.2 Zero 跳跃攻击：所有攻击图集都用 107px 角色的 pivot/ppu 切

Code Red 图集画布尺寸按动作变化：待机 107、空斩身体 65×82、剑光 138×130、
三段斩身体 107、剑光 138×130。旧 `Slice()` 给所有帧统一 pivot=0.26、ppu=100，
结果空斩那张内容高 74px 的帧被画成待机 47px 角色的 1.6 倍并整体上移 18px。

本轮 `Slice(..., normalizeBody)`：身体帧按 alpha 包围盒逐帧取「内容水平中心 / 脚底」
为 pivot，并把内容高度归一到 `CharacterHeightPx`（X=46 / Zero=47）；剑光层传
`normalizeBody:false` 保持原生像素比例，避免与身体层二次缩放错位。
另按 `EntityPlayer_Zero.tscn` 动画 track10 修正剑光层局部位置：
Saber_1/2/3=(9,-8)、Dash_slash=(19,-7)、Air_slash=(19,-7)→(8,-1)@0.033s。

### 31.3 冲刺：实现独立状态机，不再寄生宿主 cState

新增 `MegaDashController.cs`（`[DefaultExecutionOrder(10000)]`），照 Code Red `EntityPlayer.gd`：
- `Dash_start` 3帧@40fps → `Dash` Dash_timer=0.5s → 松键/反向/超时 → `Dash_skid` 7帧@24fps；
- `x = (DashSpeed 240 + dash_boost 110×0.9^n) × worldPerPx`，`worldPerPx = bodyH/46`；
- skid `x = lerp(x,0,0.3)`；冲刺/空中冲刺重力置 0，每次离地 1 次空中冲刺；
- 冲刺跳保留水平冲量并消耗空中冲刺次数；每 4 帧生成一次蓝色残影。
速度在 `FixedUpdate` 与 `HeroController.FixedUpdate` postfix 两次写入（幂等），
非冲刺状态完全不写速度，避免覆盖宿主跳跃/受击。

输入沿用丝之歌原生键位：`Z` 跳 / `X` 攻击 / `C` 冲刺 / 方向键移动（另兼容空格与鼠标左键）。

### 31.4 状态
编译 0 错 0 警；DLL 同步 SHA256=`78484d237f517fc3dcb1dcec78b66a2cf4fb3196d054cdb9dd4ee2a239804162` 两端一致。
待用户实机验证：子弹手位、Zero 空斩大小/位置、冲刺距离与残影。

## 32. 2026-11-30 四次纠错（录像 17-13-14 + 两张截图 → 四个根因）

上一版看似"修了偏移"，实机却出现 4 类新问题。本轮全部回到源码 / 像素测量定位根因，不再猜偏移：

**① 人物沉进地面（子弹位置略好转）**
`BakedSpriteSheet.Slice()` 上一版用 `(yBase+fh-maxY)/fh` 当 pivot.y——那是"内容顶部到帧顶的距离"，
≈ 0.30；而真实脚底 pivot 应为 (footY-yBase)/fh ≈ 0.26（107 帧），空斩更只有 0.061。
pivot 比脚底高约 4~20px × scale → 人偶整体下沉。
修正：body 帧统一用**第 0 帧 alpha 脚底**作整套动画 pivot，ppu 恒定 100，不再逐帧缩放。

**② Zero 跳跃/地面攻击贴图碎裂 + 巨大绿色月牙 + 身体分裂**
上一版按每帧内容高度改 ppu（空斩 54→79px ⇒ ppu 115→168），导致：
- 身体帧逐帧缩放 → 跳跃攻击人物忽大忽小、动作错位；
- 剑光层仍用 ppu=100 → 相对身体放大 1.68 倍 → 巨大绿色月牙；
- 剑光层 pivot 与身体不同体系 → 与身体分离。
修正：body / saber 全部 ppu=100；saber 用 center pivot（Godot AnimatedSprite 默认 centered=true），
位置按 tscn track10 的 (9,-8)/(19,-7) Godot 像素 × 0.01 换算；body 用统一脚底 pivot。
残影叠加数量限制 3 个、缩短到 0.12s，消除"身体分裂"错觉。

**③ 冲刺无位移且与丝之歌原版重叠**
用 dnfile 解析 Assembly-CSharp 确认 HeroController 确有 `HeroDash()/LateUpdate()/FixedUpdate()`。
根因：按 C 时宿主 PlayMaker FSM 仍调用 HeroDash()，其 dash 状态每帧覆盖我们写进 Rigidbody2D 的速度。
修正：Harmony prefix 短路 `HeroController.HeroDash()`（接管期间），并在 `LateUpdate()` postfix
最后再写一次自研速度，确保本帧最后一次写入来自 MegaDashController。

**④ X 蓄力移动定格在发射末帧**
源码 `Entity_Player_X_animation.gd` 的 `fire_chargeshot` 信号只在**松开**那一刻切 idle_charge_shot；
蓄力过程中 Sprite 保持 idle/Run，只有 Charge_fxs 光球独立播放。
上一版 `PickAnimation()` 在蓄力时 `return Anim.Charge`，而 Charge 是 IsOnce → `_frameFloat` clamp
在末帧 → 移动时定格。修正：蓄力期间不再切身体动画，光球由 UpdateEffect 负责。

编译 0 错 0 警；DLL SHA256=`a324619d218254ce97be852aa35dc64366f30452300fa2431abef54b3f54b045` 两端一致，待实机验证。

## 33. 2026-11-30 切换失效（U 无响应 + Harmony 红色报错）根因与修复

**症状**：上一版（第 32 节）同步后按 U 完全无反应，BepInEx 控制台红色异常。

**日志铁证**：
```
[Warning: HarmonyX] AccessTools.Method: Could not find method for type HeroController and name HeroDash and parameters ()
[Error: Unity Log] Exception: Method static ... Patch_SuppressVanillaDash::TargetMethod() returned an unexpected result: null
HarmonyLib.PatchClassProcessor.Patch() -> Harmony.PatchAll() -> MegaManXPlugin.Awake() (line 95)
```

**根因**：用 dnfile 读 Assembly-CSharp 元数据签名 blob 确认 `HeroController.HeroDash` 的
签名为 `20 01 01 02`（HASTHIS + 1 参数 + void + **bool**），即 `HeroDash(bool)`。
上一轮按 `Type.EmptyTypes`（无参）定位 → AccessTools 返回 null → `TargetMethod()` 返回 null
→ HarmonyX 抛 HarmonyException → `Awake()` 在 `PatchAll()` 处中断 → 插件组件生命周期异常，
输入监听未生效，U 切换完全无响应。

**修复**：
1. `Patch_SuppressVanillaDash.TargetMethod()` 改用 `new[]{ typeof(bool) }` 匹配真实签名。
2. 新增 `CombatPatchInstaller.Install()`，逐类用 `PatchClassProcessor(harmony, type).Patch()`，
   每个 try/catch，单个补丁失败只记 warning 并跳过，绝不中断 `Awake()`。
   `MegaManXPlugin.Awake()` 改为调用它而非 `_harmony.PatchAll()`。

编译 0 错 0 警；DLL SHA256=`7cb3c67ed03d1d985bee72987ca1fbd78fefea6673705c0b1ad976145f5507e9` 两端一致，待实机验证。

**教训**：给宿主方法打补丁前必须用元数据（dnfile）核对**参数签名**，不能只看方法名；
且永远不要把 `PatchAll()` 裸放在 `Awake()` 里——一个补丁失败会拖垮整个插件。

## 34. 2026-11-30 第5次实机纠错（截图 17-51 + 录像反馈）

**① Zero 跳跃攻击横躺红色碎片 + 巨大绿色月牙**
图集本身正确（atlas_all.png 证实 airBODY 是完整人物、airSABER 是弧线）。
碎片来自冲刺残影：上一版 SpawnGhost 复制了 `BodyRenderer.sprite`（攻击时是横躺挥剑帧），
且用 `BodyRenderer.transform.localScale`=(1,1,1) 而非世界 lossyScale（人偶缩放挂在父节点 _doll），
于是残影被画成"横躺 + 巨大"的红色碎片。修正：
- 新增 `HeroVisualController.DashGhostSprite`，残影只用 Run/Jump/Fall/Idle 基础帧，不用攻击覆盖帧；
- 残影 scale 改用 `BodyRenderer.transform.lossyScale`（含父级缩放）。
注：本轮确认 Slice 的脚底方向原代码正确（纹理 Y 向上，从帧底递增即脚底），未改动。

**② X 行走攻击鬼畜 + 过渡不流畅**
根因：攻击时 PickAnimation 返回 Shoot，`_currentAnim` 从 Run 切走触发 ResetAnimation 归零；
`FireShot.RestartPose()` 又归零一次；覆盖结束切回 Run 再归零 → 每射一枪行走动画从第0帧重播。
修正：新增 `_savedMoveFrame` 独立保存移动动画相位；只有"移动类之间切换"才归零；
进入招式不动相位、招式结束从相位恢复；覆盖帧播放时不写相位（避免被攻击帧污染）。

**③ 冲刺功能消失（日志 dash start=0 次）**
根因：上一版只短路宿主 HeroDash(bool)，却没把"玩家按冲刺键"事件转交自研状态机；
而 CombatInput 的 DashPressed 依赖 `Input.GetKey(C) || cs.dashing`，宿主被短路后 cs.dashing 永不亮，
玩家改键后 C 也读不到 → 自研冲刺一次都没触发。
修正：
- Harmony prefix 内调用 `MegaDashController.NotifyVanillaDashPressed()` 转接输入（支持任意绑定键/手柄）；
- 同时补 patch `HeroController.Dash()`（无参，FSM 另一入口）；
- MegaDashController.Update 用 `input.DashPressed || _vanillaDashQueued` 起手。

**④ 蓄力攻击与丝之歌重叠**
根因：丝之歌原生 NailCharge（长按攻击蓄力斩）仍触发。
修正：新增 `Patch_SuppressVanillaNailCharge`，接管期间 `CanNailCharge()` 恒返回 false。

补丁安装继续用 CombatPatchInstaller 逐类容错（新增 DashEntry / NailCharge 两项）。
编译 0 错 0 警；DLL SHA256=`d15b308cfcce774e0ba7ffb21a6a4ed211b4215fcd7ad83ff34f3613586342cd`，待实机验证。

## 35. 2026-11-30 回到 Code Red 源码逐行核对（攻击 / 跳跃攻击 / 行走攻击 / 冲刺）

### 原实现调用链（全部来自本地 refs/Mega-Man-X-Code-Red，不再猜）
- **状态机**：`scripts/entity/Player/EntityPlayer.gd:97-104` 定义 `IDLE/RUN_IN/RUNNING/JUMPING/FALLING/DASH_START/DASHING/DASH_SKID/AIRDASH`；
  `:217-243` 处理方向与 snap；`:247-444` 进入各状态的速度；`:529-539` 由 `dir` 切 IDLE/RUN_IN/RUNNING；
  `:617-632` 跳跃缓冲；`:636-640` 冲刺中松开 dash 时提前收尾；`:743-747` jump/dash buffer；
  `:757-773` 地面 dash 进入 `DASH_START`；`:792-820` 空中 dash 进入 `AIRDASH`；
  `:877-905` `jump_function(true)` 保留冲刺速度；`:997-1012` DashTimer 到时转 RUNNING/DASH_SKID/FALLING；
  `:1085-1090` `_dash_start()`；`:1104-1106` `Dash_start` 动画播完转 `DASHING`。
- **X 攻击动画**：`scripts/entity/Player/X/Entity_Player_X_animation.gd:25-149` 按状态选
  `idle_shoot / Run_shoot / Jump_shoot / Falling_shoot / Dash_shoot`，并让
  `Projectile_Spawn_Point_Sync` 跟随同一帧（`proj_spawn.seek(int(frame))`）；
  `X-weapons/Entity_Player_X_Weapon_manager.gd:85-104` 按下普通射击、松开按 0.5/1.7s 阈值放蓄力炮；
  `:217-289` 发射。
- **Zero 攻击动画**：`scripts/entity/Player/Zero/Entity_Player_Zero_saber_manager.gd:68-102`
  空中普通攻击=`Air_slash`，上+A=上挑，下+B=下刺；地面读取 `current_attack` 推进三段斩；
  冲刺中用 `Dash_slash`。`:187-204` `_do_attack()` 统一启动 Saber_animator、锁 Can_Combo、
  并允许空中移动；`:351-475` 动画结束回调推进下一段/落地/取消。
- **动画帧**：`tools/parse_tscn_anims.py` 解析 `EntityPlayer_X.tscn` / `EntityPlayer_Zero.tscn`：
  X Run=14 帧、Run_shoot=14 帧、Dash=2、Dash_start=3、Dash_skid=7；
  Zero Run=14、Jump=4/Jump_Loop=2、Fall=5/Fall_Loop=4、Dash_in=3/Dash_Loop=3/Dash_skid=6；
  三段斩身体在 `3_hit_combo` 的 frame 0-6 / 7-14 / 15-21，剑光在 `3_hit` 的 frame 0-6 / 7-14 / 15-21。

### 本轮实锤的 4 个断点（日志 `BepInEx/LogOutput.log`）
1. `dash start dir=... air=True` 大量出现 → 输入已经送达，问题不在按键/补丁是否读到。
2. dash 后立刻出现 `No sprite mapping for Zero:dash_start/dash_skid` → Zero 缺映射，冲刺阶段回退 idle。
3. `DashHeld` 只由 `Input.GetKey(C) || cs.dashing` 组成；`HeroDash/HeroDashPressed` 被短路后
   `cs.dashing` 不会亮。改键/手柄时 `DashHeld=false`，`Dashing` 第一帧就 `BeginSkid()`：
   只有起手、没有真正 dash 位移。这解释"能读到冲刺指令但冲刺无效"。
4. 按住时 FSM 每帧重复转接，日志出现连续 dash start；原版是边沿触发 + 空中一次。

### 本轮修复
- `MegaDashController`：宿主转接的保持窗口 `_hostDashHoldUntil`（DashTimer=0.5s）参与 DashHeld；
  新增 `_dashRetriggerLockUntil` 防止按住重复起手；`NotifyVanillaDashPressed()` 计数并写日志；HUD 显示 dashQ。
- `CombatPatches`：新增 `Patch_CaptureVanillaDashPressed`（HeroDashPressed 只转接不屏蔽）与
  `Patch_ApplyMegaDashAfterHostMove`（HeroController.Move 后再次写回冲刺速度），逐类容错安装。
- `BakedSpriteSheet`：补 Zero `DashStart/DashSkid` 映射；`ZeroFallLoop` 从错误的 [5,6,7,8]
  修正为源码 [9,10,11,12]；三段斩身体帧从错位的 raw[0..20] 改为源码 frame 对应的 raw[1..21]；
  `spr_pla_Zero_air_slash.png` 的 65x82 判定提前到通用 107x107 之前（跳跃攻击贴图错根因）。
- `HeroVisualController`：Zero `Dash_skid` 帧率按源码改为 18fps（X 为 24fps）。

编译 0 错 0 警；DLL SHA256=`0ef17ee270bf8566d2724dac18b53aad3919ce9e29eee90a25912b17bac92593`，
编译产物已同步到 `F:\steam\steamapps\common\Hollow Knight Silksong\BepInEx\plugins\megamanx-insilksong`。

## 36. 2026-11-30 第6次实机纠错：冲刺被做成滑翔 / Zero 剑光图集边距被放大

用户录像：`C:\Users\Zero\Videos\Captures\Hollow Knight Silksong 2026-11-30 18-28-49.mp4`
（X 空中冲刺后停在半空，蓝色残影原地堆叠＝滑翔）、
`... 18-28-20.mp4`（Zero 地面普通攻击时绿色剑光弧飘在角色身后约 1.5 个身位且偏上）。

### 冲刺为什么会变成滑翔
- 上一版照搬 Code Red 横版逻辑：在 `MegaDashController.Update()` 的
  `Start/Dashing` 阶段写 `_rb.linearVelocity.y = 0`，并置 `gravityScale = 0`；
  `ApplyDashVelocity()` 又把整个 `_desiredVel` 写回 Rigidbody2D。
- Code Red 是纯 XY 平台游戏、dash 期间关重力没有副作用；丝之歌有重力和空中冲刺，
  同样的代码就是**空中悬停 + 水平平移**，视觉上等同斗篷滑翔（用户准确指出）。
- 另一个放大因素：`CombatInput` 把 `cs.dashing / shadowDashing / backDashing` 混进
  `DashPressed/DashHeld`。宿主 HeroDash 已被我们短路，cState 由 PlayMaker FSM 脏读写，
  造成每帧抖动；日志出现连续几十次 `dash start dir=1/-1`，玩家按住时 FSM 不断重新起手。

### 本次修复（严格只接管水平分量）
- `MegaDashController.cs`：删除所有 `gravityScale` 写入与 `_savedGravity`；
  `Start/Dashing/Skid/dashJump` 只计算 `_desiredVel.x`；`ApplyDashVelocity()` 恒定
  `_rb.linearVelocity = new Vector2(_desiredVel.x, cur.y)`，Y 完全留给宿主重力/跳跃。
- `CombatInput.cs`：dash 输入只读 `Input.GetKey(DashKey)`；手柄/改键由 Harmony
  捕获 `HeroDash/HeroDashPressed` 后调 `NotifyVanillaDashPressed()` 转接，不再碰 cState。
- 保留上一轮的 `_dashRetriggerLockUntil` 与宿主转接保持窗口，防止持续按住重复起手。

### 剑光偏移根因（图集透明边距被 3.2 倍放大）
- `EntityPlayer_Zero.tscn` 中 Saber_Content/AnimatedSprite 默认 centered=true，
  节点位置由攻击动画 track10 驱动：Saber_1/2/3=`(9,-8)`、
  Air_slash=`(19,-7)→(8,-1)`、Dash_slash=`(19,-7)`、Hadengeki=`(5,-8)`、Raijinshou=`(15,-7)`。
- 实测剑光图集每帧内容中心与 131x130 / 138x130 画布几何中心相差最多约 30px
  （`spr_pla_Zero_Saber_3_hit.png` 第0帧偏左 30.5px，第7帧偏上 15.5px）。
  Godot 1:1 绘制时只是弧线正常摆动；本 mod 人偶缩放约 3.2 倍，偏移被放大到约一个身位。
- 修复：`BakedSpriteSheet.Slice()` 对剑光层（`normalizeBody=false`）逐帧计算 alpha 内容中心
  作为 Sprite pivot，使 tscn 节点位置精确落在剑光本身；身体层 pivot 不动，避免引入沉地回归。
- `HeroVisualController.FireZBuster/FireSpecial` 补上源码对应的 `_overlayBasePx`，
  不再沿用上一次攻击的残留值。

编译 0 错 0 警；DLL SHA256=`9c8d0f06c3681dd9b3dd0e7320cf2037660e719884539152286b5902531325ef`，
两端一致，待实机验证。

---

## 37. 全套盔甲（PS1 精灵表）外观接入

用户下载了 Spriters Resource 的 X5/X6 全套角色精灵表（10 张 PNG），要求把
Falcon/Gaea/Shadow/Blade/Ultimate 全套盔甲外观与能力接进 mod，X 终极甲用 X5 素材。

### 资源链路（不用盗版 ROM）
- ROM 只读不改：Falcon Gaea Restored Mod v1.1 是 PS1 镜像，已验证 ISO→DAT 结构，但
  PS1 精灵是多层压缩 4bpp + CLUT，硬啃成本高。改用公开的现成精灵表 PNG。
- 10 张表已规范命名复制到 `tools/x6_work/sheets/`，`X5_Falcon` 与 `X6_Falcon` 逐像素一致（重复）。
- 透明化：Spriters 表背景 = RGB(27,89,153) 蓝 + 两种绿块 (84,165,75)/(58,111,51)，
  `sheets_clean/` 已把三色转 alpha。绿色块是背景不是角色（实测角色本体完整）。

### 切帧（`tools/slice_armor_sheets.py` + `tools/bake_armor_frames.py`）
- Spriters 表带动作文字标注且帧间无空白，不能靠扫描空隙切。用 cv2 连通域找帧
  （面积>320、15<=w<=150、20<=h<=150），按 y 聚类成动作行，共 27~57 行/表。
- 动作→行号映射来自对原尺寸标注图的肉眼核对（非猜）：X6 四表布局一致，
  r01=Idle, r02=Shoot, r05=Run, r06=DashStart, r07=Dash, r08=Jump。
- `bake_armor_frames.py` 按连通域原始 bbox 从透明底图逐帧裁切（非均分条带，对 Zero 准确），
  每帧 pad 到 96×96、脚底对齐网格底边，输出 `assets/baked/armors/<armor>/<anim>.png`
  + manifest.json。核心动作 idle/run/dash_start/dash/jump/shoot 全部烘焙完成（9 套）。

### 代码接入
- `ArmorProfile.cs`：扩展 `ArmorId` 为 6 套（None/Falcon/Shadow/Blade/Gaea/Ultimate），
  每套 profile 加 `ArmorResource` 目录名；`ArmorRegistry.Current` 改为带 `OnArmorChanged`
  事件的属性，复用 DamageService 已有的 `ArmorRegistry.Active` 伤害倍率路径。
- `CombatInput.cs`：数字键 1-6 直接选甲（仅 X 角色下生效），HUD 显示当前盔甲名。
- `BakedSpriteSheet.GetArmorFrame(armor, anim)`：从嵌入资源加载 96 网格帧，
  pivot=(0.5,0.06) 脚底对齐。9 套 PNG 已确认嵌入 DLL。
- `HeroVisualController`：新增 `GetFramesForCurrent` + `MapAnimToArmor`，
  X 角色选中 PS1 盔甲时把 Code Red anim 名映射到盔甲动作并换帧源；
  `ArmorAdjustedFps` 按帧数等比放大 fps，保持一轮动画时长恒定。Zero/裸 X 走原逻辑不变。

### 能力依据（源码已拉到，未实装）
`anzaldoivan/mmx6` matching decomp 公开源码（只读源码不需 ROM）关键结论：
- `select_air_dash`（`src/main/dash/air_dash.c`）：armor==1→Falcon dash、==3→air dash、
  ==4→hover 悬停；`start_hover`（`src/main/player/hover.c`）把 x_vel/y_vel/gravity 归零。
- `init_move_stats`（`src/main/player/move_stats.c`）：部件 bit3 减 jump_gravity、bit4 加 dash_speed。
- 当前仅接入外观；能力（Falcon 空冲悬浮/Gaea 防击退/Shadow 手里剑/Blade 光刃/
  Ultimate 无限蓄力）留待下一轮按这些源码参数实装。

编译 0 错 0 警；DLL SHA256=`375cd4e4781455252dc2369a0a6b74998e9523a024dff48a3f44b5193591b751`，
已同步游戏目录，待实机验证。

---

## 38. X6 基准 · 从「按功能重写」切到「源码数据驱动」（2026-11-30 20:50）

### 用户约定（长期）
- 当前阶段**一律以 X6 为准**。X7 的代码/资源（Code Red 的 Axl 三角色换人、
  `Other Assets/Sprites/UI/x7_health.aseprite` 血条、X7 演示与语音）留到后期做
  「换人 + 血条」时才接入，本阶段不引入任何 X7 分支。
- 验收底线：X 和 Zero 在丝之歌中能以**原机制、原动作、原操控**行动。

### 数据管线（机械导出，不含手抄数值）
- `tools/tscn_export.py`：解析 Godot `.tscn` 的 INI 分块 + 跨行值（自写 Godot 值解析器），导出
  `assets/data/x6_x.json`(117 KB) / `x6_zero.json`(167 KB) / `x6_player.json`。
  - X：48 个 extResource、286 个 AtlasTexture、8 套 SpriteFrames(65 动画)、30 条 AnimationPlayer
    动画 / 141 轨道、14 条枪口轨道。
  - Zero：54 个 extResource、422 个 AtlasTexture、5 套 SpriteFrames(53 动画)、27 条动画 / 249 轨道。
  - 每个 SpriteFrames 帧都解析回 `res://` 原图路径 + `region`；`.gd` 常量以「原文 + 行号」保存。
- `tools/gen_x6_data.py`：把上述 JSON **编译**成 `MegaManXInSilksong/X6Data.generated.cs`（445 行静态类），
  避免运行时依赖 Newtonsoft.Json。刷新命令：
  `python tools/tscn_export.py && python tools/gen_x6_data.py`。

### 导出数据立刻纠正的手抄错误
| 项 | 旧手写值 | X6 源码真值 |
|---|---|---|
| `speed` / `DashSpeed` | 120 / 240 | `:19` 100 / `:49` 200 |
| Zero Saber_1 判定开窗 | 全程 0.18s 扇形 | `disabled` 轨道：0.0667~0.2s 才有效 |
| Zero Saber_1 连击解锁 | 0.26s 计时锁 | method 轨道 `_can_combo` @ **0.133333s** |
| Zero 判定形状 | 固定扇形 `-20~70°` r=1.5 | 逐关键帧 `position` + `extents` 矩形（4 组） |
| X 冲刺枪口 | 全状态 (22,-7) | `Dash`=(36,6)、`Dash_Start`=(30,-4)、`Jump`=(26,-11)、`Run`=(29,-8) |

### 代码改动
- `MeleeCombat.cs` **重写**：删除 TerraKnight 扇形与全部自定角度/半径/时长；改为按
  `X6Data.AttackClip` 的 `hitDisabled / hitPositions / hitExtents` 逐时间采样，
  `Physics2D.OverlapBox` 用 `extents*2` 换算，Godot Y 向下取负、朝向镜像 x。
- `CombatManager.cs`：Zero 招式按 `saber_manager.gd:68-102` 分派
  （空中 Air_slash / Aerial_Spin / Down_Thrust_Loop、冲刺 Dash_slash、上 Uppercut、
  下 Crouch_Slash、地面 Saber_1→2→3）；连击锁用 `ComboUnlockDelay(clip)`。
  `CombatInput` 新增 `VerticalInput`（down-up，对应源码 dirY）。
- `HeroVisualController.cs`：`FireSaber(int step, string clipName)` 与判定共用同一 clip，
  姿势时长取 `MeleeCombat.ClipLength(clip)`；`SpawnPointPx` 改查 `X6Data.FindMuzzle()`。
- `MegaDashController.cs`：常量改 `X6Data.*`；DASHING 速度保留 `:427` 的 `(delta*66)` 因子，
  衰减按 `:220/:222` 地面 0.9 / 空中 0.93；**空中冲刺按 `:431-434` 立刻转 FALLING**，
  只留 0.12s 一次性 X 冲量，重力与垂直物理交还宿主（治「滑翔」）。
- `CombatPatches.cs`：删除 3 个 `ApplyDashVelocity` postfix（FixedUpdate/LateUpdate/Move），
  速度唯一写入点是 `MegaDashController.FixedUpdate()`（`DefaultExecutionOrder(10000)`）。
- `ArmorProfile.cs`：新增 `ArmorOverrideEnabled = false`，暂时关闭 PS1 盔甲覆盖层
  （行号映射错误 + 抠色残留 + 攻击帧回退裸 X 会干扰基础动作判断）；1-6 暂不生效。
- 蓄力阈值改 `X6Data.ChargeThreshold1/2`(0.5/1.7) 与 `ZeroChargeThreshold1`(0.7)。

编译 0 错 0 警；DLL SHA256=`6bf43c2f0b4ff92ad4ca7887e92d61c0632ff294c59988136ed66193a9f4f892`，
已自动同步 `F:\steam\...\BepInEx\plugins\megamanx-insilksong\`。

### 仍未数据化（下一轮）
- `BakedSpriteSheet.Fps()` 与 `RemapFrames()` 仍是手抄表（数值已核对正确，但来源是手工）；
  需要把「烘焙图集行 → SpriteFrames 帧序列」的映射也由导出器生成。
- `HeroVisualController.PickAnimation()` 仍靠读 `cState`/`linearVelocity` 猜状态，
  未换成 `.gd` 的显式 state 转移表。
- `_comboAnim` 挥剑仍固定 30fps，未按 `bodyFrames.Length / clip.length` 推导。
- 盔甲资源需按标注重切、逐表独立行映射、边缘 matting、补齐全部动作帧后再打开开关。
- X7 换人 / 血条（后期）。

## 39. 第 8 轮：AIRDASH / 非循环动画 / 剑光 pivot（三段录屏纠错）

录屏：`21-17-34`（下落）、`21-18-05`（空中冲刺）、`21-18-43`（Zero 普攻）。
本轮结论全部来自 Code Red 源码与 `assets/data/x6_*.json`，不做手感调参。

### 39.1 下落状态"一个动作疯狂重复"
`x6_x.json` 的 SpriteFrames：X 的 `Jump` / `Falling` / `Jump_shoot` /
`Falling_shoot` / `Dash_start` / `Dash_skid` 全部 **`loop=False`**，4 帧 @20fps，
播完**停在末帧**直到状态切换；`FALLING` 分支（`Entity_Player_X_animation.gd:58-63`）
也只在 `prev_state` 变化时把 frame 设为 0 或 10，不重播。
Zero 的 `Fall`(5帧@24) / `Jump`(4帧@18) 同样 `loop=False`，但由
`Sprite.animation_finished` 切到 `Fall_Loop` / `Jump_Loop`（`loop=True`）继续循环
（`Entity_Player_Zero_animation.gd:62-67`）。

旧实现对所有非 `IsOnce` 动画一律 `_frameFloat %= frames.Length`，于是 X 下落
4 帧 @20fps 每 0.2s 重播一轮 —— 录屏 `fall_seq` 里 0.1s 间隔可见同一组姿势反复出现。
修复：`HeroVisualController` 帧推进处把上述"首段"动画标为 `once`（clamp 末帧）；
Zero 首段播完后 `PickAnimation` 按 `_airPhaseTimer` 切到 `*_Loop`，那时才恢复循环。

### 39.2 空中冲刺"只移动一点点距离"——读错分支
**第 38 节"空中冲刺按 `:431-434` 立刻转 FALLING、只留 0.12s 冲量"的结论作废。**
`:431-439` 是**地面 DASHING 跑到平台边缘掉落**时的兜底，不是空中冲刺。
真正的空冲是独立状态：

| 源码位置 | 行为 |
|---|---|
| `:792-818` | `JUMPING/FALLING` 且 `AirDashCount>0` 时按 dash → `AIRDASH`，`DashTimer.start(0.5)`、`AirDashCount-=1`、`HasDoubleJumped=true`、`isAttacking=false` |
| `:370-378` | `AIRDASH/STANDARD`：`IsDashJumping=true`、`velocity.y=0`、`x_velocity = DashSpeed*(delta*66)`（**不含 dash_boost**） |
| `:637-640` | 松开 dash 键 → `_on_Dash_timer_timeout()` 立即结束 |
| `:823-830` | 反向输入 → Dash Cancel → `FALLING` + `DashTimer.stop()` |
| `:997-1005` | 超时 → `AIRDASH` 转 `FALLING` |
| `:572-573` | `IsDashJumping && !is_on_floor()` 期间，FALLING/JUMPING 仍以 `(DashSpeed+max(boost,0))*(delta*66)*dir` 高速移动，`dir` 实时取输入 → 可随时改向 |
| `:1342 landed` | 落地清除 `IsDashJumping` |

这正是用户说的"随点随停，并且可以延伸到其他动作中进入一个高速移动状态"。
上一版的 0.12s 一次性 X 冲量把 0.5s 空冲 + 全程高速延续全砍了，所以只挪一点。

修复（`MegaDashController.cs` 重写）：
- 新增 `MegaDashPhase.AirDash`：0.5s、仅该相位写 `velocity.y=0`、X 速度按 `:375`。
- 新增 `_isDashJumping`：落地/切人/死亡才清除，否则按 `:572-573` 持续写高速 X；
  `ApplyDashVelocity()` 的 driving 条件包含它。
- 新增 `_dashFromDirectKey`：自研键发起时用真实 `Input.GetKey` 判断按住（松开即停），
  宿主转接才用 0.5s 保持窗口。
- `AnimName` 按 `Entity_Player_X_animation.gd:97-101` / `Zero_animation.gd:30-36`
  先 `Dash_start` 后 `Dash`。
- 删除 `_airImpulseUntil` / `_airImpulseVelX` / `_dashJumpTimer` 一次性冲量逻辑。
- 除 AIRDASH 外任何阶段仍只写 X，垂直物理交还宿主。

### 39.3 Zero 普通攻击剑光贴图位置
`EntityPlayer_Zero.tscn:5304-5310` 的 `AnimatedSprite` 是 Godot 默认
`centered=true` —— **帧矩形中心**对齐节点原点；`offset = Vector2(0,-2)` 再平移 2px。
帧内那圈透明边距是美术故意留的挥剑轨迹：
`spr_pla_Zero_Saber_3_hit.png`（138×130 网格）实测 alpha 内容中心
帧0 `(38.7,79.5)`、帧2 `(83.2,72.3)`、帧4 `(73.8,59.3)`，相对帧中心 `(69,65)`
从 -30px 扫到 +19px。人偶缩放约 3.2 倍 → 约一个身位的轨迹。

第 6 轮把 pivot 改成"每帧 alpha 内容中心"，等于强行把每帧弧线拉回同一点：
① 整体右移约 30px；② 抹平挥剑轨迹。离线对照
`_diag/vid2125/saber_pivot_compare.png`（左=旧、右=源码）确认源码版弧线与手部相连。

修复：
- `BakedSpriteSheet.Slice`：`normalizeBody=false` 时 `framePivot` 恒为 `(0.5,0.5)`，
  删除逐帧 alpha 中心计算。
- `HeroVisualController.UpdateSaberOverlay`：补 `AnimatedSprite.offset.y = -2` 的
  2px 修正；`(9,-8)` / `(19,-7)` / `(8,-1)` 等位置仍取自 `.tscn` 轨道。
- **清掉 3 处宿主 `cState.dashing` 脏读**：`CombatManager` 招式分派（会把地面普攻
  误判成 `Dash_slash`，这正是"普通攻击贴图错"的第二个来源）、`ShootPose` 枪口
  （误切 `(36,6)`）、`FireSaber` 选帧。一律只认 `MegaDashController.IsDashing`。

### 39.4 构建
`dotnet build -c Release` 0 错 0 警；DLL SHA256=
`de22baac89f09c22cc0ce11e79df6c9c8fd96efb16ae72c5f3b0665acb4dbb67`，
构建后自动同步到 `F:\steam\...\BepInEx\plugins\megamanx-insilksong\`（两端哈希一致）。

### 待实机验证
1. 下落是否停在末帧（不再 0.2s 一轮重播）、落地是否正确切回 idle/land；
2. 空中冲刺是否有明显水平位移、按住保持 0.5s、松开即停且高速延续到落地、
   落地后速度是否立刻回到普通移动；
3. Zero 地面三段斩剑光是否贴着身体从身后扫到身前、是否与判定盒同拍；
4. 静止射击枪口是否仍稳定（不再被脏读切到冲刺坐标）。

## 40. 本轮实机纠错：5 段录屏（21-51-44 / 21-52-02 / 21-52-53 / 21-53-11 / 21-54-31）
代码注释里标为「第 8 次纠错」。用户反馈：X 下落抽搐已好但 Zero 仍有；爬墙嵌墙；
冲刺像滑翔（不快且下落）、地面冲刺后停顿一下再前进；Zero 地面攻击贴图仍偏、
空中已好；X 开枪后前进/跳跃帧衔接不流畅。

### 40.1 量化与证据
用 `_diag/vid2202/motion.py` 对录屏做相位相关（丝之歌摄像机跟随，背景平移
= 角色位移）：空冲段 `dy` 峰值 -12.8 px/帧，确认"冲刺中持续下坠"；
地面冲刺段出现 `sum|dx|` 从 50 掉到 3.2 再回升的顿挫谷，确认"停一下再前进"。
`_diag/vid2202/zero_g_seq.png`（Zero 地面攻击 20fps 连续帧）显示挥剑中段
身体与剑光错拍；`x_trans_seq.png` 显示开枪姿势连续约 0.5s 不随起跳切换。

### 40.2 五个根因（全部有 X6 源码/录屏依据）
1. **Zero 下落抽搐**：`PickAnimation` 用 `_airPhaseTimer` 判定首段播完切
   `ZeroFallLoop`，但切换动画时该计时器被归零，下一帧立刻判定"首段没播完"
   又切回 `ZeroFall` → 首段↔Loop 每帧横跳，每次还把 `_frameFloat` 归零。
   X 因为 `jumpLoop/fallLoop` 与首段同名（切换根本不发生）反而正常。
2. **爬墙嵌墙**：宿主把碰撞盒推到墙面，而人偶用 108px 画布（角色只占中间
   34px）按画布中心对齐，贴墙帧角色又偏向墙侧 → 一截身体进墙。
3. **冲刺像滑翔 / 慢 / 停顿**：三处叠加
   - `x_velocity` 的 100/200 是源码"px/物理帧"单位（:569 / :427 都带
     `delta*66`），旧实现按 `角色身高/46` 换算成 Unity 世界单位，与宿主自身
     走路速度不成比例 → 冲刺比宿主跑步还慢；
   - `AIRDASH` 的 `velocity.y=0`（:375、:543 Gravity 排除 AIRDASH）原先只在
     `FixedUpdate` 写，宿主 `Update` 重新施加重力覆盖 → 一路下坠；
   - `:636-640` DashCancel 与 `:997-1005` `_on_Dash_timer_timeout()`：DASHING
     结束是 `if dir != 0: RUNNING`（继续跑）`else: DASH_SKID`。旧实现一律
     `BeginSkid()` 做 0.29s `lerp(x,0,0.3)` 抹零 → 顿挫。
4. **Zero 地面攻击错拍**：`assets/data/x6_zero.json` 的轨道显示
   `Saber_1` 身体 frame 在 `0.000~0.200s`、剑光 frame 在 `0.033~0.233s`
   （晚 1 帧），且 `visible` 到 0.033s 才 true；`Saber_2/3` 同起点无需延迟。
   旧实现用 `bodyFrameIndex/(count-1)` 直接映射 → 剑光超前 1 帧。
   帧资源本身经核对无误：`3_hit_combo` region 从 (107,0) 起 5 列 107×107，
   `3_hit` region 从 (0,0) 起 5 列 138×130，与烘焙图集 535×535 / 690×650 及
   `ComboBodyRanges` / `ComboSaberRanges` 完全一致。
5. **X 攻击后衔接**：`Entity_Player_X_animation.gd` 每物理帧按 `current_state`
   调 `_shooting_or_not_animation()`（idle_shoot / Run_shoot / Jump_shoot /
   Falling_shoot / Dash_shoot），换 animation 时 `frame = old_frame + 1`；
   FALLING 从 RUNNING 转来 `frame = 10`。旧实现 `_attackPoseTimer` 固定返回
   `Anim.Shoot`，且 `FireShot` 只在按下那一刻装一次帧 → 跑跳时一直播站立射击。

### 40.3 本轮改动
- `HeroVisualController.cs`
  - 新增 `_airLoopLatched` / `_airFamilyIsJump`：Zero 首段→Loop 一次性锁存，
    落地或跳↔落家族切换才解除；不再每帧回头重播。
  - `PickAnimation` 攻击分支改 `return ShootPose()`（按状态选射击变体）；
    一次性保持窗口不再锁住射击动画。
  - 覆盖帧播放期间：跟随 `anim` 换 `firing_anim` 并 `frame+1`；底层移动相位
    按 `PredictMoveAnim()` 的 fps 继续推进，攻击结束接着当前步伐播。
  - `WallSideSign()` 反射读宿主 `RightWall/LeftWall`（回退 `facingRight`），
    贴墙时人偶沿远离墙方向偏移 `0.18 × 碰撞盒宽`。
  - 剑光层新增 `_saberOverlayDelay` / `_saberOverlayElapsed`：`Saber_1`
    延迟 1 帧且前 0.0333s 不显示；`FireZBuster` / `FireSpecial` 显式清零。
- `MegaDashController.cs`（整体重写速度层）
  - 速度基准改为**自适应宿主走路速度**：`unit = 观测走路速度 / BaseSpeed(100)`，
    所有源码 px 速度乘 `unit`，`DashSpeed=200` 恒为宿主走路的 2 倍。
    观测只取「非冲刺 / 非 IsDashJumping / 离上次冲刺 >0.18s / 有方向输入」样本，
    上升快回落慢，避免把自己写的冲刺速度误学成基准（正反馈）。
  - `delta*66` 改回源码固定系数 `(1/60)*66 = 1.1`（旧用 Unity
    `fixedDeltaTime*66 = 1.32`，偏大 20%）。
  - 新增 `LateUpdate()`：`AIRDASH` 期间每渲染帧兜底 `velocity.y = 0`，
    其余相位一律只写 X（不会复发"滑翔"）。
  - `CancelToRun()`（DASHING→RUNNING，主动落到宿主走路速度）/ `CancelToIdle()`
    （AIRDASH 落地）/ Skid 中有方向输入提前退出；`_dashRetriggerLockUntil`
    从 0.84s 缩到 0.12s，不再挡连续冲刺。

### 40.4 构建
`dotnet build -c Release` 0 错 0 警；DLL SHA256=
`19ad7b573fad505ef3d3c7587c5af16502c613048fb12fc4a7644e03d2baa7b4`，
构建后自动同步到 `F:\steam\...\BepInEx\plugins\megamanx-insilksong\`（两端哈希一致）。

### 待实机验证（本轮）
1. Zero 下落停在 Fall 末帧后进入 Fall_Loop 平滑循环，不再 0.2s 一轮重播；
2. 爬墙时身体完整在墙外（约 0.18 身宽的反向推开是否够/是否过度）；
3. 冲刺明显快于跑步、AIRDASH 0.5s 内不下坠、松开即停但高速延续到落地、
   地面冲刺松开后直接续跑不再顿一下；
4. Zero 地面三段斩剑光与手部同拍（空中/冲刺斩不应回退）；
5. X 开枪后立刻起跳/起跑时姿势跟随状态平滑切换，不再突跳。

### 仍未做（任务 #94）
`Fps()` / `RemapFrames()` 仍是手抄表、`PickAnimation` 仍读 `cState` 猜状态、
盔甲资源需重切。盔甲层按约定继续关闭（`ArmorOverrideEnabled=false`）；
X7 的 Axl 换人 / `x7_health` 血条留到后期。

## 41. 第 9 轮：地面剑光 pivot、贴墙、弹速/配色、近战判定（截图反馈）

用户以 6 张截图反馈「上一轮完全没改善」，其中**空中攻击正常、地面普攻错**是最强线索。

### 41.1 地面三段斩剑光错位的真正根因
`BakedSpriteSheet.GetSaberComboOverlay()` 调 `GetFramesByFile()` 时**漏传
`normalizeBody:false`**，于是剑光层走了身体帧的 `Slice()` 分支：pivot 由整张图集
第一格（只有一个小绿点）的 alpha 反推，得到 `pivot.x≈0.18` 而非 Godot
`AnimatedSprite centered=true` 的 `0.5`，剑光整体被推偏一个多身位。
而 `GetZeroAirSaberOverlay()` / `GetZeroDashSaberOverlay()` 走 `GetSaberOverlay()`
（正确传了 `false`）—— 这就是「空中/冲刺斩没问题、地面斩全错」的原因。
上一轮改的是 `Slice()` 的 `false` 分支，但地面攻击根本没走到该分支，所以零改善。

修复：新增 `GetZeroAttackFrames(relativePath, frameCount, saberLayer)`，按 X6
SpriteFrames 的 region 网格精确切帧、**固定 pivot**（身体=脚底 / 剑光=帧中心），
不再做「首格 alpha 反推 pivot + 遇近空格提前中止」；帧数由源码给定
（3_hit_combo / 3_hit 均为 22 格）。`UpdateSaberOverlay()` 改为用身体帧号直接
索引剑光帧（原来按归一化比例重采样，在 Saber_3 身体6帧/剑光7帧时拉伸轨迹）。
离线合成 `_diag/fix2210/saber_pivot_fix_compare.png` 确认剑光回到手部。

### 41.2 贴墙仍嵌入一半
旧 nudge = `0.18 × bodyW ≈ 0.11` 世界单位，而实测人偶 107px 画布里角色内容
只占 `x35..83`（右缘超出画布中心 29.5px），乘 `scale≈3.2 / ppu100` 是 **0.94**
世界单位、碰撞盒半宽仅约 0.3 → 有 0.6+ 探进墙里。改为按像素精确计算
`nudge = 27px × scale/100 − halfBoxW`，并**删除 `RightWall/LeftWall` 反射**
（字段名/语义在丝之歌不保证，读反会把人偶推进墙更深），直接用
`cState.facingRight` 判断墙侧（贴墙时角色面朝墙）。

### 41.3 X 弹速与蓄力配色
- 弹速：普通 18→**36**、蓄力 14→**46**、Z Buster 12→**30**、默认 11→36。
  旧蓄力弹比普通弹还慢，实机「一发射就被人物追上」。
- 配色：洋红来自 `x_buster_l3.png`（20.8% 洋红像素）与
  `x_buster_charge.png`（70.7%），`x_charge_fx.png` 84.2% 是 Code Red 调色板
  烘出的蓝色。新增 `tools/rebake_charge_colors.py`，以用户提供的 PS1
  「正常颜色」参考图（347×67，蓝底 27/89/153，绿/黄白能量球）作调色板，
  把洋红/蓝重映射为原版绿/黄白；蓄力光球另加固定「黄白核心→绿色外环」
  径向渐变。**尺寸/帧布局/alpha 不变**，C# 的 `ProjectileRegions` 与
  `TryEffectFrameSize` 一行未改。原图备份在 `tools/x6_work/backup_fx/`，
  脚本幂等（始终从备份重烘焙）。对照图 `_diag/fix2210/charge_color_before_after.png`。
- Zero 手炮 / 特武里的蓝像素未动（用户未反馈）。

### 41.4 Zero 隔空打怪
`MeleeCombat` 判定中心原本固定在出招瞬间，挥剑中角色移动时判定盒留在原地；
且 `OverlapBox` 只要敌人大 hurtbox 的一角碰到就算命中。改为：
① 每帧取 `CharacterCenterWorld` 跟随角色；
② 要求敌人 `collider.bounds.center` 落在判定盒内缩区（x 0.45、y 0.45+12px 容差）；
③ 水平距离不得超过源码剑长 `60px × worldPerPx`。

### 41.5 构建
`dotnet build -c Release` 0 错 0 警；DLL SHA256=
`5aa9ead9dd120d518c91244d4d1e51828e957bcbf4fffd7f5a4c1c5757ae74f6`，
已同步到 `F:\steam\...\BepInEx\plugins\megamanx-insilksong\`（两端一致），
3 张重烘焙 PNG 均已嵌入。

### 待实机验证（本轮）
1. 地面三段斩剑光贴手、身体不再缺块；空中/冲刺斩保持正常；
2. 爬墙身体完整在墙外（nudge 按像素算，若偏离墙面太远可下调 `ContentOverhangPx`）；
3. 炮弹明显快于角色跑动、蓄力弹更快；蓄力/三级弹为绿/黄白，无洋红；
4. Zero 不再隔空打到怪（收紧后若出现「贴身打不到」，放宽 `maxReach` 或 y 容差）。

---

## 42. 第 10 轮：冲刺/攀墙/Zero 蓄力/弹丸配色（2026-12-01）

用户实机反馈 4 项：① 冲刺速度多次叠加到极快、空冲仍下坠、冲刺特效错；
② 攀墙下滑两角色动作重复、下滑过快、角色离墙一截（截图1）；
③ Zero 不该有蓄力、释放时多个贴图叠加（截图2）；
④ X 普通弹橙黄、二阶/三阶蓄力弹绿+黄白（截图3/4）颜色要分清。

### 42.1 冲刺速度叠加——根因是反馈环
`MegaDashController` 旧版每帧从 `Rigidbody2D.linearVelocity` 采样"宿主走路速度"
再写回 dash 倍率；采样窗口一旦吃到自己写的高速（或 FSM 残留速度），下一次
冲刺更快，形成正反馈。改为直接反射读 `HeroController.RUN_SPEED`（public
序列化字段，`InspectGameApi` IL/字段表确认），`_unit = RUN_SPEED / 100`，
并加 `maxDashSpeed = RUN_SPEED * (200+110)*1.1/100` 的硬上限。
`CancelToRun()` 也改成写 `RUN_SPEED` 而不是缓存采样值。

### 42.2 空中冲刺下坠——必须关宿主重力
Cecil IL 确认宿主 `AffectedByGravity(bool gravityApplies)` 是通过
`Rigidbody2D.gravityScale` 施加重力的；仅在 LateUpdate 写 `y=0` 挡不住下一次
FixedUpdate 的重力积分。新增 Harmony 补丁 `Patch_AirDashNoGravity`，AIRDASH
期间把 `gravityApplies` 改成 false；进入 AIRDASH 直接保存并置 0 gravityScale，
退出时恢复保存值（防止宿主把 0 缓存成 prevGravityScale 导致永久飘）。

### 42.3 冲刺特效——按源码三色残影 + Dash_jet_effect
源码 `spawn_ghost()` X 深蓝 `#1840a0/#002878/#001060`、Zero 暗红
`#900800/#700000/#480000`，三色循环；旧实现两角色统一淡蓝。
新增 `dash_jet.png`（`spr_par_play_dash.png`，7 帧 45×30 @26fps，
X offset=-38 / Zero=-50，node position=(0,14)），`StartJet/UpdateJet/StopJet`
按源码时序播放，第 7 帧 null 自然隐藏。

### 42.4 攀墙——两段状态、源码帧序、贴墙平面
旧 `PickAnimation` 贴墙全程返回 `Anim.Wall`，`BakedSpriteSheet` 对 walljump
图集没有 remap，于是整张 12/9 帧图集循环 → "动作重复播放"。
新增 `Anim.WallCling/WallSlide` 与源码帧序：
- X walljump.png 432px=4 列：Cling=[4,1,2]（3帧@30，单次），Slide=[3]（@5，循环）；
- Zero Wall.png 321px=3 列：Cling=[0,1,2]，Slide=[3,4,5]（@16，循环）。
`PickAnimation` 用一次性 latch 实现 WALLCLING→WALLSLIDING
（EntityPlayer.gd:594/:1102）。下滑速度补丁 `Patch_WallSlideSpeed` 在宿主
`Move(float,bool)` 前按源码 `wall_slide_speed=0.2` 与 0.075/0.3 lerp 修正 Y。
贴墙 X 位置不再用猜测的 `ContentOverhangPx=27`，改为扫描当前帧 alpha 可见
内容的真实 X 范围，对齐宿主碰撞盒贴墙那一侧平面 → 不嵌墙也不离墙。

### 42.5 Zero 蓄力移除 / X 激发配色
`CombatManager` 不再给 Zero 推 `SetCharging`，松开也不再触发 `FireZBuster()`
（旧路径同时装身体帧+剑光层+蓄力特效，正是截图2的多贴图叠加）。
X 蓄力释放的炮口火花从橙黄 `x_buster_intro.png` 换成绿色
`x_buster_charge.png`；普通弹仍用 L1 橙黄，Lv1→L2 绿小弹、Lv2→L3 绿大弹。

### 42.6 构建
`dotnet build -c Release` 0 错 0 警；DLL SHA256=
`85cc5d26a8020606a6fb99106104451c4f33c354376512ea69f6b63e480b0ada`，
已同步到游戏 plugins 目录。新增嵌入资源 `dash_jet.png`；
重跑 `bake_sprites.py --char fx` 后必须再跑 `rebake_charge_colors.py`
恢复三种蓄力贴图配色（已执行）。

---

## 43. 第 11 轮：炮口/尾焰/Zero 行走攻击/连击/异常加速（2026-12-01）

用户实机反馈 6 项 + 4 张 X4 参考截图。全部按 Code Red 源码 `.tscn` / `.gd` 对齐。

### 43.1 X 蓄力炮炮口特效错（截图1 vs X4 截图2/3）
源码 `Entity_Player_X_Weapon_manager.gd:217-242` 的 muzzleflash 分等级：
- 普通弹 → `buster_1` = `Buster_1_intro.png` 27x26 5帧@30fps
- Lv1 → `buster_2` = `Buster_2_intro.png` 39x39 4帧@24fps（仅 front）
- Lv2 → `buster_3` = `Buster_3_{front,back}_intro.png` 68x75 5帧@22fps（前后双层）
- Lv3 → `buster_4` 120x82 6帧@20fps
旧实现把 `x_buster_charge.png`（Buster_Charge_4 蓄力光球）当炮口，与 X4 参考图
"炮口环状火花+身后月牙"完全不符。新增 5 张 intro 素材烘焙、
`BakedSpriteSheet.TryEffectFrameSize` 精确切帧、HeroVisualController 新增
`_fxBackObject` 第二层 renderer（show_behind_parent / z-1）。
顺带修正 `x_buster_intro.png` 帧宽 26→27（135/5=27）。

### 43.2 Zero 行走攻击"站立平移"
`EntityPlayer_Zero.tscn` Saber_1/2/3 的 track9 `../Sprite:frame` 精确值是
`[0..6] / [7..14] / [15..20]`，旧 `ComboBodyRanges` 整体 +1（1..7 / 8..15 / 16..21），
跳过了站立起手帧 0、多吃下一招首帧。已按源码修正；剑光层区间不变（源码本就 0..6/7..14/15..21）。

### 43.3 三段斩收招停顿
`saber_manager.gd:101-102`：Saber_3 之后是 `Air_slash_land`，不是回 Saber_1。
旧 `%3` 循环让第三段后立刻重开第一段，但第三段 canComboAt=0.3667s 才解锁 → 停顿。
改为 Saber_1→2→3→Air_slash_land→Saber_1（后段 canComboAt=0.1538s）。

### 43.4 异常加速（冲刺受击 / 边缘跳）
- 受击：宿主 `Recoil(bool,bool)` 直接写 `RECOIL_HOR_VELOCITY` 到 linearVelocity，
  自研 dash 同帧仍写 3.1x 走路速度 → 叠加弹射。新增 `Patch_RecoilCancelsDash`
  在 Recoil prefix 调 `NotifyHeroRecoil()` 清相位/恢复重力/清零期望速度。
- 边缘跳：丝之歌 `ledgeBufferSteps` 让离地后仍能跳（Hornet 机制，洛克人没有）。
  新增 `Patch_DisableLedgeBuffer` 在宿主 Update prefix 离地时把该计数器清零。

### 43.5 特效抖动
行走时 vx 在 0.15 阈值附近抖动 → `ShootPose()` 在 Idle/Run 间横跳 →
`MuzzleWorld()` 每帧换偏移 → 炮口特效左右抖。改为发射瞬间锁定 `_fxLockedOffsetPx`
（一次性），生命周期内只跟随角色根节点平移；定位基准换成 `StableCenterWorld`
（缓存脚底偏移，不读每帧微伸缩的 col.bounds）。尾焰同样改用 StableCenterWorld。

### 43.6 冲刺残影/尾焰按源码重做
- 尾焰图集：源码 X = `spr_par_play_dash.png`(offset -38)、Zero = `spr_par_play_dash_z.png`
  (offset -50)，旧实现两角色共用 X 图。新增 `dash_jet_z.png` 43x31 7帧@26fps。
- 残影：`spawn_ghost()` + `Particle_ghost_type_2.gd` 每个残影自带 3 色数组
  （X 深蓝 #1840a0/#002878/#001060、Zero 暗红 #900800/#700000/#480000），
  每 0.05s 换色、alpha=1-0.1*i-0.5，并 tracking 当前精灵帧/翻转。
  旧实现每残影固定 1 色 + 淡蓝 0.4，既无换色也过亮。已按源码重写。

### 43.7 构建
0 错 0 警；DLL SHA256=`d0cc3718…be3fec`，已同步游戏 plugins 目录。
新增嵌入资源：`x_muzzle_l2/l3_front/l3_back/l4_front/l4_back.png`、`dash_jet_z.png`。
重跑 `bake_sprites.py --char fx` 后必须再跑 `rebake_charge_colors.py`。

---

## 44. 第 12 轮：三段斩贴图/停顿、X6 冲刺下落、撞墙加速、攀墙斩/行走斩（2026-12-01）

本轮首次拿到 **X6 反编译源码**（anzaldoivan/mmx6，tools/x6_work/src_read/x6src），
冲刺/攀墙/攻击全部以 X6 C 源码为准，不再只看 Code Red。

### 44.1 三段斩贴图错误（截图1/2/3 巨大月牙+身体碎条）
根因：`TryFrameSizeForFile` 的 `name.Contains("air_slash")` 规则把
`spr_pla_Zero_air_slash_land.png`（321x321=3x3 的 107x107 网格）误切成 65x82
（那是 air_slash.png 260x328 的网格）→ 收招身体帧被切碎。已加精确文件名优先判断。

### 44.2 三段斩后停顿
`_comboStep` 到 3（Air_slash_land）后再也不回 0，导致 `<=2` 判断恒假、每次
都强回 Saber_1 且吞输入。源码 saber_manager.gd:455-467 说收招播完
`current_attack=No_Attack`。已改为 `_comboStep==3 → 0 → Saber_1`。

### 44.3 冲刺下落 / 撞墙异常加速（X6 源码）
- `try_start_air_dash`(8003F32C)：`y_vel=0, gravity=0, dash_timer=15`。
- `check_dash_end`(80039FFC)：前方 `latched_collision_flags & mask` → 立即结束冲刺。
- `end_dash`(8003B114)：空中结束 `x_vel=0, y_vel=0, gravity=base_gravity`，无动量延续。
根因：旧实现撞墙后仍以 _isDashJumping 把 3.1x 高速写回 Rigidbody，墙挡住的那帧
速度被清，落到没墙处又写回 → 弹射；AIRDASH 结束仍保留高速 + 重力 → 越掉越快。
已改：撞墙当帧 EndDash 清速度/恢复重力/清 DashJumping；EndDash 空中路径清 X/Y；
冲刺跳路径在 EndDash 之后单独重设 _isDashJumping + 保留动量（X6 set_air_x_velocity）。

### 44.4 Zero 攀墙攻击 / 行走攻击（截图4 + 用户第5项）
Code Red 移植没有 X6 的 `PLAYER_ZERO_WALL_SLASH`，也没有行走中挥剑动画
（只有 Wallcling/Wallslide 和站立三段斩）。从 ROCK_X6.DAT 解出的 X6_Zero.png：
- 【2026-12-02 二次纠正·用户逐帧确认】攀墙斩源行经过三轮定位才定案：
  ① row23/y1504 = **LADDER SLASH（爬梯子攻击）**，错误；
  ② y941..1014 = **Land Slash（落地斩）**，也错误（在目标行的上一行）；
  ③ 正解 = y1045..1115，其上方 y1024..1031 标注带明写
     "Wall Cling / Wall Kick / Wall Slash"（15 帧 92x70，人物+白绿大扇形剑光**合成**）。
  判定"用合成行而非分离 Parts"的铁证在 `X6Data.generated.cs`：只有 Run_slash /
  Wall_slash 的 `saberAnim=""`（无独立剑光层=合成帧），其余招式（Saber_1/2/3、
  Air_slash、Crouch_Slash、Dash_slash）都有 `saberAnim="3_hit"` 等独立剑光层。
  紧邻的 y1139..1205 是 (Parts) 人物/剑光分离散件，原版 AnimationPlayer 不使用。
  15 帧含前 7 帧贴墙 idle（用户称"爬墙帧"）+ 后 8 帧挥砍/收招，与 X6Data bodyFrames={0..14} 一致。
  大扇形剑光跨帧粘连 → `bake_x6_zero_attacks.py` 固化逐帧实测边界（`ROW_WALL["segs"]`），
  不用自动检测。
- 【2026-12-02 三次纠正·最终版】实机"鬼畜"根因 = 把前 7 帧贴墙 idle 混进攻击序列，
  不是合成帧本身的问题；后 8 帧挥剑逐帧连贯、剑光完美贴合手部（见
  `_diag/canvas/wall_composite8_check.png`）。中途试过 y1137..1207 的分离 Parts
  （body7+saber7 双层），但剑光在素材表里是排版位置、不含相对人物偏移，
  手工猜 `(-15,-7)` + 额外镜像导致光剑飘离人物（用户实机反馈"光剑帧没和人物对齐"，
  见 `_diag/canvas/zero_wallslash_parts_v2_contact.png`）。最终回归单层合成帧，
  只烘焙后 8 帧到 `spr_pla_Zero_wall_slash.png`（92x70 x 8），无 overlay、无镜像。
- 【2026-12-02 四次纠错·左右朝向】用户实机反馈"左右反了"。根因：贴墙时宿主
  `facingRight` **指向墙**（X6 源码 `bullet.BulletDire = Player.PlayerDirection * -1`；
  `ShotFacingRight` 攀墙也返回 `!bodyFacingRight`），而攀墙斩合成帧素材是"朝右挥砍"。
  改回合成帧后人偶直接按宿主朝向翻转 → 面朝墙砍。正解：新增 `_wallSlashFlipVisual`，
  攀墙斩覆盖帧显示期间人偶 `localScale.x` 取反（背离墙挥砍），攻击结束
  （`_comboFramesTimer<=0`）自动恢复；贴墙对齐的可见边缘同步按 `renderFacingRight`
  选取，否则翻转后会离墙/穿墙。DLL SHA256=`9819f985…`。
- 【2026-12-02 五次纠错·进墙】用户反馈"攻击后人物跑墙里"，并指出"挥剑时身体往左平移"。
  bake 数据证实：身体质心 frame0≈40 → frame2/3≈26（左移14px）→ frame7≈43，动画自带位移。
  根因：贴墙对齐每帧用 `VisibleXRange` 取当前帧可见边缘重定位，把动画内的身体位移
  当成真实位移，逐帧把人偶往墙里推；叠加上一轮翻转符号错误（翻转后 world 边缘映射
  方向相反，旧式 `wallX - range.x*scale` 完全错）→ 大幅进墙。
  正解两条：① 修正翻转符号——翻转时 world 右缘=`dollPos - range.x*scale`、
  左缘=`dollPos - range.y*scale`，按此解 dollPos；② 攀墙斩期间锁定贴墙锚点
  （`_wallSlashAnchorX` 存相对墙面偏移，首帧算一次，整段攻击沿用），
  不再逐帧重对齐，让帧内位移纯作动画表现（贴合 X6 角色节点固定贴墙）。
  编译 0 错 0 警，DLL SHA256=`924ac916…` 已同步游戏目录（哈希一致）。
- 【2026-12-02 六次纠错·贴墙下滑抖动】用户反馈"不只攻击抖，Zero 贴墙下滑也抖，
  X 反而好"。根因：X WallSlide 是单帧 `[3]`（不换帧→不抖），Zero WallSlide 3帧
  `[3,4,5]` 循环，帧间可见边缘不同（右缘 71→72→73）；WallCling 更明显（70→76→79）。
  贴墙对齐每帧用 VisibleXRange 取当前帧可见边缘重算 → 把动画帧间位移当真实位移 → 抖。
  正解：把攀墙斩的锚点锁定【推广到所有贴墙状态】——贴墙首帧算一次锚点，整段贴墙锁定；
  仅在【离墙 / 换墙侧(facingRight 变) / 视觉翻转状态变(visualFlip 变)】时重算。
  新增 `_wallAnchorFacingRight`/`_wallAnchorFlip` 记录锚点建立条件；离墙时 valid=false。
  锚值存相对墙面偏移，墙移动自动跟随。这贴合 X6 角色节点固定贴墙、帧内位移纯动画表现。
  编译 0 错 0 警，DLL SHA256=`20a439bf…` 已同步游戏目录（哈希一致）。
- 【2026-12-02 七次纠错·攻击仍抖】下滑修好后用户反馈"攻击的时候还是抖"。
  根因：攀墙斩 8 帧自带身体位移+大剑光、可见边缘逐帧剧变；攻击中 rb.GetContacts
  因击退扰动瞬时丢失 → reallyOnWall 抖 → 锚点失效并在下一帧用挥剑中间帧边缘重算 →
  人偶左右跳。正解：新增 `wallSlashAnchorLocked = visualFlip && _wallSlashAnchorValid`，
  攀墙斩攻击窗口内无条件沿用锁定锚点（墙侧用缓存的 `_wallAnchorFacingRight`），
  无视接触抖动；首帧（visualFlip=true）即使 reallyOnWall=false 也强制建立锚点
  （招式由 CombatManager 独立射线判定贴墙触发，必在墙边）。攻击结束 visualFlip=false
  自然解锁。编译 0 错 0 警，DLL SHA256=`42f54d18…` 已同步游戏目录（哈希一致）。
- 【2026-12-02 八次纠错·抖动真正根因=素材】用户判断"不是软件问题，是做素材时就抖的，
  参考点应放身体而非光剑"——完全正确。实测原图身体质心绝对 x 仅 12.9~14.8（波动2px），
  但剑光从 41px(收招) 到 66px(大扇形) 逐帧变化；旧 bake 按【整帧内容段居中】贴画布
  `(cw-w)/2`（w 含剑光）→ 身体被剑光长度带偏 17px（烘焙图身体质心 39.8→25.9→42.7），
  这才是"挥剑左右平移+抖"的真源，软件锚点锁定只能缓解不能根治。
  正解：`bake_x6_zero_attacks.py` 新增 `body_anchor_x`，攀墙斩按【身体质心】对齐
  （x=25，剑光右延伸最多52px，92px画布够）：烘焙图身体质心波动 17px→0.79px，
  接触表 `_diag/canvas/wall_bodyanchor_contact.png` 确认 8 帧身体固定、剑光从手部挥出。
  C# pivot 取首帧内容中心，身体对齐后各帧身体相对 pivot 一致，无需改 C#。
  编译 0 错 0 警，DLL SHA256=`66002b9e…` 已同步游戏目录（哈希一致）。
- 【2026-12-02 九次纠错·单向固定偏移】素材修好后用户反馈"好了一些，只往一个方向偏"。
  根因：Slice 通用逻辑用【首帧内容中心】算 pivot.x（首帧内容含剑光 [10-50] 中心=30
  → pivot.x=30/92≈0.326），而身体质心烘焙在 x=25（0.272），差 5px；翻转后表现为
  整个人偶朝一个方向固定偏 5px。正解：Slice 加 `fixedPivotX` 覆盖参数，
  `GetZeroWallSlashFrames` 传 `25f/92f` 落在身体质心；key 带 :px 后缀避免缓存串味。
  身体渲染位置 = 人偶原点，与剑光长短无关；VisibleXRange 也随 pivot 落到身体基准。
  编译 0 错 0 警，DLL SHA256=`cd429bfc…` 已同步游戏目录（哈希一致）。
- 【2026-12-02 十次纠错·中间帧轻微离墙】用户反馈"人物轻微离开墙面，但首尾帧贴墙"。
  根因：按质心对齐后质心稳了(0.79px)，但【贴墙侧身体左缘】逐帧 12→14→12（中间帧
  缩 2px）；翻转后左缘正是贴墙轮廓，软件锚点锁首帧内容左缘(x=10)，中间帧左缘缩进
  2px → 视觉轻微离墙。数据铁证：身体左缘 12/13/14/14/14/14/13/12，内容左缘同理。
  正解：`bake_x6_zero_attacks.py` 新增 `wall_edge_anchor_x`，攀墙斩改按【贴墙侧身体
  左缘】对齐（x=12）：8 帧身体左缘全部=12、内容左缘全部=10（波动 0px），质心仅剩
  1.96px 姿势微动。pivot 仍 25/92 无需改（锚点用 VisibleXRange 相对 pivot，最终都
  让内容左缘精确贴墙，pivot 绝对值不影响贴墙精度）。诊断图 `_diag/canvas/wall_edge_FIXED.png`
  确认 8 帧轮廓齐平。编译 0 错 0 警，DLL SHA256=`d6d951a9…` 已同步（哈希一致）。
### 44.6 音效适配（2026-12-02，攀墙斩对齐通过用户验收后）
- **素材**：`assets/legacy_audio/library/weapon_X6/` 官方武器音（X Legacy Collection
  解包，原为 48kHz 单声道 4-bit MS ADPCM）。用 ffmpeg 预转成 44100Hz/单声道/16-bit PCM
  裸数据（`assets/audio/*.raw`，纯 data 无 WAV 头），运行时 `AudioClip.Create + SetData`
  直接载入，避免运行时解码 ADPCM。X6 PSX 原版音源（VAB 采样）本地未解出，暂用官方音。
- **AudioManager.cs**（新增）：静态类仿 BakedSpriteSheet 的 EmbeddedResource 骨架，
  `Initialize(log,host)` 遍历嵌入 `.raw` → float[] → AudioClip 缓存；`Play(name,vol,pitch)`
  用挂宿主的 AudioSource.PlayOneShot（2D，spatialBlend=0）；`Volume`/`Enabled` 可运行时调。
  csproj 加 `<EmbeddedResource Include="../assets/audio/*.raw" .../>`。
- **初始映射**（试听后可改，只需换 raw 文件）：
  - X 普通弹 `x_buster` = X6 STD-24（0.31s 短促高频）
  - X 蓄力炮 `x_charge_shot` = X6 NEW-20（0.91s），音量/pitch 随等级微调
  - Zero 普通斩 `zero_slash` = X6 STD-26（0.37s 低频剑风）
  - Zero 攀墙斩 `zero_wall_slash` = X6 NEW-18（0.63s）
  - Zero 行走斩 `zero_run_slash` = X6 STD-21（0.52s）
  - 冲刺 `dash` = X6 STD-28（0.41s），地面/空中共用
- **触发点**：`MegaManXPlugin.Awake` 初始化；`CombatManager` Zero 分支按 clip 映射、
  X 普通弹/蓄力炮各一处；`MegaDashController.StartDash` 一处。命中音/角色切换语音暂未接。
  编译 0 错 0 警，6 个 raw 确认嵌入 DLL，SHA256=`87da67dd…` 同步游戏目录（哈希一致）。

- row29 = 行走斩（实测 18 帧 92x64，前倾迈步挥剑 + 白/棕月牙）。
新增 `tools/bake_x6_zero_attacks.py` 去蓝底烘焙到 assets/baked/zero/Attacks/，
BakedSpriteSheet 加帧尺寸 + loader，X6Data 生成器加 Wall_slash/Run_slash
AttackClip（判定沿用 Saber_1），CombatManager 贴墙→Wall_slash、地面移动→Run_slash，
HeroVisualController.FireSaber 两招用自含剑光帧、**不叠加 Saber_Content 层**。

### 44.5 构建
0 错 0 警；DLL SHA256=`0a5f5e5f…8ed3549abd5`，已同步游戏 plugins 目录。

## 45. X6 冲刺源码 vs 当前实现逐条对照（2026-12-01 用户问询）

用户要求说明「原版冲刺逻辑」与「现在用的冲刺逻辑」。以下逐条对照，源码出自
`tools/x6_work/src_read/x6src/`（mmx6 反编译），实现出自 `MegaDashController.cs`
+ `CombatPatches.cs`。

### 45.1 X6 原版（地面冲刺 start_dash，0x8003A9C4）

```
start_dash():
  dash_momentum = 1; air_action = 1
  if 按住跳跃键(0x80):
      air_state=1; air_action=2; afterimage=1
      set_air_x_velocity();  state=6                    // 冲刺跳
  else:
      animation=0x10; x/y 属性清零
      dash_timer = (flag & 0x10) ? 0xF(15) : 0x1E(30)   // 有装甲 15 帧 / 无 30 帧
      state=0xC (DASHING)
```

### 45.2 X6 原版（空中冲刺 try_start_air_dash，0x8003F32C）

```
try_start_air_dash():
  if 未按冲刺且 check_dash_input()==0: return 0
  animation = 0xBD (AIRDASH)
  dash_momentum=1
  x_vel = 0; x_accel = 0
  y_vel = 0; gravity = 0                                // ★ 关重力
  dash_timer = 0xF (15)
  air_action = 7; is_clone=0; player_clear_attack()
  action = 0x4A; player_spawn_weapon(0x21,0x20)
  return 1
```
→ 空中冲刺**从零速度起步**，重力清零，持续 15 帧，期间 Y 恒为 0（水平直线）。

### 45.3 X6 原版（冲刺中 check_dash_end，0x80039FFC）

```
check_dash_end():
  if 前方碰撞标志(mask=朝前): return 1                  // ★ 撞墙立刻结束
  apply_player_motion()
  if |x_vel| < dash_base_speed: x_vel = ±dash_base_speed // 速度下限钳制
  if --dash_timer == 0: return 1                        // 计时到
  held = input & 0x103
  if held == 0: return 1                                // 松键结束
  if 反向键被按: return 1
  return 0
```

### 45.4 X6 原版（结束 end_dash，0x8003B114）

```
end_dash():
  if 落地标志(flag & 8):                                // 落地分支
      air_state=0; air_action=0; player_clear_dash()
      action=2; 站姿动画（按 HP）
  else:                                                 // 空中分支
      x_vel=0; x_accel=0; y_vel=0                       // ★ 三速全清
      air_state=-1; gravity = base_gravity              // ★ 恢复重力
      if dash_momentum: dash_momentum=0; afterimage=-1
      action=7 (FALLING)
```
→ **空中冲刺结束速度清零、不返还动量**；只有冲刺跳（start_dash 的 0x80 分支）靠
`set_air_x_velocity` 保留水平速度。

### 45.5 当前实现逐条对应

| X6 源码 | 当前实现 | 一致? |
|---|---|---|
| 空冲 x=0/y=0/gravity=0，15 帧 | `StartDash` 非地面分支：设 `AirDash`、`_phaseTimer=0.5s`、`gravityScale=0`、`rb.vel=(vx,0)` | ✅ 但计时用 0.5s=30 帧，**比源码 15 帧长 1 倍** |
| 空冲水平直线（Y 恒 0） | `AffectedByGravity` Prefix+Postfix、`Move` Postfix、`Update` 末尾、`LateUpdate` 四重写 Y=0 | ✅（用宿主物理兜底，机制不同结果一致） |
| 撞墙立刻结束 | `cs.touchingWall` 当帧 `EndDash()`，清 X/Y、恢复重力 | ✅ 但判定源是宿主脏读字段，非源码 collision_flags |
| dash_timer 到 / 松键 / 反向 → 结束 | `MaxDashDuration` 计时 + 松键检测 + CancelToRun/BeginSkid | ✅ |
| 结束 x/y 清零、恢复重力、不返还动量 | `EndDash()`：清 X、恢复 gravityScale、清 IsDashJumping | ✅ Set 里 y 保留宿主当前值（源码 y=0，小差异） |
| 速度下限钳制 dash_base_speed | `_desiredVel.x` Clamp 到 maxDashSpeed（上限钳制，非下限） | ⚠️ 方向相反：源码保底最低速，我们限最高速 |
| 冲刺速度 = DashSpeed(200)*delta*66 | `DashSpeedPx × PhysicsFactor(1.1) × _unit`，`_unit=宿主RUN_SPEED/100` | ⚠️ 单位换算方式不同（源码固定 200px 帧单位，我们按宿主走路速度自适应） |
| 冲刺跳保留动量 | `IsDashJumping` 路径按 DashSpeed+boost 续速 | ✅ |
| 地面 dash_timer 15/30 帧按装甲 | 固定 `DashTimerSeconds=0.5s`，不按装甲 | ⚠️ 简化（X7 盔甲接入后再细分） |

### 45.6 关键差异解释「冲刺过程中高度下降」

用户曾反馈空冲掉高度。源码保证 Y=0 的机制是 `gravity=0`（启动帧一次性写）。
我们无法直接控制宿主内部积分，只能在 `AffectedByGravity` / `Move` / `Update` /
`LateUpdate` 四个时机反复写 Y=0。这能挡住宿主重力，但挡不住**地形碰撞把角色
向上/下推**（斜坡、台阶）——这与源码的 `latched_collision_flags` 撞墙即结束语义
不同。若仍见掉高度，优先查是否在斜坡触发（应视为撞墙 EndDash，而非继续水平）。

### 45.7 音效映射纠错与遗产合集原版角色音效（2026-12-02）

用户实听后确认：X 蓄力发射音应为 **X6 STD-33**（不是之前猜的 NEW-20），
`assets/audio/x_charge_shot.raw` 已换成 STD-33 转码结果（1.027s）。
编译 0 错 0 警，DLL SHA256=`76d24cf5…` 已同步游戏目录（哈希一致）。
编译 0 错 0 警，DLL SHA256= 已同步游戏目录（哈希一致）。

**重大素材发现**：用户提供的遗产合集路径
`E:/MMX2/MMXL.2.Build.11366073/.../nativeDX10/X6/sound/se/` 下有完整的原版音效：
- `pl00/wav/*.xsew` = X 专属音效（35 个）
- `pl01/wav/*.xsew` = Zero 专属音效（28 个）
- `se_common/wav/*.xsew` = 通用音效（31 个）
- 命名 `se_pl01_PG00_ID03.xsew` 等，PG=program、ID=音效号。

`.xsew` 实为 **MS ADPCM WAVE**（RIFF 头，fc 2，48kHz），ffmpeg 可直接转 44.1kHz
16bit PCM。这比之前用的 `legacy_audio/weapon_X6` 武器音**准确得多**——后者是武器音，
不是角色动作音，这正是之前音效全错的根本原因。

试听页：`tools/build_player_se_preview.py` → `_diag/x6_player_se/index.html`
（Zero 26 + X 35 + 通用 30，去掉 BLANK/ID01 重复），待用户指定映射后替换 raw。

**源码音效 ID 铁证**（`tools/x6_work/src_read/x6src/`）：
- wall_jump: `play_sound(1,3)` + `play_sound_unless_low_health(2)` → pl01 PG00 ID3/ID2
- ceiling_jump: `play_sound(1,4)` → ID4
- falcon_dash: `play_sound(1,5)` → ID5
- 与 pl01 目录 `se_pl01_PG00_ID0x` 编号直接对应，可作映射权威依据。

**用户录像**（`_diag/video_x6/`）：19.6s，X6 Zero 实机攻击/跳跃/冲刺。
冲刺 = 黄色/白色残影 + 身体低伏前倾，与当前 mod 已实现的残影方向基本一致。

### 45.8 Zero 原版角色音效映射落地（用户实听确认，2026-12-02）

用户从 `pl01` 试听页听出的权威映射（替换之前全部猜测的武器音）：
| 动作 | pl01 编号 | raw 文件 | 触发点 |
|---|---|---|---|
| Zero 跳跃 | PG00 ID01 | zero_jump | CombatManager.Update（JumpPressed && onGround，仅 Zero） |
| Zero 落地 | PG00 ID03 | zero_land | CombatManager.Update（onGround 上升沿，仅 Zero） |
| 冲刺 | PG00 ID06 | dash | MegaDashController.StartDash（替换旧 STD-28） |
| 急停/冲刺停止 | PG00 ID07 | dash_stop | MegaDashController.BeginSkid（新增触发点） |
| 光剑挥动 | PG00 ID08 / ID09 | zero_slash / zero_run_slash / zero_wall_slash | CombatManager（按 clip） |
| X 蓄力发射 | X6 STD-33 | x_charge_shot | CombatManager（用户实听确认） |

素材统一从遗产合集 `.xsew`（MS ADPCM WAVE）转 44100Hz/单声道/16bit PCM。
AudioManager 新增 ZeroJump/ZeroLand/DashStop 三个常量。9 个 raw 全部嵌入 DLL。
编译 0 错 0 警，DLL SHA256=`203cfaa7…` 已同步游戏目录（哈希一致）。

**关于"能否从源码直接对应音效"**：部分可以。源码 `play_sound(bank, id)` 的第二参数
就是 pl01 目录的 ID 号（wall_jump=3、ceiling_jump=4、falcon_dash=5 铁证），
但遗产合集的 `.srqr`（Sound Request）表是无公开文档二进制，未解码出完整"动作→ID"映射；
且挥剑等音在 saber.c 里只调 player_set_animation，音效由动画帧事件触发，静态源码看不到。
用户实听验证是当前最可靠手段。

### 45.9 冲刺换音 / X 蓄力持续音续播 / 二段发射 / Zero 人声定位（2026-12-02 14:05）
用户新一轮实听反馈，全部落地：
- **冲刺音统一换 PG00_ID05**（pl01，源码 falcon_dash=play_sound(1,5) 铁证）：
  原 ID06 太刺耳 → `dash.raw` 换成 pl01 ID05（0.269s），音量 0.6 调小。
- **X 蓄力持续音 = PG00_ID07_LOOP**（pl00，2.71s 长音）：新增 `x_charge_loop.raw`。
  AudioManager 新增专用 `_loopSource` + `StartLoop/StopLoop`：同一 clip 重复调用
  **保留播放位置**（接后面一段，不 rewind），契合原版"持续/重复播后段"行为；
  蓄力开始(上升沿)启动、松开/切人停止，音量 0.5 调小、音高随等级略降。
- **X 二段蓄力发射 = PG00_ID09**：新增 `x_charge_shot_2.raw`；
  一段仍用 X6 STD-33，CombatManager 松开沿按 level>=2 选 ID09。
- **Zero 挥剑随机人声定位**：遗产合集 `sound/se/vo_pl01/wav/zero_*.xsew`
  （15 段招式语音）已转 PCM → `_diag/x6_zero_voice/`，并生成自动连播试听页
  `index.html`（tools/build_zero_voice_preview.py），待用户听出挥剑叠加的那句并回报编号。
- 编译 0 错 0 警，DLL SHA256=`bf9b961a89ad05e9...` 已同步游戏 plugins 目录（哈希一致）。
- 附：效率工具 `tools/build_se_player.py` → `_diag/x6_player_se/player.html`
  （91 音效自动连播+波形+快捷键标记+导出），解决逐个点击太慢。

### 45.10 冲刺 bank 纠正 / 音效分配器 / Zero 喊招人声随机机制（2026-12-02 14:19）
- **冲刺 bank 纠正**：用户实听确认是 **pl00** PG00_ID05（非 45.9 记的 pl01），
  `dash.raw` 已改 pl00 ID05（0.644s）；蓄力 pl00 ID07 保持不变。
- **音效分配器**：`tools/build_se_picker.py` → `_diag/se_picker/index.html`，
  217 候选 / 11 动作槽位 / 连播筛选 / 导出配置；`tools/apply_se_config.py` 消费配置。
  坑：预览服务器只映射 HTML 所在目录，`../` 跨目录音频 404 → 全部硬链接到同目录 `clips/`。
- **Zero 挥剑人声 = `zero_01_01`**（用户实听确认，遗产合集 `vo_pl01/wav/zero_01_01.xsew`）。
  **触发机制查清：随机，不是计时器**。X6 反编译源码铁证：
  - `src__main__dash__dash_8003A9C4.c:34`：`if (random_byte() & 4) play_sound_unless_low_health(...)`；
  - `src__rock_01__801EA7A4.c` 多处挥剑/跳跃动作同款 `if (random_byte() & 4)` 包裹语音；
  - `include__mmx6__player.h:159` 的 `voice_timer` 是 X4 遗留字段、未被引用，排除计时器。
  - `random_byte() & 4` 检查 bit2 → 约 **1/8 概率**；`play_sound_unless_low_health` = 低血量不播。
  落地：`zero_voice_01.raw`(0.149s) + AudioManager.ZeroVoice01；CombatManager 挥剑处
  `UnityEngine.Random.value < 0.125f && !IsLowHealthForVoice()` 才 `Play(0.5f)`。
- 编译 0 错 0 警，DLL SHA256=`0c972cf4a0d2f2b8...` 已同步游戏 plugins 目录（哈希一致）。

### 46. C 键固定为特殊攻击键（2026-12-04 14:30 用户确认）
- `CombatKey.SpecialKey` 默认从 K 改为 **C**，且旧配置中保存的 K 会自动迁移到 C。
- C 为专用特殊攻击键：X 终极甲触发 Nova Strike，其他情况走原有必杀（Zero 雷神掌 / X 火浪）。
- C 不再作为 mod 冲刺键；冲刺仍只读丝之歌原生 `HeroActions.Dash`（玩家改键/手柄照常生效）。
- 用户强调"丝之歌的 C 键本来就有功能（冲刺），别忘记屏蔽"，因此做**双层彻底屏蔽**：
  1. `CombatInput`：C 按住期间 Dash 三态（Pressed/Held/Released 中的起手与按住）全部屏蔽，
     `_prevDash` 仍跟踪原生状态，避免松键瞬间出现幽灵冲刺起手。
  2. `CombatPatches`：新增 `Patch_SuppressVanillaDashPressed`，接管期间短路宿主
     `HeroController.HeroDashPressed()`（IL 证实它是 FSM 的 Dash 输入总入口，内部处理
     ScuttleCharm/WallScramble，末尾调用 `HeroDash(false)`）；叠加原有 `HeroDash(bool)` /
     `Dash()` 屏蔽，宿主冲刺音、残影、护符分支一并拦掉。
- 玩家把冲刺改绑其他键/手柄时不受影响：`CombatInput` 直接读 `inputActions.Dash`，不走被 patch 的入口。
- 改动文件：`CombatInput.cs`、`MegaManXPlugin.cs`、`CombatPatches.cs`、`CombatManager.cs`（注释）。

### 47. 终极甲动画帧实证重导（2026-12-04 15:20）
- 用户实机反馈：待机混多余帧、方向相反、不同状态射击掉回裸 X、人物抽搐。
- **根因 1：条带行认错**。用原版标签 + 像素差分逐条核对 R1 条带：
  - b01=Idle（f00-09 Blink 正常待机 / f10-19 Low HP）→ 旧导入把 Low HP 混入；
  - b02=Shoot（f00-04 Shoot / f05-06 Charged / f07-12 非射击）；
  - b03=Walk（f00-02 Start / f03-07 稳定循环 / f08-16 减速转身+Unfixed 文字）→ 旧导入误取 b03 全段；
  - b05=Dash（f00-01 Start / f02-04 Loop / f05-07 End / f08-10 Unused / f11-20 Shoot+Dash）→ 旧导入把 Shoot+Dash 混进 dash；
  - b06=Jump（f00-07 Jump / f08-10 Land / f11-21 Shoot+Jump/Land）→ 旧导入误取 b07 Wall Cling/Kick 行；
  - b16=Giga Attack（f00-07）+ Defeated（f08-15）→ 旧导入把战败帧混入 Nova Strike；
  - b17=Hurt A(f00-04)/B(f08-12)/C(f13-16)/(Original)特效(f17-18) → 旧导入 Hurt C 取到 f15-18，混入特效。
  - 重导帧数：idle 10 / shoot 5 / run 5 / dash_start 2 / dash 6 / jump 11 / damage 4 / nova_strike 8。
- **根因 2：射击掉回裸 X**。`FireShot()` / `FireChargedShot()` 站立分支绕过 `GetFramesForCurrent()`，
  直接调 `BakedSpriteSheet.Get()`；已改为盔甲走自身 shoot 帧，无甲才用源码帧。
- **方向核对**：以 alpha 轮廓 IoU 对比裸 X/猎鹰/终极甲首帧，终极甲源帧与裸 X 同向
  （原图 0.885 / 镜像 0.56），故不是水平翻转问题；视觉"反向"来自误取的 Wall Kick 等行。
- 编译 0 错 4 既有警告，DLL SHA256=`38be89b72dc5cd77f0236231a0f8616532315d35ff52ced1d7a6c2033f4352c1`，
  已同步游戏 plugins 目录（哈希一致）；素材作为 EmbeddedResource 随 DLL 一起更新。

### 48. 终极甲延伸状态补齐（2026-12-04 15:40）
- 用户指出缺行走射击 / 冲刺射击 / 攀墙射击等延伸状态。按原版标签实证补 11 条独立条带：
  `run_shoot`(b04 f03-07) / `dash_shoot`(b05 f11-20) / `jump_shoot`(b06 f11-18) /
  `fall_shoot`(b06 f19-21) / `wallcling`(b07 f00,01,03) / `wallkick`(b07 f04-07) /
  `wallcling_shoot`(b07 f08-11) / `wallslide_shoot`(b07 f12-13) /
  `crouch`(b07 f14) / `crouch_shoot`(b07 f17) / `crouch_charge_shot`(b07 f19)。
  b07 的 f15/f16/f18 顶部烤进原版标签文字 `(X5/X6)` / `Shoot` / `(Charged)`，已剔除。
- `MapAnimToArmor()` 新增 RunShoot / DashShoot / JumpShoot / FallShoot / Wall / WallCling /
  WallSlide / WallClingShoot / WallSlideShoot / CrouchShoot / CrouchChargeShot 映射；
  其他盔甲取不到这些条带时自动回退裸 X。`ArmorAdjustedFps()` 同步补基准帧数，
  保持切甲后动画一轮时长与原版一致。
- `ShootPose()` 的攀墙分支此前因 X6 Godot 源码无专属帧而只用枪口、不换身体帧；
  终极甲现在有 PS1 专属攀墙射击帧，经 `GetFramesForCurrent()` 自动生效。
- 预览 `_diag/ult_extended_states.png`；编译 0 错 4 既有警告，
  DLL SHA256=`dc6ed93272aad304e79e3727a197ae62aa12854a1c603f87523e954e0fbef349`，已部署（哈希一致）。

### 49. 终极甲链路回退到 Code Red 权威帧表（2026-12-04 16:00）
- 用户实机反馈：行走方向反、站定射击脚抖、冲刺/冲刺射击抖动、跳跃射击掉回裸X、多种场景抽搐。
- 提示：去看原版帧逻辑（X6/Code Red）、参考已载入的普通X、确认素材帧没提取错。
- **证据链**：
  - `assets/data/x6_x.json` 原版帧表：idle=4 / Run=14 / Dash=2 / Jump=4 / Run_shoot=14 /
    Dash_shoot=2 / Jump_shoot=4 帧；Code Red `UltFrameTable` 逐项一致。
  - 之前 PS1 大图链路是  idle=10 / run=5 / dash=6 / jump=11 / run_shoot=5 / dash_shoot=10 / jump_shoot=8，
    帧数与帧序全部靠肉眼猜分段 → 抽搐、抖动根因。
  - 朝向 IoU（alpha 轮廓）：裸X vs CodeRed 原图 0.804 / 镜像 0.539（同向）；
    裸X vs PS1 原图 0.562 / 镜像 0.833（PS1 反向）→ "行动方向与朝向相反"根因。
  - "Code Red 只有甲片、脸是空的"是误判：`Armor_parts/Ultimate_Armor/` 是完整人物帧（有脸有甲）。
- **改动**：
  - `GetFramesForCurrent()` 终极甲分支：PS1 `GetArmorFrame(ArmorId.Ultimate,...)` → `GetUltimateArmorFrame(anim)`。
  - `UltAnimName()` 补 NovaStrike/Crouch/CrouchShoot/CrouchChargeShot 映射（之前缺，导致回退裸X）。
  - 帧率自适应 `ArmorAdjustedFps()`：终极甲跳过（帧数已与原版一致，不能再按 PS1 帧数缩放）。
- 预览 `_diag/ult_codered_authoritative.png`；编译 0 错 4 既有警告，
  DLL SHA256=`d7a059c1bad2d2b3b72ba9506ac72bb20f8d762e52b55efa771bf6686e9ff9d4`，已部署（哈希一致）。
- PS1 终极甲素材（`assets/baked/armors/ultimate/` + `x4_ultimate_r1/`）保留作档案，但游戏不再加载。

### 50. PS1 终极甲重新精确切分（2026-12-04 16:30，待用户确认预览）
- 用户纠正：Code Red 素材是单盔甲层（需叠加裸X、缺元素），不能当完整人物；坚持 PS1 大图链路。已撤销第49节的链路切换。
- 用户指出根因：**同一行含同属性不同状态区域**（如 Idle 行有 Idle / Idle(Blink) / Idle(Low HP) / (Unused)），之前把整行按单一状态处理 → 帧数对不上、抽搐。
- 基于 `_diag/labelmap_b{b}_{L,R}.png` 逐字读标签 + 像素 x 映射到帧号，精确分段：
  - b01: Idle=0-1 / Idle(Blink)=2-9 / Idle(LowHP)=10-14 / (Unused)=15-19
  - b02: Shoot=0-1 / Shoot(Charged)=2-6 / (Unloaded) / (Unfixed)=11-12
  - b03: Walk Start=0-1 / Walk Loop=2-14 / (Unfixed)=15-16
  - b04: Shoot+Walk Start=0-1 / Loop=2-13 / (Unfixed)=15-17
  - b05: Dash Start=0-1 / Loop=2-3 / End=4-5 / (Unloaded)=6-7 / (Unfixed)=8-10 / Shoot+Dash=11-19
  - b06: Jump=0-7 / Land=8-10 / Shoot+Jump=11-18 / Shoot+Land=19-21
  - b07: WallCling=0-3 / WallKick=4-7 / Shoot+WallCling=8-11 / Shoot+WallKick=12-13 / Crouch=14-15 / Shoot=16-17 / (Charged)=18-19
  - b16: NovaStrike=0-6 / (Original)=7-9 / Defeated=10-15
  - b17: HurtA=0-4 / (Unused)=5-7 / HurtB=8-12 / HurtC=13-16 / (Original)=17-18
- 朝向实证（用游戏实际帧源 spr_pla_X_idle.png 朝右为基准）：PS1 帧镜像 IoU 0.784 / 原图 0.564（jump 0.764/0.515）→ **PS1 帧必须水平镜像**。第49节"同向"结论用错基准帧，作废。
- 当前条带脚底 y=95、中心抖动≤1px，对齐本身没问题；抽搐来自混状态帧 + 无播放序。

### 51. PS1 终极甲标签分段最终定案 + Nova 5+3 逻辑 + Walk 漏切修复（2026-12-04 17:15）
- 用户截图证明 Idle 红线前=4帧、红线后=Idle(Blink)。第50节分段仍是肉眼估的，作废。
- **分段方法（铁律）**：标签是白色像素（RGB>235），把标签像素 x 范围映射到 band 的格号 →
  该格就是标签段的起点，下一标签起点-1 是终点。禁止肉眼估范围。
- **最终分段（标签像素 x→格号实证，用户已确认）**：
  - b01: Idle=0-3(4帧) / Idle(Blink)=4-9(6帧) / Idle(LowHP)=10-15 / (Unused)=16-19
  - b02: Shoot=0-4(5帧，0-1射击+2-4收尾) / Shoot(Charged)=5-11(7帧三阶段蓄力) / (Unfixed)=12
  - b03: Walk Start=0-1 / Walk Loop=2-14 / (Unfixed)=15-16（cell10 漏切已修，见下）
  - b04: Shoot+Walk Start=0-1 / Loop=2-14 / (Unfixed)=15-17
  - b05: Dash Start=0-1 / Loop=2-4 / End=5-8 / (Unused)=9-10 / Shoot+Dash=11-19
  - b06: Jump=0-7 / Land=8-10 / Shoot+Jump=11-18 / Shoot+Land=19-21
  - b16: Nova=0-7 / (Original)=8-11 / Defeated=12-15
- 用户 5 条提示逐条证实：Idle 红线前4帧、Shoot 0-1/2-4/5-11、Dash Loop2-4/End5-8、Nova 0-7，
  "Shoot态与非Shoot态一一对应"（原版帧表 Run=Run_shoot=14 / Dash=Dash_shoot=2 / Jump=Jump_shoot=4 /
  Wallcling=Wallcling_shoot=3）。第50节旧表全错。
- **Walk cell10 漏切修复**：`x4_r1_borders_from_allcells.json` band3 cell10 宽106px（正常41-58）
  塞两帧；蓝底 RGB(27,89,153) 贯穿线检测发现 x=511-519 分隔，已在 x=517 插入边界，
  band3 17→18格。备份 `.bak_walkfix`。
- **Nova 逻辑改为 PS1 专属 5+3（用户定，不套 Code Red 6+4）**：
  原版无独立 Nova 粒子节点（`Entity_Player_X_Weapon_manager.gd::nova_strike()` 只建音效/hitbox/timer），
  特效帧烤在图集里作为角色 sprite 播放。PS1 素材按大图=起手前5帧(格0-4，第5张是特效但算起手)
  + 特效3帧循环(格5-7)。
- **朝向实测（新切帧）**：PS1 idle cell0 vs 游戏裸X idle，归一化后 alpha IoU
  原图0.562/镜像0.833(f0)、原图0.560/镜像0.885(f1) → **落地必须水平镜像**。
- 状态：用户已确认分段可用；尚未落地游戏素材/代码，仅改诊断 borders json。预览
  `_diag/ult_resegment_preview.png`、`_diag/ult_fix_walk_nova_preview.png`、
  `_diag/nova_original_fx_analysis.png`。
