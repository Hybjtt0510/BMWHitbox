# BMWHitbox

**《黑神话：悟空》判定框可视化 Mod · v0.84**

把敌人的**闪身判定框（蓝色）**和**攻击判定框（黄色）**实时画到游戏画面上，并提供全局倍速、棍势预设、满棍势、真实无敌、霸体、识破/退寸、法术无冷却等练习工具。

> 仅供学习、单机测试与个人调试使用。请先备份存档；游戏更新后可能失效或闪退。

---

## 先选通道：v0.84 只验证了下面两种装法（二选一，不要混）

**同一个 `BMWHitbox-v0.84.zip` 同时支持两条通道，不需要下两个不同的 Mod 包。区别只在于 CSharpLoader 从哪来、装不装数显。**

| 通道 | 适合谁 | CSharpLoader 来源 | 数显 ShowInfo |
|---|---|---|---|
| **A · 纯净通道** | 不需要数显，只想用判定框/练习功能 | **官方上游 CSharpLoader 0.0.8 原包** | **不装** |
| **B · 数显共存通道** | 已经在用数显 | **ShowInfo `v2.0-dev.7` 或 `v2.0-dev.8` 压缩包里自带的那套** | 装同一版本的数显 |

### 实测兼容范围（2026-12-24，Windows / Steam 游戏 `1.0.21.23831`）

| 环境 | 结论 |
|---|---|
| **通道 A**：官方上游 CSharpLoader 0.0.8 原包 + BMWHitbox v0.84，**不装 ShowInfo** | ✅ 实测通过 |
| **通道 B**：ShowInfo **`v2.0-dev.7`** 包自带 CSharpLoader + ShowInfo v2.0-dev.7 + BMWHitbox v0.84 | ✅ 实测通过（作者当前推荐版） |
| **通道 B**：ShowInfo **`v2.0-dev.8`** 包自带 CSharpLoader + ShowInfo v2.0-dev.8 + BMWHitbox v0.84 | ✅ 实测通过（作者说新版游戏结算页有回归，建议优先 dev.7） |
| ShowInfo `v2.0-dev.6` 及更早、`山月定制` | ❌ 不适配，不要按本说明安装 |
| 一周年整合包 `v2.0-LZ-1stAnniv-dev.10.1.5` / `.10.1.0` / `.10.1`（含 BossRushV4） | ❌ 不支持。**即使完全不装 BMWHitbox，这些包里的 BossRushV4 自身也会崩溃或“自定义连战”没有界面/内容**；不是缺前置，也不能靠本 Mod 修。它们不是纯数显。 |
| 官方 CSharpLoader 0.0.6 / 0.0.7、其它加载器、把官方 0.0.8 与 ShowInfo 混用 | ❌ 未验证，不要混；`install.ps1` 会拒绝未识别的加载器 |
| 风灵月影等修改器 | 不做兼容适配；官方 0.0.8 默认开启 JIT，尤其不要与修改器同时开 |

> BMWHitbox 本身**不依赖 ShowInfo**，数显只是可选的邻居。ShowInfo 的说明里写作：实时关键数据显示 MOD（ShowInfo，社区俗称“数显”，作者：宋笛很厉害）。

---

## 安装前：找到游戏目录（两条通道都先做）

下面把游戏安装目录叫作 `<Game>`。典型位置例如 `D:\Steam\steamapps\common\BlackMythWukong`，每个人盘符可能不同。

1. 打开 **Steam** → 左上「库」→ 右键**黑神话：悟空** →「管理」→「浏览本地文件」。
2. 在弹出的文件夹里依次进入 **`b1` → `Binaries` → `Win64`**。
3. 这个 `Win64` 文件夹里应该能看到 `b1-Win64-Shipping.exe`。**本教程所有前置和 Mod 都是往这个 `Win64` 文件夹里放。**

> **安装/覆盖任何文件之前必须先完全退出游戏**（任务管理器里不能有 `b1-Win64-Shipping.exe`）。不要在游戏运行时替换 DLL。
>
> 如果游戏装在 `C:\Program Files (x86)\...`，解压复制时 Windows 可能要求管理员权限：右键 PowerShell →「以管理员身份运行」再执行命令。

---

## 共同前置：UE4SS（A、B 两条通道都需要）

本 Mod 的判定事件由 UE4SS 的 Lua 部分产生，**不装 UE4SS 就没有判定框**。

