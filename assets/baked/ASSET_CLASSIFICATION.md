# 素材分类索引（用户口径 · 2026-12-18 重写）

> 本文件是取帧的**唯一依据**。改版时间 2026-12-18 22:38。旧版备份 `_diag/asset_review_20261218/ASSET_CLASSIFICATION.md.bak_before_rewrite_20261218`。
> 本版基于用户 22:37 对 `face_check.png` 的**逐图亲自指认**重写，不再由我凭肉眼/目录名判断。

## 一、判据（用户定，优先级从高到低）

1. **脸部判据（2026-12-18 用户新增，最高优先级）**：
   - **能看到脸 / 露肤 / 有五官** → `FULL` 完整人物，可直接用。
   - **全头盔面罩、看不到脸** → `ARMOR_ONLY` 单甲层，**禁止当完整人物**，必须叠加裸X，且单独备注。
   - `armors/*` 游戏条带虽然多为头盔看不到脸，但属"游戏在用正常条带"，是给对应装甲角色用的成品，**不当作通用完整人物源去挪用**，也不算需要叠裸X的裸单甲源——单独一类 `GAME_STRIP`。
2. **R1 / 区域1 / FULL** = 完整人物可直接用；**R2 / R3 / 区域3 / Code Red / ARMOR ONLY** = 单甲层，必须备注、必须叠裸X、禁止当完整人物。
3. **取帧必须从 `tools/x6_work/sheets_clean/` 保色原图切**，绝不从 `baked` 归档取（baked 去绿幕会把角色青绿装甲当背景抠掉）。
4. 逐帧必须标注"这一帧是什么动作"（groups 字段），无铁证标 `PENDING_USER_CONFIRM`，**禁止自行判断动作/坐标**。
5. manifest 标签归属要准（历史错误：JZB 错归到 Magma Blade 上方行，已在 x4_ultimate_r3 修正）。
6. **分类以用户指认为准**，我不得自行"翻案"改类别；有疑问一律先问用户。

## 二、用户逐图指认铁证（face_check.png，2026-12-18 22:37）

图路径：`_diag/asset_review_20261218/face_check.png`（5列×2排）。用户原文逐格对应：

### 第一排
| 格 | 图 | 用户指认 | 分类 | 特征 |
|---|---|---|---|---|
| 1 | `x/spr_pla_X_idle.png` | 普通X（面朝右）人物较大 | `BARE_BASE_FULL` | 有脸 |
| 2 | `x/Armor_parts/Ultimate_Armor/spr_pla_X_ultimate_armor_idle.png` | **单终极甲（面朝右）较大** | `ARMOR_ONLY` ⚠ | 全头盔无脸，**唯一单甲**，禁止当完整人物 |
| 3 | `armors/x/idle.png` | 普通X（面朝左） | `GAME_STRIP` | 有脸 |
| 4 | `armors/falcon/idle.png` | 猎鹰甲，正常（面朝右） | `GAME_STRIP` | 正常 |
| 5 | `armors/shadow/idle.png` | 忍者甲（面朝右），左手腋下绿色没抠干净（影响不大） | `GAME_STRIP` | 已知小瑕疵，见第五节 |

### 第二排
| 格 | 图 | 用户指认 | 分类 | 特征 |
|---|---|---|---|---|
| 1 | `armors/ultimate/idle.png` | 终极甲，正常（面朝右） | `GAME_STRIP` | 正常 |
| 2 | `armors/blade/idle.png` | 剑圣甲，正常（面朝左） | `GAME_STRIP` | 正常 |
| 3 | `armors/gaea/idle.png` | 盖亚甲，正常（面朝左） | `GAME_STRIP` | 正常 |
| 4 | `x6_barex_states/b21/f00.png` | 普通X（Victory帧）人物较大 | `BARE_BASE_FULL` | 有脸，v108 用户确认起步帧模板 |
| 5 | `armors/zero_x5/idle.png` | Zero 未去除蓝色背景 | `GAME_STRIP` | 已知瑕疵，见第五节 |

