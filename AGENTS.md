# AGENTS.md — BMWHitbox

> 面向维护本项目的 agent。人类使用说明见 [README.md](README.md)。
>
> 本项目是《黑神话：悟空》的运行时 Mod：UE4SS Lua hook + CSharpLoader C# + UMG 覆盖层 + 原生 QPC 钩子。重点不是游戏知识，而是**哪些改动会导致闪退、卡顿或闪身判定框缺失**。
>
> 当前公开版本：**0.856**（内部迭代号为 1.12.23）。本文件不包含全部游戏机制研究，只保留与稳定性、显示缺失相关的部分。

---

## 0. 硬规则（先看）

1. **Agent 不启动游戏。** 游戏由用户从 Steam 启动/退出；部署、替换 DLL、改配置都必须在游戏完全关闭时进行。
2. **只新增/替换本 Mod 的二进制、脚本和素材。** 不要用自己的文件覆盖 CSharpLoader、UE4SS、游戏 DLL、pak 或存档。安装前备份目标文件。
3. **不把游戏程序集、提取的 C# 引用 DLL、游戏资源、日志、个人路径、token 提交到 Git。** `refs/` 已在 `.gitignore` 中。
4. **源码为唯一真值。** `dist/` 是 `scripts/build.ps1` 的产物；需要发布时从源码重建，不要手改 DLL/Lua 或让 `dist/` 与源码漂移。
5. **不要在游戏线程做重活。** 全表扫描 UObject、逐帧文件 I/O、每事件 `TryRunOnGameThread`、在菜单线程直接调游戏 API 都是已经踩过的闪退/撞库点。
6. **不要凭空造判定。** 以游戏事件和 shape 为准；空 shape warning 最多记录 `WARN EMPTY`，不要凭招式名补几何。
7. **测试拿不到真机时，只做构建 + `VerifyBindings` 预检。** 实机画面/闪退只能由用户启动游戏验证。

---

## 1. 架构与数据流

```text
UE4SS Lua (src/ShapeBridge/main.lua)
  hook BANS_GSSweepCheck / BANS_GSAttackWarnning / BANS_GSSpawnBullets / BAN_GSTriggerEffect 等
        ├─ events.tsv（后台线程可读）
        └─ control.tsv（速度、显示开关、focus_apply_seq 等）

C# Mod (src/ShapeBridge/BMWShapeBridge.cs 等)
  PollLoop（后台）：读 events.tsv -> 入队
  游戏线程 native ticker：消费事件、读 control.tsv、更新 UMG
  菜单线程（Win32）：F9 面板，只改自身状态 / 写 menu_cmd.txt
  读取玩家属性并写 Pevalue / ImmueDamage / ImmueStiff / 技能冷却等（游戏线程）

原生 BMWSpeed.dll（src/Speed/BMWSpeed.cpp）
  patch 游戏目录模块 IAT 的 QueryPerformanceCounter
  1x：无锁快路径；非 1x：seqlock + 绝对 base 映射
```

> v1.9.9 起 Lua 不再注册 `NotifyOnNewObject` 或投射物 actor 的生命周期 hook；投射物由 BANS spawn 即时触发 C# 扫描，另有约 0.5 秒一次的轻量 `scan` 事件补充。不要为了“更及时”把这些高风险 hook 加回来。
>
> 发布快照不启用临时的周期诊断扫描（全量 `AnimMontage` / 全量角色扫描）；需要排查时在本地临时加，不要把这类扫描带进发布包。

关键文件/概念：

| 文件 | 作用 |
|---|---|
| `main.lua` | Lua hook、事件写出、`control.tsv` 生产者、热键、F9 命令接收 |
| `BMWShapeBridge.cs` | 核心 Mod：轮询事件、shape/投射物读取、UMG、F9 命令、监测 |
| `TrainerMenu.cs` | F9 独立 Win32 浮层线程（System.Drawing 水墨界面） |
| `HitboxWidgetFactory.cs` | UMG 控件池/画布/投影 |
| `NativeSpeed.cs` | 加载 `BMWSpeed.dll`，延迟安装 QPC hook |
| `BMWSpeed.cpp` | QPC 时间缩放原生实现 |
| `VerifyBindings.cs` | 不启动游戏的 JIT 预检工具 |
| `menu_bg.jpg` | F9 面板水墨背景（安装到 Mod 目录） |

