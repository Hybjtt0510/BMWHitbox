# BMWHitbox

**《黑神话：悟空》判定框可视化 Mod · v0.856**

把敌人的**闪身判定框（蓝色）**和**攻击判定框（黄色）**实时画到画面上，并提供倍速、棍势、血量、无敌、霸体、识破/退寸等练习工具。

> 只供单机练习/调试。先备份存档。游戏更新后可能失效或闪退。

---

## 开始前：要装两个前置，最后才装本 Mod

**BMWHitbox 不能单独运行，它需要两个外部前置：**

1. **UE4SS**：让游戏能跑判定脚本（Lua），负责抓到“什么时候出招、判定长什么样”。**没它 = 没有判定框。**
2. **CSharpLoader**：一个“C# Mod 加载器”。我们的绘制程序 `BMWShapeBridge.dll`、F9 面板和练习功能是 C# 写的，CSharpLoader 负责把这个 DLL 加载进游戏。**它自己不画框，但没它 = Mod 根本不加载。** 本 Mod 压缩包不包含 CSharpLoader，需要你单独准备。

**CSharpLoader 有两套来源，二选一，不能混：**

| 你的情况 | CSharpLoader 用哪套 | 数显（ShowInfo） |
|---|---|---|
| **不用数显** → 选方法一 | 官方原版 **CSharpLoader 0.0.8** | 不装 |
| **要用数显** → 选方法二 | **ShowInfo `v2.0-dev.7` 或 `v2.0-dev.8` 压缩包里自带的那套** | 装同版本数显 |

> 数显 = 实时关键数据显示 MOD（ShowInfo，社区俗称“数显”，作者：宋笛很厉害）。
> 两套 CSharpLoader **不能混装**。装错时安装脚本会提示你回来看这张表。

---

## Windows 10 / 11 按键小抄（不会操作先看这里）

- `Win + E`：打开文件资源管理器（就是“我的电脑”）。
- `Ctrl + L`（或 `Alt + D`）：选中资源管理器地址栏。**把路径粘进去按回车**就能直达文件夹（复制用 `Ctrl+C`，粘贴用 `Ctrl+V`）。
- 复制文件/文件夹：选中后 `Ctrl+C`；到目标文件夹按 `Ctrl+V` 粘贴；**替换**时选“替换目标中的文件”。
- 重命名：选中后按 `F2`；删除：`Delete`；后退：`←`。
- Win11 在文件夹空白处右键 →「**在终端中打开**」；Win10 按住 `Shift` 再右键空白处 →「**在此处打开 PowerShell 窗口**」。
- 所有系统通用：在文件夹里按 `Ctrl+L`，输入 `powershell` 按回车，也能在这个文件夹打开 PowerShell。命令粘进去后按 **回车**执行。
- `Win + R`：打开“运行”小窗。输入 `%LOCALAPPDATA%\b1\shape_bridge` 回车，可打开本 Mod 的日志文件夹。

---

## 第 1 步：找到游戏文件夹（`Win64`）

下面所有东西都放到这同一个文件夹里：

```text
<你的游戏安装目录>\b1\Binaries\Win64\
```