**结论**：face_check 中**只有第 1 排第 2 格 `x/Armor_parts/Ultimate_Armor/` 是单甲层**，其余 9 张均为正常完整人物或游戏在用条带。

## 三、目录分类总表

### A. BARE_BASE_FULL —— 裸X完整人物基底（有脸）
| 目录 | 文件数 | 说明 | 用法 |
|---|---|---|---|
| `x6_barex_states/` | b16(18)/b17(15)/b18(25)/b19(15)/b20(18)/**b21(9)**/b23(16)/b25(24)/b26(31) | X6 PS1 切帧，裸X各动作 band | 普通X身体帧；单甲合成基底；b21=Victory/灵丝升腾起步（v108 定案） |
| `x/`（Godot 序列帧，26 png） | 26 | Godot 官方裸X逐动作图集（spr_pla_X_*），有脸、人物较大 | 完整人物源，参考/取帧可用 |

### B. ARMOR_ONLY ⚠ —— 单甲层（全头盔无脸，禁止当完整人物）
| 目录 | 文件数 | 说明 | 用法 |
|---|---|---|---|
| `x/Armor_parts/Ultimate_Armor/` | 20 | **用户 22:37 指认：单终极甲，全头盔无脸** | ⛔ 禁止当完整人物；要终甲完整人物用 `armors/ultimate/` 或 `sheets_clean/X4_Ultimate.png` 重切 |
| ~~`x4_ultimate_r3/`~~ | 294 | 终极甲单甲归档，历史 JZB/Magma 标签错归 | ⛔ 已隔离 |
| ~~`x5_falcon_r2/`~~ | 259 | 猎鹰单甲归档，b19 f02 缺头/f05 能量场被抠 | ⛔ 已隔离 |

### C. GAME_STRIP —— 游戏在用正常条带（96格高，对应装甲角色的成品帧）
| 目录 | 文件数 | 用户指认 | 用法 |
|---|---|---|---|
| `armors/x/` | 6 | 普通X（面朝左） | 游戏加载，正常 |
| `armors/falcon/` | 35 | 猎鹰甲正常 | 游戏加载，正常 |
| `armors/shadow/` | 36 | 忍者甲正常 | 游戏加载；腋下绿小瑕疵见第五节 |
| `armors/ultimate/` | 22 | 终极甲正常 | 游戏加载；**终甲完整人物取这套** |
| `armors/blade/` | 6 | 剑圣甲正常 | 游戏加载，正常 |
| `armors/gaea/` | 6 | 盖亚甲正常 | 游戏加载，正常 |
| `armors/fourth/` | 6 | （用户未单独点名，同批正常） | 游戏加载，正常 |
| `armors/zero_x5/` `armors/zero_x6/` | 5/5 | Zero 蓝底未去 | 游戏加载；瑕疵见第五节 |
| `armors/falcon/down_slash_saber/` `armors/ultimate/down_slash_saber/` `shared/down_slash_saber/` | 8/9/8 | 下劈剑光，140×140 | 游戏加载 |
| `zero/` `zero/Attacks/` `zero/Attacks/Saber/` `zero/Attacks/ShinMessenkou/` | 11/26/13/27 | Zero 动作与剑技 | 游戏加载 |
| `fx/` | 31 | 特效层 | 游戏加载 |
| `x8_hud/` | 6 | HUD 图标 | 游戏加载 |

### D. 保色原图（重切唯一来源，干净）
| 目录 | 文件数 | 说明 |
|---|---|---|
| `tools/x6_work/sheets_clean/` | 11 | PS1 原图保色版（RGBA），**取帧/重切必须从这取**：X4_Ultimate / X5_Falcon / X5_Fourth / X5_Gaea / X5_Ultimate / X5_Zero / X6_Blade / X6_Falcon / X6_Shadow / X6_X / X6_Zero |
| `tools/x6_work/sheets/` | 10 | PS1 原图 RGB（对照用，抠色请从 clean 版） |

