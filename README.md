# BMWHitbox

**《黑神话：悟空》判定框可视化 Mod · v0.5 测试版**

把敌人的攻击预警（蓝框）和伤害判定（黄框）实时画到游戏画面上，并提供全局倍速、棍势预设、满棍势、无敌等测试工具。

> 这是测试版 0.5，仅供学习、单机测试与个人调试使用。建议先备份存档；本 Mod 会修改运行中的角色属性、注入 QPC 时钟钩子。游戏更新后类名、字段或偏移可能变化，导致部分功能失效或闪退。
>
> **下载：** <https://github.com/Hybjtt0510/BMWHitbox/releases> （下载最新的测试版 zip；也可以直接使用仓库中的 `dist\`）。

---

## 功能

- **蓝框（闪身/预警判定）**：`BANS_GSAttackWarnning` 的攻击预警判定球，以及带真实闪身窗口的子弹/法术场 warning。
- **黄框（攻击/伤害判定）**：`BANS_GSSweepCheck` 的伤害判定球，以及投射物伤害体。
- **精确闪身窗口**：蓝框区域命中玩家时，游戏会打开 `BUS_PreciseDodgeComp` 的精确闪身窗口；Mod 按这个窗口提供监测日志。
- **全局速度**：`0.05x–20x` 的全局 QPC 倍速；默认慢速预设 `0.1x`，快速预设 `10x`，数字小键盘可随时加减速、复原。
- **F9 面板**：设置当前棍势、攻击、伤害减免，编辑速度预设，切换满棍势/无敌，显示完整快捷键表。
- **棍势预设**：在 F9 里应用一次“棍势”即可保存目标；以后按 `Num6` 可一次性回到该值。
- **满棍势**：`Num5` 每 50 ms 把当前 `Pevalue` 补到上限，独立于 `Num6` 的一次性预设。
- **无敌**：`Ctrl+Alt+F8` 把伤害减免临时调到 100%。
- **热键音效**：开关类热键有高/低音提示（需要 `sfx*.wav`）。
- **黑熊精 BPOD 处理**：隐藏黑熊精那个常驻且不造成伤害的 BPOD 黄色大球；不影响蓝 warning。
- **投射物/魔法场区分**：蓝/黄按实际可触发闪身的来源分类，而不是只看配置字段名。
- **事件与诊断日志**：记录 BANS 事件、投射物、形状、绑定、速度/帧间隔和精确窗口监测。

---

## 运行要求

- Windows 10/11 x64（Steam 版《黑神话：悟空》）
- 已安装 **UE4SS**（Lua 脚本 Mod 加载器）
- 已安装 **CSharpLoader**（C# Mod 加载器）
- 本测试版使用与当前工作机相同的加载器和游戏构建；其它游戏版本/加载器版本未验证

本项目**不包含** UE4SS、CSharpLoader、游戏本体或其资源文件。请从它们各自的官方项目安装：

- UE4SS：<https://github.com/UE4SS-RE/RE-UE4SS>
- CSharpLoader：<https://github.com/czastack/B1CSharpLoader>

安装加载器时不要覆盖已有的其它 Mod；本 Mod 只应新增自己的 Mod 目录并启用 Lua Mod 名称。

---

## 安装

先完全退出游戏（确认任务管理器里没有 `b1-Win64-Shipping.exe`）。

### 方式一：使用安装脚本（推荐）