典型位置是 `D:\Steam\steamapps\common\BlackMythWukong\b1\Binaries\Win64\`，盘符和目录以你的实际为准。

**怎么找：** 打开 Steam →「库」→ 右键《黑神话：悟空》→「管理」→「浏览本地文件」→ 依次双击进入 `b1` → `Binaries` → `Win64`。这个文件夹里应该有 `b1-Win64-Shipping.exe`。记住它，下面统称 **`Win64`**。

> **安装/覆盖文件前必须先退出游戏。** 不要在游戏开着时替换 DLL。

---

## 第 2 步：装 UE4SS（两条路都要）

1. 打开 [Nexus Mods 的 UE4SS 页面（Files）](https://www.nexusmods.com/blackmythwukong/mods/19?tab=files&file_id=400)（要登录免费 Nexus 账号）。
2. 只下载主文件 **`WukongUE4SS 1.3`**（文件 ID 400，2024-08-29）。**不要下错成其它版本/旧文件，也不要用 GitHub 上的通用版 UE4SS。**
3. 解压它，把 **`dwmapi.dll`** 和整个 **`ue4ss`** 文件夹复制进 `Win64`。完成后应存在：
   - `Win64\dwmapi.dll`
   - `Win64\ue4ss\Mods\mods.txt`
4. 如果以前已经装好 UE4SS 并能正常用，这一步不用重做。

---

## 第 3 步：装 CSharpLoader（按你的情况选方法一或方法二）

### 方法一：不用数显 → 官方原版 CSharpLoader 0.0.8

1. 打开 [CSharpLoader v0.0.8 发布页](https://github.com/czastack/B1CSharpLoader/releases/tag/v0.0.8)，下载 **`B1CSharpLoader-0.0.8.zip`**（[直接下载链接](https://github.com/czastack/B1CSharpLoader/releases/download/v0.0.8/B1CSharpLoader-0.0.8.zip)）。
2. **先退出游戏。**
3. 解压这个 zip，进入里面的 `b1\Binaries\Win64\`，能看到 **`version.dll`** 和 **`CSharpLoader`** 文件夹。
4. 如果 `Win64` 里以前装过别的 CSharpLoader：先把旧的 `version.dll` 和整个 `CSharpLoader` 文件夹**剪切到桌面备份**（别混着覆盖）。
5. 把 zip 里的 **`CSharpLoader` 文件夹**和 **`version.dll`** 一起复制进 `Win64`。完成后：
   - `Win64\version.dll` 存在
   - `Win64\CSharpLoader\CSharpModBase.dll` 存在
   - `Win64\CSharpLoader\Mods\` 里面**不要有 `ShowInfo` 文件夹**（有就整个移到桌面）
6. 官方 0.0.8 原包第一次启动**可能多弹一个黑色控制台窗口**，这是正常的，不用怕；`b1cs.ini` 默认 `EnableJit=1`，不要和风灵月影等修改器同时开。确认能用之后可以把 `Win64\CSharpLoader\b1cs.ini` 里的 `Console=1` 改成 `Console=0` 关掉黑窗（不改也能用）。

### 方法二：要用数显 → ShowInfo `v2.0-dev.7` / `v2.0-dev.8` 包自带的那套

1. 打开[数显作者（宋笛很厉害）的发布日志](https://github.com/B1-9-Curses-SpeedRunning/b1-showinfo-docs/blob/master/docs/quick-start/release.md)，下载作者当前推荐的 **`v2.0-dev.7`**（页面“推荐版本”处点蓝奏云链接）。`v2.0-dev.8` 也支持，但作者说新版游戏结算页有回归，**先用 dev.7 更稳**。
   - **不要下载页面里的 `10.1 / 10.1.0 / 10.1.5` 一周年整合包，也不要下“山月定制”或 `dev.6` 及更早版本。** 原因见文末「兼容范围」。
2. **先退出游戏。**
3. 如果以前装过官方 0.0.8 或别的加载器：先把 `Win64` 里旧的 `version.dll` 和整个 `CSharpLoader` 文件夹**剪切到桌面备份**。**不要直接覆盖混用。**
4. 解压 ShowInfo 的 zip：里面根目录就有 `version.dll` 和 `CSharpLoader\` 文件夹（`CSharpLoader\Mods\ShowInfo\showInfo.dll` 就是数显本体）。把 ShowInfo 包里的 **`version.dll`** 和整个 **`CSharpLoader` 文件夹**复制进 `Win64`。完成后：
   - `Win64\version.dll` 存在
   - `Win64\CSharpLoader\Mods\ShowInfo\showInfo.dll` 存在
   - `Win64\CSharpLoader\b1cs.ini` 是 ShowInfo 包里带的那份（里面有 `InitDelay=30`）
5. **不要运行 ShowInfo 原版自带的卸载脚本**——它会删掉整个 `CSharpLoader\` 和 `version.dll`，把我们 Mod 也一起删掉。只想停用数显时，把 `Win64\CSharpLoader\Mods\ShowInfo` 整个文件夹移到桌面即可。

---

## 第 4 步：安装 BMWHitbox v0.856

1. **下载：** [BMWHitbox-v0.856.zip](https://github.com/Hybjtt0510/BMWHitbox/releases/download/v0.856/BMWHitbox-v0.856.zip?download=1)（[Releases 页面](https://github.com/Hybjtt0510/BMWHitbox/releases)）。不要点 GitHub 的 `Source code`。
2. 把 `BMWHitbox-v0.856.zip` 解压到桌面或任意普通文件夹。解压后应能看到 `scripts`、`dist` 两个文件夹。
3. **先退出游戏。**
4. **最简单：双击解压后文件夹里的 `一键安装.bat`。** 会弹出一个黑色窗口，等它跑到停住（出现“按任意键继续”）。不要只双击 `scripts\install.ps1`，也不要在 `C:\Users\你的用户名>` 这种别的目录里直接抄命令。
   - 如果双击后说没有权限/拒绝访问：右键 `一键安装.bat` →「以管理员身份运行」。
   - 如果 Windows 弹出安全提醒：点「更多信息」→「仍要运行」（这是我们自己包里的脚本）。
5. **看黑窗里的输出：**
   - 方法一应显示 `Loader check: channel A - official upstream CSharpLoader 0.0.8, no ShowInfo`。
   - 方法二应显示 `Loader check: channel B - ShowInfo bundled CSharpLoader ...`。
   - 如果显示 `Unrecognized/mixed CSharpLoader`，说明第 3 步的加载器没放对或混了两套：**回到第 3 步按方法一/方法二重放**，不要硬装。
   - 看到 `Installed to: ...\CSharpLoader\Mods\BMWShapeBridge` 和 `...\ue4ss\Mods\BMWNativeObserver` 就是装好了。
   - 有红字报错就把整个黑窗截图发给作者，不要自己乱删加载器。
6. 启动游戏。按 **`Ctrl+Num1`** 开启检测（默认关），再按 **`Num2`** 蓝框、**`Num3`** 黄框。按 `F9` 应弹出面板，右下角写着 `v0.856`。

<details>
<summary>一键安装.bat 打不开 / 想用 PowerShell 手动跑（点开）</summary>

在解压后的文件夹空白处打开 PowerShell（Win11 右键→「在终端中打开」；Win10 `Shift`+右键→「在此处打开 PowerShell 窗口」；或按 `Ctrl+L` 输入 `powershell` 回车）。**确认提示符里是解压后的 BMWHitbox 文件夹**，再粘下面这行回车：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

找不到游戏时加 `-GameDir "你的游戏目录"`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -GameDir "E:\SteamLibrary\steamapps\common\BlackMythWukong"
```