### E. 已隔离 ⛔（抠色坏/单甲/错素材，mv 未删，禁止取帧）
位于项目根 `_quarantine_wrong_assets_20261218/`，**不在 `assets/baked/` 下故不嵌入 DLL**。详见该目录 `README.md`。

| 隔离目录 | 原分类 | 隔离原因 | 正确替代 |
|---|---|---|---|
| `falcon_victory_v110wrong/` | 错素材 | v110 误导入：先 r2 单甲无人物、后 r1 baked 抠色 | 尚未落地；见第六节 |
| `x4_ultimate_r1/` | FULL | b18 盔甲颜色异常 + baked 抠色 | `armors/ultimate/` |
| `x4_ultimate_r3/` | ARMOR_ONLY | 单甲归档，标签曾错归 | `armors/ultimate/` |
| `x5_falcon_r1/` | FULL | b19/b17 baked 抠掉青绿装甲（青绿像素 0 vs clean 30/39/28） | `armors/falcon/` |
| `x5_falcon_r2/` | ARMOR_ONLY | 单甲归档，b19 f02 缺头/f05 能量场被抠 | `armors/falcon/` |

### F. 备份/诊断（非取帧源）
- `armors/ultimate_backup_20261204_v3/`(19)、`_v4pre/`(20)、`zero/Attacks/_backup_*`、`shared/down_slash_saber_backup_*`：历史备份，禁止删（用户怕误删正常素材）。
- `assets/baked/` 根目录 `_*.png` 49 张：诊断/预览图（`_b06_probe`/`_x8hud_*` 等），非游戏加载资源。
- `tools/x6_work/sliced/*`、`tools/x6_work/*` 除 sheets/sheets_clean 外：切帧中间产物。

## 四、取帧前强制自检（每次必须执行）
1. 打开本索引 + 目标 manifest 的 `_meta.classification`。
2. **看脸**：目标目录代表帧放大后有无脸/五官 → FULL 还是单甲/条带，按第 1、2 节判据。
3. 需要完整人物 → 只能从 A 类（BARE_BASE_FULL）或 D 类（sheets_clean）取；**绝不从 B 类单甲、E 类隔离区取**。
4. 需要装甲完整人物 → 用 C 类对应 `armors/<装甲>/`，或从 D 类 `sheets_clean` 按官方坐标重切。
5. 逐帧标注动作，无铁证标 `PENDING_USER_CONFIRM` 并问用户。
6. 取完自查：青绿/肤色像素是否被抠掉（对照 clean 源统计）。

## 五、已知瑕疵（记录，不擅自修）
- `armors/shadow/idle.png`：用户 22:37 指认"左手腋下部分绿色没抠干净，影响不大"。
- `armors/zero_x5/idle.png`：用户 22:37 指认"Zero 未去除蓝色背景"。
- 隔离区 `x4_ultimate_r1/b18`（盔甲颜色异常）、`x5_falcon_r1/b19`（手臂大腿青绿被抠）：用户已判错，禁止再用。

## 六、未决事项（等用户拍板，不自行处理）
- [x] **三甲 Victory 已落地（v111，2026-12-19）**：从 `sheets_clean` 保色源按官方标签重切 f00–f05（F05 用户确认保留），落地 `armors/{falcon,shadow,ultimate}/victory/`。`GetFalcon/Shadow/UltimateSuperJumpVictoryFrames()` 全部指向正常路径，v110 悬空引用已消除。部署 SHA=`59d587d6…`。详见 `_diag/v111_report.md`。
  - 判据补记：Victory/Exit 标签归属曾判反（Exit 正下方是 f4 非 f5），但游戏本就要用 f4/f5 两帧，结果正确、不影响 v111。Exit 段 f4–f9 的 f8/f9 是**两个分开绿框**（地面收束能量条 / 空中上升能量条），不能按连通块合并。
- [ ] `armors/falcon/victory/` 隔离区最终处置（重切替换 / 删除 / 保留隔离）——正常帧已在游戏用，隔离区保留作证。
- [ ] x4_ultimate_r1 其余 band 的逐帧分段用户确认。

