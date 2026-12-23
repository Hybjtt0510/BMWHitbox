# BMWHitbox

**《黑神话：悟空》判定框可视化 Mod · v0.82**

把敌人的**闪身判定框（蓝色）**和**攻击判定框（黄色）**实时画到游戏画面上，并提供全局倍速、棍势预设、满棍势、真实无敌、霸体、识破/退寸、法术无冷却等测试工具。

## 下载与安装

**下载：** [点击下载 BMWHitbox-v0.82.zip](https://github.com/Hybjtt0510/BMWHitbox/releases/download/v0.82/BMWHitbox-v0.82.zip?download=1)（[Releases 页面](https://github.com/Hybjtt0510/BMWHitbox/releases)）。不要下载 GitHub 的 `Source code` 压缩包。

1. 完全退出游戏。
2. 解压 `BMWHitbox-v0.82.zip`。
3. 在解压后的目录打开 PowerShell，运行：

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1
   ```

4. 启动游戏。按 `Ctrl+Num1` 开启检测，再按 `Num2` / `Num3` 显示判定框。

> 前提：已安装 UE4SS 和 CSharpLoader（见下方“运行要求”）。脚本会自动查找游戏目录；找不到时加 `-GameDir "你的游戏安装目录"`。可先加 `-DryRun` 只查看安装位置。脚本会备份被覆盖的旧文件。
>
> 仅供学习、单机测试与个人调试使用。请先备份存档；游戏更新后可能失效或闪退。

---

## 功能

- **闪身判定框（蓝色）**：`BANS_GSAttackWarnning` 的攻击预警判定球，以及带真实闪身窗口的子弹/法术场 warning。
- **攻击判定框（黄色）**：`BANS_GSSweepCheck` 的伤害判定球，以及投射物伤害体。
- **技能效果范围（SkillEffect）**：通过 `BAN_GSTriggerEffect` 读取技能效果描述并绘制范围（当前支持 `AnnularSector` / `Circle`），用于补充 BANS 之外的伤害范围（例如部分闪电、冲击波）；显示跟随 `Num3` 攻击判定框。
- **精确闪身窗口**：闪身判定框区域命中玩家时，游戏会打开 `BUS_PreciseDodgeComp` 的精确闪身窗口；Mod 可按这个窗口提供监测日志（默认关闭）。
- **全局速度**：`0.05x–20x` 的全局 QPC 倍速；默认慢速预设 `0.1x`，快速预设 `10x`，数字小键盘可随时加减速、复原。
- **F9 面板**：水墨风格浮层（1320×920）；判定框开关置顶可点（检测总开关、闪身判定框、攻击判定框、BPOD 身体框），下方是棍势/基础攻击/当前血量/速度、时间流速与状态开关，右侧快捷键按方向键 / Num / Ctrl 分组。
- **棍势预设**：在 F9 里应用一次“棍势”即可保存目标；以后按 `Num6` 可一次性回到该值。
- **满棍势**：`Num5` 每 50 ms 把当前 `Pevalue` 补到上限，独立于 `Num6` 的一次性预设。
- **真实无敌**：`Num8` 或 F9 切换，使用游戏原生 `ImmueDamage` 免伤。
- **霸体**：`Num7` 或 F9 切换，使用游戏原生 `ImmueStiff` 免疫硬直。
- **基础攻击 / 当前血量**：F9 一次性设置；基础攻击只写 `AtkBase`，当前血量只写 `Hp` 并保存预设；`Num*` 可把当前血量设为预设。
- **恢复正常攻击力**：F9 按钮或 `Num/`，由游戏原生属性系统重算。
- **方向键开关**：`↑` 识破/退寸必成功、`↓` 法术无冷却、`←` 翻滚必闪身、`→` 定身必瞬击。
- **安全回速**：暂停、退出菜单或游戏线程长时间停顿时，自动把速度恢复到 1x。
- **热键音效**：开关类热键有高/低音提示（需要 `sfx*.wav`）。
- **BPOD 过滤**：隐藏常驻且不造成伤害的 BPOD 巨大攻击判定框；不影响闪身判定框。
- **投射物/魔法场区分**：蓝/黄按实际可触发闪身的来源分类，而不是只看配置字段名。
- **尺寸与显示修正**：支持 `CustomShape(5)` 的静态网格包围盒；投射物按 `CheckShapeIsValid` / `EnableSweepCheck` / `SweepDelayTimer` 门控；非伤害子弹按 `bHasDmgEffect` 过滤。
- **事件与诊断日志**：记录 BANS、投射物、SkillEffect 触发、形状、绑定、速度/帧间隔和精确窗口监测；可用 `perf.on` / `diag.on` 按需开启性能/诊断日志。

---

## 特别说明：与风灵月影的关系

本项目**没有针对风灵月影做专门的兼容适配**。风灵月影是闭源软件，早期尝试适配时遇到过兼容性问题，之后没有继续做适配。两者同时使用可能出现快捷键冲突、数值/时钟叠加等不可预期行为；需要使用风灵月影的其它功能时，建议单独运行并自行评估兼容性。

本项目以判定框可视化为核心，并集成少量常用的辅助功能（全局倍速、棍势预设、满棍势、真实无敌、霸体、识破/退寸、法术无冷却等）。希望它能为喜欢反复挑战、研究 Boss 招式和练习闪身/识破的玩家提供一些便利。

---

## 运行要求

- Windows 10/11 x64（Steam 版《黑神话：悟空》）
- 已安装 **UE4SS v3.0.1 Beta #0**（黑猴适配包，Git SHA `bbdd918`，2024-08-29）
- 已安装 **CSharpLoader 0.0.6 兼容版**
- 本版本使用与当前工作机相同的加载器和游戏构建；其它游戏版本/加载器版本未验证

本项目**不包含** UE4SS、CSharpLoader、游戏本体或其资源文件。前置下载和放置位置如下；**不要下错版本**：

| 前置 | 在哪里下载 | 下载哪个文件 | 解压后放到哪里 |
|---|---|---|---|
| **UE4SS** | [Nexus Mods 黑猴专区 Files 页](https://www.nexusmods.com/blackmythwukong/mods/19?tab=files&file_id=400) | 主文件 **`WukongUE4SS 1.3`**（文件 ID 400，2024-08-29；不是其它版本/旧文件） | 把 `dwmapi.dll` 和整个 `ue4ss` 文件夹放到 `<Game>\b1\Binaries\Win64\` |
| **CSharpLoader** | [GitHub 0.0.6 发布页](https://github.com/czastack/B1CSharpLoader/releases/tag/v0.0.6) | 直接下载 [B1CSharpLoader-compatible-0.0.6.zip](https://github.com/czastack/B1CSharpLoader/releases/download/v0.0.6/B1CSharpLoader-compatible-0.0.6.zip) | 把 `CSharpLoader` 文件夹和 `version.dll` 放到 `<Game>\b1\Binaries\Win64\` |

> Nexus 页面里通常有多个文件和老版本：只下载 **`WukongUE4SS 1.3`**。不要用 GitHub 上的 UE4SS 通用版；也不要安装 CSharpLoader 最新 0.0.8（JIT 模式可能和其它修改器冲突，本项目验证的是 0.0.6）。
> 已装好上述版本时，不要再覆盖/重装加载器；直接安装本 Mod 即可。

安装加载器时不要覆盖已有的其它 Mod；本 Mod 只应新增自己的 Mod 目录并启用 Lua Mod 名称。

---

## 手动安装 / 卸载

### 手动安装

设游戏安装目录为 `<Game>`，例如 `D:\Steam\steamapps\common\BlackMythWukong`。先完全退出游戏。

1. 把 `dist\` 下的以下文件复制到
   `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\BMWShapeBridge\`：
   - `BMWShapeBridge.dll`
   - `BMWSpeed.dll`
   - `sfx_on.wav`
   - `sfx_off.wav`
   - `menu_bg.jpg`（F9 面板背景）
2. 把 `dist\main.lua` 复制到
   `<Game>\b1\Binaries\Win64\ue4ss\Mods\BMWNativeObserver\Scripts\main.lua`。
3. 编辑 `<Game>\b1\Binaries\Win64\ue4ss\Mods\mods.txt`，确保存在一行：
   ```text
   BMWNativeObserver : 1
   ```
   如果原来没有，在文件末尾添加即可。
4. 启动游戏。

> 如加载器本身未安装或没有被注入，游戏不会加载 C# DLL 或 Lua 脚本；请先确认 UE4SS 和 CSharpLoader 正常工作。

### 卸载

1. 退出游戏。
2. 删除 `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\BMWShapeBridge\`。
3. 删除 `<Game>\b1\Binaries\Win64\ue4ss\Mods\BMWNativeObserver\`（如果该目录只有本 Mod 的文件）。
4. 从 `ue4ss\Mods\mods.txt` 中删除或把 `BMWNativeObserver` 改为 `0`。
5. 可选：删除 `%LOCALAPPDATA%\b1\shape_bridge\`（日志、预设等）。
6. 不要删除整个 `CSharpLoader\` 或 `ue4ss\`，除非你确认没有安装其它 Mod。

---

## 热键

小键盘；**NumLock 必须打开**。

| 键 | 作用 |
|---|---|
| `F9` | 打开/关闭面板（Esc 也可关闭；只在游戏前台显示） |
| `Ctrl+Num1` | 判定检测总开关（默认关；开=注册 hook，关=注销） |
| `Num1` | 慢速预设切换（默认 0.1x）；再按回原速 |
| `Num4` / `Ctrl+Num5` | 快速预设切换（默认 10x）；再按回原速 |
| `Num5` | 保持满棍势（每 50 ms 补到上限） |
| `Num6` | 一次性回到 F9 保存的预设棍势 |
| `Num7` | 霸体（免疫硬直）开关 |
| `↑` / `↓` / `←` / `→` | `↑`=识破/退寸必成功（共用一键），`↓`=法术无冷却，`←`=翻滚必闪身，`→`=定身必瞬击 |
| `Num2` | 闪身判定框（蓝色）显示开关 |
| `Num3` | 攻击判定框（黄色）显示开关 |
| `Ctrl+Num3` | BPOD/身体框显示开关 |
| `Num+` / `Num-` | 当前速度 ×2 / ÷2 |
| `Num.` | 速度复原到 1.0x |
| `Ctrl+Num.` | 全部重置（速度等运行状态） |
| `Num8` | 真实无敌（免伤）开关 |
| `Num/` | 恢复正常攻击力（一次性） |
| `Num*` | 当前血量设为 F9 保存的预设（一次性） |
| `Ctrl+Num/` | 暂停 / 恢复 |

打开检测后默认不显示任何框，需要再按 `Num2` / `Num3` 分别打开。

慢速/快速预设是切换式（默认 0.1x / 10x，F9 可改）；满棍势、真实无敌、霸体、显示框和四个方向键开关都是独立开关。

启用类按键播放高音“叮”，关闭/复原类播放低音“叮”。

> **Num0 不可用**：本机 UE4SS（2024-08-29 构建，3.x）有已知 bug，`Key.NUM_ZERO` 被错误映射到 Numpad9，所以本 Mod 不使用 Num0，改用 `Num1` 作为慢速/总开关，总开关改用 `Ctrl+Num1`。

---

### 闪身判定框和攻击判定框是什么意思

- **闪身判定框（蓝色）**是游戏的攻击预警/可闪范围。只有玩家位于闪身判定框范围内时，游戏才会为精确闪身组件打开窗口；闪身判定框不等于攻击判定框。
- **攻击判定框（黄色）**是实际伤害判定的范围/时间。
- **技能效果范围（SkillEffect）**也显示在攻击判定框层（`Num3`），用于 BANS/投射物之外的伤害效果（例如部分闪电、冲击波）。它是一次性触发，显示时间短，不代表持续判定。
- 两者可以同时出现，也可能只在空间上部分重叠。闪身判定框出现时不要假设一定会掉血；攻击判定框出现也不代表一定能精确闪身。
- 游戏中还有**没有任何 shape 的 warning 记录**。本 Mod 不会为这种记录凭空造一个闪身判定框；可通过日志和精确窗口监测判断这一招是否真的可闪。
- 当闪身判定框与攻击判定框完全重合时，为避免黄色线条盖住蓝色线条，默认只显示闪身判定框；此时关闭 `Num2` 可以看到攻击判定框。

---

## F9 面板

F9 打开水墨风格浮层（1320×920，背景 `menu_bg.jpg`，安装包会安装该文件）。面板分为：

- **判定框**：`检测总开关`、`闪身判定框`、`攻击判定框`、`BPOD 身体框` 四个按钮，可直接点击切换（与对应热键等效）。
- **数值调节**：显示当前棍势（含预设）、基础攻击和当前血量；输入后点“应用”。棍势“应用”会一次性写入当前值并保存预设目标；基础攻击只写 `AtkBase`；当前血量只写 `Hp`（夹在 1–HpMax）并保存到 `hp_preset.txt`。
- **时间流速**：显示当前流速；输入速度后点“设定”；`切到慢速` / `切到快速` 按钮对应慢速/快速预设；`慢速预设` / `快速预设` 输入后点“保存并应用”，保存到 `speed_presets.txt`。
- **状态开关**：`满棍势`、`无敌`、`霸体`，以及一次性按钮`恢复正常攻击力`。满棍势每 50 ms 补到上限，开启时手动棍势和 `Num6` 会被拒绝；无敌使用 `ImmueDamage` 真免伤（`Num8`）；霸体使用 `ImmueStiff` 免疫硬直（`Num7`）；`恢复正常攻击力`（`Num/`）让游戏重算属性，不改血量、棍势或倍速。旧版的自定义伤害减免输入已移除，需要免伤请用“无敌”按钮或 `Num8`。
- **快捷键**：右侧按“方向键 / Num 数字键 / Ctrl 组合”分组显示；方向键为 `↑` 识破/退寸、`↓` 法术无冷却、`←` 翻滚必闪身、`→` 定身必瞬击。
- **预设棍势的使用**：
  1. 在战斗中看 F9 显示的当前棍势/上限。
  2. 在“当前棍势”右侧输入框填目标值，点“应用”。当前值会被写入一次，同时保存目标（`focus_preset.txt`，跨启动保留）。
  3. 之后消耗棍势，按 **`Num6`** 一次性写回该目标。
  4. 该热键不是持续锁；`Num5` 才是持续满棍势。

面板中的“满棍势”和“预设棍势”是两套独立机制；不要把“初始棍势”理解成每场自动应用。

面板是无标题栏的独立顶置 Win32 浮层（不是 UMG 内嵌），顶部空白处可拖动，右上角 × 关闭；只在游戏在前台时打开，`Esc` 或 `F9` 关闭，切到其它程序后自动隐藏。`menu_bg.jpg` 缺失时会回退到纯色背景。

---

## 日志与排查

日志和数据位于：

```text
%LOCALAPPDATA%\b1\shape_bridge\
```

常用文件：

| 文件 | 用途 |
|---|---|
| `bridge.log` | C# 主日志：启动版本、钩子状态、事件处理、框生成、`STAT`、`PERF`、`MON`、`COST` |
| `events.tsv` | Lua 写出的 BANS/投射物/SkillEffect 事件 |
| `events.tsv.lua.log` | Lua hook/热键加载结果 |
| `control.tsv` | 当前速度、显示开关、控制序号、无敌/霸体/方向键状态 |
| `speed_presets.txt` | 慢速/快速预设值 |
| `focus_preset.txt` | `Num6` 使用的预设棍势 |
| `monitor.on` | 存在时开启精确窗口监测（见下） |
| `perf.on` | 可选：输出真实帧间隔与 Mod 耗时（`PERF` / `COST`） |
| `diag.on` | 可选：输出高频几何诊断日志（开销较高，排查后删除） |

### 常见问题

- **完全没有框**：确认已按 `Ctrl+Num1` 开启检测，并分别打开 `Num2`/`Num3`；确认日志出现 `init v0.82` 和 `HOOKS ON`。
- **某一招没有闪身判定框**：先看 `bridge.log` 是否出现对应 warning 和 shape。有些 warning 在游戏数据里本身就是空 shape；有些招式只由特定动画段触发。也可能是版本变化导致 hook 失效。
- **只有攻击判定框没有闪身判定框**：可能是投射物/魔法场的 warning 分类不同（魔法场需要 `bAttackWarningTriggerPreciseDodge=true`），或该 warning 确实没有开放闪身窗口。
- **某个下砸/踩脚没有闪身判定框**：部分 warning 的判定形状只有 `PD_` socket，这类 warning 已按判定形状处理。若仍有缺框，开启精确窗口监测后反馈日志。
- **投射物判定框尺寸异常**：支持 `CustomShape(5)` 的静态网格包围盒，并加入投射物激活门控；如果仍有异常，请附对应时间段的 `bridge.log`，重点看 `CUSTOM`、`CHECK`、`sweep` 相关行。
- **技能效果范围不显示或位置不对**：确认 `Num3` 已打开；在 `bridge.log` 中查找 `SKILLTRIGGER` 与 `SKILLRANGE unsupported`。目前只绘制 `AnnularSector` / `Circle`，其它 `RangeType` 会记录 unsupported；没有 `SKILLTRIGGER` 表示对应 notify 没有触发。
- **真实无敌 / 霸体没有生效**：确认对应热键或 F9 按钮已打开，再看 `control.tsv` 的 `invincible` / `poise` 状态；这些功能依赖游戏内部字段，游戏更新后可能失效。
- **识破/退寸没有成功或法术仍有冷却**：确认 `↑` / `↓` 已打开；看 `bridge.log` 的 `JUDGE gp(...)` / `immediate has288=` / `HP DROPPED` 与 `SPELLNOCD hooked` / `zeroed remaining cooldown entries`。`↑` 的识破/退寸失败时会真实扣血且不回补。
- **减速后卡顿**：QPC 路径使用非 1x 无锁读取；若再次遇到，保留 `bridge.log` 中的 `PERF` 行。
- **游戏闪退**：先确认是否同时装了两个以上重度 UI/性能类 C# Mod。退出游戏，保留 `b1.log` 与 `UE4SS.log`，再尝试只保留本 Mod 和加载器。不要在关卡加载过程中反复切图或热插拔 Mod。
- **F9 打不开**：先点一下游戏让它在前台；F9 是独立 Win32 浮层，切到其它程序会隐藏。若快捷键被其它软件占用，可在日志里查看 `RegisterHotKey` 错误。

---

## 精确闪身窗口监测（测试用）

这是一个轻量的调试功能，默认关闭：

1. 在 `%LOCALAPPDATA%\b1\shape_bridge\` 下创建名为 `monitor.on` 的文件（内容不限）。
2. 重启游戏后，`bridge.log` 会出现 `MON ON`。
3. 每次玩家精确闪身窗口打开/关闭，会写出：
   ```text
   MON PD enter t=... warn=... lastWarn=...
   MON PD end durMs=... warnMax=... lastWarn=...
   ```
   - `warn`：进入窗口时有效的闪身判定框 warning binding 数量。
   - `warnMax`：窗口期间曾经达到的最大数量；`0` 表示窗口开了但整段没有闪身判定框。
   - `lastWarn`：最近一次非玩家 `BANS_GSAttackWarnning` 的键名。
4. 测完可删除 `monitor.on`；不删除时每次启动都会继续记录。

开启监测会增加一点游戏线程轮询开销；只在排查缺框时使用。

---

## 已知限制

- 这是 **v0.82**，仅供学习、单机测试与个人调试；请先备份存档。
- `↑` 识破/退寸为测试功能：成功时化解伤害、HP 不变；未成功时会按游戏伤害真实扣血，当前版本不会回补。请在可接受风险下使用。
- `↓` 法术无冷却只清零技能剩余冷却，不减少蓝耗、气力、棍势消耗，也不改变动作时长。
- 游戏更新后反射字段、类名或资产结构可能变化，本 Mod 可能失效或崩溃；这类问题需要重新适配。
- 部分 warning 在游戏数据里没有 shape；本 Mod 不补画不存在的判定。
- 极少数尚未单独处理的形状类型（例如 `CheckShapeType` 的 `0`/`4`）可能回退到组件或 Actor 包围盒，尺寸不一定完全准确。
- 投射物/魔法场与 SkillEffect 的判定框是对游戏判定数据的可视化近似，不保证与实际碰撞逐面一致。
- 技能效果范围目前只覆盖 `AnnularSector` / `Circle`；其它范围类型只会记录 `SKILLRANGE unsupported`，不会凭空画圆。
- 蓝黄完全重合时只保留闪身判定框，这是有意设计；需要看攻击判定框时关闭 `Num2`。
- 剩余 BANS Lua hook 仍可能是未来闪退的来源；较高风险的对象生命周期 hook 和自动快照触发已移除。
- 全局倍速基于 QPC 钩子，目标是影响游戏世界/菜单/过场等同一时钟的部分；不同 UI 是否全部跟随尚未完整验证。
- 速度操作会改变游戏逻辑时间。不要在需要正常计时、联机或其它不希望改变时间的场景中使用。
- 与其它 C#/UMG Mod（尤其实时信息面板、调试面板）同时使用时，资源与游戏线程开销会叠加；遇到闪退/卡顿请先用最小 Mod 集复现。
- 本 Mod 需要与游戏版本匹配的加载器；加载器或游戏更新后不保证直接兼容。
- 与风灵月影没有专门的兼容适配，详见上文的“特别说明”。

---

## 反馈问题时请附上

- 版本号（应看到 `init v0.82`）。
- 发生了哪些招式/阶段，闪身判定框还是攻击判定框缺失。
- 新功能（无敌/霸体/方向键开关）的问题请说明对应热键和是否已打开。
- `bridge.log` 相关时间段（可附完整文件）以及 `events.tsv.lua.log`。
- 若反馈精确窗口问题，提供开启 `monitor.on` 后的 `MON` 行。
- 游戏版本、CSharpLoader/UE4SS 版本、是否有其它 Mod 或修改器同时启用。

---

## 目录

```text
src/ShapeBridge/    C# Mod、Lua 脚本（构建产物由脚本生成）
src/Speed/          QPC 速度钩子原生代码
src/VerifyBindings/ 部署前托管方法预检工具
assets/             热键音效、F9 背景
dist/               可直接安装的 DLL / Lua / 音效 / 背景
scripts/            构建与安装脚本
```

构建源码所需的游戏程序集不在仓库中；见 [AGENTS.md](AGENTS.md) 的构建说明。

---

## 声明

- 本项目不包含《黑神话：悟空》游戏本体、游戏资源、CSharpLoader 或 UE4SS。
- 本项目与风灵月影及其作者没有隶属或合作关系，也未做专门兼容适配。
- 本项目仅供学习、研究与单机游戏测试；请在备份存档后使用，并遵守游戏与服务条款。
- 使用本 Mod 造成的任何游戏异常、存档损坏或账号风险由使用者自行承担。