只想先看装到哪、不实际复制，加 `-DryRun`。**如果你在 PowerShell 里看到的提示符是 `PS C:\Users\xxx>` 而不是解压出来的 BMWHitbox 文件夹，`.\scripts\install.ps1` 就会报“不存在”——那是跑错目录了，不是游戏的问题。** 先双击 `一键安装.bat` 最省事。

</details>

**成功自检（可选）**：`Win+R` 输入 `%LOCALAPPDATA%\b1\shape_bridge` 回车，打开 `bridge.log`，最上面应有 `init v0.856`、`SPEEDHACK dll=...\BMWShapeBridge\BMWSpeed.dll`、`SPEEDHACK loaded`。

---

### 手动安装（不想用脚本时）

先完成第 2、3 步。然后完全退出游戏：

1. 把 `dist\` 里的 `BMWShapeBridge.dll`、`BMWSpeed.dll`、`sfx_on.wav`、`sfx_off.wav`、`menu_bg.jpg` 复制到 `Win64\CSharpLoader\Mods\BMWShapeBridge\`（文件夹没有就新建）。
2. 把 `dist\main.lua` 复制并覆盖到 `Win64\ue4ss\Mods\BMWNativeObserver\Scripts\main.lua`。
3. 打开 `Win64\ue4ss\Mods\mods.txt`，确保有一行 `BMWNativeObserver : 1`，没有就加在末尾，保存。
4. 启动游戏。

### 卸载 BMWHitbox（不伤加载器/数显）

1. 退出游戏。
2. 删除 `Win64\CSharpLoader\Mods\BMWShapeBridge\` 整个文件夹。
3. 删除 `Win64\ue4ss\Mods\BMWNativeObserver\` 整个文件夹。
4. 打开 `Win64\ue4ss\Mods\mods.txt`，把 `BMWNativeObserver : 1` 改成 `BMWNativeObserver : 0`（或删掉这一行）。
5. 可选：删除 `%LOCALAPPDATA%\b1\shape_bridge\` 清掉日志和预设。
6. **不要**为了卸载我们去删 `CSharpLoader\`、`version.dll` 或 `ue4ss\` 整个文件夹——会把数显和加载器也删了。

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
- **HUD 重建自愈（v0.85 引入，v0.851 保留）**：某些电脑/时机下游戏会重建 HUD 页面。旧版把上一张画布的线框放回复用池，之后虽然日志计数正常、属性也写成功，线框却画在已经作废的画布上，表现为“几乎不显示、偶尔才有且位置不对”。v0.85 起给控件池按画布分世代：HUD 一换就丢弃旧世代绑定（不把旧控件放回复用池），让新的判定在当前画布上重建；复用前也校验控件属于当前世代。
- **多屏坐标与近裁剪（v0.851 修复）**：视口投影得到的像素先经 Slate 的 `ScreenToWidgetLocal` 换算为当前画布局部坐标，不再把视口像素直接当桌面绝对坐标（修复副屏负坐标/窗口偏移时整类框画到屏幕外）。跨越相机近裁剪面的判定线先截取可见段再投影，不再因为任一端在镜头后就把整条线隐藏，改善贴近镜头、大判定体或包围玩家的框只缺一部分/整段消失。
- **v0.852 回归修复**：修复黄眉 `AntiASS` 自定义网格漏乘世界缩放导致的巨大黄框（恢复真实大小，仍按该场真实存活时间显示）；修复百眼魔君二阶段待机/EyeBall 等待项占满投射物名额、导致符箓完全无框；修复夜叉王 `r=0` 胶囊预警只画轴向线而漏掉整圈蓝框/记 WIDGET FAIL；并修正建框首帧把画布局部坐标再次换算的问题。
- **v0.856 修复**：预警胶囊/盒改为按骨骼当前世界旋转逐帧更新，修正夜叉王部分横劈、纵劈蓝框的朝向和跟随；蓝黄完全重叠时仍只显示蓝框，关闭蓝框才显示同位置的黄框。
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

- **完全没有框**：确认已按 `Ctrl+Num1` 开启检测，并分别打开 `Num2`/`Num3`；确认日志出现 `init v0.856`、`JUDGE hooks installed`，且 `control.tsv` 里 `enabled=1`、`show_warn=1`、`show_dmg=1`。`init` 之后没有 `SPEEDHACK dll=...\BMWShapeBridge\BMWSpeed.dll` / `loaded` 说明加载器/路径不对（v0.84 专门修复了 Develop=1 时找不到 BMWSpeed.dll 的问题）。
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

## 兼容范围（进阶：装好后再看也行）

实测时间 2026-12-24，游戏为 Steam 版 `1.0.21.23831`。**只有下面勾选的环境实测过：**

| 环境 | 结果 |
|---|---|
| **方法一 / 通道 A**：官方上游 CSharpLoader **0.0.8 原包** + 本 Mod，不装数显 | ✅ 通过 |
| **方法二 / 通道 B**：ShowInfo **`v2.0-dev.7`** 包自带 CSharpLoader + ShowInfo v2.0-dev.7 + 本 Mod | ✅ 通过（作者推荐的当前版本） |
| **方法二 / 通道 B**：ShowInfo **`v2.0-dev.8`** 包自带 CSharpLoader + ShowInfo v2.0-dev.8 + 本 Mod | ✅ 通过（作者说新版游戏结算页有回归，建议优先 dev.7） |
| ShowInfo `v2.0-dev.6` 及更早、`山月定制` | ❌ 不适配，别装 |
| 一周年整合包 `v2.0-LZ-1stAnniv-dev.10.1.5` / `.10.1.0` / `.10.1` | ❌ 不支持（见下） |
| 官方 CSharpLoader 0.0.6 / 0.0.7、其它加载器、把官方 0.0.8 与数显混用 | ❌ 未验证，别混；安装脚本会拦未识别/混装的加载器 |
| 风灵月影等修改器 | 不做兼容；官方0.0.8 默认 JIT，不要同时开 |

> v0.856 修复夜叉王部分预警蓝框的朝向与逐帧跟随；完全重叠时仍只显示蓝框。沿用 v0.85 的 HUD 重建自愈、v0.851 的多屏坐标与近裁剪修复、v0.852 的尺寸与投射物名额修复；加载器通道与玩法功能不变。**只维护最新版，请使用 v0.856**；如果仍遇到框不显示/缺边/错位，附上 `bridge.log` 里 `init`、`CANVAS`、`CANVAS REBUILD`、`PREWARM`、`STAT`、`WIDGET FAIL`、`PROJ EVICT WAIT` 行。

**为什么一周年整合包不支持**：它们不是纯数显，是在 ShowInfo 上又捆了 `BossRushV4`（加“自定义连战”菜单的那个连战 Mod）和一套新加载器。我们实测**完全不带 BMWHitbox**：`10.1.5` 继续游戏读档就崩；`10.1` 点自定义连战报游戏错误屏，还遇到启动引擎断言；`10.1.0` 点自定义连战只有音效没有界面/内容。它们是随包 BossRushV4 自己与当前游戏不兼容，不是缺前置，也不能靠本 Mod 修，所以不列支持。ShowInfo dev.10 纯显示本体 + 新加载器不带 BossRushV4 时本身可与本 Mod 共存，但官方整合包不推荐使用。

**山月定制**也不是皮肤：它带特制 ShowInfo `v2.0-dev.9-se2`（改了显示数据/布局），并把无限生命、最大生命2000、棍势200、四灾抗性等练习功能预设成非默认值，同时捆的是同一套旧 BossRushV4；按作者/维护者决定不适配、不测试。

**为什么不能随便换个 CSharpLoader**：它是承载所有 C# Mod 的宿主，版本/配置（是否 JIT、初始化时机、输入与热键、加载方式）会直接影响游戏和两个 Mod；两套包（官方0.0.8 vs ShowInfo自带重编版）的 `CSharpLoader` 文件并不相同，所以只能用上面两张已验证配套。详情不用玩家操心：`scripts/install.ps1` 会按 `version.dll` + `CSharpModBase.dll` 的 SHA-256 自动识别通道 A/B，混装或遇到不认识的加载器会直接拒绝并提示回安装步骤。

---

## 已知限制

- 这是 **v0.856**，仅供学习、单机测试与个人调试；请先备份存档。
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
- **v0.856 沿用 v0.84 / v0.85 验证的两条通道**：A = 官方上游 CSharpLoader 0.0.8 原包 + 只装本 Mod（不装 ShowInfo）；B = ShowInfo v2.0-dev.7 或 v2.0-dev.8 自带 CSharpLoader + 对应 ShowInfo + 本 Mod。其它加载器/混装未验证。一周年 `10.1 / 10.1.0 / 10.1.5` 整合包（随包 BossRushV4 自身崩/空壳）、山月定制、ShowInfo dev.6 及以下均不适配。
- 本 Mod 需要与游戏版本匹配的加载器；加载器或游戏更新后不保证直接兼容。
- 与风灵月影等修改器没有专门的兼容适配；官方 0.0.8 默认 JIT，尤其不要混用。

---

## 反馈问题时请附上

- 版本号（应看到 `init v0.856`，F9 面板右下角应显示 `v0.856`）。
- 发生了哪些招式/阶段，闪身判定框还是攻击判定框缺失。
- 新功能（无敌/霸体/方向键开关）的问题请说明对应热键和是否已打开。
- `bridge.log` 相关时间段（可附完整文件）以及 `events.tsv.lua.log`。
- 若反馈精确窗口问题，提供开启 `monitor.on` 后的 `MON` 行。
- 游戏版本、你选的通道（A = 官方 CSharpLoader 0.0.8 无 ShowInfo；B = ShowInfo dev.7/dev.8 自带加载器，写明哪版数显）、UE4SS 版本，以及是否有其它 Mod 或修改器同时启用。

---

## 目录

```text
一键安装.bat       双击即可运行 scripts\install.ps1（推荐新手）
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