日志位置：`%LOCALAPPDATA%\b1\shape_bridge\`。`bridge.log` 是主日志；`events.tsv` 是事件流水；`events.tsv.lua.log` 是 Lua 侧 hook 结果。

---

## 2. 必须保留的最小游戏语义

只为解释颜色/失效，不是游戏资料库：

- `BANS_GSAttackWarnning`：蓝 warning（攻击预警/闪身判定形状）。只有它在玩家位置命中时，玩家侧 `BUS_PreciseDodgeComp` 才会打开精闪窗口。
- `BANS_GSSweepCheck`：黄 damage（实际受击判定）。
- `BAN_GSTriggerEffect` → `GetSkillEffectDesc` 的 `SkillDamage` 范围（如部分闪电/冲击波）没有 BANS shape：按游戏返回的 `RangeType` / `RangeParam` 绘制；当前只支持 `AnnularSector` / `Circle`，其它类型记录 `SKILLRANGE unsupported`。不要按 Boss 名 / EffectID 白名单补几何；它是一次性触发，不是持续判定。
- `AttackWarnningCheckShape` 里的 `PD_` socket 可能是**真正的 warning 判定形状**，不是预览；`v1.5.4` 一刀切跳过 `PD_` 曾导致黑熊精多段下砸/踩脚没有闪身判定框。当前代码对 warning 照常写 `PD_`，只有非 warning 才跳过。
- 空 shape 的 `BANS_GSAttackWarnning` 无法由本 Mod 画出真实几何；只打 `WARN EMPTY`，用 `monitor.on` 确认是否真的开窗。
- 投射物闪身判定框：`BGUBulletBaseCS` 在 `bEnableAttackWarning && bHasDmgEffect` 时是蓝；`BGUMagicFieldBaseCS` 只在 `bAttackWarningTriggerPreciseDodge=true` 时是蓝。不要只看单个配置字段。
- 黑熊精的 `socket=BPOD`、`radius>=500` 常驻黄球要过滤，但只过滤非 warning；蓝 warning 不能被吞。
- 玩家精闪窗口状态：`BUS_PreciseDodgeComp.PreciseDodgeData` 的 `CurrentPreciseDodgeTimeSeconds`（窗口内 >0）。监测以此为准，不用“是否播放了闪身动作”代替。
- 真实无敌：`EBGUSimpleState.ImmueDamage(1)`。`DmgDef=10000` 实际只到约 80% 减伤，v1.11.0 已删除自定义减伤输入和 DmgDef 写入；不要回退到改减伤数值来“无敌”。
- 霸体：`EBGUSimpleState.ImmueStiff(17)`；写入 `Tenacity=99` 后读回仍为 0，不要回退到 Tenacity。每 50ms 检查并补齐，关闭时只移除本 Mod 自己加的状态。
- 基础攻击：F9 只写 `AtkBase` 一次，不改 `AtkMul` / `DmgAddition`；菜单读数也读 `AtkBase`。“恢复正常攻击力”（F9 按钮或 `Num/`）见 §2.2 的 v0.84 语义：**不要**只发 `Evt_AttrRefreshReq`（实机证实它不会撤销 Mod 的绝对写），也不要无脑写死最初快照；用 `原始快照 + (当前值 − Mod 最后写入值)` 撤销 Mod 的影响并保留期间游戏自然增减。
- 当前血量：F9“应用”只写 `Hp` 一次并保存 `hp_preset.txt`（夹在 1–HpMax，不改 HpMax、不锁、随后受伤/回血照常）；`Num*` 一次性把当前血量设为该预设。
- 快捷键：真实无敌从 `Ctrl+Alt+F8` 移到 `Num8`（紧邻 `Num7` 霸体，旧绑定已删除）；`Num/` 恢复正常攻击力，`Num*` 当前血量设为预设。
- 方向键开关：`control.tsv` 的 `judge_up` / `spell_nocd` / `judge_left` / `judge_right`；`↑`=识破/退寸共用一键、`↓`=法术无冷却、`←`=翻滚必闪身、`→`=定身必瞬击。`judge_down` 字段已删除，旧 control 残留会被 Lua 启动重写忽略。

### 2.1 识破/退寸与法术无冷却（v1.12.5 实机验收）

- **↑ 识破/退寸（`judge_up`）**：同一键负责劈棍破棍式与戳棍退寸，只在 `ComboA_z_01`（含 `_weak`）/ `combob_z_01`（含 `qiang_combob_z_01`）切手重棍起点触发；按游戏时间 0.1s 后发一次自伤事件，0.2s 后结束。优先走 `BUS_EventCollectionCS.Evt_TriggerNormalDamageEvent`，delegate 为空时直接反射调用玩家的 `BUS_BeAttackedComp.OnHandleNormalDamageEffect`（`DmgReason=Skill(2)`，EffectID 20280704）。成功时日志 `immediate has288=1`、HP 不变；失败时 `HP DROPPED` 且真实扣血。**不要回补/限幅 HP**；0.2s 黄框只是视觉提示，不是弹射物/碰撞体。不要恢复 Buff 287/288、PreHR、`TriggerEffectToTarget` 等已否决路径。
- **↓ 法术无冷却（`spell_nocd`）**：每游戏帧遍历 `BUS_SkillInstsCompSvr.SkillInstsData`（后备 `BUS_SkillInstsComp`），把 `SkillCanCastCooldownRemainingTime` 中 >0 的项清零，必要时把 `BeginCalcSkillPreCDTime` 置 -1；日志 `SPELLNOCD hooked ...` / `zeroed remaining cooldown entries=...`。`CancelSkillCD(33)` 只让检查函数放行、实际仍冷却，已废弃。

### 2.2 F9 菜单（v0.856 / 内部 v1.12.23）

- 面板 1320×920，水墨背景 `menu_bg.jpg`（Mod 目录或 `%LOCALAPPDATA%\b1\shape_bridge\`；缺失回退纯色渐变）。
- 左块从上到下：判定框（检测总开关 / 闪身判定框 / 攻击判定框 / BPOD 身体框，4 个可点按钮）→ 数值调节（当前棍势 / 基础攻击 / 当前血量）→ 时间流速 → 状态开关（满棍势 / 无敌 / 霸体 / 恢复正常攻击力）；右块快捷键按方向键 / Num / Ctrl 分组。
- 按钮经 `menu_cmd.txt` 发命令：`mod_toggle`、`show_warn=toggle`、`show_dmg=toggle`、`show_bpod=toggle`、`focus_lock=toggle`、`invincible=toggle`、`poise=toggle`、`speed=` 等；Lua 的 `enabled=` 供菜单显示检测总开关状态。
- 菜单线程用 `System.Drawing`（编译需 `/r:System.Drawing.dll`）；安装/部署必须把 `menu_bg.jpg` 放到 Mod 目录。菜单线程不能调游戏对象。
- **恢复正常攻击力（v0.84 定稿）**：`RestoreNormalAttack` 只在有活动编辑时工作；`target = _baseAtkEditOriginal + (curBase − _baseAtkEditWritten)`，再经 `BGUSetAttrValue(AtkBase, target)` 让游戏 setter 重算 `Atk`。v1.12.10 证明 setter 写 `AtkBase` 有效；v1.12.13/0.82 的 `Evt_AttrRefreshReq` 实机只回 `sent` 而 `AtkBase` 仍为999/1024，已废弃（0.84 源码不再引用它）。再次编辑时先把 `oldBase − _baseAtkEditWritten` 并入 `_baseAtkEditOriginal`，避免下一次绝对写吞掉游戏自然变化。成功后清状态并记 `source=NumDivide|F9 … via=preEditSnapshot+delta … naturalDelta=… target=… result=restored after[base=… mul=… atk=… dmgAdd=…]`；无活动编辑重复按只记 `skipped … reason=no-active-edit`，不写属性。
- **当前血量 / 寅虎**：`Set hp` / `Num*` 只写一次 `Hp`，夹在1–HpMax，不改 `HpMax`、不锁。**寅虎（六六村切磋）会被游戏自身残血阈值直接判挑战失败**（社区实测不触发救命毫毛/正常死亡流程；我们日志只见一次Hp写入，未碰战败状态）。这是游戏机制不是 Mod bug，README 已知限制必须保留，别去“修”游戏战败逻辑。

---

## 3. 闪退/卡死：必须守住的约束

### 3.1 AOT 驱动与线程

- AOT 下 `FTicker.AddTicker` 是空实现；主驱动是反射调用 native `Reg_CoreTicker`。只在前者失败时用限量回退。
- **不要**在每个事件/每帧调用 `TryRunOnGameThread`。Mono 蹦床用完后会出现 `Ran out of trampolines of type 1 in 'mscorlib.dll'`。
- 后台线程只允许读文件、入队、写日志；`UObject`/`UMG`/玩家属性只能在游戏线程访问。
- F9 菜单是独立 Win32 线程：**绝不能在菜单线程调游戏对象**，只能通过 `SetCurrent` 传值、写 `menu_cmd.txt` 发命令。

### 3.2 对象生命周期/切图

- 使用或访问 UObject 前校验 `IsValidLowLevel()` / `IsPendingKill` / `IsPendingKillPending()`；组件、骨骼网格、socket 都要校验，异常要捕获。
- 关卡切换时只丢引用，不在加载中 `SetVisibility`/销毁 UMG；`_lastWorld` 失效时必须 `ClearBindingsFast()` 并返回。
- 玩家查找必须跳过 `Default__*` CDO（其属性可能是 `-1/-1`），优先 `GetPlayerCharacter()`，再低频扫描对象。
- 不要缓存跨世界的 `UObject` 包装器；跨世界继续调用会访问已释放对象。
- 切图/加载期间不要创建/销毁控件，也不要在加载钩子里做扫描。不要注册 UE4SS 的 LoadMap hook；本机曾导致启动崩溃。

### 3.3 UMG/绑定

- 只在游戏线程创建 UMG；不要在战斗已开始的首帧一次创建成百上千控件。当前通过预先创建 6000 个隐藏控件池（1500 条线 × 4 层）、约 8 个/帧来移除首帧卡顿。
- 控件池必须有归还路径；`WIDGET FAIL`/`WARN LIMIT` 的日志路径不能删除。
- **v0.85 HUD 重建生命周期（真实远程复现，改动核心）**：同一 `UWorld` 下游戏的 HUD page 2 可能被重建很多次（远程日志一次会话 `PREWARM start … widgets=0` 至少10次），旧 `UCanvasPanel` 失效后 `HitboxWidgetFactory.GetCanvas` 会清池并 `_created=0`，随后重新预建6000。v0.84 及以前**只清了工厂池，没有清 `BMWShapeBridge.Bindings`/`Projectiles`**：旧 Binding 仍指向旧画布上的 `UBorder`，日志 `wFail=0`、`SHAPE/DIRECTWARN` 都正常却看不见；旧 Binding 被 `RemoveAt→Destroy` 时还把旧 UBorder 压入新 `_free`，`CreateBoxColored` 只改属性不再 `AddChildToCanvas`，于是“偶有框、位置不对”。v0.85 约束：每个池有 `Generation`（每次重置池++）；`_boxGeneration` 记录每个 UBorder 的世代，`CreateBoxColored` 弹池和 `Destroy` 归还都必须 `IsCurrentBox`（低层有效且世代==当前）；`BMWShapeBridge._widgetGeneration` 同步：tick开头/预暖/BeginFrame 后 `CheckWidgetGeneration`，世代变化时 `CANVAS REBUILD gen=A->B at=… drop stale bindings=N projectiles=M pool=…` 并 **`ClearBindingsFast()` 而非 RemoveAt/Destroy**（旧控件绝不归还新池），随后 `UpdateDirectWarnings` 的轮询在同 tick/下一tick 重建当前活跃 warning；事件驱动的 damage/projectile 后续新事件重建。不要改回“只重置工厂池、Bindings原样留着”，也不要让旧世代控件进入新池。
- **v0.851 坐标换算与近裁剪（保留 v0.85 的世代修复，补上远程剩余缺陷）**：v0.85 远程仍“整类看不见、部分边缺、错位”，日志 `CANVAS GENERATION gen=0->6` 但换代点绑定为零、没有一条 `CANVAS REBUILD`，所以不能把剩余问题继续归咎于控件池。`TryScreenToCanvas` 在有当前帧几何时必须走 `USlateLibrary.ScreenToWidgetLocal(world, _frameGeo, screen, out local, false)`：`ProjectWorldLocationToScreen` 返回的是**视口局部像素**，Slate 的 `AbsoluteToLocal` 要的是应用/桌面绝对坐标；直接把视口像素喂给 `AbsoluteToLocal` 会在多屏/窗口偏移（例如副屏负坐标）时整类算到屏幕外。没有帧几何时才退回旧的校准路径。`ProjectSegmentToCanvas` 先按相机位置/朝向的有符号深度在相机近裁剪面 `NearClip=5` 截段，再把两端投影；只有整段在近裁剪之后（无可见交段）才返回 false。整段共用一次投影，不要退回“任一端 `ProjectToCanvas` 失败就整条隐藏”的旧写法。`BMWShapeBridge.cs` 的线段调用点与 `HitboxWidgetFactory.cs` 都走这套路径。
- **v0.852 四处回归修复（保留以上全部修复）**：
  - **只换算一次**：`ProjectSegmentToCanvas` 已经返回当前画布局部坐标；`AddLinePair` 必须调用 `TryCreateCanvasLineColored(world, localX1, localY1, localX2, localY2, …)`，它直接建控件，不得再调用 `ToCanvas`/`ScreenToWidgetLocal`。旧 `TryCreateScreenLineColored` 对局部坐标二次换算，首帧长度/方向错误、退化几何还会被计为 WIDGET FAIL；不要再给已经 local 的坐标套第二层转换。
  - **夜叉王零半径胶囊**：`AM_HYS_HongHaiEr_02A_Atk_06_dalei` 等 `CapsuleShape` 给 `r=0、Scale=(110或170,110或170,3000)`。`AddSocketCapsule` 的 `ringRadius=max(radius,|scale.x|,|scale.y|)`、`half=max(|scale.z|,ringRadius)`；环与轴向线都用 `ringRadius`。旧代码把 radius=0 当半径，24 段环全长为0 → 只剩4根轴向线，`WIDGET FAIL`/`wFail` 增长（第一轮误判为池耗尽，`live=0/created=6000` 实为线段在借控件前就被拒绝，并不是池泄漏）。不要再回退成只用 radius。
  - **百眼魔君 P2 符箓名额饥饿**：`Projectiles` 里包含尚未 Built 的 `SWEEP WAIT valid=0` EyeBall；旧 `Count>=24` 把24个永不完成的等待项当满额，真实符箓连 `AddProjectile` 都进不来，整段 `bindings=0`。现 `MAX_TRACKED_PROJECTILES=128` 且 `AddProjectile` 满额时 `TryEvictUnbuiltProjectile()` 淘汰最老的 `!Built` 等待项并记 `PROJ EVICT WAIT`，只保护已建成绑定。不要改回固定24，也不要按 EyeBall 名字直接删（保留等待项将来变有效的通路）；`STAT projectiles` 包含等待项，不等于可见框数量。
  - **黄眉 AntiASS 自定义网格**：`MF_LYS_HuangMei_03_AntiASS_C_` 的 `SM_Tube_01` local bounds=10000,10000,2000、WorldScale=0.04，真实半尺寸400,400,80；旧 `UseWaveCheckWorldScale` 白名单漏它，`AddCompBox(...,scaleLocal=false)` 画成约200m巨框。白名单改名 `UseCustomMeshWorldScale` 并精确加入 `MF_LYS_HuangMei_03_AntiASS_C_`（不含 AntiASS2 的球型 r330，它由 `GetScaledSphereRadius` 本来已缩放）。不要泛化到所有 type=5（其它 mesh local bounds 语义不同）。其10.125s寿命是真的 actor 存活到 `PROJ END`，不是残留绑定；本次只修巨大尺寸，是否应作为状态场隐藏需更多命中证据。
- **v0.856 Socket 朝向（保留以上全部修复）**：蓝 warning 的 `shape.Rotation.X/Y/Z` 不是 `FRotator(Pitch=X,Yaw=Y,Roll=Z)`；`BUS_SweepCheckHitComp.AttackWarnningCheck` 按 `SocketWorldQ * Quat(X, rot.X) * Quat(Y, rot.Y) * Quat(Z, rot.Z)` 组合。普通 sweep 的盒/胶囊用 `SocketWorldQ * shape.Rotation.ToOrientationQuat()`。`Binding.Pose` 每条胶囊/盒线保存局部偏量，`UpdateBindings` 每帧取一次当前 `GetSocketTransform(RTS_World)` 后旋转；不要再改回创建时把方向旋死、也不要沿用错轴映射。`skipDuplicateDamage = warning && sameAsDamage && (!dodgeWarning || _showWarn)`：蓝开着同几何只画蓝 warning，关蓝才重建黄 damage；不要恢复双层叠画。大 OBB（如夜叉王 `Dao60MSector`/`Dao60M`）可能跟随真实 actor 姿态摆动，且 `Dao60M` 的 `SWEEP WAIT delay=1.50` 等待期不算有效判定。
- `MAX_BINDINGS=1500`，蓝 warning 满容量时淘汰黄 damage；黄线不能占满容量把蓝线静默挤掉。单 Notify 上限 `MAX_WARN_SHAPES_PER_NOTIFY=16`、`MAX_SWEEP_SHAPES_PER_NOTIFY=16`，超过要打 `WARN SHAPE TRUNC`/`SWEEP SHAPE TRUNC`。
- UMG 画布来自 `GSE.GSUI.GSUI.UIMgr.FindUIPage(world, 2).MainCon`；缓存前要校验 world 和 canvas 仍有效。

### 3.4 原生 QPC 钩子（闪退/崩溃边界）

- 只在首次请求非 1x 速度时安装；启动/1x 不安装、不启动后台重扫。
- 1x 必须走无锁快路径（真实 QPC + offset）；不要直接返回裸真实 QPC，否则时间倒跳。
- 非 1x 读取端是 seqlock + 绝对 base 映射，**不要重新引入每调用一次的自旋锁/累加器**（v1.8.7 之前的时间抖动/竞争根因）。
- 真实时间用 `ntdll!NtQueryPerformanceCounter`；不要调用被钩住的 QPC 原函数。速度切换只由写锁串行化。
- `BMWSpeed.cpp` 文件保持 **ASCII 注释**，MSVC 默认代码页 936，UTF-8 中文注释曾导致编译错误。
- **NativeSpeed 路径（v0.84）**：官方新版 CSharpLoader 在 `Develop=1` 时按字节加载 Mod 程序集，`Assembly.Location` 为空，`Path.GetDirectoryName("")` 抛 `ArgumentException: Invalid path`（R05 0.83 实测），会让原生 QPC 完全没装上，只能走很不可靠的 dilation 兜底。`NativeSpeed.FindSpeedDll()` 必须仅在 `Assembly.Location` 非空时用它，并回退从 `Process.MainModule.FileName` 所在目录和 `AppDomain.BaseDirectory` 拼 `CSharpLoader\Mods\<程序集名>\BMWSpeed.dll`（保留 CodeBase 候选）；成功要打 `SPEEDHACK dll=<path>`。不要改回只靠 Assembly.Location。
- **fallback dilation 复位（v0.84）**：只有 `NativeSpeed.Ok==false` 才回退 `SetGlobalTimeDilation`。`ApplyFallbackDilation()` 返回 bool；加速写入仍可受500ms节流，但**目标=1x 的复位必须绕过节流**，且调用方只在写入成功后才清 `_fallbackDilationActive`；失败/找不到玩家下一帧重试。否则刚加速<500ms按 `Num.` 会永久卡在旧 dilation（R05 0.83 实测：Lua已回1、游戏仍快）。1x正常路径不碰 dilation。
- 检测到暂停菜单、退出菜单或游戏线程 >1s 无 tick 时，C# 先把 QPC 回 1x，并通过 `menu_cmd.txt` 让 Lua 状态也回 1x；这是防止时钟残留的安全行为，不要当故障删掉。日志 `GAME PAUSE`、`SPEED SAFE request/ack`。

### 3.5 加载器/安装

- 不修改 CSharpLoader 或 UE4SS 本体；本 Mod 的目录是 `CSharpLoader\Mods\BMWShapeBridge` 与 `ue4ss\Mods\BMWNativeObserver\Scripts`。
- UE4SS 必须在 `ue4ss\Mods\mods.txt` 里启用 `BMWNativeObserver : 1`；CSharpLoader 需要对应 DLL。
- 安装/替换前退出游戏；启动后再替换 DLL 不能热更新，且可能崩溃/锁文件。
- `一键安装.bat` 用 `%~dp0scripts\install.ps1` 按脚本自身位置调用安装器，不依赖玩家当前在哪个目录；README 以双击它为主，PowerShell 相对路径仅作备用（从 `C:\Users\xxx` 直接抄 `.\scripts\install.ps1` 会找不到文件）。
- 用户同时开其它 UMG/性能类 C# Mod 时的卡死风险会叠加；排查时使用最小 Mod 集。
- **v0.84 只支持两条实测通道**（`scripts/install.ps1` 会按 `version.dll`+`CSharpModBase.dll` SHA256 识别并拒绝未知/混装）：
  - **A 纯净版**：官方上游 `czastack/B1CSharpLoader` v0.0.8 原包（`version.dll` 7AF04FB8…、`CSharpModBase` F057030A…、`CSharpManager` 49F929B8…，默认 `Develop=1 Console=1 EnableJit=1`，可能弹控制台）+ 只装我们；**不装 ShowInfo**。v0.84 实测通过（无我方异常；唯一“寅虎残血自动战败”是游戏机制）。
  - **B 数显共存**：ShowInfo `v2.0-dev.7` 或 `v2.0-dev.8`（作者：宋笛很厉害，社区俗称数显）**压缩包自带的整套** CSharpLoader（`version.dll` 9E92C4AE…、`CSharpModBase` 969AAC96…、`CSharpManager` 289E664E…、`InitDelay=30`）+ 对应 ShowInfo + 我们；v0.84 在 dev.7、dev.8 均实测通过。不要把 ShowInfo 塞进官方0.0.8，不要混用。
- **明确不支持**：ShowInfo `v2.0-dev.6` 及以下、`山月定制`（特制 ShowInfo v2.0-dev.9-se2 + 预设练习数值）、一周年整合包 `v2.0-LZ-1stAnniv-dev.10.1.5/.10.1.0/.10.1`。三个整合包自带 `BossRushV4`：即使完全卸载 BMWHitbox，10.1.5 也启动/读档崩；10.1 在自定义连战错误屏；10.1.0 自定义连战空壳（只有音效无内容，带我们时变 native AV）。`ShowInfo dev10` 本体+新 JIT 加载器在不带 BossRushV4 时可与 v0.83 跑10分钟无异常，但官方整合包不作为支持目标。不要为这些坏上游包承诺兼容或花时间“修”。

---

## 4. 卡顿：性能陷阱

- QPC 每个调用拿全局锁会拖慢游戏/渲染/音频；当前实现无锁读取，只对变速操作加写锁。
- 不要恢复每 2 秒的后台 IAT 重扫线程；不要在 1x 常驻慢路径。
- 不要在游戏线程逐帧扫全部 Montage/对象表（会掉到 1–10 FPS）；低频且有限量地扫描/缓存。不要恢复临时的周期性全量 `AnimMontage` / 全量角色诊断扫描。
- 不要在游戏线程同步写大文件。`bridge.log`、快照、`events.tsv` 的写入均走队列/后台；队列有上限并记录丢弃。
- `PollLoop` 的频率由显示开关决定（显示框时 1ms，否则 8ms），并配 `timeBeginPeriod(1)`；降低轮询频率会增加显示延迟，但不要无脑对所有后台线程都开 1ms。
- UMG 预创建/缓存、F9 双缓冲和“只在值变化时重绘”不要轻易删掉，这些是首帧/菜单卡顿的修复。
- 精确窗口监测（`monitor.on`）会在游戏线程按约 15ms 反射读取属性；只在排查时开启，测完删除该文件并重启。
- 复杂调试日志（`STAT`、`PERF`、`MON`）比静默更昂贵；需要排查时保留，不要长期加更高频的逐帧输出。
- 高频几何日志默认关闭；需要时创建 `perf.on` / `diag.on`，测完删除。`perf.on` 输出 `PERF` / `COST`，`diag.on` 输出 10Hz 几何日志、开销较高。

---

## 5. “判定框缺失/失效”的排查顺序

1. 看启动日志：`init v0.856`、`SPEEDHACK dll=<path>`、`SPEEDHACK loaded`；开启检测后看 `JUDGE hooks installed`。不是 1x 才需要 install。
2. 确认用户操作：`Ctrl+Num1` 是否打开检测、`Num2` 是否打开闪身判定框、游戏是否在前台、`NumLock` 是否打开。
3. 看 Lua：`events.tsv.lua.log` 的 hook 注册/恢复；`events.tsv` 有没有对应 warning；没有事件就是动画没触发/段没执行/游戏更新。
4. 看 C#：`WARN EMPTY`（空 shape）、`SHAPE`/`SHAPE-PRE`、`socket missing`、`SOCKET FALLBACK`、`WARN SHAPE TRUNC`、`WARN LIMIT`、`WARN DROP`、`BINDING LIMIT`、`WIDGET FAIL`。
5. 颜色来源是否正确：子弹/魔法场规则；不要把魔法场的 `bAttackWarningTriggerPreciseDodge=false` 画蓝；不要把攻击判定框覆盖问题当成闪身判定框缺失。
6. 是否被过滤：黑熊 BPOD 只过滤非 warning，其它 Boss 不动；warning 的 `PD_` 不能跳过。
7. 是否真开精闪窗口：启用 `monitor.on` 后看 `MON PD enter/end` 的 `warnMax`。`warnMax=0` 才是“窗口开了但整段没有闪身判定框”；没有进入窗口不能证明招式实际能闪。
8. 速度/热键无反应：看 `SPEEDHACK install patched=...`、`control.tsv` 的 `global=`、`focus_apply_seq=`、`focus_lock=`；F9 命令走 `menu_cmd.txt` 的 seq，被测试宿主推高后会被忽略。
9. 技能效果范围（闪电等）：看 `bridge.log` 的 `SKILLTRIGGER` / `SKILLRANGE unsupported`；没有 `SKILLTRIGGER` 是 notify 没触发，`unsupported` 是范围类型没覆盖。
10. 真实无敌 / 霸体：看 `bridge.log` 的 `INVINCIBLE immune=`、`POISE add ImmueStiff` / `POISE immuneStiff=`，以及 `control.tsv` 的 `invincible` / `poise`。
11. 方向键：`judge_up` / `spell_nocd` / `judge_left` / `judge_right` 在 `control.tsv`；`↑` 看 `JUDGE gp(...) arm self-hit`、`self-hit sent ... immediate has288=`、`HP DROPPED`；`↓` 看 `SPELLNOCD hooked` / `zeroed remaining cooldown entries`；`←` / `→` 看 `JUDGE left/right`。
12. F9 菜单/背景：看 `MENU window ready`、`MENU background loaded ...`；`MENU thread fail` 多是 System.Drawing/加载异常；背景缺失回退纯色；菜单命令走 `menu_cmd.txt` 的 seq。
13. 数值/恢复：看 `bridge.log` 的 `MENU set baseAtk=… saved[orig=… written=…]`、`MENU set hp=`（`one-shot preset saved`）、`MENU restore normalAtk source=F9|NumDivide via=preEditSnapshot+delta … naturalDelta=… target=… result=restored|failed after[...]`；重复按无活动编辑应见 `skipped reason=no-active-edit`。`Num*` 打 `HP preset hotkey`。

不要靠猜坐标/招式名补框，也不要把“某个持续通知没触发”误判为 Mod 丢形状。

---

## 6. 构建、预检、版本

本仓库不包含游戏引用程序集。需要本地已有（从游戏安装/提取）：

```text
UnrealEngine.dll
UnrealEngine.Runtime.dll
b1.Native.dll
BtlSvr.Main.dll
B1UI_GSE.Script.dll
b1.NativePlugins.dll
GSE.ProtobufDB.dll
```

以及游戏 `CSharpLoader\CSharpModBase.dll`。

```powershell
# 1) 构建 native + C# + 运行预检
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1 `
  -GameDir "D:\Steam\steamapps\common\BlackMythWukong" `
  -RefDir "D:\path\to\refs"