## 八、sliced 标签认字 + 全局索引（2026-12-19 新增）
- **缺口根因**：10 套 sliced 的 `labels.json` 只有标签白字 x 坐标、无文字动作名 → 每次取帧都得重新看图认字，"一下找不到"。
- **X6_Shadow 已做样板**（用户确认分区口径后）：
  - `labels.json` 每行新增 `action_labels`（row_name / classification / segments 文字+起始帧 / usage 警示），原坐标字段不动。
  - **分区铁律**：r00–r20 (y25–1853)=`FULL` 完整人物；r21–r40 (y1881–3588)=`ARMOR_ONLY` 单甲区（**不是"重复套"**，是同动作的单甲版，⛔禁止当完整人物、必须叠裸X）。r40=调色板参考非动作。
  - 分区产物：`_diag/shadow_zone_split_20261219/ZONE_{FULL,ARMOR_ONLY}.md` + 两张预览图。
  - 认字核对图：`_diag/shadow_labels_hd_20261219/board_*.png`（41 行高清标签）。
  - 自检：r16 `Rising Fire [X4]/Wing Spiral [X5]` 正下方第一帧=f18（用户 01:43 确认，忍者甲灵丝升腾上升固定帧）。
- **全局索引**：`_diag/material_index/index.html`（自包含单文件，963 项）——汇总 baked 成品 / sliced 逐行 / sheets_clean 保色源 / 隔离区，支持搜索+分类筛选+点开看完整路径。生成器 `_diag/build_material_index.py`。
- **其余 9 套已补标注（394 行）**：X4_Ultimate/X5_Fourth/X5_Gaea/X5_Ultimate/X5_Zero/X6_Blade/X6_Falcon/X6_X/X6_Zero，每行 `action_labels` 含行级动作名 + classification + zone_note 分区说明。
  - **分区结论（看图判定，待用户复核）**：X6 系（Falcon/Blade/影甲）+ X4/X5_Ultimate 都有 `FULL 完整人物` + `ARMOR_ONLY 单甲第二套`（r20/r21 起）+ `PALETTE 调色板`；X5_Gaea 仅 FULL+调色板无单甲套；X6_X 裸X全 FULL；X5_Fourth = 第四装甲 FULL + 裸X基底 BARE_BASE_FULL；X5_Zero/X6_Zero = GAME_STRIP（蓝底未去瑕疵）+ 月牙调色板。
  - 段级逐帧动作名未对 9 套全做（帧号算法易错，避免编造），需要时看图确认，参考 X6_Shadow 样板。
  - 脚本 `annotate_remaining_sets.py`；备份 `_diag/_bak_labels_remaining_20261219/`。索引 UNANNOTATED 已归零。

## 七、历史错误记录（我犯过的，防复发）
1. **v110 区域错误**：装甲 X 准备帧误用 `x5_falcon_r2/b19`（单甲无人物）、`x5_falcon_r1/b19`（baked 抠色）。正解：从 `sheets_clean` 保色源重切。
2. **隔离后展示又捡回坏帧**：`victory_current_state.png` 从隔离区取 r1 b19/b18 拼图，隔离白做。⛔ 展示/取帧一律不得读隔离区。
3. **自行翻案分类**：我曾想把用户指认为单甲的 `x/Armor_parts/Ultimate_Armor/` 改成"完整人物"。⛔ 分类用户说了算，不许自行改判。
4. **脸判据缺失**：此前靠"看着像完整小人"判断，错把全头盔无脸的单甲当完整人物。⛔ 今后一律看脸。
5. **JZB/Magma Blade 标签错归**：x4_ultimate_r3 b9=JZB、b10=Magma Blade，已修正保留 `.bak_pre_label_fix`。
6. **抠色淡 / alpha 软边**：PS1 实色被 alpha 公式削淡 → `SOLID_RGB` 保护（v108）。
7. **.NET 补零**：`$"f{i:02d}"` 生成 `f02d.png` → 必须 `{i:00}`（v107）。