在仓库根目录打开 PowerShell：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -GameDir "D:\Steam\steamapps\common\BlackMythWukong"
```

- 脚本只读 `dist\`，不联网、不下载东西。
- 会备份将被覆盖的旧文件（`.bak_时间戳`）。
- 会确保 UE4SS 的 `mods.txt` 中有 `BMWNativeObserver : 1`。
- `-GameDir` 不传时会尝试自动查找 Steam 库。
- 可先加 `-DryRun` 只查看安装位置。

### 方式二：手动安装

设游戏安装目录为 `<Game>`，例如 `D:\Steam\steamapps\common\BlackMythWukong`。

1. 把 `dist\` 下的以下文件复制到  
   `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\BMWShapeBridge\`：
   - `BMWShapeBridge.dll`
   - `BMWSpeed.dll`
   - `sfx_on.wav`
   - `sfx_off.wav`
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
5. 可选：删除 `%LOCALAPPDATA%\b1\shape_bridge\`（日志、预设、快照）。
6. 不要删除整个 `CSharpLoader\` 或 `ue4ss\`，除非你确认没有安装其它 Mod。

---

## 快速开始

1. 启动游戏，进入可操作状态。
2. 按 **`Ctrl+Num1`** 打开判定检测（默认关闭；打开时会注册 Lua hook）。
3. 按 **`Num2`** 显示蓝框，按 **`Num3`** 显示黄框。
4. 按 **`F9`** 打开面板，设置棍势/攻击/伤害减免、速度预设、满棍势和无敌。

> **NumLock 必须打开。** 本机 UE4SS 的 `Key.NUM_ZERO` 存在映射错误，所以本 Mod 不使用 Num0，改用 Num1 作为慢速/总开关。
>
> F9 面板只在游戏窗口处于前台时显示；切到其它程序会隐藏。

### 热键

| 键 | 作用 |
|---|---|
| `F9` | 打开/关闭面板 |
| `Ctrl+Num1` | 判定检测总开关（默认关；开=注册 hook，关=注销） |
| `Num1` | 慢速预设切换（默认 0.1x）；再按回原速 |
| `Num4` / `Ctrl+Num5` | 快速预设切换（默认 10x）；再按回原速 |
| `Num5` | 保持满棍势（每 50 ms 补到上限） |
| `Num6` | 一次性回到 F9 保存的预设棍势 |
| `Num2` | 蓝框（闪身/预警）显示开关 |
| `Num3` | 黄框（伤害）显示开关 |
| `Ctrl+Num3` | 黑熊精 BPOD/身体框显示开关 |
| `Num+` / `Num-` | 当前速度 ×2 / ÷2 |
| `Num.` | 速度复原到 1.0x |
| `Ctrl+Num.` | 全部重置（速度等运行状态） |
| `Ctrl+Alt+F8` | 无敌（伤害减免 100%）开关 |
| `Ctrl+Num/` | 暂停 / 恢复 |

### 蓝框和黄框是什么意思

- **蓝框**是游戏的攻击预警/可闪范围。只有玩家位于蓝框范围内时，游戏才会为精确闪身组件打开窗口；蓝框不等于伤害框。
- **黄框**是实际伤害判定的范围/时间。
- 两者可以同时出现，也可能只在空间上部分重叠。蓝框出现时不要假设一定会掉血；黄框出现也不代表一定能精确闪身。
- 游戏中还有**没有任何 shape 的 warning 记录**。本 Mod 不会为这种记录凭空造一个蓝框；可通过日志和精确窗口监测判断这一招是否真的可闪。

---

## F9 面板

- **棍势**：按游戏的 `Pevalue` 原始值填写。点“应用”会一次性设置当前棍势，并把值保存为预设目标。
- **攻击**：`Atk` 原始值。
- **伤害减免**：填写百分比（0–100），写入时换算为游戏内部值。
- **速度**：直接设置当前全局速度（0.05–20x）。
- **`Num1 慢速值` / `Ctrl+Num5 快速值`**：编辑热键预设并保存到 `speed_presets.txt`。改预设不会立即改当前速度，下一次使用对应热键/按钮才生效。
- **满棍势**：每 50 ms 补满，独立持续运行；开启时，F9 的手动棍势和 `Num6` 会被拒绝，避免互相覆盖。
- **无敌**：临时将伤害减免设为 100%，关闭时恢复原值。
- **预设棍势的使用**：
  1. 在战斗中看 F9 显示的当前棍势/上限。
  2. 在“棍势”输入框填目标值，点“应用”。当前值会被写入一次，同时保存目标（`focus_preset.txt`，跨启动保留）。
  3. 之后消耗棍势，按 **`Num6`** 一次性写回该目标。
  4. 该热键不是持续锁；`Num5` 才是持续满棍势。

面板中的“满棍势”和“预设棍势”是两套独立机制；不要把“初始棍势”理解成每场自动应用。

---

## 日志与排查

日志和数据位于：

```text
%LOCALAPPDATA%\b1\shape_bridge\
```

常用文件：

| 文件 | 用途 |
|---|---|
| `bridge.log` | C# 主日志：启动版本、钩子状态、事件处理、框生成、`STAT`、`PERF`、`MON` |
| `events.tsv` | Lua 写出的 BANS/投射物事件 |
| `events.tsv.lua.log` | Lua hook/热键加载结果 |
| `control.tsv` | 当前速度、显示开关、控制序号 |
| `speed_presets.txt` | 慢速/快速预设值 |
| `focus_preset.txt` | `Num6` 使用的预设棍势 |
| `snapshot_*.tsv` | 玩家受击时的现场快照 |
| `monitor.on` | 存在时开启精确窗口监测（见下） |

### 常见问题

- **完全没有框**：确认已按 `Ctrl+Num1` 开启检测，并分别打开 `Num2`/`Num3`；确认日志出现 `init v0.5-beta` 和 `HOOKS ON`。
- **某一招没有蓝框**：先看 `bridge.log` 是否出现对应 warning 和 shape。有些 warning 在游戏数据里本身就是空 shape；有些招式只由特定动画段触发。也可能是版本变化导致 hook 失效。
- **只有黄框没有蓝框**：可能是投射物/魔法场的 warning 分类不同（魔法场需要 `bAttackWarningTriggerPreciseDodge=true`），或该 warning 确实没有开放闪身窗口。
- **黑熊精某个下砸/踩脚没有蓝框**：v0.5 已修复一个历史问题：部分 warning 的判定形状只有 `PD_` socket。若仍有缺框，开启精确窗口监测后反馈日志。
- **减速后卡顿**：v0.5 的 QPC 路径已改为非 1x 无锁读取；若再次遇到，保留 `bridge.log` 中的 `PERF` 行。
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
   - `warn`：进入窗口时有效的蓝色 warning binding 数量。
   - `warnMax`：窗口期间曾经达到的最大数量；`0` 表示窗口开了但整段没有蓝框。
   - `lastWarn`：最近一次非玩家 `BANS_GSAttackWarnning` 的键名。
4. 测完可删除 `monitor.on`；不删除时每次启动都会继续记录。

开启监测会增加一点游戏线程轮询开销；只在排查缺框时使用。

---

## 已知限制

- 这是 **v0.5 测试版**。目前的主要验证集中在寅虎和黑熊精；其它 Boss、所有招式阶段和所有游戏版本尚未逐一验证。
- 游戏更新后反射字段、类名或资产结构可能变化，本 Mod 可能失效或崩溃；这类问题需要重新适配。
- 部分 warning 在游戏数据里没有 shape；本 Mod 不补画不存在的判定。
- 全局倍速基于 QPC 钩子，目标是影响游戏世界/菜单/过场等同一时钟的部分；不同 UI 是否全部跟随尚未完整验证。
- 速度操作会改变游戏逻辑时间。不要在需要正常计时、联机或其它不希望改变时间的场景中使用。
- 与其它 C#/UMG Mod（尤其实时信息面板、调试面板）同时使用时，资源与游戏线程开销会叠加；遇到闪退/卡顿请先用最小 Mod 集复现。
- 本 Mod 需要与游戏版本匹配的加载器；加载器或游戏更新后不保证直接兼容。

---

## 反馈问题时请附上

- 版本号（应看到 `init v0.5-beta`）。
- 发生了哪些招式/阶段、蓝框还是黄框缺失。
- `bridge.log` 相关时间段（可附完整文件）以及 `events.tsv.lua.log`。
- 若反馈精确窗口问题，提供开启 `monitor.on` 后的 `MON` 行。
- 游戏版本、CSharpLoader/UE4SS 版本、是否有其它 Mod 同时启用。

---

## 目录

```text
src/ShapeBridge/    C# Mod、Lua 脚本（构建产物由脚本生成）
src/Speed/          QPC 速度钩子原生代码
src/VerifyBindings/ 部署前托管方法预检工具
assets/             热键音效
dist/               可直接安装的 DLL / Lua / 音效
scripts/            构建与安装脚本
```

构建源码所需的游戏程序集不在仓库中；见 [AGENTS.md](AGENTS.md) 的构建说明。

---

## 声明

- 本项目不包含《黑神话：悟空》游戏本体、游戏资源、CSharpLoader 或 UE4SS。
- 本项目仅供学习、研究与单机游戏测试；请在备份存档后使用，并遵守游戏与服务条款。
- 使用本 Mod 造成的任何游戏异常、存档损坏或账号风险由使用者自行承担。