# 2) 安装 dist（游戏必须关闭）
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 `
  -GameDir "D:\Steam\steamapps\common\BlackMythWukong"
```

- C# 使用 .NET Framework 4 的 `csc.exe`（C# 5 语法），不要引入 C# 6+ 语法。
- F9 面板使用 `System.Drawing`：csc 必须加 `/r:System.Drawing.dll`（`scripts/build.ps1` 已处理）；`dist\` 与安装目录必须包含 `menu_bg.jpg`（`scripts/install.ps1` 已处理），缺失时菜单回退纯色渐变。
- 原生使用 MSVC C++（`cl /LD /O2 /MT /EHsc`）；`build.ps1` 通过 vswhere/常见 VS 路径找 `vcvars64.bat`。
- 预检必须 `ALL OK`；不能只验证 C# 编译成功，要验证 JIT 到所有关键方法。
- 修改源码后同步版本字符串：`BMWShapeBridge.cs` 的 `Version` 与 `main.lua` 的头部/启动日志；不要只改文档版本。
- 公开发布：当前发布号为 `v0.856`（内部 1.12.23）；内部迭代号出现在源码注释里。不要混淆“发布号”和“内部构建号”。
- `.gitignore` 中的 `refs/`、日志、备份不可提交。`dist/` 是发布产物，需与源码同步构建。

---

## 7. 已知失效/限制（维护时不要误解）

- 多段招式只会在实际播放的动画段触发对应 Notify；没触发不等于 Mod 丢框。
- 一些 warning 的 shape 列表在游戏数据里为空（黑熊 `Atk_Fast_02` 的若干段、`FireWind` 的若干段等）；不要补假框。
- 黑熊精 `BPOD` 常驻攻击判定框是有意被过滤的；其它 Boss 的 BPOD 不要一起隐藏。
- 部分 Boss/全部招式和全部 UI 的时间倍率尚未逐一验证。
- 精确闪身成功动作 `AM_Wukong_PreciseDodge_*` 不是窗口开启的判据；窗口以 `BUS_PreciseDodgeComp` 的倒计时为准。
- SkillEffect 范围目前仅覆盖 `AnnularSector` / `Circle`；其它 `RangeType` 只记录 `SKILLRANGE unsupported`，不要凭 Boss 名 / EffectID 补几何。
- v1.12.5 已实机验收 `↑` 识破/退寸与 `↓` 法术无冷却；失败时真实扣血且不回补是当前设计，不要恢复 HP 回补/限幅。
- F9 首开残帧已修（v1.12.8 用户确认）：显示前用 DWM cloak 整窗暂隐，显示/刷新读数后用 `RedrawWindow(RDW_INVALIDATE|RDW_UPDATENOW|RDW_ALLCHILDREN)` 同步绘制父子控件，再解除 cloak；菜单线程启动时预热一次 GDI+。不要简化回只 `ShowWindow`。
- v1.12.8 黄眉显示修复：容量 1500 / 预热 6000 / sweep 上限 16；`MF_LYS_HuangMei_03_B1305` 电裂缝不被蓝预警淘汰且去重；`75xiao/45xiao1` 的 Root r99999 与 `Ct_02` r6000 定向放行；`JinShen` 金身状态场不画。不要用全局取消 Root 过滤或淘汰规则来替代。
- v0.84 实测排错记录：0.82 的恢复攻击力靠 `Evt_AttrRefreshReq` 不生效；0.83 在新加载器 Develop=1 下 NativeSpeed 找不到 DLL、fallback 复位被节流；0.84 已修并实机回归。不要回退这些修复。
- v0.85 实测背景：远程 Windows 玩家反馈“其他功能成功、框几乎不显示、偶尔有且位置不对”，三核心文件 SHA-256 与0.84一致；日志大量 `SHAPE/DIRECTWARN`、`wFail=0/warnDrop=0/skipped=0` 但 `PREWARM start widgets=0`反复出现，`STAT bindings=240 widgets=960`后再次重建。确认是旧世代控件被错当新画布可用；修复见 §3.1。该类问题只在 HUD 实际重建且旧 Binding 未清零的机器/时机暴露，普通本机回归可能不复现，必须用受影响机日志的 `CANVAS REBUILD`、`PREWARM`、`STAT bindings/widgets` 验证。
- v0.851 实测状态：本机首轮（`init v0.86`测试构建）318张截图未见异常，后来23:20–23:38长测三处问题（黄眉AntiASS巨框、百眼P2符箓无框、夜叉王胶囊缺环），已由后续版本取代；不再把 v0.851 当有效候选。
- v0.852 实测状态（2026-12-24 23:58:30–2026-12-25 00:15:01，用户从Steam正常启动，本机双屏 B通道加载器无ShowInfo）：`init v0.852`、`SPEEDHACK loaded`、`NativeTicker registered valid=True`；整段 `WIDGET FAIL=0`、所有102条`STAT`的`wFail=0`、无Exception/WARN LIMIT/BINDING LIMIT/EVENT DROP/FATAL/MissingMethod。00:05:05夜叉王 `AM_HYS_HongHaiEr_02A_Atk_06_dalei` 胶囊警告再出现时没有WIDGET FAIL，连带`BUILT …Dao60MSector… bindings=40`。00:11:27百眼P2 24个EyeBall等待后 `projectiles` 增至109（>旧24）、`BUILT …P2_Bullet_8603…`成功、`STAT bindings=216 widgets=864 peak=1176 wFail=0`，证明符箓不再被名额卡死；随后101个EyeBall等待项仍在但未再挤掉新符箓。监测用`monitor_live`1s兜底 + `FastGrab.exe … 1600 80 50 60` 50ms目标约20fps，共11842张高频截图（全段含空闲avg_fps=6.5；用户认为之前1s太稀，下一轮继续用高频）。**本轮日志没有再遇到黄眉AntiASS那招，AntiASS缩放修复属于代码/离线构建验证，仍需受影响机或下一轮实机确认；远程原双屏坐标/近裁剪也仍需按Release清单确认。** 测完00:25:18两监测已正常STOP、flags `monitor.on`/`perf.on`已删，游戏进程0。自用v0.83/v0.84快照仍未动。
- v1.11.0 的 `ImmueStiff(17)` 霸体和 F9 的 Esc 关闭保留；若效果异常，先看对应 `POISE` / `JUDGE` / `MENU` 日志，不要凭旧版 Tenacity/DmgDef 的经验改回去。
- F9 面板只在游戏前台显示；启动初期的 `menu_cmd.txt` 旧序号/手工测试残留会吞命令，需要重启或看日志。
- 游戏更新（类名、字段、C# 加载器、UE4SS 行为）是最大的不可控失效源；修改前先确认 `init` 日志、`SPEEDHACK dll/loaded`、`JUDGE hooks installed` 和 `SHAPE` 是否仍然出现。

---

## 8. 提交/发布前检查

- [ ] `scripts/build.ps1` 构建成功，`VerifyBindings` 输出 `ALL OK`
- [ ] `build.ps1` 已引用 `System.Drawing.dll`，`dist\` 含 `menu_bg.jpg`，`install.ps1` 会安装它
- [ ] Lua 语法通过（可用 Lua 解释器 `compile` 而不执行；不要在游戏里靠报错发现语法）
- [ ] `dist/` 文件与源码版本一致
- [ ] 没有提交日志、个人路径、游戏 DLL、token、临时 profile/cookie
- [ ] 若涉及 UI/布局修改，先记录“未实机验证”
- [ ] 用户已在实机确认关键场景（闪身判定框/热键/速度）后，才把发布说明写成“已验证”