1. 打开 [Nexus Mods 黑神话悟空 UE4SS 页面（Files）](https://www.nexusmods.com/blackmythwukong/mods/19?tab=files&file_id=400)。Nexus 需要登录/注册免费账号。
2. 只下载主文件 **`WukongUE4SS 1.3`**（文件 ID 400，2024-08-29；**不要**下 GitHub 上的 UE4SS 通用版，也不要下其它老版本）。
3. 把它解压，里面应有 `dwmapi.dll` 和 `ue4ss` 文件夹。
4. 把 **`dwmapi.dll`** 和整个 **`ue4ss` 文件夹**复制到 `<Game>\b1\Binaries\Win64\`。完成后应存在：
   - `<Game>\b1\Binaries\Win64\dwmapi.dll`
   - `<Game>\b1\Binaries\Win64\ue4ss\Mods\mods.txt`
5. **已经装好并能进游戏**的话不用重装这一步，直接去下面你选的通道。

---

## 通道 A · 纯净通道（不用数显）

**你要装的前置只有：UE4SS + 官方上游 CSharpLoader 0.0.8。不要装 ShowInfo。**

1. 打开 [CSharpLoader v0.0.8 发布页](https://github.com/czastack/B1CSharpLoader/releases/tag/v0.0.8)，下载 **`B1CSharpLoader-0.0.8.zip`**（直链：[点击下载](https://github.com/czastack/B1CSharpLoader/releases/download/v0.0.8/B1CSharpLoader-0.0.8.zip)）。
2. **完全退出游戏。**
3. 解压后进入包里的 `b1\Binaries\Win64\`，应能看到 **`version.dll`** 和 **`CSharpLoader`** 文件夹。
4. 如果 `<Game>\b1\Binaries\Win64\` 里以前装过其它 CSharpLoader：先把旧的 `version.dll` 和整个 `CSharpLoader` 文件夹**剪切到桌面备份**（别把两套混在一起；里面如果已有本 Mod，会在下面重新装回）。
5. 把包里的 **`CSharpLoader` 文件夹**和 **`version.dll`** 复制进 `<Game>\b1\Binaries\Win64\`。完成后至少应有：
   - `<Game>\b1\Binaries\Win64\version.dll`
   - `<Game>\b1\Binaries\Win64\CSharpLoader\CSharpModBase.dll`
   - `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\`（里面此时**不应有 `ShowInfo` 文件夹**；有的话整夹移走到桌面）
6. 官方 0.0.8 的 `CSharpLoader\b1cs.ini` 默认是 `Develop=1`、`Console=1`、`EnableJit=1`：
   - 启动游戏时可能多弹一个**黑色控制台窗口**，这是原包正常行为，不要点它里面的东西当报错；
   - 想安静一点，可以在确认能运行后把它改成 `Console=0` 保存；`EnableJit=1` 是官方原包默认值，本通道就是按原包默认值实测的；
   - 官方 0.0.8 是 **JIT 模式**，可能与其他修改器（如风灵月影）冲突，不要同时开。
7. 继续看下面「安装 BMWHitbox」。

---

## 通道 B · 数显共存通道（ShowInfo v2.0-dev.7 / v2.0-dev.8）

**CSharpLoader 必须用 ShowInfo 压缩包自带的那套，不要用官方 0.0.8 原包，不要两套混。**

1. 打开[ShowInfo（数显，作者：宋笛很厉害）发布日志](https://github.com/B1-9-Curses-SpeedRunning/b1-showinfo-docs/blob/master/docs/quick-start/release.md)。
2. 优先下载作者当前推荐版 **`v2.0-dev.7`**（页面“推荐版本”处的蓝奏云链接；`v2.0-dev.8` 也实测通过，但作者说新版游戏结算页有回归、建议先用 dev.7）。**不要下 10.1 / 10.1.0 / 10.1.5 一周年整合包**（原因见上面兼容表）。
3. **完全退出游戏。**
4. 如果以前装过官方 0.0.8 或别的 CSharpLoader：先把旧的 `<Game>\b1\Binaries\Win64\version.dll` 和整个 `CSharpLoader` 文件夹**剪切到桌面备份**。**不要直接覆盖混用。**
5. 解压 ShowInfo 的 `v2.0-dev.7.zip`，包里根目录有 `version.dll` 和 `CSharpLoader\`（其中 `CSharpLoader\Mods\ShowInfo\showInfo.dll` 就是数显本体）。把 **`version.dll`** 和整个 **`CSharpLoader` 文件夹**复制到 `<Game>\b1\Binaries\Win64\`。完成后应存在：
   - `<Game>\b1\Binaries\Win64\version.dll`
   - `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\ShowInfo\showInfo.dll`
   - `<Game>\b1\Binaries\Win64\CSharpLoader\b1cs.ini`（ShowInfo 自带，含 `InitDelay=30`）
6. **不要运行 ShowInfo 原版的卸载脚本**：它会删除整个 `CSharpLoader\` 和 `version.dll`，会把我们的 Mod 和加载器一起删掉。只停用数显时把 `CSharpLoader\Mods\ShowInfo` 整个文件夹移到桌面即可；要卸载本 Mod 见下面专门章节。
7. 继续看下面「安装 BMWHitbox」。

---

## 安装 BMWHitbox（A、B 两条通道的最后一步都一样）

1. **下载：** [BMWHitbox-v0.84.zip](https://github.com/Hybjtt0510/BMWHitbox/releases/download/v0.84/BMWHitbox-v0.84.zip?download=1)（[Releases 页面](https://github.com/Hybjtt0510/BMWHitbox/releases)）。不要下 GitHub 的 `Source code` 压缩包。
2. 把 zip 解压到一个普通文件夹（例如桌面）。解压后应能看到 `scripts`、`dist`、`README.md`。
3. **完全退出游戏。**
4. 在解压后的文件夹里打开 PowerShell：在文件夹空白处按住 Shift + 右键 →「在此处打开 PowerShell 窗口」（或点资源管理器地址栏，输入 `powershell` 回车）。运行：

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1
   ```

   - 脚本会自动找 Steam 游戏目录。找不到时加 `-GameDir "你的游戏目录"`，例如：
     ```powershell
     powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -GameDir "D:\Steam\steamapps\common\BlackMythWukong"
     ```
   - 只想看它会往哪装、不实际复制，可加 `-DryRun`。
5. **看脚本输出**：
   - 通道 A 应显示 `Loader check: channel A - official upstream CSharpLoader 0.0.8, no ShowInfo`；
   - 通道 B 应显示 `Loader check: channel B - ShowInfo bundled CSharpLoader ...`；
   - 如果报 `Unrecognized/mixed CSharpLoader`，说明前置没按上面 A 或 B 放对，或混了两套：**停下来回到对应通道检查 `version.dll` / `CSharpLoader`**，不要硬装。
   - 看到 `Installed to: ...\CSharpLoader\Mods\BMWShapeBridge` 与 `...\ue4ss\Mods\BMWNativeObserver\Scripts` 即安装成功。脚本会先备份我们旧的同名文件。
6. 启动游戏。按 **`Ctrl+Num1`** 开启判定检测（默认关），再按 **`Num2`** 显示闪身蓝框、**`Num3`** 显示攻击黄框。
7. 自检：按 `F9` 应出现墨色面板，右下角是 **`v0.84`**；日志 `%LOCALAPPDATA%\b1\shape_bridge\bridge.log` 第一行附近应有 `init v0.84`、`SPEEDHACK dll=...\BMWShapeBridge\BMWSpeed.dll`、`SPEEDHACK loaded`。

> 本 Mod 不包含 UE4SS、CSharpLoader、ShowInfo、游戏本体或游戏资源。请在作者官方页面下载前置。

---

### 手动安装（不想用脚本时）

先完成你选的通道 A 或 B。然后设 `<Game>` 为你的游戏目录，完全退出游戏。

1. 把 `dist\` 下的这些文件复制到 `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\BMWShapeBridge\`：
   - `BMWShapeBridge.dll`
   - `BMWSpeed.dll`
   - `sfx_on.wav`
   - `sfx_off.wav`
   - `menu_bg.jpg`（F9 面板背景）
2. 把 `dist\main.lua` 复制（覆盖）到 `<Game>\b1\Binaries\Win64\ue4ss\Mods\BMWNativeObserver\Scripts\main.lua`。
3. 打开 `<Game>\b1\Binaries\Win64\ue4ss\Mods\mods.txt`，确保有一行：
   ```text
   BMWNativeObserver : 1
   ```
   没有就加在文件末尾，保存。
4. 启动游戏。

### 卸载 BMWHitbox（不伤及其他 Mod / 加载器）

1. 完全退出游戏。
2. 删除 `<Game>\b1\Binaries\Win64\CSharpLoader\Mods\BMWShapeBridge\`。
3. 删除 `<Game>\b1\Binaries\Win64\ue4ss\Mods\BMWNativeObserver\`（确认里面只有本 Mod 的文件）。
4. 打开 `ue4ss\Mods\mods.txt`，删除 `BMWNativeObserver : 1` 这一行或改成 `BMWNativeObserver : 0`。
5. 可选：删除 `%LOCALAPPDATA%\b1\shape_bridge\`（日志、预设）。
6. **不要**为了卸载本 Mod 去删整个 `CSharpLoader\`、`ue4ss\` 或 `version.dll`——那会把数显/加载器/其它 Mod 一起删掉。要卸载数显，只移除 `CSharpLoader\Mods\ShowInfo`；要彻底移除某套加载器，先确认没有别的 C# Mod 还在用。

---

## 功能

- **闪身判定框（蓝色）**：`BANS_GSAttackWarnning` 的攻击预警形状，以及带真实闪身窗口的子弹/法术场 warning。
- **攻击判定框（黄色）**：`BANS_GSSweepCheck` 的伤害判定形状，以及投射物伤害体。
- **技能效果范围（SkillEffect）**：通过 `BAN_GSTriggerEffect` 读取技能效果描述并绘制范围（当前支持 `AnnularSector` / `Circle`），用于补充 BANS 之外的伤害范围（例如部分闪电、冲击波）；显示跟随 `Num3` 攻击判定框。
- **精确闪身窗口监测**：按 `BUS_PreciseDodgeComp` 的真实窗口写监测日志（默认关闭，见下）。
- **全局速度**：`0.05x–20x`；正常走原生 `BMWSpeed.dll` 的 QPC 倍速，默认慢速预设 `0.1x`、快速预设 `10x`。若原生钩子不可用才回退 `SetGlobalTimeDilation`（v0.84 修复了回退复位）。
- **F9 面板**：水墨风格独立浮层（1320×920）；判定框开关置顶可点（检测总开关、闪身判定框、攻击判定框、BPOD 身体框），下方是棍势 / 基础攻击 / 当前血量 / 速度、时间流速与状态开关，右侧按方向键 / Num / Ctrl 分组列出全部快捷键。
- **棍势预设**：在 F9 里应用一次“棍势”会写入当前值并保存目标；以后按 `Num6` 一次性回到该值。`Num5` 是每 50 ms 补到上限的持续满棍势，两套独立。
- **真实无敌**：`Num8` 或 F9 切换，使用游戏原生 `ImmueDamage` 免伤。
- **霸体**：`Num7` 或 F9 切换，使用游戏原生 `ImmueStiff` 免疫硬直。
- **基础攻击 / 当前血量**：F9 一次性设置；基础攻击只写 `AtkBase`，当前血量只写 `Hp` 并保存预设；`Num*` 把当前血量一次性设为预设（夹在 1–HpMax，不锁、不改 HpMax）。
- **恢复正常攻击力**：F9 按钮或 `Num/`。内存里保存“首次编辑前原始 AtkBase”和“Mod 最后一次写入值”，恢复时用 `原始值 + (当前值 − 最后写入值)` 经游戏 setter 写回 `AtkBase`，既撤掉 Mod 写入，又保留编辑期间游戏自己让基础攻击发生的自然增减；不改 `AtkMul` / `DmgAddition`。
- **方向键开关**：`↑` 识破/退寸必成功、`↓` 法术无冷却、`←` 翻滚必闪身、`→` 定身必瞬击。
- **安全回速**：暂停、退出菜单或游戏线程长时间停顿时，自动把速度恢复到 1x；v0.84 同时修复了 `Num.` 在刚加速后复原不生效的问题。
- **热键音效**：开关类热键有高/低音提示（需要 `sfx*.wav`）。
- **BPOD 过滤 / 投射物分类 / 尺寸修正**：隐藏常驻且不造成伤害的 BPOD 巨大框；蓝黄按实际可触发闪身的来源分类；支持 `CustomShape(5)` 静态网格包围盒、投射物 sweep 门控、非伤害子弹过滤。
- **事件与诊断日志**：记录 BANS、投射物、SkillEffect、形状/绑定、速度/帧间隔和精确窗口监测；`perf.on` / `diag.on` 按需开启。

> **与风灵月影等修改器**：本项目没有做兼容适配。官方 CSharpLoader 0.0.8 默认开启 JIT，可能与风灵月影等修改器冲突；需要使用其它修改器时请单独运行。数显共存通道的加载器是 ShowInfo 自带版本，也不要和官方 0.0.8 或修改器混叠。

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

> **Num0 不可用**：本机 UE4SS（2024-08-29 构建，3.x）有已知 bug，`Key.NUM_ZERO` 被错误映射到 Numpad9，所以本 Mod 不使用 Num0。慢速预设是 `Num1`，检测总开关是 `Ctrl+Num1`。

> **关于当前血量和寅虎**：`当前血量` / `Num*` 只是一次性写 `Hp`，不改战斗规则。**寅虎（六六村画中世界）是切磋不是生死战**：游戏自己的规则会在天命人残血时直接判挑战失败（社区实测也不触发救命毫毛/正常死亡流程）。把血量改得很低去打寅虎会被游戏自动判负，这是游戏机制，不是本 Mod 的 bug；要练寅虎时不要把当前血量改到残血。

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
- **状态开关**：`满棍势`、`无敌`、`霸体`，以及一次性按钮`恢复正常攻击力`。满棍势每 50 ms 补到上限，开启时手动棍势和 `Num6` 会被拒绝；无敌使用 `ImmueDamage` 真免伤（`Num8`）；霸体使用 `ImmueStiff` 免疫硬直（`Num7`）；`恢复正常攻击力`（`Num/`）用编辑前快照撤销 Mod 对 `AtkBase` 的写入（保留期间游戏自然增减），不改血量、棍势或倍速。旧版的自定义伤害减免输入已移除，需要免伤请用“无敌”按钮或 `Num8`。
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

- **完全没有框**：确认已按 `Ctrl+Num1` 开启检测，并分别打开 `Num2`/`Num3`；确认日志出现 `init v0.84`、`JUDGE hooks installed`，且 `control.tsv` 里 `enabled=1`、`show_warn=1`、`show_dmg=1`。`init` 之后没有 `SPEEDHACK dll=...\BMWShapeBridge\BMWSpeed.dll` / `loaded` 说明加载器/路径不对（v0.84 专门修复了 Develop=1 时找不到 BMWSpeed.dll 的问题）。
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

- 这是 **v0.84**，仅供学习、单机测试与个人调试；请先备份存档。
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
- **寅虎是切磋，不是生死战**：把“当前血量”/`Num*` 改到残血后去打寅虎，会被**游戏自身的切磋规则**直接判挑战失败（不是本 Mod 改动战败逻辑）。练习寅虎时不要把血量设到残血。
- 与其它 C#/UMG Mod（尤其实时信息面板、调试面板）同时使用时，资源与游戏线程开销会叠加；遇到闪退/卡顿请先用最小 Mod 集复现。
- **v0.84 只验证了两条通道**：A = 官方上游 CSharpLoader 0.0.8 原包 + 只装本 Mod（不装 ShowInfo）；B = ShowInfo v2.0-dev.7 或 v2.0-dev.8 自带 CSharpLoader + 对应 ShowInfo + 本 Mod。其它加载器/混装未验证。一周年 `10.1 / 10.1.0 / 10.1.5` 整合包（随包 BossRushV4 自身崩/空壳）、山月定制、ShowInfo dev.6 及以下均不适配。
- 本 Mod 需要与游戏版本匹配的加载器；加载器或游戏更新后不保证直接兼容。
- 与风灵月影等修改器没有专门的兼容适配；官方 0.0.8 默认 JIT，尤其不要混用。

---

## 反馈问题时请附上

- 版本号（应看到 `init v0.84`）。
- 发生了哪些招式/阶段，闪身判定框还是攻击判定框缺失。
- 新功能（无敌/霸体/方向键开关）的问题请说明对应热键和是否已打开。
- `bridge.log` 相关时间段（可附完整文件）以及 `events.tsv.lua.log`。
- 若反馈精确窗口问题，提供开启 `monitor.on` 后的 `MON` 行。
- 游戏版本、你选的通道（A = 官方 CSharpLoader 0.0.8 无 ShowInfo；B = ShowInfo dev.7/dev.8 自带加载器，写明哪版数显）、UE4SS 版本，以及是否有其它 Mod 或修改器同时启用。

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
