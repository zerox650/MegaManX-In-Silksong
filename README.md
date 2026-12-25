# MegaManX in Silksong

![MegaManX in Silksong 封面](docs/cover.jpg)

把《洛克人 X》系列的角色、盔甲与战斗系统搬进《空洞骑士：丝之歌》的 BepInEx 5 Mod。
以《洛克人 X6 / Code Red》的逐帧判定与动画数据为基准，自研投射物、近战判定、能量与拼刀系统，并在原生存档与场景流程下接管大黄蜂。

> 当前版本：**v1.0.2**（对应 `Releases/MegaManXInSilksong-v1.0.2.zip`）

## 使用声明

- **不允许使用本 Mod 盈利**：禁止任何形式的商业使用、付费分发或变相收费。
- **不允许移动版移植**：禁止将本 Mod 移植到移动端或用于移动版游戏。
- 《洛克人 / Mega Man》系列版权与角色美术归**卡普空（Capcom）**所有；《空洞骑士：丝之歌》版权归 Team Cherry 所有。

## 功能概览

- **可玩角色**
  - **X**：裸 X、猎鹰装甲（Falcon）、影装甲（Shadow）、终极装甲（Ultimate），四套外观与招式独立。
  - **Zero**：X6 光剑三段斩 / 冲刺斩 / 空中斩 / 下劈 / 升龙斩，支持光剑拼刀与远程弹反弹-消除。
  - **幻梦零（Genmu Zero）**：Zero 的状态叠加（非独立技能），改变招式分派、剑气与受击规则。
- **X 的技能与机制**
  - 泡泡弹 / 蓄力弹：普通弹 **18**、一段蓄力 **25**、二段蓄力 **54**（终极甲二段蓄力 **70**）；影甲普通射击改为三向手里剑，蓄力月牙 **54**。
  - 猎鹰甲：千兆针雨 12 列 / 每波 6 发均匀铺满全屏、单发 **20**；飞行护盾接触伤害 **1**。
  - 影甲：C 键必杀「円光輪」双月牙环绕（单发 **10**、20Hz 高频命中）、攀墙不下滑、免疫尖刺、禁用空中冲刺。
  - 终极甲 / 裸 X：天星击伤害 **99**（终极甲）/ **70**（裸 X），终极甲入场爆发 **5**；换甲消耗 **10**，切换终极甲消耗 **50** 且需能量高于 **80**。
- **Zero 的技能与机制**
  - 光剑三段斩 / 冲刺斩 / 空中斩 / 升龙斩统一 **34**（下劈仍走骨钉 ×2）；拼刀与弹反消除远程弹。
  - C 键与方向键三招必杀（消耗 **10**）：真·灭闪光、落凤破（穿墙能量弹）、天照霸（程序化 6 条青白光柱以人物为圆心平移环绕，每柱 **10**、默认 **6 次/秒**）。
  - 幻梦零：需 ≥**50** 能量进入，每秒回血 **1**、耗 **10** 能量，能量低于 1 自动退出；免疫 1 血伤害、2 血变 1 血且受击不进硬直。绿月牙与 12 向空圆斩 **34**、全屏攻击 **50**、↑+C 大剑气 **100**、超大蓄力剑气 **100**，附带气焰。
- **能量获取与消耗**
  - 命中回能：X **+5** / Zero **+2** / 终极甲 **+1**（原生下劈命中敌人同样生效）；草、器物、尖刺与非玩家伤害不回能。
  - 主要耗能：换甲 **10**、终极甲切换 **50**（门槛 >80）、猎鹰千兆 **10**、影甲円光輪 **10**、Zero 必杀 **10**、裸 X 天星击 **50**、护盾接触 **1**、进入幻梦零 **50**。
  - 能量上限、消耗与回能数值均可在设置界面或 `tuning.json` 中调整。
- **设置**：安装 ModMenu 时自动接入 ModMenu；未安装时自动注入**游戏原生 Options → MegaManX 设置**滚动菜单（伤害设置 / 功能开关 / 能量设置 / 法术免疫怪处理），效果与 ModMenu 完全一致，无需 F8 或前置 Mod。
- **存在彩蛋**：游戏内藏有彩蛋，等待玩家自行发现。

## 安装

1. 安装 BepInEx 5（Silksong 1.0.30000 对应版本）。
2. 解压 `Releases/MegaManXInSilksong-v1.0.2.zip`，将其中 `BepInEx/plugins/megamanx-insilksong/` 整个目录复制到游戏根目录对应位置：
   ```
   <Silksong>/BepInEx/plugins/megamanx-insilksong/
     ├── MegaManXInSilksong.dll
     └── tuning.json
   ```
3. 首次启动会自动生成/补全 `tuning.json`。运行中修改该文件约 0.5 秒后自动热载入，也可按 `F7` 强制重载。

## 默认按键

| 按键 | 功能 |
| --- | --- |
| `U` | 接管 / 切换 X ↔ Zero |
| `F6` | 交还控制权给大黄蜂 |
| `1` / `2` / `3` / `4` | 切换 X 外观：裸 X / 猎鹰 / 影 / 终极（Zero 按 `2` 进入/退出幻梦零） |
| `Z` | 跳跃（方向键移动，冲刺走丝之歌原生 Dash） |
| `X` / 鼠标左键 | 攻击 |
| `C` | 特殊攻击（终极甲天星击、Zero 特殊技；配合方向键触发三招必杀） |
| `F7` | 强制重载 `tuning.json` |
| `F9` | 导出 tk2d 图集（开发用） |

所有主要按键均可在 `BepInEx/config/io.github.zerox.megamanx-insilksong.cfg` 中改绑。

## 从源码构建

```bash
cp SilksongPath.props.example SilksongPath.props   # 填入本机 Silksong 安装目录
dotnet build MegaManXInSilksong/MegaManXInSilksong.csproj -c Release -p:SkipCopyMod=true
```

- Debug 构建：使用本机 `SilksongFolder` 的 DLL 引用并保留全部诊断日志，编译后自动复制到 `SilksongPluginsFolder`。
- Release 构建：使用 NuGet `Silksong.GameLibs`，启用 `#if RELEASE` 日志过滤（静默本 Mod 日志），不生成 PDB；发布包放在 `Releases/`。
- `assets/baked/**/*.png` 与 `assets/audio/*.raw` 作为嵌入资源编入 DLL；改动 PNG 后必须重新编译。

## 版本记录

### v1.0.2
- 植被与投射物命中链收敛：草 / 树莓等软植被可正常割取与采集、X 子弹命中软植被后穿透不消失；排除 v92 空间重定向、割后残草残碰撞、`Scene Appearance Region` 场景外观体积与 `DebrisPiece` / `ObjectBounce` 动态碎块吞弹。
- 战斗与手感修复：原生下劈命中敌人正常回能（X +5 / Zero +2 / 终甲 +1）；猎鹰甲防护盾可伤害带 `HealthManager` 的 trigger 木桩；雪山寒冷 / 冷水 / 脏水环境免疫；高速移动过场景不再弹回上一场景。
- 菜单与设置修复：原生 Options 的 MegaManX 设置页不再空白、返回不再卡死；穿戴猎鹰甲与换人后的血条 / 帧率恢复正常。
- 平衡调整：猎鹰甲千兆针雨改为 12 列 / 每波 6 发均匀铺满全屏、单发固定伤害 20。
- 性能修复：移除坐椅子后 1Hz 存档诊断心跳的全程序集类型扫描，根治移动时每秒一次的帧时间抽动；接管态 HUD / OnPreCull / 环境免疫热路径降载。
- Release DLL SHA256：`085afcc44f5054de65589951d90b794fea658442e35f5f9f8c3baafa6a087720`

### v1.0.1
- 修复丝母地面地刺（`Spike Collider`）无法被 Zero 打中/打下去：临时伤害源 `DamageEnemies.Tinked` 等 `UnityEvent` 未初始化导致原生 tink 链在 `OnTinkEffectTink()` 抛 NRE。
- 修复 `NailTravelGuardShared.IsPropSource` 只识别 `Component` 而漏判 `GameObject`，恢复 tink 火花精确落点并消除误报日志。
- 汇总 v1.0.0 之后全部修复：拼刀分类对齐原版 `DamageHero` 并加防重入/顿帧闸门、地刺/器物判定兜底、Zero 命中 +2 能量、双死交还后锁定、蒸汽复位链收敛与大黄蜂动画/相机/跑速恢复等。
- Release DLL SHA256：`d905bf6dd56e78212bfc9edb53d8a7be50218a3c5cca065c742e6651864c2ed7`

### v1.0.0
- 首个正式发布：幻梦零全套、天照霸、原生 Options 滚动设置（ModMenu 自动检测）、四套 X 装甲与 Zero 战斗系统。
- 关闭诊断日志输出。
- Release DLL SHA256：`d031010adea0c63f966d18bdd11e841c97c9848426a74d74342347960dcf7a00`

## 素材与致谢

- 角色与特效素材来自《洛克人 X》系列（Capcom / Sprite-Inc）及《 Mega Man X Code Red 》（Dr-Doofus-The，MIT 许可仅覆盖其代码与项目自有资源，**不覆盖 Capcom 角色美术**）。
- 本仓库仅供个人学习与 Mod 开发交流，具体使用限制见「使用声明」。
- 判定与动画参数参考 `Mega Man X6` / `Code Red` 的 `EntityPlayer_Zero.tscn`，由 `tools/gen_x6_data.py` 机械导出至 `X6Data.generated.cs`。
