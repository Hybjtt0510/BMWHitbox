using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CSharpModBase;
using UnrealEngine.Engine;
using UnrealEngine.UMG;
using UnrealEngine.Runtime;
using BMWHitboxUIPrototype;
using b1;
using BtlShare;

namespace BMWShapeBridge
{
    /// <summary>
    /// v1.0：判定框视觉升级 + 投射物/环境伤害覆盖 + 时间缩放联动。
    ///
    /// 数据流：
    ///   UE4SS Lua hook -> events.tsv -> 本 Mod 轮询 -> FindObject/地址包装
    ///   -> 读 BANS shape / projectile config -> 在 MainCon 上画双层线条。
    ///
    /// 动画时钟使用 control.tsv 里的 anim 倍率；游戏暂停时 0，减速/加速时同步。
    /// </summary>
    public class ShapeBridgeMod : ICSharpMod
    {
        public string Name { get { return "BMWShapeBridge"; } }
        public string Version { get { return "0.856"; } }

        // v1.1：段数下调（几何精度略降，控件数直接降 1/3）
        private const int SPHERE_SEGMENTS = 16;
        private const int BULLET_SEGMENTS = 8;
        private const int CYLINDER_SEGMENTS = 16;
        // v1.1：每帧最多允许多少条线（一条线 = 一个 Binding）。
        // v1.12.8：黄眉实测同时存在 BANS 预警、下砸多球 sweep、常驻电裂缝和弹体，
        // 600 条时会先淘汰黄框。控件池硬上限 6000 ÷ 4 层 = 1500 条。
        private const int MAX_BINDINGS = 1500;
        // v0.852：24 个待机/无效 sweep 的投射物不能再占满名额，把真正会命中的符箓挤掉。
        private const int MAX_TRACKED_PROJECTILES = 128;
        // v1.8.6：一次 warning/sweep Notify 最多读取多少条 shape；warning 优先。
        // v1.12.8：黄眉 Atk_13 实测 total=9，原来的 8 会静默漏掉第 9 个下砸球。
        private const int MAX_WARN_SHAPES_PER_NOTIFY = 16;
        private const int MAX_SWEEP_SHAPES_PER_NOTIFY = 16;
        // v1.1：投射物/激光这类“永不超时”的框，最多活 20 秒（防止 actor 复用导致常驻）
        private const int NEVER_LIFETIME_MS = 20000;
        // 瞬间伤害没有持续判定：20ms 点亮 + 120ms 衰减后立即消失。
        private const int SKILL_HIT_GROW_MS = 20;
        private const int SKILL_HIT_FADE_MS = 120;
        private const float FLAT_CYLINDER_HEIGHT_RATIO = 0.15f;
        // 游戏线程 1s 无 tick 或检测到游戏暂停时，自动把 Lua 速度目标回 1x；这是安全回退，不修改人物属性。
        private const int AUTO_SAFE_STALL_MS = 1000;
        // v1.1：身体 socket 锚点：0=socket 原值（默认），1=actor 中心，2=actor bounds 中心
        private static readonly int BODY_ANCHOR = 0;

        private class Binding
        {
            public UBorder Core;
            public UBorder Glow;
            public UBorder Glow2;
            public UBorder Glow3;
            public UBorder Glow4;
            public UCanvasPanelSlot CoreSlot;
            public UCanvasPanelSlot GlowSlot;
            public UCanvasPanelSlot Glow2Slot;
            public UCanvasPanelSlot Glow3Slot;
            public UCanvasPanelSlot Glow4Slot;
            public USkeletalMeshComponent Mesh;
            public FName Socket;
            public USceneComponent Comp;
            public AActor Actor;
            public bool UseSocket;
            public bool UseComp;
            public bool UseActor;
            public bool Absolute;
            public FVector OffA;
            public FVector OffB;
            // v1.23（公开 0.856）：随当前 Socket 世界旋转每帧重算的胶囊/盒线。
            // OffA/OffB 存的是 shape 局部偏量；旧球体线不走这里，仍按原平移方式。
            public SocketPose Pose;
            public FVector WorldA;
            public FVector WorldB;
            public string Key;
            public bool Warning;
            public float Thickness;
            public int GrowMs;
            public int FadeMs;
            public double BornMs;
            public double ExpireMs;
            public bool NeverExpire;
            public bool LongLogged;
            public bool LocalComp;
            public bool ScaleLocal;
            public int LastSeen;
            public bool Shown;
            public bool ColorSteady;
            // v1.12.2：GP 自触发时在角色中心画 0.2s 的临时黄框；不受 show_dmg 隐藏开关影响。
            public bool AlwaysShow;
        }

        // 同一 Socket 上的多条线共享一次 GetSocketTransform；每帧只查询一次。
        // 旋转顺序严格照游戏 BUS_SweepCheckHitComp.AttackWarnningCheck：
        //   Q = SocketWorldQ * Quat(X, shapeRot.X) * Quat(Y, shapeRot.Y) * Quat(Z, shapeRot.Z)
        // 注意 shape.Rotation 的三轴不是 FRotator 的 Pitch/Yaw/Roll 映射；旧代码用错了轴。
        private class SocketPose
        {
            public USkeletalMeshComponent Mesh;
            public FName Socket;
            public FVector ShapeRot;
            public bool WarningShape;
            public int Stamp = -1;
            public FVector Location;
            public FQuat Rotation;
            public FQuat ShapeRotation;

            public bool Refresh(int stamp)
            {
                if (Stamp == stamp) return true;
                try
                {
                    FTransform tf = Mesh.GetSocketTransform(Socket, ERelativeTransformSpace.RTS_World);
                    Location = tf.Translation;
                    Rotation = tf.Rotation;
                }
                catch { return false; }
                ShapeRotation = ComposeShapeRotation(Rotation, ShapeRot, WarningShape);
                Stamp = stamp;
                return true;
            }
        }

        // v1.9.2：直接轮询攻击者当前的 AttackWarningConfigMap，不再只等 Lua 文件事件。
        private class WarnAttacker
        {
            public AActor Actor;
            public object Comp;
            public long Addr;
            public string Name;
        }

        private class ProjectileRec
        {
            public string Key;
            public string Name;
            public BGUProjectileBaseActor Actor;
            public BUS_ProjectileConfigInfoComp Cfg;
            public USceneComponent CheckComp;
            public bool Built;
            public int BuildAttempts;
            public float LaserLength;
            public Binding LaserBind;
            public Binding LaserWarnBind;
            public int LastSeen;
            public int BornMs;
            // v1.8.3：攻击预警是否能触发闪身窗口（决定蓝/黄）
            public bool IsBullet;
            public bool IsMagicField;
            public bool HasDmgEffect;
            public bool DodgeWarning;
            public bool SweepWaitLogged;
            public bool WarningEnabled;
            public string CustomMesh;
            public bool CustomIsCylinder;
            public bool CustomIsSphere;
        }

        private static string _dir;
        private static string _events;
        private static string _log;
        private static string _control;
        private static readonly object Lock = new object();
        private static readonly List<Binding> Bindings = new List<Binding>();
        private static readonly Dictionary<string, ProjectileRec> Projectiles = new Dictionary<string, ProjectileRec>();
        private static volatile int _bindingCount;
        private static volatile bool _wantUpdates;
        private static long _eventsPos;
        private static string _pending = "";
        private static FileStream _pollStream;
        private static readonly byte[] _pollBuf = new byte[256 * 1024];
        private static int _lastPollErrLogMs;
        private static int _lastLogFlushMs;
        private static bool _diagEnabled;
        private static bool _perfEnabled;
        private static UWorld _lastWorld;
        private static bool _canvasLostLogged;
        // v0.85：UI 控件池的画布世代。HUD 重建后旧 Binding 的 UBorder 属于旧画布，
        // 必须整批丢弃（不归还新池），随后由常规 warning/event 路径在新画布上重建。
        private static long _widgetGeneration;
        private static DateTime _controlTime;
        private static volatile float _animScale = 1f;
        // v1.8.7：F9 可编辑的 Num1 / Ctrl+Num5 速度预设（Lua 写 control，C# 只读显示）
        private static float _slowPreset = 0.1f;
        private static float _fastPreset = 10f;
        private static volatile bool _worldLoading;
        private static bool _showWarn = true;
        private static bool _showDamage = true;
        private static volatile bool _pollFast;
        private static bool _showBpod = false;
        private static bool _modEnabled = false; // Lua control.tsv enabled=1：检测总开关状态（F9 判定框按钮用）
        private static int _bpodSkipLogged;
        private static string _lastCalib = "";
        private static double _animMs;
        private static int _lastRealMs;
        private static int _socketPoseStamp;
        private static int _socketPoseDiagCount;
        private static bool _socketPoseFailLogged;
        private static int _lastProjRefresh;
        private static int _lastScanMs;
        // v0.853：BANS_GSSpawnBullets 事件到达后立即扫描并短时连扫，不再被 400ms 定期扫描节流。
        private static int _lastForcedScanMs;
        private static int _scanBurstUntilMs;
        private static int _lastBossMontageLogMs;
        private static bool _skillDescLogged;
        private static bool _unitDebugLogged;
        private static bool _selectRangeDebugLogged;
        private static int _skillRingSeq;
        private static MethodInfo _skillEffectDescMethod;
        private static bool _skillEffectDescMethodSearched;
        private static bool _skillBaseTargetSearched;
        private static FieldInfo _effectBaseTargetFuncsField;
        private static MethodInfo _effectGetTargetMethod;
        private static readonly HashSet<string> _skillRangeUnsupported = new HashSet<string>();
        private static readonly HashSet<int> _skillDescMissing = new HashSet<int>();
        private static readonly Dictionary<string, int> _skillRingSeen = new Dictionary<string, int>();
        private static int _lastHpCheck;
        private static float _lastPlayerHp = -1f;
        private static string _lastPlayerName;
        private static string _damageLog;
        private static bool _hpFailLogged;
        private static bool _hpDiagLogged;
        private static bool _compClassReady;
        private static TSubclassOf<UActorComponent> _actorCompSubclass;
        private static readonly Queue<string> _logQueue = new Queue<string>();
        private static readonly Queue<string> _eventQueue = new Queue<string>();
        // ---- 游戏线程驱动（v1.3）----
        // FTicker 在 AOT runtime 下是空实现（AddTicker 里 IsAOT 直接 return），
        // 但 native 的 Reg_CoreTicker 仍然存在；先反射走 native，失败再退回低频 TryRunOnGameThread。
        private static UnrealEngine.Runtime.FTickerDelegate _tickDelegate;
        private static bool _tickerAdded;
        private static bool _nativeTickerRegistered;
        private static int _nativeTickerTicks;
        private static int _lastNativeTickMs;
        private static int _lastNativeTry;
        private static int _nativeTries;
        private static readonly Action _registerNativeAction = RegisterNativeOnGameThread;
        private static volatile int _lastTickMs;
        private static int _driverStartMs;
        private static object _nativeRegDelegate;
        private static Delegate _nativeHandler;
        private static FDelegateHandle _nativeHandle;
        private static bool _fallbackStarted;
        private static volatile bool _fallbackStop;
        private static int _fallbackBudget = 12000;
        private static int _fallbackCalls;
        private static readonly Action _fallbackAction = FallbackTick;
        private static int _logDropped;
        private static int _eventDropped;
        private static int _updateTicks;
        private static long _lastStatMs;
        private static int _lastPStateProj;
        private static int _lastPStateBody;
        private static int _shapesSkipped;
        // v1.8.8：非 1x 时的真实帧间隔统计。用 ntdll 的原始 QPC，不受 BMWSpeed 钩子影响。
        private static bool _perfUnavailable;
        private static long _perfFreq;
        private static long _perfLastCounter;
        private static long _perfWindowStart;
        private static int _perfFrames;
        private static double _perfMaxGapMs;
        private static int _perfOver25;
        private static int _perfOver40;
        private static float _perfSpeed = 1f;
        private static int _lastTickCostLogMs;
        private static int _tickCostFrames;
        private static double _tickCostSumMs;
        private static double _tickCostMaxMs;
        private static bool _speedHeld;
        private static int _speedResumeSince;
        // ---- v1.10.0：退出/暂停/长卡顿时自动回 1x（C# 先强制 QPC=1，再通知 Lua 把状态写回 1x）----
        private static volatile bool _autoSafeSpeedPending;
        private static int _lastSafeCmdMs;
        private static int _lastPauseProbeMs;
        private static bool _gamePauseWas;
        private static bool _pauseProbeFailLogged;
        // v1.10.1：后台读 b1.log，遇到切图/退出标记直接请求回 1x（不依赖暂停探测或 tick 停顿）
        private static string _gameLogPath;
        private static long _gameLogPos;
        private static int _gameLogLastPoll;
        private static bool _gameLogInit;
        private static string _gameLogPending = "";
        private static readonly byte[] _gameLogBuf = new byte[64 * 1024];
        private static bool _idleStallLogged;
        private static int _warnEvicted;
        private static int _warnDropped;
        private static int _peakBindingCount;
        private static int _widgetFailCount;
        private static int _socketFallbackCount;
        private static int _boneFallbackCount;
        private static int _warnLineFailCount;
        private static int _warnSkipShowCount;
        private static int _missingDiagCount;
        private static bool _boneIndexErrLogged;
        private static readonly HashSet<string> _missingDiagSeen = new HashSet<string>();
        private static readonly List<WarnAttacker> _warnAttackers = new List<WarnAttacker>();
        private static readonly HashSet<string> _directWarnActive = new HashSet<string>();
        private static readonly HashSet<string> _directWarnOwners = new HashSet<string>();
        private static readonly Dictionary<string, List<string>> _luaWarnKeysByOwner = new Dictionary<string, List<string>>();
        private static int _lastWarnCacheMs;
        private static int _directWarnAddedLogged;
        private static int _directWarnSkipLogged;
        private static int _directWarnAttachLogged;
        private static int _directWarnMissLogged;
        private static int _weaponMeshLogged;
        private static int _shapeSkipLogged;
        private static int _physBodySkipLogged;
        private static int _projectileReclassLogged;
        private static int _customShapeLogged;
        private static int _noDmgBulletLogged;
        private static int _markerSkipLogged;
        private static int _lysNoEffectSkipLogged;
        private static int _skillAreaLogged;
        private static int _skillAreaAnyLogged;
        private static bool _projectileVisibilityDirty;
        private static bool _widgetLimitLogged;
        // ---- v1.7.1 热键音效（Lua 写控制文件，C# 播放 WAV）----
        private static int _sfxLast = -1;
        private static bool _sfxSeen;
        private static string _sfxOnPath;
        private static string _sfxOffPath;
        private static bool _sfxMissingLogged;
        private static bool _sfxInit;
        // ---- v1.7.2 保持满棍势（Pevalue / PevalueMax）----
        private static bool _focusLock;
        private static bool _focusInitLogged;
        private static bool _focusFailLogged;
        private static ABGUCharacter _focusPlayer;
        private static int _lastFocusApply;
        private static int _lastFocusFind;
        private static int _lastFocusLog;
        // ---- v1.8.9：棍势预设（F9 保存目标，Num6 一次性应用）----
        private static float _focusPreset = float.NaN;
        private static int _focusApplySeq;
        private static bool _focusApplySeen;
        private static bool _focusApplyPending;
        // ---- v1.8.9：轻量精确闪身窗口监测（monitor.on 存在时启用）----
        private static bool _monitorEnabled;
        private static bool _pdInitLogged;
        private static bool _pdMissingLogged;
        private static bool _pdFailLogged;
        private static int _pdLastPoll;
        private static int _pdNextFind;
        private static object _pdCompObj;
        private static object _pdDataObj;
        private static long _pdOwnerAddr;
        private static bool _pdInWindow;
        private static int _pdWindowStartMs;
        private static int _pdWarnMax;
        private static string _lastWarnKey;
        private static int _lastWarnAtMs;
        // ---- v1.10.1（monitor.on）：GP/精防的成功字段监测 ----
        private static bool _pdExtraInit;
        private static int _pdLastAward = -1;
        private static int _pdLastIdx = -1;
        private static int _pdLastLevel = -1;
        private static int _pdLastDir = -1;
        private static int _pdLastStartSkill = -1;
        private static bool _pdLastCan;
        private static object _gpCompObj;
        private static object _gpArmorObj;
        private static int _gpNextFind;
        private static bool _gpMissingLogged;
        private static bool _gpInitLogged;
        private static bool _gpLastPreHR;
        private static bool _gpLastSuper;
        private static object _ossCompObj;
        private static int _ossNextFind;
        private static bool _ossMissingLogged;
        private static bool _ossInitLogged;
        private static bool _ossLastIn;
        private static bool _ossLastSuccess;
        private static object _stCompObj;
        private static int _stNextFind;
        private static bool _stMissingLogged;
        private static object _smCompObj;
        private static object _smDataObj;
        private static int _smNextFind;
        private static bool _smMissingLogged;
        private static int _smLastPoll;
        private static int _smLogBudget = 400;
        private static readonly Dictionary<int, string> _smSeen = new Dictionary<int, string>();
        // ---- v1.12.12：基础攻击编辑前的原始 AtkBase 快照；v1.12.15 起叠加编辑期间游戏自然增减后撤销 ----
        private static bool _baseAtkEditActive;
        private static float _baseAtkEditOriginal = float.NaN;
        private static float _baseAtkEditWritten = float.NaN;
        private static long _baseAtkEditOwnerAddr;
        private static bool _atkRestoreSeen;
        private static int _atkRestoreSeq;
        private static bool _atkRestorePending;
        // ---- v1.12.14：当前血量目标预设；F9应用保存，Num* 一键一次性设为该目标 ----
        private static float _hpPreset = 200f;
        private static bool _hpPresetApplySeen;
        private static int _hpPresetApplySeq;
        private static bool _hpPresetApplyPending;
        // ---- v1.7.2 无敌（伤害减免 100%）与菜单读值 ----
        private static bool _invincible;
        private static bool _invincibleRestore;
        private static bool _invincibleFailLogged;
        private static bool _invincibleImmuneOwned;
        private static bool _invincibleImmuneLogged;
        private static int _lastInvincibleApply;
        private static int _lastInvincibleLog;
        // ---- v1.10.0/v1.11.0：霸体（改用游戏原生 ImmueStiff(17)，Tenacity 写入无效）----
        private static bool _poiseEnabled;
        private static bool _poiseChecked;
        private static bool _poiseImmueOwned;
        private static bool _poiseImmueLogged;
        private static bool _poiseRestore;
        private static bool _poiseFailLogged;
        private static int _lastPoiseApply;
        private static int _lastPoiseLog;
        // ---- v1.12.0：↓ 法术无冷却 = 游戏原生 EBGUSimpleState.CancelSkillCD(33) ----
        private static bool _spellNoCdEnabled;
        private static bool _spellNoCdChecked;
        private static bool _spellNoCdOwned;
        private static bool _spellNoCdLogged;
        private static bool _spellNoCdRestore;
        private static bool _spellNoCdFailLogged;
        private static int _lastSpellNoCdApply;
        private static int _lastSpellNoCdLog;
        // v1.12.4：v1.12.0 的 CancelSkillCD(33) 只是 GSSkillCastChecker 的放行状态，
        // 实机（05:46）用户反馈法术仍进冷却。改为直接查询/清零技能CD表剩余时间：
        // BUC_SkillInstsData.SkillCanCastCooldownRemainingTime[SkillID] -> 0，并重置
        // BeginCalcSkillPreCDTime。组件是 BUS_SkillInstsCompSvr（后备 BUS_SkillInstsComp）。
        private static object _spellCdComp;
        private static object _spellCdData;
        private static int _spellCdNextFind;
        private static long _spellCdPlayerAddr;
        private static bool _spellCdMissingLogged;
        private static bool _spellCdFailLogged;
        private static int _spellCdLastLogMs;
        private static long _spellCdTotalZeroed;
        // ---- v1.12.0：箭头判定（↑=识破+退寸 左=翻滚闪身 右=定身瞬击）----
        private static bool _judgeUp;
        private static bool _judgeLeft;
        private static bool _judgeRight;
        private static string _judgeLastMontage = "";
        private static long _judgePlayerAddr;
        private static object _judgeArmorComp;
        private static object _judgeArmorData;
        private static int _judgeNextFind;
        private static bool _judgeCompMissingLogged;
        private static bool _judgePreHRSet;
        private static object _judgePdComp;
        private static object _judgePdData;
        private static int _judgePdNextFind;
        private static bool _judgePdMissingLogged;
        private static int _judgeLastPreHRLogMs;
        private static object _judgeRollEvent;
        private static object _judgeMapEvent;
        private static b1.EventDelDefine.Del_TriggerRollSkill _judgeRollPre;
        private static b1.EventDelDefine.Del_TriggerRollSkill _judgeRollPost;
        private static b1.EventDelDefine.Del_OnSkillMappingStart _judgeMapPre;
        private static b1.EventDelDefine.Del_OnSkillMappingStart _judgeMapPost;
        private static int _judgeHookLastCheck;
        private static bool _judgeHooksInstalled;
        private static bool _judgeHookFailLogged;
        private static int _judgeLastHookLogMs;
        private static bool _judgeRollHookSeen;
        private static bool _judgeMapHookSeen;
        // v1.12.1：识破/退寸不再加 287/288（v1.12.0 实机只出了个音效，没有红光/无伤/buff）。
        // 新方案：重棍起手后 0.1s（游戏时间），让游戏自己的伤害效果命中玩家一次，
        // 走原生“化解攻击”（识破/退寸）判定。仅用 0.2s 的逻辑窗口，无持续危险实体。
        private const float GP_SELF_HIT_DELAY_MS = 100f;
        private const float GP_SELF_HIT_WINDOW_MS = 200f;
        private static bool _gpHitPending;
        private static float _gpHitPendingElapsedMs;
        private static string _gpHitPendingKind = "";
        private static string _gpHitPendingMont = "";
        private static bool _gpHitWindowActive;
        private static float _gpHitWindowElapsedMs;
        private static int _gpHitLastRealMs;
        private static int _gpHitEffectId;
        private static bool _gpHitEffectSearched;
        private static ABGUCharacter _gpHitCaster;
        private static int _gpHitCasterNextScan;
        private static bool _gpHitFailLogged;
        private static int _gpHitCount;
        private static int _gpHitBoxId;
        private static float _gpHpHpBefore = -1f; // v1.12.3: HP before the self-hit, for damage/识破 diagnostics
        private static int _gpHpWatchUntil;
        private static float _gpHpLastSeen = -1f;
        private static readonly int[] GpHitEffectCandidates = new int[]
        {
            // 亢金龙（当前 Boss）普通招式的 SkillDamage EffectID（来自 bridge.log 的 FILTER effects= 记录）
            34015000, 34015001, 34015002, 34010803, 34011001, 34010401, 34010801, 34010402,
            // 其它 Boss 的常见普通攻击 SkillDamage，作为候选；运行时用 GetSkillDamageExpandDesc 的
            // CanTriggerFightBackCounter 过滤，只选游戏标记为“可触发化解攻击”的效果。
            20280704, 20280203, 20280702, 20280204, 20280205, 20281006, 20284001, 20280902,
            20280206, 20281802, 20281701, 20281601, 20280201, 20281801, 20281501, 20281702,
            20280202, 20280903, 20280905, 20281003, 20281005, 30255501, 30251201, 30250301,
            30250201, 30250402, 30251202, 30250101, 30250202, 30250203, 30250401, 30251101
        };
        private struct JudgeSave
        {
            public bool Active;
            public float Time;
            public bool Can;
            public float ForcedTime;
        }
        private static readonly Stack<JudgeSave> _judgeRollSaves = new Stack<JudgeSave>();
        private static readonly Stack<JudgeSave> _judgeMapSaves = new Stack<JudgeSave>();
        private static volatile float _globalSpeed = 1f;
        private static int _lastMenuRead;
        private static int _lastFallbackDilation;
        private static bool _fallbackDilationActive;
        // ---- v1.8.5：低延迟（首组框预创建 + 高分辨率轮询）----
        private static UWorld _prewarmWorld;
        private static int _prewarmWorldSince;
        private static int _prewarmStartedMs;
        private static bool _prewarmStartLogged;
        private static bool _prewarmDoneLogged;
        private static bool _prewarmWaitLogged;
        private static int _lastPrewarmProbe;
        private static bool _fastTimerActive;
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uPeriod);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);
        [DllImport("ntdll.dll")]
        private static extern int NtQueryPerformanceCounter(out long performanceCounter, out long performanceFrequency);
        private const uint SND_ASYNC = 0x0001;
        private const uint SND_NODEFAULT = 0x0002;
        private const uint SND_FILENAME = 0x00020000;

        // v1.7 激光剑配色：
        //   核心 = 近白（但不是纯白，避免亮背景上糊成一片）
        //   外圈 = 3 层高饱和蓝，alpha 由内到外递减，叠出“发光体”的体积感
        private static readonly FLinearColor BlueCoreSteady = new FLinearColor { R = 0.70f, G = 0.90f, B = 1.00f, A = 0.96f };
        private static readonly FLinearColor BlueCoreFlash = new FLinearColor { R = 0.97f, G = 0.99f, B = 1.00f, A = 1.00f };
        private static readonly FLinearColor BlueHalo = new FLinearColor { R = 0.05f, G = 0.45f, B = 1.00f, A = 1.00f };
        private static readonly FLinearColor BlueHaloFlash = new FLinearColor { R = 0.55f, G = 0.82f, B = 1.00f, A = 1.00f };
        private static readonly FLinearColor BlueHaloFar = new FLinearColor { R = 0.01f, G = 0.28f, B = 1.00f, A = 1.00f };
        private static readonly FLinearColor OrangeCoreSteady = new FLinearColor { R = 1.00f, G = 0.78f, B = 0.28f, A = 0.96f };
        private static readonly FLinearColor OrangeCoreFlash = new FLinearColor { R = 1.00f, G = 0.98f, B = 0.86f, A = 1.00f };
        private static readonly FLinearColor OrangeHalo = new FLinearColor { R = 1.00f, G = 0.48f, B = 0.06f, A = 1.00f };
        private static readonly FLinearColor OrangeHaloFlash = new FLinearColor { R = 1.00f, G = 0.82f, B = 0.45f, A = 1.00f };
        private static readonly FLinearColor OrangeHaloFar = new FLinearColor { R = 1.00f, G = 0.30f, B = 0.01f, A = 1.00f };

        private static void RotateLargeLog(string path, long limitBytes)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                FileInfo fi = new FileInfo(path);
                if (fi.Length < limitBytes) return;
                string prev = path + ".1";
                if (File.Exists(prev)) File.Delete(prev);
                File.Move(path, prev);
            }
            catch { }
        }

        public void Init()
        {
            try
            {
                _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "b1", "shape_bridge");
                Directory.CreateDirectory(_dir);
                _events = Path.Combine(_dir, "events.tsv");
                _log = Path.Combine(_dir, "bridge.log");
                _control = Path.Combine(_dir, "control.tsv");
                _gameLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "b1", "Saved", "Logs", "b1.log");
                try
                {
                    if (File.Exists(_gameLogPath))
                    {
                        _gameLogPos = new FileInfo(_gameLogPath).Length;
                        _gameLogInit = true;
                    }
                }
                catch { }
                _damageLog = Path.Combine(_dir, "damage.tsv");
                try { RotateLargeLog(_log, 16L * 1024 * 1024); } catch { }
                try { if (File.Exists(_events)) _eventsPos = new FileInfo(_events).Length; } catch { }
                try { _diagEnabled = File.Exists(Path.Combine(_dir, "diag.on")); } catch { }
                try { _perfEnabled = File.Exists(Path.Combine(_dir, "perf.on")); } catch { }
                Log("init v" + Version);
                Log("FLAGS diag=" + (_diagEnabled ? 1 : 0) + " perf=" + (_perfEnabled ? 1 : 0));
                try { LoadFocusPreset(); } catch { }
                try { LoadHpPreset(); } catch { }
                try
                {
                    _monitorEnabled = File.Exists(Path.Combine(_dir, "monitor.on"));
                    Log("MON " + (_monitorEnabled ? "ON (monitor.on)" : "OFF"));
                }
                catch { }
                try { InitSfx(); } catch { }
                try { NativeSpeed.Init(Log); } catch (Exception e) { Log("SPEEDHACK init fail " + e.GetType().Name + ": " + e.Message); }
                try { TrainerMenu.Start(Log); } catch (Exception e) { Log("MENU start fail " + e.GetType().Name + ": " + e.Message); }
                try { Log("IsAOT=" + UnrealEngine.SharedRuntimeState.IsAOT); } catch { }
                _driverStartMs = Environment.TickCount;

                Thread p = new Thread(PollLoop);
                p.IsBackground = true;
                p.Name = "BMWShapeBridgePoll";
                p.Start();

                // v1.3：先走 native ticker（绕过 FTicker 的 IsAOT 空实现）；失败再试 FTicker。
                // native 注册必须在游戏线程上做，所以用一次性 TryRunOnGameThread 投递。
                QueueNativeRegister();
                try { if (!UnrealEngine.SharedRuntimeState.IsAOT) TryAddTicker(); } catch { }
            }
            catch (Exception e)
            {
                try { Log("init fatal " + e.GetType().Name + ": " + e.Message); } catch { }
            }
        }

        public void DeInit()
        {
            _fallbackStop = true;
            try { SetFastPollTimer(false); } catch { }
            try
            {
                ABGUCharacter p = FindFocusPlayer();
                if (p != null)
                {
                    if (_invincibleImmuneOwned)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueDamage, true);
                        _invincibleImmuneOwned = false;
                    }
                    if (_poiseImmueOwned)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueStiff, true);
                        _poiseImmueOwned = false;
                    }
                    if (_spellNoCdOwned)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.CancelSkillCD, true);
                        _spellNoCdOwned = false;
                    }
                    if (_judgePreHRSet && _judgeArmorData != null &&
                        ReadBoolMember(_judgeArmorData, "PreHRCounterattacking", false))
                        SetMember(_judgeArmorData, "PreHRCounterattacking", false);
                }
            }
            catch { }
            try { RemoveJudgeHooks(); } catch { }
            try { _judgeRollSaves.Clear(); _judgeMapSaves.Clear(); } catch { }
            try { TryUnregisterNativeTicker(); } catch { }
            try { if (_tickerAdded && _tickDelegate != null) FTicker.RemoveTicker(_tickDelegate); } catch { }
            try { ClearBindings(); } catch { }
        }

        private static void InitSfx()
        {
            _sfxInit = true;
            string asmDir = null;
            try { asmDir = Path.GetDirectoryName(typeof(ShapeBridgeMod).Assembly.Location); } catch { }
            string dir = !string.IsNullOrEmpty(asmDir) ? asmDir : _dir;
            _sfxOnPath = Path.Combine(dir, "sfx_on.wav");
            _sfxOffPath = Path.Combine(dir, "sfx_off.wav");
            if (!File.Exists(_sfxOnPath) || !File.Exists(_sfxOffPath))
            {
                // 回退到数据目录（deploy 也会把 wav 复制一份过去）
                _sfxOnPath = Path.Combine(_dir, "sfx_on.wav");
                _sfxOffPath = Path.Combine(_dir, "sfx_off.wav");
            }
            Log("sfx on=" + _sfxOnPath + " exists=" + File.Exists(_sfxOnPath) +
                " off=" + _sfxOffPath + " exists=" + File.Exists(_sfxOffPath));
        }

        private static void PlaySfx(bool on)
        {
            if (!_sfxInit) { try { InitSfx(); } catch { } }
            string path = on ? _sfxOnPath : _sfxOffPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                if (!_sfxMissingLogged)
                {
                    _sfxMissingLogged = true;
                    Log("SFX missing: " + (path ?? "?"));
                }
                return;
            }
            bool ok = false;
            try { ok = PlaySound(path, IntPtr.Zero, SND_FILENAME | SND_ASYNC | SND_NODEFAULT); } catch { }
            Log("SFX " + (on ? "on" : "off") + " " + (ok ? "ok" : "fail") + " " + path);
        }

        private static void PollLoop()
        {
            while (true)
            {
                // 显示框开启时 1ms 轮询，Mod 关着/不显示时 8ms；事件读取句柄常驻，日志 50ms 批量刷。
                Thread.Sleep(_pollFast ? 1 : 8);
                int now = Environment.TickCount;
                try { PollEvents(); }
                catch (Exception e)
                {
                    ClosePollStream();
                    if (now - _lastPollErrLogMs > 5000)
                    {
                        _lastPollErrLogMs = now;
                        Log("poll " + e.GetType().Name + ": " + e.Message);
                    }
                }
                if (now - _lastLogFlushMs >= 50)
                {
                    _lastLogFlushMs = now;
                    try { FlushLog(); } catch { }
                }
                try { SpeedStallGuard(now); } catch { }
                try { IdleStallLog(now); } catch { }
                try { PollExitLog(now); } catch { }

                // 启动 3 秒后还没有任何 tick：启用降级驱动
                if (!_fallbackStarted)
                {
                    bool noTick = _lastTickMs == 0 || now - _lastTickMs > 5000;
                    if (noTick && now - _driverStartMs > 3000) StartFallbackDriver();
                }
                // native ticker 注册失败时每 3 秒重试（最多 10 次，避免 TryRunOnGameThread 堆桩）
                if (!_nativeTickerRegistered && _nativeTries < 10)
                {
                    if (now - _lastNativeTry > 3000)
                    {
                        _lastNativeTry = now;
                        QueueNativeRegister();
                    }
                }
            }
        }

        private static void ClosePollStream()
        {
            try { if (_pollStream != null) _pollStream.Dispose(); } catch { }
            _pollStream = null;
        }

        /// <summary>
        /// v1.9.11：变速超过 1x 时，如果游戏线程长时间不 tick（加载、编译着色器、严重卡顿），
        /// 后台线程先把 QPC 时钟降回 1x；连续 tick 稳定 2 秒后再恢复目标速度。
        /// 这样加载阶段不会被 10x 时钟拖着，也不会把一次卡顿放大成整段游戏时间跳跃。
        /// </summary>
        private static void SpeedStallGuard(int now)
        {
            if (_autoSafeSpeedPending) return;
            if (_lastTickMs == 0) return;
            float target = _globalSpeed;
            if (!_speedHeld)
            {
                if (target <= 1.0001f || !NativeSpeed.Ok) return;
                int idle = now - _lastTickMs;
                if (idle > 300)
                {
                    _speedHeld = true;
                    _speedResumeSince = 0;
                    NativeSpeed.SetSpeed(1f, Log);
                    Log("SPEED HOLD idle=" + idle + "ms target=" +
                        target.ToString("0.###", CultureInfo.InvariantCulture));
                }
                return;
            }

            if (target <= 1.0001f || !NativeSpeed.Ok)
            {
                _speedHeld = false;
                _speedResumeSince = 0;
                return;
            }
            // ReadControl 在游戏线程写入了新速度：让下一次判断重新接管。
            if (NativeSpeed.GetLastSpeed() > 1.0001f)
            {
                _speedHeld = false;
                _speedResumeSince = 0;
                return;
            }

            int idle2 = now - _lastTickMs;
            // 1s 级无 tick 通常意味着加载、切图或退出；不只临时降速，而是直接回 1x 并通知 Lua。
            if (idle2 >= AUTO_SAFE_STALL_MS && target > 1.0001f)
            {
                RequestAutoSafeSpeed("stall");
                return;
            }
            if (idle2 < 100)
            {
                if (_speedResumeSince == 0) _speedResumeSince = now;
                else if (now - _speedResumeSince >= 2000)
                {
                    _speedHeld = false;
                    _speedResumeSince = 0;
                    NativeSpeed.SetSpeed(target, Log);
                    Log("SPEED RELEASE target=" + target.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }
            else
            {
                _speedResumeSince = 0;
            }
        }

        /// <summary>
        /// v1.10.0：安全回 1x。先在后端强制 QPC=1，再通过 menu_cmd 通知 Lua 把 State.global 改回 1x，
        /// 不触碰人物属性。调用可能来自后台线程，所以这里只做线程安全的状态与文件操作。
        /// </summary>
        private static void RequestAutoSafeSpeed(string reason)
        {
            if (_autoSafeSpeedPending) return;
            if (_globalSpeed <= 1.0001f) return;
            float target = _globalSpeed;
            _autoSafeSpeedPending = true;
            _lastSafeCmdMs = Environment.TickCount;
            _globalSpeed = 1f;
            _speedResumeSince = 0;
            Log("SPEED SAFE request reason=" + reason + " target=" +
                target.ToString("0.###", CultureInfo.InvariantCulture));
            try { NativeSpeed.SetSpeed(1f, Log); } catch { }
            try { TrainerMenu.SendSafeSpeedReset(); }
            catch (Exception e) { Log("SPEED SAFE cmd fail " + e.GetType().Name + ": " + e.Message); }
        }

        /// <summary>
        /// v1.10.0：进入游戏暂停菜单（退出复战/连战、回主界面、退出游戏通常都先经过它）时回 1x。
        /// 只在速度目标 &gt;1x 时触发，1x 不产生任何额外行为。状态变化会写日志，便于实机验证。
        /// </summary>
        private static void UpdatePauseSpeedReset(int now)
        {
            if (_autoSafeSpeedPending && now - _lastSafeCmdMs > 1000)
            {
                // 极少数情况下 speed_safe 会被同期的 F9 命令覆盖，或文件写入丢失；每秒重发一次，
                // 直到 Lua 把 control 的 global 写回 1 并确认（ReadControl 里清 pending）。
                _lastSafeCmdMs = now;
                try { TrainerMenu.SendSafeSpeedReset(); }
                catch (Exception e) { Log("SPEED SAFE retry fail " + e.GetType().Name + ": " + e.Message); }
            }
            if (now - _lastPauseProbeMs < 250) return;
            _lastPauseProbeMs = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            bool paused = false;
            try { paused = UGameplayStatics.IsGamePaused(p); }
            catch (Exception e)
            {
                if (!_pauseProbeFailLogged)
                {
                    _pauseProbeFailLogged = true;
                    Log("GAME PAUSE probe fail " + e.GetType().Name + ": " + e.Message);
                }
                return;
            }
            if (paused != _gamePauseWas)
            {
                _gamePauseWas = paused;
                Log("GAME PAUSE " + (paused ? "ON" : "OFF"));
            }
            // 暂停界面里如果已经是 1x，不重复通知；Lua 的 ack 是 control.tsv 里的 global=1。
            if (paused && _globalSpeed > 1.0001f) RequestAutoSafeSpeed("pause");
        }

        /// <summary>
        /// v1.10.1：后台读游戏日志；切图（b.LevelStreamingIgnoreZAxis = "1"）和退出游戏
        /// （Closing by request）时立即触发安全回 1x，不等游戏线程停顿/暂停探测。
        /// 只读日志，不改游戏文件/人物属性；初始化时从当前末尾开始，避免重放旧会话。
        /// </summary>
        private static void PollExitLog(int now)
        {
            if (now - _gameLogLastPoll < 200) return;
            _gameLogLastPoll = now;
            string path = _gameLogPath;
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (!File.Exists(path)) return;
                long len = new FileInfo(path).Length;
                if (!_gameLogInit)
                {
                    _gameLogInit = true;
                    _gameLogPos = len;
                    _gameLogPending = "";
                    return;
                }
                if (len < _gameLogPos)
                {
                    _gameLogPos = 0;
                    _gameLogPending = "";
                }
                if (len == _gameLogPos) return;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(_gameLogPos, SeekOrigin.Begin);
                    for (int round = 0; round < 4; round++)
                    {
                        int n = fs.Read(_gameLogBuf, 0, _gameLogBuf.Length);
                        if (n <= 0) break;
                        _gameLogPos += n;
                        _gameLogPending += Encoding.UTF8.GetString(_gameLogBuf, 0, n);
                        int nl;
                        while ((nl = _gameLogPending.IndexOf('\n')) >= 0)
                        {
                            string line = _gameLogPending.Substring(0, nl).TrimEnd('\r');
                            _gameLogPending = _gameLogPending.Substring(nl + 1);
                            if (line.IndexOf("b.LevelStreamingIgnoreZAxis = \"1\"", StringComparison.Ordinal) >= 0)
                                RequestAutoSafeSpeed("game-log:level");
                            else if (line.IndexOf("Closing by request", StringComparison.Ordinal) >= 0)
                                RequestAutoSafeSpeed("game-log:closing");
                        }
                        if (_gameLogPending.Length > 4096)
                            _gameLogPending = _gameLogPending.Substring(_gameLogPending.Length - 4096);
                        if (n < _gameLogBuf.Length) break;
                    }
                }
            }
            catch { }
        }

        private static void IdleStallLog(int now)
        {
            if (_lastTickMs == 0) return;
            int idle = now - _lastTickMs;
            if (idle > 1000)
            {
                if (!_idleStallLogged)
                {
                    _idleStallLogged = true;
                    Log("STALL idle=" + idle + "ms speed=" +
                        _globalSpeed.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }
            else if (_idleStallLogged && idle < 100)
            {
                _idleStallLogged = false;
                Log("STALL END");
            }
        }

        private static void SetFastPollTimer(bool on)
        {
            if (on == _fastTimerActive) return;
            if (on)
            {
                uint ret = 1;
                try { ret = TimeBeginPeriod(1); } catch { }
                _fastTimerActive = ret == 0;
                Log("POLL timer 1ms " + (_fastTimerActive ? "on" : ("fail ret=" + ret)));
            }
            else
            {
                try { TimeEndPeriod(1); } catch { }
                _fastTimerActive = false;
                Log("POLL timer default");
            }
        }

        /// <summary>
        /// v1.8.5：蓝/黄框显示时，预先分批创建隐藏 UBorder（v1.12.8 为 6000 个 = 1500 条线 × 4 层），
        /// 把第一组 warning 在战斗线程临时创建 800+ 个控件的几十 ms 延迟移出战斗。
        /// </summary>
        private static void UpdatePrewarm()
        {
            if (!_showWarn && !_showDamage && !_showBpod) return;
            int now = Environment.TickCount;
            if (_prewarmDoneLogged && now - _lastPrewarmProbe < 1000) return;
            _lastPrewarmProbe = now;

            ABGUCharacter player = FindFocusPlayer();
            if (player == null)
            {
                _prewarmWorld = null;
                _prewarmStartLogged = false;
                _prewarmDoneLogged = false;
                _prewarmWaitLogged = false;
                return;
            }
            UWorld world = null;
            try { world = player.World; } catch { }
            if (world == null || !world.IsValidLowLevel())
            {
                _prewarmWorld = null;
                return;
            }
            if (_prewarmWorld == null || !HitboxWidgetFactory.SameWorld(_prewarmWorld, world))
            {
                _prewarmWorld = world;
                _prewarmWorldSince = now;
                _prewarmStartLogged = false;
                _prewarmDoneLogged = false;
                _prewarmWaitLogged = false;
                return;
            }
            if (now - _prewarmWorldSince < 1000) return;

            UCanvasPanel canvas = HitboxWidgetFactory.GetCanvas(world);
            CheckWidgetGeneration("prewarm");
            if (canvas == null)
            {
                if (!_prewarmWaitLogged)
                {
                    _prewarmWaitLogged = true;
                    Log("PREWARM wait canvas (page 2 not ready)");
                }
                return;
            }
            int created = HitboxWidgetFactory.CreatedCount;
            if (created >= HitboxWidgetFactory.PrewarmTarget)
            {
                if (!_prewarmDoneLogged)
                {
                    _prewarmDoneLogged = true;
                    if (_prewarmStartedMs == 0) _prewarmStartedMs = now;
                    Log("PREWARM done widgets=" + created + " ms=" + (now - _prewarmStartedMs));
                }
                return;
            }
            // 同一个 world 下 HUD 页面若被重建，CreateCount 会归零；必须恢复逐帧预建。
            if (_prewarmDoneLogged)
            {
                _prewarmDoneLogged = false;
                _prewarmStartLogged = false;
                _prewarmStartedMs = 0;
            }
            if (!_prewarmStartLogged)
            {
                _prewarmStartLogged = true;
                _prewarmStartedMs = now;
                Log("PREWARM start target=" + HitboxWidgetFactory.PrewarmTarget + " widgets=" + created);
            }
            HitboxWidgetFactory.Prewarm(canvas, 8);
        }

        private static void QueueNativeRegister()
        {
            _nativeTries++;
            try { Utils.TryRunOnGameThread(_registerNativeAction); }
            catch { TryRegisterNativeTicker(); }
        }

        private static void RegisterNativeOnGameThread()
        {
            if (_nativeTickerRegistered) return;
            TryRegisterNativeTicker();
        }

        /// <summary>v1.3：反射调用 native 的 Reg_CoreTicker，绕过 FTicker.AddTicker 的 IsAOT 短路。</summary>
        private static bool TryRegisterNativeTicker()
        {
            try
            {
                Assembly asm = typeof(FTicker).Assembly;
                Type nf = asm.GetType("UnrealEngine.Runtime.Native.Native_FTicker");
                if (nf == null) { Log("NativeTicker: type missing"); return false; }
                FieldInfo fld = nf.GetField("Reg_CoreTicker", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fld == null) { Log("NativeTicker: Reg_CoreTicker field missing"); return false; }
                object reg = fld.GetValue(null);
                if (reg == null) { Log("NativeTicker: Reg_CoreTicker NULL"); return false; }
                Type delType = nf.GetNestedType("Del_RegisterTicker", BindingFlags.Public | BindingFlags.NonPublic);
                if (delType == null) { Log("NativeTicker: Del_RegisterTicker missing"); return false; }
                MethodInfo m = typeof(ShapeBridgeMod).GetMethod("OnTickerNative", BindingFlags.NonPublic | BindingFlags.Static);
                if (m == null) { Log("NativeTicker: OnTickerNative missing"); return false; }
                Delegate handler = Delegate.CreateDelegate(delType, m);
                MethodInfo invoke = reg.GetType().GetMethod("Invoke");
                if (invoke == null) { Log("NativeTicker: Invoke missing"); return false; }

                object[] args = new object[] { IntPtr.Zero, handler, _nativeHandle, (csbool)true, 0f };
                invoke.Invoke(reg, args);
                _nativeHandle = (FDelegateHandle)args[2];
                _nativeHandler = handler;
                _nativeRegDelegate = reg;
                _nativeTickerRegistered = true;
                Log("NativeTicker registered valid=" + _nativeHandle.IsValid);
                return true;
            }
            catch (Exception e)
            {
                Log("NativeTicker failed " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private static void TryUnregisterNativeTicker()
        {
            if (!_nativeTickerRegistered || _nativeRegDelegate == null) return;
            try
            {
                MethodInfo invoke = _nativeRegDelegate.GetType().GetMethod("Invoke");
                object[] args = new object[] { IntPtr.Zero, _nativeHandler, _nativeHandle, (csbool)false, 0f };
                invoke.Invoke(_nativeRegDelegate, args);
                Log("NativeTicker unregistered");
            }
            catch (Exception e) { Log("NativeTicker unregister " + e.GetType().Name + ": " + e.Message); }
            _nativeTickerRegistered = false;
        }

        private static csbool OnTickerNative(float deltaTime)
        {
            _lastNativeTickMs = Environment.TickCount;
            System.Threading.Interlocked.Increment(ref _nativeTickerTicks);
            OnGameThreadTick(deltaTime);
            return true;
        }

        private static void StartFallbackDriver()
        {
            if (_fallbackStarted) return;
            _fallbackStarted = true;
            Thread t = new Thread(FallbackLoop);
            t.IsBackground = true;
            t.Name = "BMWShapeBridgeFallback";
            t.Start();
        }

        private static void FallbackLoop()
        {
            Log("FALLBACK driver start budget=" + _fallbackBudget);
            while (!_fallbackStop)
            {
                int nt = _lastNativeTickMs;
                if (nt != 0 && Environment.TickCount - nt < 1000)
                {
                    Log("FALLBACK stop: native ticker alive");
                    return;
                }
                if (_fallbackBudget <= 0)
                {
                    Log("FALLBACK budget exhausted; restart game");
                    return;
                }
                try { Utils.TryRunOnGameThread(_fallbackAction); } catch { }
                _fallbackBudget--;
                _fallbackCalls++;
                if (_fallbackCalls % 100 == 0) Log("FALLBACK calls=" + _fallbackCalls + " budget=" + _fallbackBudget);
                Thread.Sleep(100);
            }
        }

        private static void FallbackTick()
        {
            OnGameThreadTick(0.016f);
        }

        private static void TryAddTicker()
        {
            try
            {
                if (_tickDelegate == null)
                    _tickDelegate = new UnrealEngine.Runtime.FTickerDelegate(OnGameThreadTick);
                FTicker.AddTicker(_tickDelegate, 0f);
                _tickerAdded = true;
                Log("FTicker registered");
            }
            catch (Exception e)
            {
                Log("FTicker failed " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>把日志攒到后台线程写，避免游戏线程每条都开/关文件。</summary>
        private static void FlushLog()
        {
            string payload = null;
            lock (Lock)
            {
                if (_logQueue.Count == 0) return;
                int n = _logQueue.Count;
                if (n > 400) n = 400; // 一次最多写 400 行，避免长时间占着锁
                StringBuilder sb = new StringBuilder(n * 96);
                for (int i = 0; i < n; i++) sb.Append(_logQueue.Dequeue());
                payload = sb.ToString();
            }
            if (!string.IsNullOrEmpty(payload))
                File.AppendAllText(_log, payload, new UTF8Encoding(false));
        }

        private static void PollEvents()
        {
            if (_pollStream == null)
            {
                if (!File.Exists(_events)) return;
                _pollStream = new FileStream(_events, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            long len = _pollStream.Length;
            if (len < _eventsPos)
            {
                _eventsPos = 0;
                _pending = "";
            }
            if (len <= _eventsPos) return;

            _pollStream.Seek(_eventsPos, SeekOrigin.Begin);
            int toRead = (int)Math.Min(len - _eventsPos, (long)_pollBuf.Length);
            int read = _pollStream.Read(_pollBuf, 0, toRead);
            if (read <= 0) return;
            _eventsPos += read;
            string txt = Encoding.UTF8.GetString(_pollBuf, 0, read);
            string all = _pending + txt;
            int start = 0;
            // v1.1：一批事件只投递一次 game-thread 回调，避免每行一个 delegate。
            List<string> batch = null;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != '\n') continue;
                string line = all.Substring(start, i - start).TrimEnd('\r');
                start = i + 1;
                if (line.Length == 0) continue;
                if (batch == null) batch = new List<string>(8);
                batch.Add(line);
            }
            _pending = all.Substring(start);
            if (_pending.Length > 200000) _pending = "";
            if (batch != null)
            {
                // v1.2：只入队，由游戏线程的 FTicker 取走执行；后台线程不再调 TryRunOnGameThread。
                lock (Lock)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (_eventQueue.Count >= 4000) { System.Threading.Interlocked.Increment(ref _eventDropped); break; }
                        _eventQueue.Enqueue(batch[i]);
                    }
                }
            }
        }

        /// <summary>
        /// v1.2：游戏线程每帧回调（FTicker）。事件处理和 UMG 更新都在这里做，
        /// 后台 PollLoop 只负责读文件、入队、写日志。
        /// </summary>
        private static bool OnGameThreadTick(float deltaTime)
        {
            _lastTickMs = Environment.TickCount;
            long costStart = 0;
            if (_perfEnabled)
            {
                long costFreq;
                try { NtQueryPerformanceCounter(out costStart, out costFreq); } catch { costStart = 0; }
            }
            try
            {
                int n = 0;
                while (n < 200)
                {
                    string line = null;
                    lock (Lock)
                    {
                        if (_eventQueue.Count == 0) break;
                        line = _eventQueue.Dequeue();
                    }
                    if (line == null) break;
                    try { Handle(line); } catch { }
                    n++;
                }

                ReadControl();
                UpdatePauseSpeedReset(Environment.TickCount);
                if (_worldLoading) return true;
                SyncWidgetGeneration("tick");
                UpdateDirectWarnings(Environment.TickCount);
                TrackPerf();
                UpdatePrewarm();
                UpdateFocusLock();
                UpdateInvincibleLock();
                UpdatePoiseLock();
                UpdateSpellNoCdLock();
                if (_judgeUp || _judgeLeft || _judgeRight || _gpHitPending || _gpHitWindowActive || _gpHpWatchUntil != 0)
                    UpdateJudgeMods();
                ApplyMenuCommand();
                ApplyFocusPresetIfPending();
                UpdateMenuReadout();
                if (!NativeSpeed.Ok)
                {
                    // 仅当 native 安装失败且确实处于变速时才回退到 SetGlobalTimeDilation；
                    // 1x 默认不碰 dilation，避免覆盖游戏自己的慢动作。
                    if (Math.Abs(_globalSpeed - 1f) > 0.0001f)
                    {
                        if (ApplyFallbackDilation()) _fallbackDilationActive = true;
                    }
                    else if (_fallbackDilationActive)
                    {
                        // v0.84：只有确认已经写回 1x 才清标志；找不到玩家/写入失败时下帧继续重试。
                        if (ApplyFallbackDilation()) _fallbackDilationActive = false;
                    }
                }
                // v0.853：spawn 事件后的短时强制扫描，即使当前没有任何 binding 也要跑；
                // 否则短命投射物会在下一次 400ms 扫描前就死亡/命中（慢速时才拖得到）。
                int nowScan = Environment.TickCount;
                if (_scanBurstUntilMs != 0)
                {
                    if (unchecked(nowScan - _scanBurstUntilMs) > 0) _scanBurstUntilMs = 0;
                    else ScanProjectiles(true);
                }
                if (_wantUpdates) UpdateAll();
                UpdatePreciseMonitor();
                int dropped = System.Threading.Interlocked.Exchange(ref _eventDropped, 0);
                if (dropped > 0) Log("EVENT DROP " + dropped);
            }
            catch (Exception e)
            {
                Log("tick " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                if (_perfEnabled && costStart != 0) RecordTickCost(costStart);
            }
            return true;
        }

        /// <summary>
        /// v1.9.11：perf.on 时统计整个游戏线程回调（事件、直接 warning、绑定更新、UMG、菜单）的耗时。
        /// 这不是 render thread 时间，也不是 GPU 时间；它是 Mod 自己给游戏线程增加的重叠成本。
        /// </summary>
        private static void RecordTickCost(long start)
        {
            try
            {
                long counter, freq;
                if (NtQueryPerformanceCounter(out counter, out freq) != 0 || freq <= 0) return;
                double ms = (double)(counter - start) * 1000.0 / (double)freq;
                _tickCostFrames++;
                _tickCostSumMs += ms;
                if (ms > _tickCostMaxMs) _tickCostMaxMs = ms;
                int now = Environment.TickCount;
                if (_lastTickCostLogMs == 0)
                {
                    _lastTickCostLogMs = now;
                    return;
                }
                if (now - _lastTickCostLogMs < 5000) return;
                if (_tickCostFrames > 0)
                {
                    Log("COST frames=" + _tickCostFrames +
                        " avgMs=" + (_tickCostSumMs / _tickCostFrames).ToString("0.###", CultureInfo.InvariantCulture) +
                        " maxMs=" + _tickCostMaxMs.ToString("0.###", CultureInfo.InvariantCulture));
                }
                _tickCostFrames = 0;
                _tickCostSumMs = 0.0;
                _tickCostMaxMs = 0.0;
                _lastTickCostLogMs = now;
            }
            catch { }
        }

        /// <summary>
        /// v1.8.8：记录真实帧间隔；非 1x 时总是记录，1x 时在 monitor.on 或 perf.on 时记录，
        /// 用于同时判断降速/加速以及正常 1x 时的帧率/卡顿。
        /// 不走被钩住的 QueryPerformanceCounter，直接调用 ntdll 原始接口。
        /// </summary>
        private static void TrackPerf()
        {
            if (_perfUnavailable) return;
            try
            {
                bool slow = Math.Abs(_globalSpeed - 1f) > 0.0001f;
                if (!slow && !_monitorEnabled && !_perfEnabled)
                {
                    _perfSpeed = 1f;
                    _perfLastCounter = 0;
                    _perfWindowStart = 0;
                    _perfFrames = 0;
                    _perfMaxGapMs = 0;
                    _perfOver25 = 0;
                    _perfOver40 = 0;
                    return;
                }
                long counter, freq;
                if (NtQueryPerformanceCounter(out counter, out freq) != 0) return;
                if (freq > 0) _perfFreq = freq;
                if (_perfFreq <= 0) return;
                if (Math.Abs(_perfSpeed - _globalSpeed) > 0.0001f)
                {
                    _perfSpeed = _globalSpeed;
                    _perfLastCounter = counter;
                    _perfWindowStart = counter;
                    _perfFrames = 0;
                    _perfMaxGapMs = 0;
                    _perfOver25 = 0;
                    _perfOver40 = 0;
                    return;
                }
                if (_perfLastCounter != 0)
                {
                    double gap = (double)(counter - _perfLastCounter) * 1000.0 / (double)_perfFreq;
                    if (gap > 0.0)
                    {
                        _perfFrames++;
                        if (gap > _perfMaxGapMs) _perfMaxGapMs = gap;
                        if (gap > 25.0) _perfOver25++;
                        if (gap > 40.0) _perfOver40++;
                    }
                }
                _perfLastCounter = counter;
                if (_perfWindowStart == 0)
                {
                    _perfWindowStart = counter;
                    return;
                }
                double elapsed = (double)(counter - _perfWindowStart) * 1000.0 / (double)_perfFreq;
                if (elapsed >= 1000.0)
                {
                    double fps = _perfFrames > 0 ? (double)_perfFrames * 1000.0 / elapsed : 0.0;
                    Log("PERF speed=" + _globalSpeed.ToString("0.###", CultureInfo.InvariantCulture) +
                        " frames=" + _perfFrames +
                        " fps=" + fps.ToString("0.0", CultureInfo.InvariantCulture) +
                        " maxGapMs=" + _perfMaxGapMs.ToString("0.0", CultureInfo.InvariantCulture) +
                        " over25=" + _perfOver25 + " over40=" + _perfOver40);
                    _perfWindowStart = counter;
                    _perfFrames = 0;
                    _perfMaxGapMs = 0;
                    _perfOver25 = 0;
                    _perfOver40 = 0;
                }
            }
            catch (Exception e)
            {
                _perfUnavailable = true;
                Log("PERF unavailable " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void LoadFocusPreset()
        {
            try
            {
                string path = Path.Combine(_dir, "focus_preset.txt");
                if (!File.Exists(path)) return;
                string s = File.ReadAllText(path).Trim();
                float v;
                if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) &&
                    !float.IsNaN(v) && !float.IsInfinity(v))
                {
                    _focusPreset = v;
                    Log("FOCUS preset loaded=" + v.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }
            catch { }
        }

        private static void SaveFocusPreset()
        {
            try
            {
                string path = Path.Combine(_dir, "focus_preset.txt");
                File.WriteAllText(path, _focusPreset.ToString("0.######", CultureInfo.InvariantCulture),
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Log("FOCUS preset save fail " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void LoadHpPreset()
        {
            try
            {
                string path = Path.Combine(_dir, "hp_preset.txt");
                if (!File.Exists(path)) return;
                float v;
                if (float.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) &&
                    !float.IsNaN(v) && !float.IsInfinity(v) && v >= 1f)
                {
                    _hpPreset = v;
                    Log("HP preset loaded=" + v.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }
            catch { }
        }

        private static void SaveHpPreset()
        {
            try
            {
                string path = Path.Combine(_dir, "hp_preset.txt");
                File.WriteAllText(path, _hpPreset.ToString("0.######", CultureInfo.InvariantCulture), new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Log("HP preset save fail " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>v1.8.9：F9 保存目标，Num6 只做一次当前棍势写入；不锁。</summary>
        private static void ApplyFocusPresetIfPending()
        {
            if (!_focusApplyPending) return;
            _focusApplyPending = false;
            if (_focusLock)
            {
                Log("FOCUS preset ignored (满棍势开启)");
                return;
            }
            if (float.IsNaN(_focusPreset))
            {
                Log("FOCUS preset not set; 先在 F9 的“棍势”里应用一次");
                return;
            }
            ABGUCharacter p = FindFocusPlayer();
            if (p == null)
            {
                Log("FOCUS preset no player");
                return;
            }
            try
            {
                float max = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.PevalueMax);
                float value = _focusPreset;
                if (value < 0f) value = 0f;
                if (max > 0f && value > max) value = max;
                BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.Pevalue, value);
                Log("FOCUS preset apply value=" + value.ToString("F1", CultureInfo.InvariantCulture) +
                    " max=" + max.ToString("F1", CultureInfo.InvariantCulture));
            }
            catch (Exception e)
            {
                Log("FOCUS preset apply fail " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static float ReadFloatMember(object obj, string name, float def)
        {
            object v = GetMember(obj, name);
            if (v == null) return def;
            try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        private static int ReadIntMember(object obj, string name, int def)
        {
            object v = GetMember(obj, name);
            if (v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return def; }
        }

        private static int CountWarningBindings(out string keys)
        {
            int n = 0;
            List<string> uniq = new List<string>();
            try
            {
                for (int i = 0; i < Bindings.Count; i++)
                {
                    Binding b = Bindings[i];
                    if (b == null || !b.Warning) continue;
                    n++;
                    if (uniq.Count >= 3) continue;
                    string sn = ShortName(b.Key ?? "?");
                    bool has = false;
                    for (int j = 0; j < uniq.Count; j++) if (uniq[j] == sn) { has = true; break; }
                    if (!has) uniq.Add(sn);
                }
            }
            catch { }
            keys = string.Join(";", uniq.ToArray());
            return n;
        }

        /// <summary>
        /// v1.8.9：轻量精确闪身窗口监测（monitor.on 存在时启用）。
        /// 记录每次窗口 enter/end、当时有效的蓝色 warning binding 数量和最近的 BANS warning。
        /// 用于区分“窗口开了没有蓝框”和“窗口根本没开”；不是之前的全量事件监测。
        /// </summary>
        private static void UpdatePreciseMonitor()
        {
            if (!_monitorEnabled) return;
            int now = Environment.TickCount;
            if (now - _pdLastPoll < 15) return;
            _pdLastPoll = now;
            try
            {
                ABGUCharacter p = FindFocusPlayer();
                if (p == null)
                {
                    _pdInWindow = false;
                    return;
                }

                long addr = 0;
                try { addr = p.GetAddress().ToInt64(); } catch { }
                if (addr != 0 && addr != _pdOwnerAddr)
                {
                    _pdOwnerAddr = addr;
                    _pdCompObj = null;
                    _pdDataObj = null;
                    _pdInitLogged = false;
                    _pdMissingLogged = false;
                    _pdFailLogged = false;
                    _pdNextFind = 0;
                    _pdInWindow = false;
                    _pdExtraInit = false;
                    _pdLastAward = -1;
                    _pdLastIdx = -1;
                    _pdLastLevel = -1;
                    _pdLastDir = -1;
                    _pdLastStartSkill = -1;
                    _pdLastCan = false;
                    _gpCompObj = null;
                    _gpArmorObj = null;
                    _gpNextFind = 0;
                    _gpMissingLogged = false;
                    _gpInitLogged = false;
                    _gpLastPreHR = false;
                    _gpLastSuper = false;
                    _ossCompObj = null;
                    _ossNextFind = 0;
                    _ossMissingLogged = false;
                    _ossInitLogged = false;
                    _ossLastIn = false;
                    _ossLastSuccess = false;
                    _stCompObj = null;
                    _stNextFind = 0;
                    _stMissingLogged = false;
                    _smCompObj = null;
                    _smDataObj = null;
                    _smNextFind = 0;
                    _smMissingLogged = false;
                    _smLastPoll = 0;
                    _smLogBudget = 400;
                    _smSeen.Clear();
                }

                if (_pdCompObj == null)
                {
                    if (now < _pdNextFind) return;
                    _pdCompObj = FindActorCsComponent(p, "BUS_PreciseDodgeComp");
                    if (_pdCompObj == null) _pdCompObj = FindActorCsComponent(p, "BUS_PreciseDodgeCompImpl");
                    if (_pdCompObj == null)
                    {
                        _pdNextFind = now + 1000;
                        if (!_pdMissingLogged)
                        {
                            _pdMissingLogged = true;
                            Log("MON PDCOMP missing");
                        }
                        return;
                    }
                    Log("MON PDCOMP found");
                    _pdDataObj = GetMember(_pdCompObj, "PreciseDodgeData");
                    _pdInitLogged = false;
                }
                if (_pdDataObj == null)
                {
                    _pdDataObj = GetMember(_pdCompObj, "PreciseDodgeData");
                    if (_pdDataObj == null) return;
                }

                float t = ReadFloatMember(_pdDataObj, "CurrentPreciseDodgeTimeSeconds", float.NaN);
                if (float.IsNaN(t)) return;
                float tol = ReadFloatMember(_pdDataObj, "PreciseDodgeTolerantTimeSeconds", float.NaN);
                bool can = ReadBoolMember(_pdDataObj, "CanPreciseDodge", false);
                int award = ReadIntMember(_pdDataObj, "CurrentAwardCount", -1);
                int idx = ReadIntMember(_pdDataObj, "CurStateIndex", -1);
                int level = ReadIntMember(_pdDataObj, "CurrentAwardsLevel", -1);
                int dir = ReadIntMember(_pdDataObj, "PreciseDodgeDirection", -1);
                int startSkill = ReadIntMember(_pdDataObj, "PreciseDodgeStartSkillId", -1);

                if (!_pdInitLogged)
                {
                    _pdInitLogged = true;
                    _pdLastAward = award;
                    _pdLastIdx = idx;
                    _pdLastLevel = level;
                    _pdLastDir = dir;
                    _pdLastStartSkill = startSkill;
                    _pdLastCan = can;
                    _pdExtraInit = true;
                    Log("MON PD INIT t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                        " tol=" + tol.ToString("0.000", CultureInfo.InvariantCulture) +
                        " can=" + (can ? 1 : 0) + " award=" + award + " idx=" + idx);
                    Log("MON PD EXTRA level=" + level + " dir=" + dir + " start=" + startSkill +
                        " can=" + (can ? 1 : 0));
                    Log("MON PD combo=" + JoinInts(GetMember(_pdDataObj, "PreciseDodgeCombo")));
                }
                else if (_pdExtraInit &&
                         (award != _pdLastAward || idx != _pdLastIdx || level != _pdLastLevel ||
                          dir != _pdLastDir || startSkill != _pdLastStartSkill || can != _pdLastCan))
                {
                    Log("MON PD state award=" + award + " idx=" + idx + " level=" + level +
                        " dir=" + dir + " start=" + startSkill + " can=" + (can ? 1 : 0) +
                        " t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                        " mont=" + MontageName(p) + " stance=" + StanceName(p));
                    _pdLastAward = award;
                    _pdLastIdx = idx;
                    _pdLastLevel = level;
                    _pdLastDir = dir;
                    _pdLastStartSkill = startSkill;
                    _pdLastCan = can;
                }

                bool inWin = t > 0.0001f;
                if (inWin && !_pdInWindow)
                {
                    _pdInWindow = true;
                    _pdWindowStartMs = now;
                    string keys;
                    int wc = CountWarningBindings(out keys);
                    _pdWarnMax = wc;
                    string lastWarn = string.IsNullOrEmpty(_lastWarnKey) ? "none" : ShortName(_lastWarnKey);
                    int warnAge = _lastWarnAtMs == 0 ? -1 : (now - _lastWarnAtMs);
                    Log("MON PD enter t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                        " tol=" + tol.ToString("0.000", CultureInfo.InvariantCulture) +
                        " can=" + (can ? 1 : 0) + " award=" + award + " idx=" + idx +
                        " warn=" + wc + " showWarn=" + (_showWarn ? 1 : 0) +
                        " keys=" + keys + " lastWarn=" + lastWarn + " ageMs=" + warnAge +
                        " stance=" + StanceName(p));
                }
                else if (!inWin && _pdInWindow)
                {
                    _pdInWindow = false;
                    string lastWarn2 = string.IsNullOrEmpty(_lastWarnKey) ? "none" : ShortName(_lastWarnKey);
                    int warnAge2 = _lastWarnAtMs == 0 ? -1 : (now - _lastWarnAtMs);
                    Log("MON PD end durMs=" + (now - _pdWindowStartMs) + " warnMax=" + _pdWarnMax +
                        " lastWarn=" + lastWarn2 + " ageMs=" + warnAge2 +
                        " stance=" + StanceName(p));
                }
                else if (inWin)
                {
                    string keys;
                    int wc = CountWarningBindings(out keys);
                    if (_pdWarnMax == 0 && wc > 0)
                        Log("MON PD warnAppear warn=" + wc + " keys=" + keys);
                    if (wc > _pdWarnMax) _pdWarnMax = wc;
                }
                UpdateGpMonitor(p, now);
                UpdateOssGpMonitor(p, now);
                UpdateSkillMapMonitor(p, now);
            }
            catch (Exception e)
            {
                if (!_pdFailLogged)
                {
                    _pdFailLogged = true;
                    Log("MON PD fail " + e.GetType().Name + ": " + e.Message);
                }
                _pdCompObj = null;
                _pdDataObj = null;
                _pdNextFind = Environment.TickCount + 1000;
            }
        }

        private static string MontageName(ABGUCharacter p)
        {
            try
            {
                if (p == null) return "?";
                UAnimMontage m = p.GetCurrentMontage();
                if (m != null) return ShortName(m.GetFullName(null));
            }
            catch { }
            return "?";
        }

        private static string JoinInts(object obj)
        {
            IEnumerable list = obj as IEnumerable;
            if (list == null) return "?";
            StringBuilder sb = new StringBuilder();
            int n = 0;
            try
            {
                foreach (object o in list)
                {
                    if (o == null) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture));
                    if (++n >= 24)
                    {
                        sb.Append(",...");
                        break;
                    }
                }
            }
            catch { return "?"; }
            return sb.Length == 0 ? "[]" : sb.ToString();
        }

        /// <summary>
        /// v1.10.2（仅 monitor.on）：读取当前架势（StanceType_Combo：Heavy/PROP/POKE）。
        /// 用来验证“劈棍=识破、戳棍=退寸”的分离方案；只读。
        /// </summary>
        private static string StanceName(ABGUCharacter p)
        {
            try
            {
                if (_stCompObj == null)
                {
                    int now = Environment.TickCount;
                    if (now < _stNextFind) return "?";
                    _stCompObj = FindActorCsComponent(p, "BUS_PlayerInputActionComp");
                    if (_stCompObj == null)
                    {
                        _stNextFind = now + 1000;
                        if (!_stMissingLogged)
                        {
                            _stMissingLogged = true;
                            Log("MON STANCECOMP missing");
                        }
                        return "?";
                    }
                    Log("MON STANCECOMP found type=" + _stCompObj.GetType().Name);
                }
                object prd = GetMember(_stCompObj, "PlayerRoleData");
                object role = GetMember(prd, "RoleData");
                object cs = GetMember(role, "RoleCs");
                object actor = GetMember(cs, "Actor");
                object wear = GetMember(actor, "Wear");
                object stance = GetMember(wear, "Stance");
                if (stance == null) return "?";
                return Convert.ToInt32(stance, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            }
            catch { return "?"; }
        }

        /// <summary>
        /// v1.10.1（仅 monitor.on）：监测 BUC_ArmorData.PreHRCounterattacking 的开关，
        /// 用来确认识破/退寸的 GP 窗口什么时候真正为 true，以及是否带 SuperArmor。
        /// 不读写游戏逻辑，只记录。测试变量名时和 PD/OSS 日志按时间对照。
        /// </summary>
        private static void UpdateGpMonitor(ABGUCharacter p, int now)
        {
            if (_gpArmorObj == null)
            {
                if (_gpCompObj == null)
                {
                    if (now < _gpNextFind) return;
                    _gpCompObj = FindActorCsComponent(p, "BUS_ArmorCompImpl");
                    if (_gpCompObj == null)
                    {
                        _gpNextFind = now + 1000;
                        if (!_gpMissingLogged)
                        {
                            _gpMissingLogged = true;
                            Log("MON GPCOMP missing");
                        }
                        return;
                    }
                    Log("MON GPCOMP found type=" + _gpCompObj.GetType().Name);
                    _gpInitLogged = false;
                }
                _gpArmorObj = GetMember(_gpCompObj, "ArmorData");
                if (_gpArmorObj == null) return;
            }
            bool pre = ReadBoolMember(_gpArmorObj, "PreHRCounterattacking", false);
            bool sup = ReadBoolMember(_gpArmorObj, "PreHRCounterattackingUsingSuperArmor", false);
            if (!_gpInitLogged)
            {
                _gpInitLogged = true;
                _gpLastPreHR = pre;
                _gpLastSuper = sup;
                Log("MON GP INIT preHR=" + (pre ? 1 : 0) + " super=" + (sup ? 1 : 0) +
                    " mont=" + MontageName(p) + " stance=" + StanceName(p));
                return;
            }
            if (pre != _gpLastPreHR || sup != _gpLastSuper)
            {
                Log("MON GP window " + (pre ? "ON" : "OFF") +
                    " preHR=" + (pre ? 1 : 0) + " super=" + (sup ? 1 : 0) +
                    " mont=" + MontageName(p) + " stance=" + StanceName(p));
                _gpLastPreHR = pre;
                _gpLastSuper = sup;
            }
        }

        /// <summary>
        /// v1.10.1（仅 monitor.on）：读取 BUS_OSSTriggerComp._GPEvent 的 bInGPSkill/bSuccess。
        /// 游戏只在映射技能 10705 时进入 GP，并在 BuffID_GPSuccess(288) 加入时把 bSuccess 置 1。
        /// 结构体字段每次都要重新从组件取（装箱副本不会原地更新）。
        /// </summary>
        private static void UpdateOssGpMonitor(ABGUCharacter p, int now)
        {
            if (_ossCompObj == null)
            {
                if (now < _ossNextFind) return;
                _ossCompObj = FindActorCsComponent(p, "BUS_OSSTriggerComp");
                if (_ossCompObj == null)
                {
                    _ossNextFind = now + 1000;
                    if (!_ossMissingLogged)
                    {
                        _ossMissingLogged = true;
                        Log("MON OSSCOMP missing");
                    }
                    return;
                }
                Log("MON OSSCOMP found type=" + _ossCompObj.GetType().Name);
                _ossInitLogged = false;
            }
            object ev = GetMember(_ossCompObj, "_GPEvent");
            if (ev == null) return;
            bool inGp = ReadBoolMember(ev, "bInGPSkill", false);
            bool success = ReadBoolMember(ev, "bSuccess", false);
            if (!_ossInitLogged)
            {
                _ossInitLogged = true;
                _ossLastIn = inGp;
                _ossLastSuccess = success;
                Log("MON GP OSS INIT in=" + (inGp ? 1 : 0) + " success=" + (success ? 1 : 0) +
                    " mont=" + MontageName(p) + " stance=" + StanceName(p));
                return;
            }
            if (inGp != _ossLastIn || success != _ossLastSuccess)
            {
                Log("MON GP OSS in=" + (inGp ? 1 : 0) + " success=" + (success ? 1 : 0) +
                    " mont=" + MontageName(p) + " stance=" + StanceName(p));
                _ossLastIn = inGp;
                _ossLastSuccess = success;
            }
        }

        /// <summary>
        /// v1.10.2（仅 monitor.on）：读取 BUS_SkillMappingComp.SkillMappingData.SkillMappingInstsList。
        /// 只记录映射结果（OriginSkillID -> 结果技能ID/蒙太奇）发生变化的条目，用来确认
        /// 翻滚/定身走的是哪个技能映射、以及定身→瞬击对应哪些 ID。最多写 400 条。
        /// </summary>
        private static void UpdateSkillMapMonitor(ABGUCharacter p, int now)
        {
            if (now - _smLastPoll < 100) return;
            _smLastPoll = now;
            try
            {
                if (_smCompObj == null)
                {
                    if (now < _smNextFind) return;
                    _smCompObj = FindActorCsComponent(p, "BUS_SkillMappingComp");
                    if (_smCompObj == null)
                    {
                        _smNextFind = now + 1000;
                        if (!_smMissingLogged)
                        {
                            _smMissingLogged = true;
                            Log("MON SMCOMP missing");
                        }
                        return;
                    }
                    Log("MON SMCOMP found type=" + _smCompObj.GetType().Name);
                }
                if (_smDataObj == null)
                {
                    _smDataObj = GetMember(_smCompObj, "SkillMappingData");
                    if (_smDataObj == null) return;
                }
                object listObj = GetMember(_smDataObj, "SkillMappingInstsList");
                IEnumerable list = listObj as IEnumerable;
                if (list == null) return;
                foreach (object item in list)
                {
                    if (item == null) continue;
                    int main = ReadIntMember(item, "_mainSkillID", -1);
                    int result = ReadIntMember(item, "_curResultSkillID", -1);
                    if (main < 0 || result < 0) continue;
                    string mont = GetMember(item, "_curResultMontage") as string ?? "";
                    string section = GetMember(item, "_curResultSectionName") as string ?? "";
                    string sig = result + "|" + mont + "|" + section;
                    string old = null;
                    bool had = _smSeen.TryGetValue(main, out old);
                    if (had && old == sig) continue;
                    _smSeen[main] = sig;
                    if (_smLogBudget <= 0) continue;
                    _smLogBudget--;
                    Log("MON SKILLMAP main=" + main + " result=" + result +
                        " mont=" + ShortName(mont) + " section=" + section +
                        (had ? " changed=1" : "") + " stance=" + StanceName(p));
                }
            }
            catch (Exception e)
            {
                _smCompObj = null;
                _smDataObj = null;
                _smNextFind = now + 1000;
                if (!_smMissingLogged)
                {
                    _smMissingLogged = true;
                    Log("MON SM fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static void ReadControl()
        {
            try
            {
                if (!File.Exists(_control)) { _animScale = 1f; _pollFast = false; SetFastPollTimer(false); return; }
                DateTime wt = File.GetLastWriteTimeUtc(_control);
                if (wt == _controlTime) return;
                _controlTime = wt;
                string txt = File.ReadAllText(_control);
                if (txt == null || txt.Length == 0) return;
                string[] lines = txt.Split('\n');
                int sfxSeq = -1;
                int focusApplySeq = -1;
                int atkRestoreSeq = -1;
                int hpPresetSeq = -1;
                string sfxKind = null;
                bool focusLock = _focusLock;
                bool invincible = _invincible;
                bool poise = _poiseEnabled;
                bool spellNoCd = _spellNoCdEnabled;
                bool judgeUp = _judgeUp;
                bool judgeLeft = _judgeLeft;
                bool judgeRight = _judgeRight;
                bool modEnabled = _modEnabled;
                float parsedGlobal = -1f;
                for (int i = 0; i < lines.Length; i++)
                {
                    string s = lines[i].Trim();
                    if (s.StartsWith("anim=", StringComparison.Ordinal))
                    {
                        float v;
                        if (!float.TryParse(s.Substring(5), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) continue;
                        if (float.IsNaN(v) || v < 0f) v = 0f;
                        if (v > 20f) v = 20f;
                        _animScale = v;
                    }
                    else if (s.StartsWith("enabled=", StringComparison.Ordinal))
                    {
                        modEnabled = s.EndsWith("1", StringComparison.Ordinal);
                    }
                    else if (s.StartsWith("show_warn=", StringComparison.Ordinal))
                    {
                        bool v = s.EndsWith("1", StringComparison.Ordinal);
                        if (v != _showWarn)
                        {
                            _showWarn = v;
                            Log("DISPLAY showWarn=" + (v ? 1 : 0) + " showDmg=" + (_showDamage ? 1 : 0));
                            // Rebuild projectiles once the game thread next runs: whether
                            // damage bindings exist is decided at build time (duplicate
                            // warning/damage geometry), so in-flight projectiles must be
                            // rebuilt when the warning display changes.
                            _projectileVisibilityDirty = true;
                        }
                    }
                    else if (s.StartsWith("show_dmg=", StringComparison.Ordinal))
                    {
                        bool v = s.EndsWith("1", StringComparison.Ordinal);
                        if (v != _showDamage)
                        {
                            _showDamage = v;
                            Log("DISPLAY showWarn=" + (_showWarn ? 1 : 0) + " showDmg=" + (v ? 1 : 0));
                            // 投射物若是黄框关闭时首次被扫描到，BuildProjectileShapes 会按
                            // “不创建黄框”直接完成构建；之后只把开关设回 1 不会补回这些黄框。
                            // 显示开关变化时重建在场投射物，使离场前重新开启也能立即恢复。
                            _projectileVisibilityDirty = true;
                        }
                    }
                    else if (s.StartsWith("show_bpod=", StringComparison.Ordinal)) _showBpod = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("focus_lock=", StringComparison.Ordinal)) focusLock = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("invincible=", StringComparison.Ordinal)) invincible = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("poise=", StringComparison.Ordinal)) poise = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("spell_nocd=", StringComparison.Ordinal)) spellNoCd = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("judge_up=", StringComparison.Ordinal)) judgeUp = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("judge_left=", StringComparison.Ordinal)) judgeLeft = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("judge_right=", StringComparison.Ordinal)) judgeRight = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("global=", StringComparison.Ordinal))
                    {
                        float g;
                        if (float.TryParse(s.Substring(7), NumberStyles.Float, CultureInfo.InvariantCulture, out g) && g > 0f)
                            parsedGlobal = g;
                    }
                    else if (s.StartsWith("slow_speed=", StringComparison.Ordinal))
                    {
                        float sp;
                        if (float.TryParse(s.Substring(11), NumberStyles.Float, CultureInfo.InvariantCulture, out sp) && sp > 0f)
                        {
                            if (sp < 0.05f) sp = 0.05f;
                            if (sp > 20f) sp = 20f;
                            _slowPreset = sp;
                        }
                    }
                    else if (s.StartsWith("fast_speed=", StringComparison.Ordinal))
                    {
                        float fp;
                        if (float.TryParse(s.Substring(11), NumberStyles.Float, CultureInfo.InvariantCulture, out fp) && fp > 0f)
                        {
                            if (fp < 0.05f) fp = 0.05f;
                            if (fp > 20f) fp = 20f;
                            _fastPreset = fp;
                        }
                    }
                    else if (s.StartsWith("sfx_seq=", StringComparison.Ordinal))
                    {
                        int v;
                        if (int.TryParse(s.Substring(8), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) sfxSeq = v;
                    }
                    else if (s.StartsWith("sfx_kind=", StringComparison.Ordinal)) sfxKind = s.Substring(9).Trim();
                    else if (s.StartsWith("focus_apply_seq=", StringComparison.Ordinal))
                    {
                        int v;
                        if (int.TryParse(s.Substring(16), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) focusApplySeq = v;
                    }
                    else if (s.StartsWith("atk_restore_seq=", StringComparison.Ordinal))
                    {
                        int v;
                        if (int.TryParse(s.Substring(16), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) atkRestoreSeq = v;
                    }
                    else if (s.StartsWith("hp_preset_seq=", StringComparison.Ordinal))
                    {
                        int v;
                        if (int.TryParse(s.Substring(14), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) hpPresetSeq = v;
                    }
                }
                _modEnabled = modEnabled;
                _pollFast = _showWarn || _showDamage || _showBpod;
                SetFastPollTimer(_pollFast);
                if (focusLock != _focusLock)
                {
                    _focusLock = focusLock;
                    _focusInitLogged = false;
                    _focusFailLogged = false;
                    _lastFocusLog = 0;
                    Log("FOCUS lock " + (_focusLock ? "ON" : "OFF"));
                }
                // v1.10.0：自动安全回 1x 进行中时，即使 Lua 旧状态还在写 10x，也保持在 1x；
                // 等 Lua 处理 speed_safe 后把 control 的 global 写成 1，才确认（ack）并清除 pending。
                bool safeAck = false;
                if (_autoSafeSpeedPending)
                {
                    if (parsedGlobal >= 0f && parsedGlobal <= 1.0001f)
                    {
                        _autoSafeSpeedPending = false;
                        safeAck = true;
                    }
                    _globalSpeed = 1f;
                }
                else if (parsedGlobal > 0f)
                {
                    _globalSpeed = parsedGlobal;
                }
                // v1.8.1：SetSpeed 内部按需安装 native 钩子；1x 时这里什么都不装。
                NativeSpeed.SetSpeed(_globalSpeed, Log);
                if (safeAck) Log("SPEED SAFE ack");
                if (invincible != _invincible)
                {
                    _invincible = invincible;
                    _invincibleFailLogged = false;
                    if (_invincible)
                    {
                        _invincibleRestore = false;
                        _invincibleImmuneLogged = false;
                        _lastInvincibleLog = 0;
                        Log("INVINCIBLE ON");
                    }
                    else
                    {
                        _invincibleRestore = _invincibleImmuneOwned;
                        Log("INVINCIBLE OFF" + (_invincibleRestore ? " (remove pending)" : ""));
                    }
                }
                if (poise != _poiseEnabled)
                {
                    _poiseEnabled = poise;
                    _poiseFailLogged = false;
                    if (_poiseEnabled)
                    {
                        _poiseChecked = false;
                        _poiseImmueLogged = false;
                        _poiseRestore = false;
                        Log("POISE ON");
                    }
                    else
                    {
                        _poiseRestore = true;
                        Log("POISE OFF");
                    }
                }
                if (spellNoCd != _spellNoCdEnabled)
                {
                    _spellNoCdEnabled = spellNoCd;
                    _spellNoCdFailLogged = false;
                    if (_spellNoCdEnabled)
                    {
                        _spellNoCdChecked = false;
                        _spellNoCdLogged = false;
                        _spellNoCdRestore = false;
                        Log("SPELLNOCD ON");
                    }
                    else
                    {
                        _spellNoCdRestore = _spellNoCdOwned;
                        Log("SPELLNOCD OFF");
                    }
                }
                if (judgeUp != _judgeUp)
                {
                    _judgeUp = judgeUp;
                    _judgeLastMontage = "";
                    _gpHitPending = false;
                    _gpHitWindowActive = false;
                    _gpHpWatchUntil = 0;
                    _gpHitFailLogged = false;
                    Log("JUDGE up(shiPo+tuiCun) " + (judgeUp ? "ON" : "OFF"));
                }
                if (judgeLeft != _judgeLeft)
                {
                    _judgeLeft = judgeLeft;
                    Log("JUDGE left(shanShen) " + (judgeLeft ? "ON" : "OFF"));
                }
                if (judgeRight != _judgeRight)
                {
                    _judgeRight = judgeRight;
                    Log("JUDGE right(dingShen) " + (judgeRight ? "ON" : "OFF"));
                }
                if (sfxSeq >= 0)
                {
                    if (!_sfxSeen)
                    {
                        // 首次读到只记录基准，避免把上一局遗留的序号当成一次按键
                        _sfxSeen = true;
                        _sfxLast = sfxSeq;
                    }
                    else if (sfxSeq > _sfxLast)
                    {
                        _sfxLast = sfxSeq;
                        PlaySfx(string.Equals(sfxKind, "on", StringComparison.OrdinalIgnoreCase));
                    }
                }
                if (focusApplySeq >= 0)
                {
                    if (!_focusApplySeen)
                    {
                        // 首次读到只记录基准，避免把上一局遗留的序号当成一次按键
                        _focusApplySeen = true;
                        _focusApplySeq = focusApplySeq;
                    }
                    else if (focusApplySeq > _focusApplySeq)
                    {
                        _focusApplySeq = focusApplySeq;
                        _focusApplyPending = true;
                    }
                    else if (focusApplySeq < _focusApplySeq)
                    {
                        // Lua 新一局/重启会把序号归零；只重置基准，不触发
                        _focusApplySeq = focusApplySeq;
                    }
                }
                if (atkRestoreSeq >= 0)
                {
                    if (!_atkRestoreSeen)
                    {
                        _atkRestoreSeen = true;
                        _atkRestoreSeq = atkRestoreSeq;
                    }
                    else if (atkRestoreSeq > _atkRestoreSeq)
                    {
                        _atkRestoreSeq = atkRestoreSeq;
                        _atkRestorePending = true;
                    }
                    else if (atkRestoreSeq < _atkRestoreSeq)
                    {
                        _atkRestoreSeq = atkRestoreSeq;
                    }
                }
                if (hpPresetSeq >= 0)
                {
                    if (!_hpPresetApplySeen)
                    {
                        _hpPresetApplySeen = true;
                        _hpPresetApplySeq = hpPresetSeq;
                    }
                    else if (hpPresetSeq > _hpPresetApplySeq)
                    {
                        _hpPresetApplySeq = hpPresetSeq;
                        _hpPresetApplyPending = true;
                    }
                    else if (hpPresetSeq < _hpPresetApplySeq)
                    {
                        _hpPresetApplySeq = hpPresetSeq;
                    }
                }
            }
            catch { }
        }

        private static void RegisterLuaWarnKey(string ownerAddr, string fullName)
        {
            if (string.IsNullOrEmpty(ownerAddr) || string.IsNullOrEmpty(fullName)) return;
            List<string> list;
            if (!_luaWarnKeysByOwner.TryGetValue(ownerAddr, out list))
            {
                list = new List<string>();
                _luaWarnKeysByOwner[ownerAddr] = list;
            }
            if (!list.Contains(fullName))
            {
                if (list.Count >= 64) list.RemoveAt(0);
                list.Add(fullName);
            }
        }

        private static void RemoveLuaWarnKeysForOwner(string ownerAddr)
        {
            List<string> list;
            if (!_luaWarnKeysByOwner.TryGetValue(ownerAddr, out list)) return;
            for (int i = 0; i < list.Count; i++) ClearKey(list[i]);
            _luaWarnKeysByOwner.Remove(ownerAddr);
        }

        private static WarnAttacker FindWarnAttacker(long addr)
        {
            for (int i = 0; i < _warnAttackers.Count; i++)
            {
                WarnAttacker wa = _warnAttackers[i];
                if (wa != null && wa.Addr == addr) return wa;
            }
            return null;
        }

        private static AActor ResolveOwnerActor(string ownerAddr, string ownerName)
        {
            AActor actor = null;
            if (!string.IsNullOrEmpty(ownerAddr) && ownerAddr != "0" && ownerAddr != "?")
            {
                try { actor = FindByAddr<AActor>(ownerAddr); } catch { }
            }
            if (actor == null && !string.IsNullOrEmpty(ownerName))
            {
                try { actor = Find<AActor>(ownerName); } catch { }
            }
            return actor;
        }

        // 与 BANS_GSSweepCheck / BANS_GSAttackWarnning 的 WrapCheckShapeList 对齐：
        // WeaponIndex>=0 时，游戏会把 shape.SKComp 设成该武器的 SkeletalMeshComp；
        // 这些 Hit_Weapon_*/Hit_* socket 在武器 actor 上，不在 CharacterMesh0 上。
        private static USkeletalMeshComponent ResolveWeaponMesh(AActor ownerActor, int weaponIndex)
        {
            if (ownerActor == null || weaponIndex < 0) return null;
            try
            {
                AActor weapon = BGUFunctionLibraryCS.BGUGetWeaponByIndex(ownerActor, weaponIndex);
                BGUWeaponBase wb = weapon as BGUWeaponBase;
                if (wb != null) return wb.SkeletalMeshComp;
            }
            catch { }
            return null;
        }

        private static void EnsureWarnAttacker(string ownerAddr, string ownerName)
        {
            if (string.IsNullOrEmpty(ownerAddr) || ownerAddr == "0" || ownerAddr == "?") return;
            long addr;
            if (!long.TryParse(ownerAddr, NumberStyles.Integer, CultureInfo.InvariantCulture, out addr) || addr == 0) return;
            if (FindWarnAttacker(addr) != null) return;
            AActor actor = null;
            try { actor = FindByAddr<AActor>(ownerAddr); } catch { }
            if (actor == null) { try { actor = Find<AActor>(ownerName); } catch { } }
            if (actor == null)
            {
                if (_directWarnMissLogged < 20)
                {
                    _directWarnMissLogged++;
                    Log("DIRECTWARN no-actor ownerAddr=" + ownerAddr + " owner=" + ShortName(ownerName));
                }
                return;
            }
            try { if (actor.IsPendingKill) return; } catch { }
            object comp = FindActorCsComponent(actor, "BUS_SweepCheckHitComp");
            if (comp == null)
            {
                if (_directWarnMissLogged < 20)
                {
                    _directWarnMissLogged++;
                    Log("DIRECTWARN no-comp owner=" + ShortName(objname_safe(actor)));
                }
                return;
            }
            WarnAttacker wa = new WarnAttacker();
            wa.Actor = actor;
            wa.Comp = comp;
            wa.Addr = addr;
            wa.Name = ShortName(objname_safe(actor));
            _warnAttackers.Add(wa);
            if (_directWarnAttachLogged < 20)
            {
                _directWarnAttachLogged++;
                Log("DIRECTWARN attach owner=" + wa.Name + " addr=" + addr);
            }
        }

        private static void RefreshWarnAttackerCache(int now)
        {
            if (now - _lastWarnCacheMs < 1000) return;
            _lastWarnCacheMs = now;
            // 不主动全表扫描附近角色（那会周期性卡顿）。攻击者是在第一条 Lua BANS 事件
            // 到达时通过 ownerAddr 加进缓存的；从下一次 notify 开始就能走同帧直读。
            for (int i = _warnAttackers.Count - 1; i >= 0; i--)
            {
                WarnAttacker wa = _warnAttackers[i];
                bool dead = wa == null || wa.Actor == null || wa.Comp == null;
                if (!dead)
                {
                    try { dead = wa.Actor.IsPendingKill || !wa.Actor.IsValidLowLevel(); } catch { dead = true; }
                }
                if (dead) _warnAttackers.RemoveAt(i);
            }
            if (_directWarnOwners.Count > 0)
            {
                List<string> lost = new List<string>();
                foreach (string oaddr in _directWarnOwners)
                {
                    bool found = false;
                    for (int j = 0; j < _warnAttackers.Count; j++)
                    {
                        if (_warnAttackers[j].Addr.ToString(CultureInfo.InvariantCulture) == oaddr)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found) lost.Add(oaddr);
                }
                for (int i = 0; i < lost.Count; i++) _directWarnOwners.Remove(lost[i]);
            }
        }

        private static int AddDirectWarningConfig(string key, object cfg, WarnAttacker wa)
        {
            try
            {
                object arrObj = GetMember(cfg, "AttackWarnningCheckShape");
                if (arrObj == null) return 0;
                ACharacter ownerChar = wa.Actor as ACharacter;
                USkeletalMeshComponent ownerMesh = null;
                try { ownerMesh = GetMember(cfg, "SKComp") as USkeletalMeshComponent; } catch { }
                if (ownerMesh == null)
                {
                    if (ownerChar != null) { try { ownerMesh = ownerChar.Mesh; } catch { } }
                }
                UWorld world = _lastWorld;
                if (world == null) { try { world = wa.Actor.World; } catch { } }
                if (world == null) return 0;
                _lastWorld = world;
                FVector fixedOffset = default(FVector);
                object offObj = GetMember(cfg, "FixedLocalOffset");
                if (offObj != null) { try { fixedOffset = (FVector)offObj; } catch { } }
                string dummy;
                int before = CountWarningBindings(out dummy);
                // 配置里的 warning 形状本身可能指向一个动画骨骼；ReadShapesObject 仍按
                // socket/bone 解析。这里的重点是尽早拿到“激活”的 warning，而不是等到文件事件。
                // 不覆盖运行时配置已经自带的 shape.SKComp；v1.9.2 的蓝框已按这条路径正常工作。
                ReadShapesObject(key, arrObj, ownerMesh, world, true, 6000, fixedOffset, null, ownerChar, null);
                int after = CountWarningBindings(out dummy);
                return after - before;
            }
            catch (Exception e)
            {
                if (_directWarnAddedLogged < 40)
                {
                    _directWarnAddedLogged++;
                    Log("DIRECTWARN err " + e.GetType().Name + ": " + e.Message);
                }
                return 0;
            }
        }

        /// <summary>
        /// v1.9.2：不等 Lua 事件。每帧直接读附近敌人的 BUS_SweepCheckHitComp 当前
        /// AttackWarningConfigMap；收到就立刻画蓝框，并在配置消失时立刻撤掉。
        /// 失败/找不到组件时仍走原来的 Lua warning 路径。
        /// </summary>
        private static void UpdateDirectWarnings(int now)
        {
            try { RefreshWarnAttackerCache(now); } catch { }
            HashSet<string> active = new HashSet<string>();
            for (int i = 0; i < _warnAttackers.Count; i++)
            {
                WarnAttacker wa = _warnAttackers[i];
                if (wa == null || wa.Actor == null || wa.Comp == null) continue;
                try { if (wa.Actor.IsPendingKill) continue; } catch { }
                object data = null;
                try { data = GetMember(wa.Comp, "SweepCheckHitData"); } catch { }
                if (data == null) continue;
                IDictionary map = null;
                try { map = GetMember(data, "AttackWarningConfigMap") as IDictionary; } catch { }
                if (map == null || map.Count == 0) continue;
                foreach (DictionaryEntry entry in map)
                {
                    object cfg = entry.Value;
                    if (cfg == null) continue;
                    if (ReadBoolMember(cfg, "bPaused", false)) continue;
                    string mk = entry.Key == null ? "?" : entry.Key.ToString();
                    string key = "dw|" + wa.Addr.ToString(CultureInfo.InvariantCulture) + "|" + mk;
                    active.Add(key);
                    if (_directWarnActive.Contains(key)) continue;
                    int added = AddDirectWarningConfig(key, cfg, wa);
                    if (added > 0)
                    {
                        string ownerAddr = wa.Addr.ToString(CultureInfo.InvariantCulture);
                        if (_directWarnOwners.Add(ownerAddr))
                        {
                            RemoveLuaWarnKeysForOwner(ownerAddr);
                            Log("DIRECTWARN takeover owner=" + wa.Name + " ownerAddr=" + ownerAddr + " key=" + key);
                        }
                        _directWarnAddedLogged++;
                        if (_directWarnAddedLogged <= 40)
                            Log("DIRECTWARN add key=" + key + " owner=" + wa.Name + " bindings=" + added);
                    }
                }
            }
            if (_directWarnActive.Count > 0)
            {
                List<string> gone = new List<string>();
                foreach (string k in _directWarnActive)
                    if (!active.Contains(k)) gone.Add(k);
                for (int i = 0; i < gone.Count; i++) ClearKey(gone[i]);
            }
            _directWarnActive.Clear();
            foreach (string k in active) _directWarnActive.Add(k);
        }

        private static void UpdateAll()
        {
            // v1.5.1：世界被销毁（切图）时直接丢框，避免对旧 UMG/旧 actor 继续操作
            if (_lastWorld != null)
            {
                try
                {
                    if (!_lastWorld.IsValidLowLevel())
                    {
                        Log("WORLD INVALID, clear");
                        ClearBindingsFast();
                        _lastWorld = null;
                        return;
                    }
                }
                catch { }
            }
            int now = Environment.TickCount;
            int dt = _lastRealMs == 0 ? 0 : now - _lastRealMs;
            _lastRealMs = now;
            if (dt < 0 || dt > 1000) dt = 16;
            _animMs += dt * _animScale;

            if (now - _lastProjRefresh > 100)
            {
                _lastProjRefresh = now;
                RefreshProjectiles();
            }

            if (_projectileVisibilityDirty)
            {
                _projectileVisibilityDirty = false;
                if (Projectiles.Count > 0)
                {
                    // skipDuplicateDamage is decided when a projectile is built. If the
                    // warning visibility toggles during a volley, rebuild every active
                    // projectile so the whole volley changes blue/yellow together instead
                    // of leaving a mix of bullets built under different show_warn values.
                    foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
                    {
                        ProjectileRec rec = kv.Value;
                        if (rec == null || rec.Actor == null || !rec.Actor.IsValidLowLevel() || rec.Actor.IsPendingKill) continue;
                        ClearKey(rec.Key);
                        rec.Built = false;
                        rec.LaserBind = null;
                        rec.LaserWarnBind = null;
                        BuildProjectileShapes(rec);
                    }
                    Log("PROJ REBUILD showWarn=" + (_showWarn ? 1 : 0) + " showDmg=" + (_showDamage ? 1 : 0));
                }
            }

            if (now - _lastHpCheck > 500)
            {
                _lastHpCheck = now;
                CheckPlayerDamage(now);
            }

            UpdateBindings();

            string calib = HitboxWidgetFactory.CalibrationInfo;
            if (!string.IsNullOrEmpty(calib) && calib != _lastCalib)
            {
                _lastCalib = calib;
                Log("CANVAS " + calib);
            }

            _updateTicks++;
            if (now - _lastStatMs > 5000)
            {
                _lastStatMs = now;
                Log("STAT bindings=" + Bindings.Count + " peak=" + _peakBindingCount + " projectiles=" + Projectiles.Count +
                    " widgets=" + HitboxWidgetFactory.LiveCount + " created=" + HitboxWidgetFactory.CreatedCount +
                    " pool=" + HitboxWidgetFactory.FreeCount + " ticks=" + _updateTicks +
                    " anim=" + _animScale.ToString("F2", CultureInfo.InvariantCulture) +
                    " skipped=" + _shapesSkipped +
                    " warnEvict=" + _warnEvicted + " warnDrop=" + _warnDropped +
                    " wFail=" + _widgetFailCount + " sockFb=" + _socketFallbackCount +
                    " sockBone=" + _boneFallbackCount +
                    " memMB=" + (GC.GetTotalMemory(false) / (1024 * 1024)) +
                    " gc=" + GC.CollectionCount(0) +
                    " nativeTicks=" + _nativeTickerTicks);
                _updateTicks = 0;
            }

            // v1.4：投射物 10Hz 采样（火球只活 0.5 秒也能采到 4~5 个点）；
            // 身体/法术场 2Hz 采样即可。
            if (_diagEnabled && now - _lastPStateProj > 100)
            {
                _lastPStateProj = now;
                DumpProjectilePState();
            }
            if (_diagEnabled && now - _lastPStateBody > 500)
            {
                _lastPStateBody = now;
                DumpBodyPState();
            }
        }

        private static void DumpProjectilePState()
        {
            try
            {
                int n = 0;
                foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
                {
                    ProjectileRec rec = kv.Value;
                    if (rec == null || rec.CheckComp == null) continue;
                    FVector cl = default(FVector);
                    FRotator cr = default(FRotator);
                    try { cl = rec.CheckComp.GetWorldLocation(); cr = rec.CheckComp.GetWorldRotation(); } catch { }
                    FVector cs = new FVector { mX = 1f, mY = 1f, mZ = 1f };
                    try { cs = rec.CheckComp.GetWorldScale(); } catch { }
                    Log("PSTATE proj " + ShortName(rec.Name) +
                        " comp=" + ShortName(objname_safe(rec.CheckComp)) +
                        " loc=" + Fmt(cl) +
                        " rot=" + (int)cr.mPitch + "," + (int)cr.mYaw + "," + (int)cr.mRoll +
                        " ws=" + cs.mX.ToString("F2", CultureInfo.InvariantCulture) + "," +
                        cs.mY.ToString("F2", CultureInfo.InvariantCulture) + "," +
                        cs.mZ.ToString("F2", CultureInfo.InvariantCulture) +
                        " age=" + ((Environment.TickCount - rec.BornMs)));
                    if (++n >= 8) break;
                }
            }
            catch { }
        }

        private static void DumpBodyPState()
        {
            try
            {
                int m = 0;
                HashSet<string> seen = new HashSet<string>();
                for (int i = 0; i < Bindings.Count && m < 6; i++)
                {
                    Binding b = Bindings[i];
                    if (b == null || !b.UseSocket || b.Mesh == null) continue;
                    string sn = "?";
                    try { sn = b.Socket.ToString(); } catch { }
                    bool body = sn == "BPOD" || sn == "pelvis" || sn == "Root"
                        || sn.StartsWith("Hit_Body", StringComparison.Ordinal)
                        || sn.StartsWith("spine", StringComparison.OrdinalIgnoreCase);
                    if (!body) continue;
                    if (!seen.Add(b.Key ?? "?")) continue;
                    FVector sl = default(FVector);
                    try { sl = b.Mesh.GetSocketLocation(b.Socket); } catch { }
                    Log("PSTATE body " + ShortName(b.Key ?? "?") + " sock=" + sn + " loc=" + Fmt(sl));
                    m++;
                }
            }
            catch { }
        }

        private static void UpdateBindings()
        {
            if (_lastWorld == null) return;
            bool frameOk = HitboxWidgetFactory.BeginFrame(_lastWorld);
            if (!frameOk)
            {
                if (Bindings.Count > 0 && !_canvasLostLogged)
                {
                    _canvasLostLogged = true;
                    Log("CANVAS LOST, skip UMG updates bindings=" + Bindings.Count);
                }
                return;
            }
            CheckWidgetGeneration("bindings");
            _canvasLostLogged = false;
            if (Bindings.Count == 0)
            {
                HitboxWidgetFactory.EndFrame();
                return;
            }
            try
            {
            _socketPoseStamp++;
            for (int i = Bindings.Count - 1; i >= 0; i--)
            {
                Binding b = Bindings[i];
                if (b == null) { Bindings.RemoveAt(i); _bindingCount = Bindings.Count; continue; }
                if (b.Warning && !_showWarn) { SetVisible(b, false); continue; }
                if (!b.Warning && !b.AlwaysShow && !_showDamage) { SetVisible(b, false); continue; }

                if (!b.NeverExpire && b.ExpireMs > 0 && _animMs > b.ExpireMs)
                {
                    // 超过应过期时间 1.5 秒以上才被回收：说明 End 事件没来 / 时钟异常，留证据。
                    if (_animMs > b.ExpireMs + 1500)
                    {
                        Log("STALE key=" + ShortName(b.Key ?? "?") + " over=" + (int)(_animMs - b.ExpireMs));
                        ProbeBinding(b, -1);
                    }
                    RemoveAt(i);
                    continue;
                }
                if (b.NeverExpire && !b.LongLogged && _animMs - b.BornMs > NEVER_LIFETIME_MS)
                {
                    b.LongLogged = true;
                    Log("LONG-LIVED key=" + ShortName(b.Key ?? "?") + " age=" + (int)(_animMs - b.BornMs));
                    ProbeBinding(b, -1);
                }

                FVector pa, pb;
                if (b.Absolute)
                {
                    pa = b.WorldA;
                    pb = b.WorldB;
                }
                else if (b.UseSocket)
                {
                    if (b.Mesh == null || !b.Mesh.IsValidLowLevel() || b.Mesh.IsPendingKill)
                    {
                        RemoveAt(i);
                        continue;
                    }
                    FVector c;
                    try { c = b.Mesh.GetSocketLocation(b.Socket); }
                    catch { RemoveAt(i); continue; }
                    FVector oa = b.OffA;
                    FVector ob = b.OffB;
                    if (b.Pose != null)
                    {
                        // v1.23：局部偏量不能用创建时冻结的世界方向；每帧按游戏同一
                        // 四元数组合重转，Socket 从横劈转到竖劈/落地时朝向才能跟随。
                        if (b.Pose.Stamp != _socketPoseStamp && !b.Pose.Refresh(_socketPoseStamp))
                        {
                            RemoveAt(i);
                            continue;
                        }
                        c = b.Pose.Location;
                        FQuat q = b.Pose.ShapeRotation;
                        try { oa = q.RotateVector(oa); ob = q.RotateVector(ob); }
                        catch { RemoveAt(i); continue; }
                    }
                    pa = new FVector { mX = c.mX + oa.mX, mY = c.mY + oa.mY, mZ = c.mZ + oa.mZ };
                    pb = new FVector { mX = c.mX + ob.mX, mY = c.mY + ob.mY, mZ = c.mZ + ob.mZ };
                }
                else if (b.UseActor)
                {
                    if (b.Actor == null || !b.Actor.IsValidLowLevel() || b.Actor.IsPendingKill)
                    {
                        RemoveAt(i);
                        continue;
                    }
                    FVector c;
                    try { c = b.Actor.GetActorLocation(); }
                    catch { RemoveAt(i); continue; }
                    pa = new FVector { mX = c.mX + b.OffA.mX, mY = c.mY + b.OffA.mY, mZ = c.mZ + b.OffA.mZ };
                    pb = new FVector { mX = c.mX + b.OffB.mX, mY = c.mY + b.OffB.mY, mZ = c.mZ + b.OffB.mZ };
                }
                else if (b.UseComp)
                {
                    if (b.Comp == null || !b.Comp.IsValidLowLevel() || b.Comp.IsPendingKill)
                    {
                        RemoveAt(i);
                        continue;
                    }
                    FVector c;
                    FRotator rot = default(FRotator);
                    try
                    {
                        c = b.Comp.GetWorldLocation();
                        if (b.LocalComp) rot = b.Comp.GetWorldRotation();
                    }
                    catch { RemoveAt(i); continue; }
                    if (b.LocalComp)
                    {
                        FVector oa = b.OffA;
                        FVector ob = b.OffB;
                        if (b.ScaleLocal)
                        {
                            FVector s = new FVector { mX = 1f, mY = 1f, mZ = 1f };
                            try { s = b.Comp.GetWorldScale(); } catch { }
                            oa = new FVector { mX = oa.mX * s.mX, mY = oa.mY * s.mY, mZ = oa.mZ * s.mZ };
                            ob = new FVector { mX = ob.mX * s.mX, mY = ob.mY * s.mY, mZ = ob.mZ * s.mZ };
                        }
                        FVector ra = RotateByRot(rot, oa);
                        FVector rb = RotateByRot(rot, ob);
                        pa = new FVector { mX = c.mX + ra.mX, mY = c.mY + ra.mY, mZ = c.mZ + ra.mZ };
                        pb = new FVector { mX = c.mX + rb.mX, mY = c.mY + rb.mY, mZ = c.mZ + rb.mZ };
                    }
                    else
                    {
                        pa = new FVector { mX = c.mX + b.OffA.mX, mY = c.mY + b.OffA.mY, mZ = c.mZ + b.OffA.mZ };
                        pb = new FVector { mX = c.mX + b.OffB.mX, mY = c.mY + b.OffB.mY, mZ = c.mZ + b.OffB.mZ };
                    }
                }
                else
                {
                    RemoveAt(i);
                    continue;
                }

                UWorld world = _lastWorld;
                if (world == null) continue;

                FVector2D a, e;
                // v0.86：整段一起投影并在相机近裁剪面裁段；只有真实在镜头后且没有可见交段时才隐藏。
                if (!HitboxWidgetFactory.ProjectSegmentToCanvas(world, pa, pb, out a, out e))
                {
                    SetVisible(b, false);
                    continue;
                }

                double dx = e.mX - a.mX;
                double dy = e.mY - a.mY;
                float len = (float)Math.Sqrt(dx * dx + dy * dy);
                if (len < 0.5f)
                {
                    SetVisible(b, false);
                    continue;
                }

                float age = (float)(_animMs - b.BornMs);
                float expand = b.GrowMs > 0 ? (float)b.GrowMs : 22f;
                float decay = b.FadeMs > 0 ? (float)b.FadeMs : 130f;
                bool applyColor = !b.ColorSteady;
                if (age > (expand > decay ? expand : decay)) b.ColorSteady = true;
                float w;
                if (age <= expand)
                {
                    // 出鞘：短暂白热 + 迅速张开，像激光剑点亮
                    float p = age <= 0f ? 0f : age / expand;
                    w = 1.15f + 6.2f * p;
                }
                else
                {
                    // 衰减：收到 0.68x 稳态，稳态比 v1.6 更细
                    float p = (age - expand) / decay;
                    if (p < 0f) p = 0f;
                    if (p > 1f) p = 1f;
                    float q = 1f - p;
                    w = 0.68f + (7.35f - 0.68f) * q * q;
                }

                float ct = age <= 0f ? 0f : age / decay;
                if (ct < 0f) ct = 0f;
                if (ct > 1f) ct = 1f;
                float smooth = ct * ct * (3f - 2f * ct);

                FLinearColor coreSteady = b.Warning ? BlueCoreSteady : OrangeCoreSteady;
                FLinearColor coreFlash = b.Warning ? BlueCoreFlash : OrangeCoreFlash;
                FLinearColor haloNear = b.Warning ? BlueHalo : OrangeHalo;
                FLinearColor haloFlash = b.Warning ? BlueHaloFlash : OrangeHaloFlash;
                FLinearColor haloFar = b.Warning ? BlueHaloFar : OrangeHaloFar;

                // 中心：从白热过渡到近白，始终接近不透明（旧版只有 0.55 alpha，中心发灰）
                FLinearColor coreC = Lerp(coreFlash, coreSteady, smooth);
                coreC.A = 1.0f - 0.04f * smooth;

                // 三层高饱和蓝光：内层最亮，向外逐层变淡
                FLinearColor glowC = Lerp(haloFlash, haloNear, smooth);
                FLinearColor glow2C = Lerp(haloFlash, haloNear, smooth);
                FLinearColor glow3C = Lerp(haloFlash, haloFar, smooth);
                glowC.A = 0.58f - 0.06f * smooth;
                glow2C.A = 0.30f - 0.04f * smooth;
                glow3C.A = 0.14f - 0.02f * smooth;
                float coreThick = b.Thickness * w;
                if (coreThick < 0.55f) coreThick = 0.55f;
                float glowThick = coreThick * 2.1f;
                float glow2Thick = coreThick * 4.2f;
                float glow3Thick = coreThick * 7.8f;

                float mx = (float)((a.mX + e.mX) * 0.5);
                float my = (float)((a.mY + e.mY) * 0.5);
                float angle = (float)(Math.Atan2(dy, dx) * 180.0 / Math.PI);

                if (b.Glow4 != null) SetLine(b.Glow4, b.Glow4Slot, mx, my, len, glow3Thick * 1.35f, angle, glow3C, applyColor);
                if (b.Glow3 != null) SetLine(b.Glow3, b.Glow3Slot, mx, my, len, glow3Thick, angle, glow3C, applyColor);
                if (b.Glow2 != null) SetLine(b.Glow2, b.Glow2Slot, mx, my, len, glow2Thick, angle, glow2C, applyColor);
                if (b.Glow != null) SetLine(b.Glow, b.GlowSlot, mx, my, len, glowThick, angle, glowC, applyColor);
                SetLine(b.Core, b.CoreSlot, mx, my, len, coreThick, angle, coreC, applyColor);
                SetVisible(b, true);
            }
            }
            finally
            {
                HitboxWidgetFactory.EndFrame();
            }
        }

        private static void SetLine(UBorder box, UCanvasPanelSlot slot, float x, float y, float len, float thick,
                                    float angle, FLinearColor color, bool setColor)
        {
            if (box == null) return;
            if (slot == null) slot = box.Slot as UCanvasPanelSlot;
            if (slot == null) return;
            slot.SetPosition(new FVector2D { mX = x, mY = y });
            slot.SetSize(new FVector2D { mX = len, mY = thick });
            box.SetRenderTransformAngle(angle);
            if (setColor) box.SetBrushColor(color);
        }

        private static void SetVisible(Binding b, bool visible)
        {
            if (b == null || b.Shown == visible) return;
            b.Shown = visible;
            ESlateVisibility v = visible ? ESlateVisibility.Visible : ESlateVisibility.Collapsed;
            try { if (b.Core != null) b.Core.SetVisibility(v); } catch { }
            try { if (b.Glow != null) b.Glow.SetVisibility(v); } catch { }
            try { if (b.Glow2 != null) b.Glow2.SetVisibility(v); } catch { }
            try { if (b.Glow3 != null) b.Glow3.SetVisibility(v); } catch { }
            try { if (b.Glow4 != null) b.Glow4.SetVisibility(v); } catch { }
        }

        private static void RemoveAt(int i)
        {
            Binding b = Bindings[i];
            try { HitboxWidgetFactory.Destroy(b.Core); } catch { }
            try { HitboxWidgetFactory.Destroy(b.Glow); } catch { }
            try { HitboxWidgetFactory.Destroy(b.Glow2); } catch { }
            try { HitboxWidgetFactory.Destroy(b.Glow3); } catch { }
            try { HitboxWidgetFactory.Destroy(b.Glow4); } catch { }
            Bindings.RemoveAt(i);
            _bindingCount = Bindings.Count;
            if (Bindings.Count == 0 && Projectiles.Count == 0) _wantUpdates = false;
        }

        private static void Handle(string line)
        {
            try
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 2) return;
                string kind = parts[0];
                if (kind == "skilltrigger")
                {
                    HandleSkillTrigger(parts);
                    return;
                }
                string name = parts[1];
                string addr = parts.Length > 2 ? parts[2] : "0";
                string owner = parts.Length > 3 ? parts[3] : "?";
                string meshName = parts.Length > 4 ? parts[4] : "?";
                string worldName = parts.Length > 5 ? parts[5] : "?";
                string ownerAddr = parts.Length > 7 ? parts[7] : "0";
                string meshAddr = parts.Length > 8 ? parts[8] : "0";
                string worldAddr = parts.Length > 9 ? parts[9] : "0";
                int dur = 0;
                if (parts.Length > 6) { try { dur = (int)Convert.ToSingle(parts[6], CultureInfo.InvariantCulture); } catch { } }
                if (dur <= 0) dur = 800;

                // v1.5.1：不用 Lua 的 LoadMap hook（会让 UE4SS 后续 RegisterHook 崩），
                // 改在这里检测 world 变化：换图时直接丢旧框，不碰旧 UMG。
                if (!string.IsNullOrEmpty(worldName) && worldName != "?")
                {
                    UWorld evWorld0 = FindWorld(worldName, worldAddr);
                    if (evWorld0 != null)
                    {
                        if (_lastWorld != null && _lastWorld != evWorld0)
                        {
                            Log("WORLD CHANGE");
                            ClearBindingsFast();
                        }
                        _lastWorld = evWorld0;
                    }
                }

                // 即使事件是玩家/子弹，也先把 world 记下来；否则 BSD 这种
                // 只有 SpawnBullets、没有敌方 BANS shape 的战斗会一直没有 world。
                if (!string.IsNullOrEmpty(worldName) && worldName != "?")
                {
                    UWorld evWorld = FindWorld(worldName, worldAddr);
                    if (evWorld != null) _lastWorld = evWorld;
                }

                if (kind == "probe")
                {
                    DumpProbe();
                    return;
                }
                if (kind == "loading")
                {
                    _worldLoading = true;
                    ClearBindingsFast();
                    _lastWorld = null;
                    Log("LOADING start");
                    return;
                }
                if (kind == "loaded")
                {
                    _worldLoading = false;
                    Log("LOADING done");
                    return;
                }
                if (kind == "end")
                {
                    ClearKey(name);
                    return;
                }
                if (kind == "clear")
                {
                    ClearBindings();
                    return;
                }
                if (kind == "snapshot")
                {
                    Log("SNAPSHOT " + name + " bindings=" + Bindings.Count + " projectiles=" + Projectiles.Count);
                    return;
                }
                if (kind == "proj")
                {
                    AddProjectile(name, addr, worldName, worldAddr);
                    return;
                }
                if (kind == "projend")
                {
                    RemoveProjectile("proj:" + name);
                    return;
                }
                if (kind == "body")
                {
                    // CloseHitMove/CloseCollisionCompHitMove 不是可靠的伤害体积，
                    // 之前画出来的胶囊会和实际 Boss 位置错位，先只记录不绘制。
                    Log("BODY " + name + " owner=" + owner);
                    return;
                }
                if (kind == "sweep" || kind == "warn")
                {
                    AddBans(kind, name, addr, owner, meshName, worldName, worldAddr, meshAddr, dur, ownerAddr);
                    return;
                }
                if (kind == "skillarea")
                {
                    HandleSkillArea(name, addr, owner, worldName, worldAddr, dur, ownerAddr);
                    return;
                }
                if (kind == "scan")
                {
                    ScanProjectiles();
                    return;
                }
                if (kind == "spawn" || kind == "caster")
                {
                    Log("EVENT " + kind + " " + name + " owner=" + owner);
                    _scanBurstUntilMs = unchecked(Environment.TickCount + 180);
                    ScanProjectiles(true);
                    return;
                }
                if (kind.StartsWith("other:", StringComparison.Ordinal)) return;
            }
            catch (Exception e)
            {
                Log("handle " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void AddBans(string kind, string fullName, string addr, string owner, string meshName,
                                    string worldName, string worldAddr, string meshAddr, int dur, string ownerAddr)
        {
            if (IsPlayerName(owner))
            {
                Log("SKIP player " + kind + " " + fullName);
                return;
            }
            try { EnsureWarnAttacker(ownerAddr, owner); } catch { }
            if (kind != "sweep")
            {
                _lastWarnKey = fullName;
                _lastWarnAtMs = Environment.TickCount;
                if (!string.IsNullOrEmpty(ownerAddr))
                {
                    if (_directWarnOwners.Contains(ownerAddr))
                    {
                        if (_monitorEnabled && _directWarnSkipLogged < 30)
                        {
                            _directWarnSkipLogged++;
                            Log("DIRECTWARN skip-lua " + ShortName(fullName) + " ownerAddr=" + ownerAddr);
                        }
                        return;
                    }
                    RegisterLuaWarnKey(ownerAddr, fullName);
                }
            }

            USkeletalMeshComponent mesh = FindByAddr<USkeletalMeshComponent>(meshAddr);
            if (mesh == null) mesh = Find<USkeletalMeshComponent>(meshName);
            UWorld world = FindWorld(worldName, worldAddr);
            if (world == null) world = _lastWorld;
            if (world != null) _lastWorld = world;

            ClearKey(fullName);
            AActor ownerActor = ResolveOwnerActor(ownerAddr, owner);
            ACharacter ownerChar = ownerActor as ACharacter;

            if (kind == "sweep")
            {
                BANS_GSSweepCheck sweep = FindByAddr<BANS_GSSweepCheck>(addr);
                if (sweep == null) sweep = Find<BANS_GSSweepCheck>(fullName);
                if (sweep == null) { Log("NOT FOUND sweep " + fullName); return; }
                try
                {
                    string effectDiag = "";
                    if (_monitorEnabled)
                    {
                        effectDiag = " effects=" + FormatIntArray(sweep.EffectIDList) +
                            " scene=" + FormatIntArray(sweep.EffectIDListForSceneItem) +
                            " before=" + CountArrayMember(sweep, "EffectsWithCondition_Before") +
                            " after=" + CountArrayMember(sweep, "EffectsWithCondition_After") +
                            " abn=" + CountArrayMember(sweep, "AbnormalStateEffectList");
                    }
                    Log("FILTER " + ShortName(fullName) + " group=" + sweep.SweepCheckGroupID +
                        " filter=" + (int)sweep.HitCheckConf.ResultFilterType + effectDiag);
                }
                catch { }
                if (IsLysDragonOwner(owner) && IsEffectlessSweep(sweep))
                {
                    if (_lysNoEffectSkipLogged < 80)
                    {
                        _lysNoEffectSkipLogged++;
                        Log("SKIP LYS-NOEFFECT " + ShortName(fullName));
                    }
                    return;
                }
                int weaponIndex = -1;
                try { weaponIndex = sweep.WeaponIndex; } catch { }
                USkeletalMeshComponent weaponMesh = ResolveWeaponMesh(ownerActor, weaponIndex);
                if (weaponMesh != null && _weaponMeshLogged < 20)
                {
                    _weaponMeshLogged++;
                    Log("SWEEP WEAPON " + ShortName(fullName) + " wi=" + weaponIndex +
                        " mesh=" + ShortName(objname_safe(weaponMesh)) +
                        " owner=" + ShortName(objname_safe(ownerActor)));
                }
                ReadSweepShapes(fullName, sweep, mesh, world, dur, ownerChar, weaponMesh);
                return;
            }

            UObject obj = FindObjectSmart(addr, fullName);
            if (obj == null) { Log("NOT FOUND warn " + fullName); return; }
            object arrObj = GetMember(obj, "AttackWarnningCheckShape");
            FVector fixedOffset = default(FVector);
            object offObj = GetMember(obj, "AttackWarnningFixedLocalOffset");
            if (offObj != null) { try { fixedOffset = (FVector)offObj; } catch { } }
            List<FTransform> preWarn = ReadPreTransformList(GetMember(obj, "AttackWarnningCheckPreTransformMap"), "warn");
            int warnWeaponIndex = -1;
            object warnWiObj = GetMember(obj, "WeaponIndex");
            if (warnWiObj != null) { try { warnWeaponIndex = Convert.ToInt32(warnWiObj); } catch { } }
            USkeletalMeshComponent warnWeaponMesh = ResolveWeaponMesh(ownerActor, warnWeaponIndex);
            if (warnWeaponMesh != null && _weaponMeshLogged < 20)
            {
                _weaponMeshLogged++;
                Log("WARN WEAPON " + ShortName(fullName) + " wi=" + warnWeaponIndex +
                    " mesh=" + ShortName(objname_safe(warnWeaponMesh)) +
                    " owner=" + ShortName(objname_safe(ownerActor)));
            }
            ReadShapesObject(fullName, arrObj, mesh, world, true, dur, fixedOffset, preWarn, ownerChar, warnWeaponMesh);
            if (_monitorEnabled)
            {
                string dummy;
                int wc = CountWarningBindings(out dummy);
                Log("MON WARN ADD " + ShortName(fullName) + " duration=" + dur +
                    " warnCnt=" + wc + " bindings=" + Bindings.Count);
            }
        }

        private static List<FTransform> ReadPreTransformList(object mapObj, string tag)
        {
            try
            {
                IDictionary dict = mapObj as IDictionary;
                if (dict == null || dict.Count == 0) return null;
                object last = null;
                foreach (object v in dict.Values) last = v;
                if (last == null) return null;
                FieldInfo f = last.GetType().GetField("TransformList",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                List<FTransform> list = f == null ? null : f.GetValue(last) as List<FTransform>;
                Log("PRETRANS " + tag + " map=" + dict.Count + " n=" + (list == null ? -1 : list.Count));
                return list;
            }
            catch { return null; }
        }

        private static void ReadSweepShapes(string key, BANS_GSSweepCheck sweep, USkeletalMeshComponent mesh, UWorld world, int dur,
                                            ACharacter ownerChar, USkeletalMeshComponent weaponMesh)
        {
            try
            {
                TArrayReadWrite<FUStCheckShape> arr = sweep.SweepCheckShape;
                if (arr == null) { Log("sweep arr=null " + key); return; }
                List<FUStCheckShape> shapes = arr.ToList();
                if (shapes == null) return;
                int physicalBodyCount = 0;
                for (int i = 0; i < shapes.Count; i++)
                {
                    string sock = null;
                    try { sock = shapes[i].SocketName.ToString(); } catch { }
                    if (IsPhysicalBodySocket(sock)) physicalBodyCount++;
                }
                bool physicalBodyList = physicalBodyCount > 0;
                if (physicalBodyList && !_showBpod && _physBodySkipLogged < 80)
                {
                    _physBodySkipLogged++;
                    Log("SKIP PHYS-BODY SWEEP " + ShortName(key) + " total=" + shapes.Count + " pb=" + physicalBodyCount);
                }
                List<FTransform> pre = ReadPreTransformList(GetMember(sweep, "SweepCheckPreTransformMap"), "sweep");
                if (shapes.Count > MAX_SWEEP_SHAPES_PER_NOTIFY)
                    Log("SWEEP SHAPE TRUNC " + ShortName(key) + " total=" + shapes.Count + " keep=" + MAX_SWEEP_SHAPES_PER_NOTIFY);
                for (int i = 0; i < shapes.Count && i < MAX_SWEEP_SHAPES_PER_NOTIFY; i++)
                {
                    FUStCheckShape s = shapes[i];
                    USkeletalMeshComponent shapeMesh = null;
                    try { shapeMesh = s.SKComp; } catch { }
                    string socketName = null;
                    try { socketName = s.SocketName.ToString(); } catch { }
                    if (physicalBodyList && !_showBpod && IsPhysicalBodyListChild(socketName)) continue;
                    FVector? pp = (pre != null && i < pre.Count) ? pre[i].Translation : (FVector?)null;
                    AddShape(key, s.Radius, socketName, s.IsCapsuleShape, s.Scale, s.Rotation,
                             default(FVector), shapeMesh, mesh, world, false, dur, pp, weaponMesh);
                }
                // 同 WrapCheckShapeList：SweepCheckShapeExtend 里的 ID 还会额外生成若干
                // 球形状（WeaponIndex>=0 时同样挂到武器 Mesh 上）。
                try
                {
                    TArrayReadWrite<int> extArr = sweep.SweepCheckShapeExtend;
                    if (extArr != null)
                    {
                        List<int> ext = extArr.ToList();
                        if (ext != null && ext.Count > 0)
                        {
                            Type dbType = BGUFunctionLibraryCS_BgwType();
                            MethodInfo getDesc = dbType == null ? null :
                                dbType.GetMethod("GetSweepCheckDesc", BindingFlags.Public | BindingFlags.Static);
                            int extAdded = 0;
                            for (int i = 0; i < ext.Count && i < 16; i++)
                            {
                                object desc = null;
                                if (getDesc != null) { try { desc = getDesc.Invoke(null, new object[] { ext[i] }); } catch { } }
                                if (desc == null) continue;
                                object rObj = GetMember(desc, "Radius");
                                object snObj = GetMember(desc, "SocketName");
                                if (rObj == null || snObj == null) continue;
                                float r = 0f;
                                try { r = Convert.ToSingle(rObj, CultureInfo.InvariantCulture); } catch { }
                                string sn = snObj.ToString();
                                if (r <= 0.01f || string.IsNullOrEmpty(sn)) continue;
                                if (physicalBodyList && !_showBpod && IsPhysicalBodyListChild(sn)) continue;
                                AddShape(key + ":" + ext[i], r, sn, false, default(FVector), default(FVector),
                                         default(FVector), null, mesh, world, false, dur, null, weaponMesh);
                                extAdded++;
                            }
                            if (_weaponMeshLogged < 20 && extAdded > 0)
                            {
                                _weaponMeshLogged++;
                                Log("SWEEP EXTEND " + ShortName(key) + " count=" + extAdded);
                            }
                        }
                    }
                }
                catch { }
            }
            catch (Exception e) { Log("sweep read " + e.GetType().Name + ": " + e.Message); }
        }

        private static Type BGUFunctionLibraryCS_BgwType()
        {
            try { return typeof(BGUFunctionLibraryCS).Assembly.GetType("b1.BGW_GameDB"); }
            catch { return null; }
        }

        private static void ReadShapesObject(string key, object arrObj, USkeletalMeshComponent mesh, UWorld world, bool warning, int dur,
                                             FVector fixedOffset, List<FTransform> pre = null,
                                             ACharacter ownerChar = null, USkeletalMeshComponent weaponMesh = null)
        {
            try
            {
                if (arrObj == null) { Log("warn arr=null " + key); return; }
                IEnumerable list = arrObj as IEnumerable;
                if (list == null)
                {
                    MethodInfo toList = arrObj.GetType().GetMethod("ToList");
                    if (toList != null) list = toList.Invoke(arrObj, null) as IEnumerable;
                }
                if (list == null) { Log("warn not enumerable " + key); return; }

                List<object> shapeList = new List<object>();
                foreach (object so in list) shapeList.Add(so);
                int physicalBodyCount = 0;
                for (int i = 0; i < shapeList.Count; i++)
                {
                    object sn0 = GetField(shapeList[i].GetType(), shapeList[i], "SocketName");
                    if (IsPhysicalBodySocket(sn0 == null ? null : sn0.ToString())) physicalBodyCount++;
                }
                bool physicalBodyList = physicalBodyCount > 0;
                if (physicalBodyList && !_showBpod && _physBodySkipLogged < 80)
                {
                    _physBodySkipLogged++;
                    Log("SKIP PHYS-BODY WARN " + ShortName(key) + " total=" + shapeList.Count + " pb=" + physicalBodyCount);
                }

                int n = 0;
                int sourceIndex = 0;
                foreach (object shape in shapeList)
                {
                    if (n >= MAX_WARN_SHAPES_PER_NOTIFY)
                    {
                        Log("WARN SHAPE TRUNC " + ShortName(key) + " keep=" + MAX_WARN_SHAPES_PER_NOTIFY);
                        break;
                    }
                    int idx = sourceIndex++;
                    Type st = shape.GetType();
                    float radius = Convert.ToSingle(GetField(st, shape, "Radius"));
                    object sn = GetField(st, shape, "SocketName");
                    if (physicalBodyList && !_showBpod && IsPhysicalBodyListChild(sn == null ? null : sn.ToString())) continue;
                    bool capsule = false;
                    object capObj = GetField(st, shape, "IsCapsuleShape");
                    if (capObj != null) { try { capsule = Convert.ToBoolean(capObj); } catch { } }
                    FVector scale = new FVector();
                    object scObj = GetField(st, shape, "Scale");
                    if (scObj != null) { try { scale = (FVector)scObj; } catch { } }
                    FVector shapeRot = new FVector();
                    object rotObj = GetField(st, shape, "Rotation");
                    if (rotObj != null) { try { shapeRot = (FVector)rotObj; } catch { } }
                    USkeletalMeshComponent shapeMesh = null;
                    object smObj = GetField(st, shape, "SKComp");
                    if (smObj != null) { try { shapeMesh = smObj as USkeletalMeshComponent; } catch { } }
                    FVector? pp = (pre != null && idx < pre.Count) ? pre[idx].Translation : (FVector?)null;
                    AddShape(key, radius, sn == null ? "?" : sn.ToString(), capsule, scale, shapeRot,
                             fixedOffset, shapeMesh, mesh, world, warning, dur, pp, weaponMesh);
                    n++;
                }
                if (n == 0) Log("WARN EMPTY " + ShortName(key));
            }
            catch (Exception e) { Log("warn read " + e.GetType().Name + ": " + e.Message); }
        }

        private static object GetField(Type t, object obj, string name)
        {
            try
            {
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(obj);
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) return p.GetValue(obj, null);
            }
            catch { }
            return null;
        }

        private static bool HasSocketOrBone(USkeletalMeshComponent mesh, FName socket, out bool isBone)
        {
            isBone = false;
            if (mesh == null) return false;
            try { if (mesh.DoesSocketExist(socket)) return true; } catch { }
            // v1.9.0：BANS 的 SocketName 来自 GetSocketCompTransformByTime ->
            // Montage/Sequence_GetBoneTransformCS，Hit_Weapon_*/Hit_Axe_*/Hit_0* 这些名字是骨骼，
            // 不是 socket。只查 DoesSocketExist 会把整组黄框（有时蓝 warning）静默丢掉。
            try
            {
                if (mesh.GetBoneIndex(socket) >= 0)
                {
                    isBone = true;
                    return true;
                }
            }
            catch (Exception e)
            {
                if (!_boneIndexErrLogged)
                {
                    _boneIndexErrLogged = true;
                    Log("BONEIDX FAIL " + e.GetType().Name + ": " + e.Message);
                }
            }
            return false;
        }

        private static bool IsEnemyHitReactionKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            return key.IndexOf("_bh_", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("/Behit/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsBodyVolumeSocket(string socket)
        {
            if (string.IsNullOrEmpty(socket)) return false;
            if (socket.Equals("Root", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.Equals("BPOD", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.Equals("pelvis", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("PB_", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("Hit_Body", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("Hit_Head", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("Hit_Neck", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("Hit_Chest", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("bodypart_", StringComparison.OrdinalIgnoreCase)) return true;
            if (socket.StartsWith("spine", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsPhysicalBodySocket(string socket)
        {
            return !string.IsNullOrEmpty(socket)
                && socket.StartsWith("PB_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPhysicalBodyListChild(string socket)
        {
            if (string.IsNullOrEmpty(socket)) return false;
            return IsPhysicalBodySocket(socket)
                || socket.StartsWith("Hit_Body", StringComparison.OrdinalIgnoreCase);
        }

        private static string BoneMatches(USkinnedMeshComponent mesh, string socket, int max)
        {
            try
            {
                int n = mesh.GetNumBones();
                if (n <= 0) return "n=" + n;
                if (n > 5000) return "n=" + n + "(skip)";
                string prefix = socket;
                int us = socket.LastIndexOf('_');
                if (us > 0) prefix = socket.Substring(0, us);
                StringBuilder sb = new StringBuilder();
                int found = 0;
                for (int i = 0; i < n && found < max; i++)
                {
                    string bn = "";
                    try { bn = mesh.GetBoneName(i).ToString(); } catch { continue; }
                    if (bn.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (found > 0) sb.Append(',');
                        sb.Append(bn);
                        found++;
                    }
                }
                if (found == 0) return "n=" + n + " none";
                return "n=" + n + " " + sb.ToString();
            }
            catch (Exception e) { return "err:" + e.GetType().Name; }
        }

        // v1.9.1：Hit_Weapon_*/Hit_0* 既不是 socket 也不是 mesh 骨骼时，打一次组件清单。
        // 目的：确认它们到底在哪个 mesh / child actor / 静态武器上，再决定是否走动画骨骼 transform。
        private static void LogMissingSocketDiag(string key, string socket, float radius,
            USkeletalMeshComponent shapeMesh, USkeletalMeshComponent ownerMesh, USkeletalMeshComponent curMesh)
        {
            if (_missingDiagCount >= 80) return;
            string tag = ShortName(key) + "|" + socket;
            if (!_missingDiagSeen.Add(tag)) return;
            _missingDiagCount++;
            try
            {
                Log("MISS DIAG " + ShortName(key) + " sock=" + socket +
                    " r=" + radius.ToString("F0", CultureInfo.InvariantCulture) +
                    " shapeMesh=" + (shapeMesh == null ? "-" : ShortName(objname_safe(shapeMesh))) +
                    " ownerMesh=" + (ownerMesh == null ? "-" : ShortName(objname_safe(ownerMesh))) +
                    " curMesh=" + (curMesh == null ? "-" : ShortName(objname_safe(curMesh))));
                AActor ownerActor = null;
                if (curMesh != null) ownerActor = curMesh.GetOwner();
                if (ownerActor == null && ownerMesh != null) ownerActor = ownerMesh.GetOwner();
                if (ownerActor == null && shapeMesh != null) ownerActor = shapeMesh.GetOwner();
                if (ownerActor == null) return;
                List<UActorComponent> comps = GetActorComponents(ownerActor);
                Log("MISS ACTOR " + ShortName(objname_safe(ownerActor)) + " comps=" + comps.Count);
                FName fname = new FName(socket);
                for (int i = 0; i < comps.Count; i++)
                {
                    UActorComponent c = comps[i];
                    USkinnedMeshComponent sk = c as USkinnedMeshComponent;
                    if (sk != null)
                    {
                        int nb = -1;
                        bool hasS = false;
                        int bi = -2;
                        try { nb = sk.GetNumBones(); } catch { }
                        try { hasS = sk.DoesSocketExist(fname); } catch { }
                        try { bi = sk.GetBoneIndex(fname); } catch { }
                        Log("MISS SK #" + i + " " + ShortName(objname_safe(sk)) +
                            " bones=" + nb + " sock=" + (hasS ? 1 : 0) + " boneIdx=" + bi +
                            " matches=" + BoneMatches(sk, socket, 6));
                        continue;
                    }
                    USceneComponent sc = c as USceneComponent;
                    if (sc != null)
                    {
                        bool hasS = false;
                        try { hasS = sc.DoesSocketExist(fname); } catch { }
                        if (hasS) Log("MISS SCENE SOCKET #" + i + " " + ShortName(objname_safe(sc)));
                    }
                }
                // 只在前几条缺失上扫附近 actor，防止把可能挂在武器 actor / child actor 上的
                // Hit_Weapon_* 漏掉；每帧不做，也不在正常路径做。
                if (_missingDiagCount <= 4)
                {
                    FVector ol;
                    try { ol = ownerActor.GetActorLocation(); } catch { ol = default(FVector); }
                    int actors = 0;
                    TObjectIterator<AActor> all = UObject.GetObjects<AActor>(
                        EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                    foreach (AActor a in all)
                    {
                        if (a == null || a.IsPendingKill || a == ownerActor) continue;
                        FVector al;
                        try { al = a.GetActorLocation(); } catch { continue; }
                        float dx = (float)(al.mX - ol.mX);
                        float dy = (float)(al.mY - ol.mY);
                        float dz = (float)(al.mZ - ol.mZ);
                        if (dx * dx + dy * dy + dz * dz > 2000f * 2000f) continue;
                        actors++;
                        List<UActorComponent> acs2 = GetActorComponents(a);
                        for (int j = 0; j < acs2.Count; j++)
                        {
                            USkinnedMeshComponent sk2 = acs2[j] as USkinnedMeshComponent;
                            if (sk2 != null)
                            {
                                bool hasSocket2 = false;
                                int boneIdx2 = -2;
                                try { hasSocket2 = sk2.DoesSocketExist(fname); } catch { }
                                try { boneIdx2 = sk2.GetBoneIndex(fname); } catch { }
                                if (hasSocket2 || boneIdx2 >= 0)
                                    Log("MISS NEAR ACTOR " + ShortName(objname_safe(a)) +
                                        " comp=" + ShortName(objname_safe(sk2)) +
                                        " sock=" + (hasSocket2 ? 1 : 0) + " boneIdx=" + boneIdx2 +
                                        " matches=" + BoneMatches(sk2, socket, 6));
                            }
                            else
                            {
                                USceneComponent sc2 = acs2[j] as USceneComponent;
                                if (sc2 == null) continue;
                                bool hasSocket2 = false;
                                try { hasSocket2 = sc2.DoesSocketExist(fname); } catch { }
                                if (hasSocket2)
                                    Log("MISS NEAR ACTOR " + ShortName(objname_safe(a)) +
                                        " scene=" + ShortName(objname_safe(sc2)));
                            }
                        }
                    }
                    Log("MISS NEAR SCAN actors=" + actors + " sock=" + socket);
                }
                // 这些名字如果不是 mesh 上的 socket/bone，游戏实际用 Montage_GetBoneTransform
                // 从动画骨骼取位置。这里试一次动画解析，确认它是否认得这个名字。
                try
                {
                    ACharacter ach = ownerActor as ACharacter;
                    UAnimMontage cm = ach != null ? ach.GetCurrentMontage() : null;
                    UAnimInstance ai = ownerMesh != null ? ownerMesh.GetAnimInstance() : null;
                    if (cm != null && ai != null)
                    {
                        float pos = ai.Montage_GetPosition(cm);
                        FTransform tr = UGSE_AnimFuncLib.Montage_GetBoneRelativeTransformCS(
                            cm, pos, fname, default(FName), false);
                        Log("MISS ANIM montage=" + ShortName(objname_safe(cm)) +
                            " pos=" + pos.ToString("F3", CultureInfo.InvariantCulture) +
                            " loc=" + Fmt(tr.Translation) + " sock=" + socket);
                    }
                    else
                    {
                        Log("MISS ANIM unavailable char=" + (ach != null ? 1 : 0) +
                            " montage=" + (cm != null ? 1 : 0) + " animInst=" + (ai != null ? 1 : 0));
                    }
                }
                catch (Exception e) { Log("MISS ANIM ERR " + e.GetType().Name + ": " + e.Message); }
            }
            catch (Exception e) { Log("MISS DIAG ERR " + e.GetType().Name + ": " + e.Message); }
        }

        // v1.12.8：黄眉实机日志（monitor.on）确认 Root 大球不能一律当触发器跳过。
        //   - 75xiao / 45xiao1（吼叫投技）：真正命中链给的是 Root r=99999 的 sweep，
        //     附带 38009999（before/after 条件效果）；玩家确实被命中，却原来被这里吞掉。
        //   - Ct_02（金身吼叫）：真正命中是 Root r=6000、effects=38002101 的 sweep；
        //     同招 r=99999 的大球没有该命中效果，仍按原规则跳过，避免把辅助球画出来。
        // 只放行黄眉这两个已由实机日志确认的家族；其它 Boss 的 Root 大球策略不变。
        private static bool IsYellowbrowRootAttackSweep(string key, float radius)
        {
            if (string.IsNullOrEmpty(key)) return false;
            const string prefix = "AM_LYS_HuangMei_03_";
            int start = key.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return false;
            int nameStart = start + prefix.Length;
            int dot = key.IndexOf('.', nameStart);
            string montage = dot > nameStart ? key.Substring(nameStart, dot - nameStart)
                                             : key.Substring(nameStart);
            if (montage.IndexOf("xiao", StringComparison.OrdinalIgnoreCase) >= 0)
                return radius >= 90000f;
            return string.Equals(montage, "Ct_02", StringComparison.OrdinalIgnoreCase)
                && radius >= 3000f && radius <= 6000f;
        }

        private static void AddShape(string key, float radius, string socket, bool capsule, FVector scale,
                                      FVector shapeRot, FVector fixedOffset,
                                      USkeletalMeshComponent shapeMesh, USkeletalMeshComponent ownerMesh,
                                      UWorld world, bool warning, int dur, FVector? prePos = null,
                                      USkeletalMeshComponent fallbackMesh = null)
        {
            if (world == null) return;
            if (radius < 0f) radius = -radius;
            // BANS shape 的类型只有 SphereShape(2)/CapsuleShape(3)，由 IsCapsuleShape 决定；
            // Scale=(1,1,1) 是 warning 数据里的默认值，不是 1cm 盒子尺寸。
            // 之前把非零 Scale 当 Box 用，PD_* 的闪身判定框全被画成 1cm 小盒子而看不见。
            bool isBox = !warning && !capsule &&
                (Math.Abs(scale.mX) > 0.01f || Math.Abs(scale.mY) > 0.01f || Math.Abs(scale.mZ) > 0.01f);
            if (!isBox && !capsule && radius <= 0.01f) return;
            if (!_showBpod && IsPhysicalBodySocket(socket))
            {
                if (_physBodySkipLogged < 80)
                {
                    _physBodySkipLogged++;
                    Log("SKIP PB-BODY " + ShortName(key) + " sock=" + socket);
                }
                return;
            }
            if (!warning)
            {
                // 幽魂等怪在 JieZhan/接战 montage 里用 Root 上 r=4000/10000 的 sweep 做触发器；
                // 它不是攻击判定。别把它画成满屏黄十字（仅过滤非 warning，蓝框预警不动）。
                if (!string.IsNullOrEmpty(socket) && socket.Equals("Root", StringComparison.OrdinalIgnoreCase)
                    && radius >= 3000f && !IsYellowbrowRootAttackSweep(key, radius))
                {
                    if (_shapeSkipLogged < 40)
                    {
                        _shapeSkipLogged++;
                        Log("SKIP GIANT-ROOT " + ShortName(key) + " r=" + radius.ToString("F0", CultureInfo.InvariantCulture));
                    }
                    return;
                }
                // 敌人被击/踉跄 montage 里的 Hit_Head/Hit_Body 等是身体碰撞体积，不是出招框；
                // 只在 _bh_/Behit montage 里过滤，攻击 montage 的 Hit_Body 攻击判定框保持现状。
                if (!_showBpod && IsEnemyHitReactionKey(key) && IsBodyVolumeSocket(socket))
                {
                    if (_shapeSkipLogged < 40)
                    {
                        _shapeSkipLogged++;
                        Log("SKIP ENEMY-BH " + ShortName(key) + " sock=" + socket);
                    }
                    return;
                }
            }

            USkeletalMeshComponent mesh = null;
            if (shapeMesh != null && shapeMesh.IsValidLowLevel()) mesh = shapeMesh;
            if (mesh == null) mesh = ownerMesh;
            if (mesh == null) { Log("  shape no mesh key=" + key); return; }
            if (string.IsNullOrEmpty(socket) || socket == "?" || socket == "None")
            {
                Log("  shape no socket key=" + key + " r=" + radius);
                return;
            }

            FName fname = new FName(socket);
            bool exists = false;
            bool boneOnly = false;
            exists = HasSocketOrBone(mesh, fname, out boneOnly);
            if (!exists && ownerMesh != null && ownerMesh != mesh)
            {
                mesh = ownerMesh;
                exists = HasSocketOrBone(mesh, fname, out boneOnly);
            }
            if (!exists)
            {
                // v1.8.6：部分 warning/判定 socket 挂在 Boss 的武器/其它 SkeletalMesh 上，
                // 而 NotifyParam.MeshComp 只给 CharacterMesh0。在这里按 owner 的全部骨骼 Mesh 兜底找一次。
                try
                {
                    AActor ownerActor = mesh.GetOwner();
                    if (ownerActor != null)
                    {
                        List<UActorComponent> acs = GetActorComponents(ownerActor);
                        for (int i = 0; i < acs.Count; i++)
                        {
                            USkeletalMeshComponent other = acs[i] as USkeletalMeshComponent;
                            if (other == null || other == mesh) continue;
                            bool has = false;
                            bool otherBone = false;
                            try { has = other.IsValidLowLevel() && HasSocketOrBone(other, fname, out otherBone); } catch { }
                            if (!has) continue;
                            mesh = other;
                            exists = true;
                            boneOnly = otherBone;
                            _socketFallbackCount++;
                            if (_socketFallbackCount <= 10)
                                Log("SOCKET FALLBACK " + ShortName(key) + " sock=" + socket + " mesh=" + ShortName(objname_safe(other)));
                            break;
                        }
                    }
                }
                catch { }
            }
            if (!exists && fallbackMesh != null && fallbackMesh != mesh)
            {
                bool fbBone = false;
                bool fbHas = false;
                try { fbHas = fallbackMesh.IsValidLowLevel() && HasSocketOrBone(fallbackMesh, fname, out fbBone); } catch { }
                if (fbHas)
                {
                    mesh = fallbackMesh;
                    exists = true;
                    boneOnly = fbBone;
                    _socketFallbackCount++;
                    if (_socketFallbackCount <= 10)
                        Log("SOCKET FALLBACK WEAPON " + ShortName(key) + " sock=" + socket +
                            " mesh=" + ShortName(objname_safe(fallbackMesh)));
                }
            }
            if (!exists)
            {
                Log("  socket missing key=" + key + " socket=" + socket);
                LogMissingSocketDiag(key, socket, radius, shapeMesh, ownerMesh, mesh);
                return;
            }
            if (boneOnly)
            {
                _boneFallbackCount++;
                if (_boneFallbackCount <= 20)
                    Log("BONE FALLBACK " + ShortName(key) + " sock=" + socket + " mesh=" + ShortName(objname_safe(mesh)));
            }

            // v1.8.9：PD_ 实际出现在 AttackWarnningCheckShape 里，是游戏用于蓝框判定/开精闪窗口
            // 的 shape（部分黑熊招只有 PD_ shape）。v1.5.4 曾把它当预览跳过，导致这些招没有蓝框；
            // 现在 warning 的 PD_ shape 必须照常画。只对非 warning 保留旧的跳过，避免身体伤害框误显示。
            if (!warning && socket.StartsWith("PD_", StringComparison.Ordinal))
            {
                if (_bpodSkipLogged < 20)
                {
                    _bpodSkipLogged++;
                    Log("SKIP PD " + ShortName(key) + " sock=" + socket);
                }
                return;
            }

            // v1.5.3：只对黑熊精（GYCY_Xiong）隐藏 BPOD 大球；
            // 其它 Boss 的 BPOD/大球一律不动。Ctrl+Num4 可临时打开。
            // v1.8.9：只过滤非 warning（黄）；蓝 warning 即使挂在 BPOD 也不能被隐藏。
            bool isBearBoss = key != null && key.IndexOf("GYCY_Xiong", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!_showBpod && !warning && isBearBoss && socket == "BPOD" && radius >= 500f)
            {
                if (_bpodSkipLogged < 20)
                {
                    _bpodSkipLogged++;
                    Log("SKIP BEAR-BPOD " + ShortName(key) + " r=" + (int)radius);
                }
                return;
            }

            // 游戏缓存的动画时间点 transform（pre）：球直接用这个位置，和判定同源
            if (prePos.HasValue && !capsule
                && Math.Abs(scale.mX) < 0.01f && Math.Abs(scale.mY) < 0.01f && Math.Abs(scale.mZ) < 0.01f)
            {
                Log("SHAPE-PRE " + ShortName(key) + " sock=" + socket +
                    " r=" + radius.ToString("F1", CultureInfo.InvariantCulture) + " pos=" + Fmt(prePos.Value));
                AddWorldSphere(key, prePos.Value, radius, world, warning, dur, SPHERE_SEGMENTS, true);
                return;
            }

            if (Bindings.Count < 4000)
            {
                Log("SHAPE " + ShortName(key) + " sock=" + socket +
                    " r=" + radius.ToString("F1", CultureInfo.InvariantCulture) +
                    " scale=" + scale.mX.ToString("F1", CultureInfo.InvariantCulture) + "," +
                    scale.mY.ToString("F1", CultureInfo.InvariantCulture) + "," +
                    scale.mZ.ToString("F1", CultureInfo.InvariantCulture) +
                    " rot=" + shapeRot.mX.ToString("F1", CultureInfo.InvariantCulture) + "," +
                    shapeRot.mY.ToString("F1", CultureInfo.InvariantCulture) + "," +
                    shapeRot.mZ.ToString("F1", CultureInfo.InvariantCulture) +
                    " shapeMesh=" + (shapeMesh == null ? "-" : ShortName(objname_safe(shapeMesh))) +
                    " mesh=" + ShortName(objname_safe(mesh)) +
                    " cap=" + capsule);
            }

            // 身体类 socket（BPOD/pelvis/Hit_Body/Root）诊断：
            // v1.1 起默认按 socket 原值画（BODY_ANCHOR=0），不再偷偷用 bounds 中心平移——
            // 之前的“校正”会把球画到空地/树上，而且掩盖了 socket 到底在哪。
            // 需要对比时把 BODY_ANCHOR 改成 1（actor 中心）或 2（bounds 中心）重编译。
            if (!isBox && !capsule)
            {
                bool bodySocket = socket == "BPOD" || socket == "pelvis" || socket == "Root"
                    || socket.StartsWith("Hit_Body", StringComparison.Ordinal)
                    || socket.StartsWith("spine", StringComparison.OrdinalIgnoreCase);
                if (bodySocket)
                {
                    try
                    {
                        AActor owner = mesh.GetOwner();
                        FVector sl = mesh.GetSocketLocation(fname);
                        FVector al = sl;
                        FVector bo = sl;
                        if (owner != null)
                        {
                            try { al = owner.GetActorLocation(); } catch { }
                            try { FVector be = default(FVector); owner.GetActorBounds(false, out bo, out be, false); } catch { }
                        }
                        Log("BODYANCHOR " + ShortName(key) + " sock=" + socket +
                            " sockLoc=" + Fmt(sl) + " actorLoc=" + Fmt(al) + " bounds=" + Fmt(bo) +
                            " mesh=" + ShortName(objname_safe(mesh)) +
                            " meshVis=" + (mesh.IsVisible() ? 1 : 0) +
                            " owner=" + ShortName(objname_safe(owner)) +
                            " mode=" + BODY_ANCHOR);
                        if (BODY_ANCHOR == 1)
                        {
                            fixedOffset.mX += al.mX - sl.mX;
                            fixedOffset.mY += al.mY - sl.mY;
                            fixedOffset.mZ += al.mZ - sl.mZ;
                        }
                        else if (BODY_ANCHOR == 2)
                        {
                            fixedOffset.mX += bo.mX - sl.mX;
                            fixedOffset.mY += bo.mY - sl.mY;
                            fixedOffset.mZ += bo.mZ - sl.mZ;
                        }
                    }
                    catch { }
                }
            }

            int segs = warning ? 12 : SPHERE_SEGMENTS;
            if (isBox) AddSocketBox(key, mesh, fname, radius, scale, shapeRot, fixedOffset, world, warning, dur);
            else if (capsule) AddSocketCapsule(key, mesh, fname, radius, scale, shapeRot, fixedOffset, world, warning, dur, segs);
            else AddSocketSphere(key, mesh, fname, radius, fixedOffset, world, warning, dur, segs);
        }

        private static FVector RotateByRot(FRotator rot, FVector v)
        {
            FVector r = UMathLibrary.GetRightVector(rot);
            FVector f = UMathLibrary.GetForwardVector(rot);
            FVector u = UMathLibrary.GetUpVector(rot);
            return new FVector
            {
                mX = f.mX * v.mX + r.mX * v.mY + u.mX * v.mZ,
                mY = f.mY * v.mX + r.mY * v.mY + u.mY * v.mZ,
                mZ = f.mZ * v.mX + r.mZ * v.mY + u.mZ * v.mZ
            };
        }

        // v1.23（公开 0.856）：从游戏 BUS_SweepCheckHitComp 的 IL 取同一个公式。
        // 攻击预警（蓝）走 AttackWarnningCheck：shape.Rotation 的 X/Y/Z 是依次绕
        // 当前 Socket 局部 X/Y/Z 轴旋转的角度（度），组合在 Socket 世界四元数右侧。
        // 普通 sweep 的盒/胶囊走 SingleSweepCheck：shape.Rotation 当作方向向量，
        // 用 ToOrientationQuat 后同样右乘 Socket 世界四元数。
        // 旧实现把 X/Y/Z 错塞进 FRotator 的 Pitch/Yaw/Roll，且只在创建时算一次，
        // 所以 (0,90,0) 被绕 Z 轴转（胶囊长轴仍在竖直 Z），横劈必然垂直于刀。
        private static FQuat ComposeShapeRotation(FQuat socketWorld, FVector shapeRot, bool warningShape)
        {
            if (warningShape)
            {
                const double deg2rad = Math.PI / 180.0;
                FQuat q = socketWorld;
                q = q * new FQuat(new FVector { mX = 1.0, mY = 0.0, mZ = 0.0 }, shapeRot.mX * deg2rad);
                q = q * new FQuat(new FVector { mX = 0.0, mY = 1.0, mZ = 0.0 }, shapeRot.mY * deg2rad);
                q = q * new FQuat(new FVector { mX = 0.0, mY = 0.0, mZ = 1.0 }, shapeRot.mZ * deg2rad);
                return q;
            }
            try { return socketWorld * shapeRot.ToOrientationQuat(); }
            catch { return socketWorld; }
        }

        private static SocketPose CreateSocketPose(string key, USkeletalMeshComponent mesh, FName socket,
                                                   FVector shapeRot, bool warning)
        {
            SocketPose pose = new SocketPose();
            pose.Mesh = mesh;
            pose.Socket = socket;
            pose.ShapeRot = shapeRot;
            pose.WarningShape = warning;
            if (!pose.Refresh(0))
            {
                if (!_socketPoseFailLogged)
                {
                    _socketPoseFailLogged = true;
                    Log("SOCKPOSE FAIL " + ShortName(key) + " sock=" + socket);
                }
                return null;
            }
            if (_monitorEnabled && warning && _socketPoseDiagCount < 40)
            {
                _socketPoseDiagCount++;
                FQuat q = pose.ShapeRotation;
                FVector ax = q.RotateVector(new FVector { mX = 1.0, mY = 0.0, mZ = 0.0 });
                FVector ay = q.RotateVector(new FVector { mX = 0.0, mY = 1.0, mZ = 0.0 });
                FVector az = q.RotateVector(new FVector { mX = 0.0, mY = 0.0, mZ = 1.0 });
                Log("SOCKPOSE " + ShortName(key) + " sock=" + socket +
                    " mode=" + (warning ? "warn" : "sweep") +
                    " shapeRot=" + Fmt(shapeRot) + " loc=" + Fmt(pose.Location) +
                    " axisX=" + Fmt(ax) + " axisY=" + Fmt(ay) + " axisZ=" + Fmt(az));
            }
            return pose;
        }

        private static void AddSocketSphere(string key, USkeletalMeshComponent mesh, FName socket, float radius,
                                             FVector fixedOffset, UWorld world, bool warning, int dur, int segments)
        {
            if (radius <= 0f) return;
            for (int plane = 0; plane < 3; plane++)
            {
                for (int i = 0; i < segments; i++)
                {
                    double a0 = Math.PI * 2.0 * i / segments;
                    double a1 = Math.PI * 2.0 * (i + 1) / segments;
                    AddSocketLine(key, mesh, socket, AddVec(RingPoint(plane, radius, a0), fixedOffset),
                                  AddVec(RingPoint(plane, radius, a1), fixedOffset), world, warning, dur, 1.4f);
                }
            }
        }

        private static void AddSocketBox(string key, USkeletalMeshComponent mesh, FName socket, float radius,
                                          FVector scale, FVector shapeRot, FVector fixedOffset,
                                          UWorld world, bool warning, int dur, FVector? prePos = null)
        {
            float hx = (float)Math.Abs(scale.mX) > 0.01f ? (float)Math.Abs(scale.mX) : radius;
            float hy = (float)Math.Abs(scale.mY) > 0.01f ? (float)Math.Abs(scale.mY) : radius;
            float hz = (float)Math.Abs(scale.mZ) > 0.01f ? (float)Math.Abs(scale.mZ) : radius;
            SocketPose pose = CreateSocketPose(key, mesh, socket, shapeRot, warning);
            if (pose == null) return;
            FVector[] c = new FVector[8];
            int idx = 0;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        FVector local = new FVector { mX = ix * hx, mY = iy * hy, mZ = iz * hz };
                        // 只存局部角点（含 fixedOffset）；世界朝向由共享 Pose 每帧重算。
                        c[idx++] = AddVec(local, fixedOffset);
                    }
            int[,] edges = new int[,] {
                {0,1},{1,3},{3,2},{2,0},
                {4,5},{5,7},{7,6},{6,4},
                {0,4},{1,5},{2,6},{3,7}
            };
            for (int i = 0; i < edges.GetLength(0); i++)
                AddSocketRotatedLine(key, pose, c[edges[i, 0]], c[edges[i, 1]], world, warning, dur, 1.3f);
        }

        private static void AddSocketCapsule(string key, USkeletalMeshComponent mesh, FName socket, float radius,
                                              FVector scale, FVector shapeRot, FVector fixedOffset,
                                              UWorld world, bool warning, int dur, int segments)
        {
            // v0.852：夜叉王部分 CapsuleShape 的 r=0，真实尺寸在 Scale=(半径X, 半径Y, 半高Z)。
            // 旧代码只用 radius 画环，24 段全是零长度（WIDGET FAIL），只剩几根轴向线，
            // 看起来就是“蓝框漏了/只剩几条怪线”。取 Radius 与 XY Scale 的最大值即可兼容两种写法。
            float ringRadius = radius;
            float sx = (float)Math.Abs(scale.mX);
            float sy = (float)Math.Abs(scale.mY);
            if (sx > ringRadius) ringRadius = sx;
            if (sy > ringRadius) ringRadius = sy;
            float half = (float)Math.Abs(scale.mZ);
            if (half < ringRadius) half = ringRadius;
            if (half <= ringRadius + 0.5f)
            {
                AddSocketSphere(key, mesh, socket, ringRadius, fixedOffset, world, warning, dur, segments);
                return;
            }
            SocketPose pose = CreateSocketPose(key, mesh, socket, shapeRot, warning);
            if (pose == null) return;
            for (int i = 0; i < segments; i++)
            {
                double a0 = Math.PI * 2.0 * i / segments;
                double a1 = Math.PI * 2.0 * (i + 1) / segments;
                for (int s = -1; s <= 1; s += 2)
                {
                    FVector p0 = new FVector { mX = (float)Math.Cos(a0) * ringRadius, mY = (float)Math.Sin(a0) * ringRadius, mZ = s * half };
                    FVector p1 = new FVector { mX = (float)Math.Cos(a1) * ringRadius, mY = (float)Math.Sin(a1) * ringRadius, mZ = s * half };
                    AddSocketRotatedLine(key, pose, AddVec(p0, fixedOffset), AddVec(p1, fixedOffset),
                                        world, warning, dur, 1.3f);
                }
            }
            double[] ang = new double[] { 0, Math.PI * 0.5, Math.PI, Math.PI * 1.5 };
            for (int i = 0; i < ang.Length; i++)
            {
                FVector a = new FVector { mX = (float)Math.Cos(ang[i]) * ringRadius, mY = (float)Math.Sin(ang[i]) * ringRadius, mZ = -half };
                FVector b = new FVector { mX = a.mX, mY = a.mY, mZ = half };
                AddSocketRotatedLine(key, pose, AddVec(a, fixedOffset), AddVec(b, fixedOffset),
                                    world, warning, dur, 1.3f);
            }
        }

        private static void AddSocketRotatedLine(string key, SocketPose pose, FVector localA, FVector localB,
                                                 UWorld world, bool warning, int dur, float thick)
        {
            try
            {
                FQuat q = pose.ShapeRotation;
                FVector oa = q.RotateVector(localA);
                FVector ob = q.RotateVector(localB);
                FVector c = pose.Location;
                FVector pa = new FVector { mX = c.mX + oa.mX, mY = c.mY + oa.mY, mZ = c.mZ + oa.mZ };
                FVector pb = new FVector { mX = c.mX + ob.mX, mY = c.mY + ob.mY, mZ = c.mZ + ob.mZ };
                Binding b = AddLinePair(key, pa, pb, world, warning, dur, thick, pose.Mesh, pose.Socket,
                                        localA, localB, null, false, false);
                if (b != null)
                {
                    // UseSocket 分支发现 Pose 后：OffA/OffB 是局部量，按当前帧 ShapeRotation 重转。
                    b.Pose = pose;
                }
            }
            catch (Exception e)
            {
                if (warning && _monitorEnabled && _warnLineFailCount < 30)
                {
                    _warnLineFailCount++;
                    Log("WARN LINE FAIL " + ShortName(key) + " sock=" + pose.Socket +
                        " " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static void AddSocketLine(string key, USkeletalMeshComponent mesh, FName socket, FVector offA, FVector offB,
                                           UWorld world, bool warning, int dur, float thick)
        {
            try
            {
                FVector c = mesh.GetSocketLocation(socket);
                FVector pa = new FVector { mX = c.mX + offA.mX, mY = c.mY + offA.mY, mZ = c.mZ + offA.mZ };
                FVector pb = new FVector { mX = c.mX + offB.mX, mY = c.mY + offB.mY, mZ = c.mZ + offB.mZ };
                AddLinePair(key, pa, pb, world, warning, dur, thick, mesh, socket, offA, offB, null, false, false);
            }
            catch (Exception e)
            {
                if (warning && _monitorEnabled && _warnLineFailCount < 30)
                {
                    _warnLineFailCount++;
                    Log("WARN LINE FAIL " + ShortName(key) + " sock=" + socket +
                        " " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static void AddCompLine(string key, USceneComponent comp, FVector offA, FVector offB,
                                         UWorld world, bool warning, int dur, float thick, bool never, bool local,
                                         bool scaleLocal = false)
        {
            FVector c;
            FRotator rot = default(FRotator);
            FVector scale = new FVector { mX = 1f, mY = 1f, mZ = 1f };
            try
            {
                c = comp.GetWorldLocation();
                if (local) rot = comp.GetWorldRotation();
                if (local && scaleLocal) scale = comp.GetWorldScale();
            }
            catch { return; }
            FVector oa = (local && scaleLocal)
                ? new FVector { mX = offA.mX * scale.mX, mY = offA.mY * scale.mY, mZ = offA.mZ * scale.mZ }
                : offA;
            FVector ob = (local && scaleLocal)
                ? new FVector { mX = offB.mX * scale.mX, mY = offB.mY * scale.mY, mZ = offB.mZ * scale.mZ }
                : offB;
            FVector a = local ? RotateByRot(rot, oa) : oa;
            FVector b = local ? RotateByRot(rot, ob) : ob;
            FVector pa = new FVector { mX = c.mX + a.mX, mY = c.mY + a.mY, mZ = c.mZ + a.mZ };
            FVector pb = new FVector { mX = c.mX + b.mX, mY = c.mY + b.mY, mZ = c.mZ + b.mZ };
            AddLinePair(key, pa, pb, world, warning, dur, thick, null, default(FName), offA, offB, comp, true, never);
            if (local && Bindings.Count > 0)
            {
                Binding last = Bindings[Bindings.Count - 1];
                if (last != null && last.Key == key)
                {
                    last.LocalComp = true;
                    last.ScaleLocal = scaleLocal;
                }
            }
        }

        private static void AddWorldLine(string key, FVector a, FVector b, UWorld world, bool warning, int dur, float thick, bool never)
        {
            AddLinePair(key, a, b, world, warning, dur, thick, null, default(FName), default(FVector), default(FVector), null, false, never);
        }

        // 黄眉电裂缝：MF_LYS_HuangMei_03_B1305。它是持续到 actor 失效的独立地面攻击场，
        // 不提供闪身（dodgeWarn=0），只应按黄框留在屏幕上。它比随后出现的预警早得多，
        // 若按“最旧黄框”淘汰，会在裂缝本体仍存在时把它的线全删掉。
        private static bool IsProtectedGroundCrackBinding(Binding b)
        {
            return b != null && !string.IsNullOrEmpty(b.Key)
                && b.Key.IndexOf("MF_LYS_HuangMei_03_B1305_C_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryEvictOneDamageBinding()
        {
            for (int i = 0; i < Bindings.Count; i++)
            {
                Binding b = Bindings[i];
                if (b == null || b.Warning || IsProtectedGroundCrackBinding(b)) continue;
                RemoveAt(i);
                return true;
            }
            return false;
        }

        private static Binding AddLinePair(string key, FVector pa, FVector pb, UWorld world, bool warning, int dur, float thick,
                                         USkeletalMeshComponent mesh, FName socket, FVector offA, FVector offB,
                                         USceneComponent comp, bool useComp, bool never, int tailMs = 150,
                                         int growMs = 0, int fadeMs = 0, bool alwaysShow = false)
        {
            if (world == null) return null;
            if (!alwaysShow && warning && !_showWarn)
            {
                if (_monitorEnabled && _warnSkipShowCount < 20)
                {
                    _warnSkipShowCount++;
                    Log("WARN SKIP showWarn=0 key=" + ShortName(key));
                }
                return null;
            }
            if (!alwaysShow && !warning && !_showDamage) return null;
            if (Bindings.Count >= MAX_BINDINGS)
            {
                if (warning)
                {
                    // v1.8.6：warning 优先。黄 damage 不能把蓝 warning 挤出容量。
                    if (TryEvictOneDamageBinding())
                    {
                        _warnEvicted++;
                        if (_warnEvicted == 1 || (_warnEvicted % 200) == 0)
                            Log("EVICT damage for warning " + ShortName(key) + " evicted=" + _warnEvicted);
                    }
                    else
                    {
                        _shapesSkipped++;
                        _warnDropped++;
                        if (_warnDropped == 1 || (_warnDropped % 100) == 0)
                            Log("WARN LIMIT dropped " + ShortName(key) + " bindings=" + Bindings.Count + " dropped=" + _warnDropped);
                        return null;
                    }
                }
                else
                {
                    _shapesSkipped++;
                    if (!_widgetLimitLogged)
                    {
                        _widgetLimitLogged = true;
                        Log("BINDING LIMIT " + MAX_BINDINGS + " reached, skip new damage shapes");
                    }
                    return null;
                }
            }
            FVector2D a, e;
            bool segVisible = HitboxWidgetFactory.ProjectSegmentToCanvas(world, pa, pb, out a, out e);
            if (!segVisible)
            {
                // 出生在屏幕外也要先建控件；UpdateBindings 会在进入视野后显示。
                a = new FVector2D { mX = 0, mY = 0 };
                e = new FVector2D { mX = 1, mY = 0 };
            }

            FLinearColor coreC = warning ? BlueCoreFlash : OrangeCoreFlash;
            FLinearColor glowNearC = warning ? BlueHaloFlash : OrangeHaloFlash;
            FLinearColor glowMidC = warning ? BlueHalo : OrangeHalo;
            FLinearColor glowFarC = warning ? BlueHaloFar : OrangeHaloFar;
            glowNearC.A = 0.58f;
            glowMidC.A = 0.30f;
            glowFarC.A = 0.14f;
            // v1.7：core + 3 层发光 = 4 个控件/线；层数不够时只会少画外圈，不影响核心
            UBorder glow3Box = HitboxWidgetFactory.TryCreateCanvasLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(3f, thick * 7.8f), glowFarC);
            UBorder glow2Box = HitboxWidgetFactory.TryCreateCanvasLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(2f, thick * 4.2f), glowMidC);
            UBorder glowBox = HitboxWidgetFactory.TryCreateCanvasLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(1.2f, thick * 2.1f), glowNearC);
            UBorder core = HitboxWidgetFactory.TryCreateCanvasLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(0.55f, thick), coreC);
            if (core == null)
            {
                // 控件到上限/画布丢失时把已经借出来的发光层还回池子，避免池子被借空
                _widgetFailCount++;
                if (_widgetFailCount <= 5 || (_widgetFailCount % 200) == 0)
                    Log("WIDGET FAIL key=" + ShortName(key) + " warn=" + (warning ? 1 : 0) +
                        " live=" + HitboxWidgetFactory.LiveCount + " created=" + HitboxWidgetFactory.CreatedCount);
                HitboxWidgetFactory.Destroy(glow3Box);
                HitboxWidgetFactory.Destroy(glow2Box);
                HitboxWidgetFactory.Destroy(glowBox);
                return null;
            }
            try { core.SetVisibility(ESlateVisibility.Collapsed); } catch { }
            try { if (glowBox != null) glowBox.SetVisibility(ESlateVisibility.Collapsed); } catch { }
            try { if (glow2Box != null) glow2Box.SetVisibility(ESlateVisibility.Collapsed); } catch { }
            try { if (glow3Box != null) glow3Box.SetVisibility(ESlateVisibility.Collapsed); } catch { }

            Binding b = new Binding();
            b.Core = core;
            b.Glow = glowBox;
            b.Glow2 = glow2Box;
            b.Glow3 = glow3Box;
            b.Glow4 = null;
            b.CoreSlot = core.Slot as UCanvasPanelSlot;
            b.GlowSlot = glowBox == null ? null : glowBox.Slot as UCanvasPanelSlot;
            b.Glow2Slot = glow2Box == null ? null : glow2Box.Slot as UCanvasPanelSlot;
            b.Glow3Slot = glow3Box == null ? null : glow3Box.Slot as UCanvasPanelSlot;
            b.Glow4Slot = null;
            b.Shown = false;
            b.ColorSteady = false;
            b.AlwaysShow = alwaysShow;
            b.Key = key;
            b.Warning = warning;
            b.Thickness = thick;
            b.GrowMs = growMs;
            b.FadeMs = fadeMs;
            b.BornMs = _animMs;
            b.ExpireMs = never ? 0 : _animMs + dur + tailMs;
            b.NeverExpire = never;
            b.LastSeen = Environment.TickCount;
            if (mesh != null)
            {
                b.Mesh = mesh;
                b.Socket = socket;
                b.UseSocket = true;
                b.OffA = offA;
                b.OffB = offB;
            }
            else if (useComp)
            {
                b.Comp = comp;
                b.UseComp = true;
                b.OffA = offA;
                b.OffB = offB;
            }
            else
            {
                b.Absolute = true;
                b.WorldA = pa;
                b.WorldB = pb;
            }
            Bindings.Add(b);
            _bindingCount = Bindings.Count;
            if (_bindingCount > _peakBindingCount) _peakBindingCount = _bindingCount;
            _wantUpdates = true;
            return b;
        }

        // BAN_GSTriggerEffect + FUStSkillEffectDesc are used by every unit, not
        // just LYS. Query the game DB for the actual EffectID instead of keeping
        // an ID/name whitelist. SkillDamage is a one-shot effect: there is no
        // ongoing damage volume, so the visible ring is only a short readout.
        private static Type FindLoadedType(string fullName)
        {
            try
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = a.GetType(fullName);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        private static MethodInfo FindSkillEffectDescMethod()
        {
            if (_skillEffectDescMethodSearched) return _skillEffectDescMethod;
            _skillEffectDescMethodSearched = true;
            try
            {
                Type dbType = BGUFunctionLibraryCS_BgwType();
                if (dbType == null) return null;
                foreach (MethodInfo mi in dbType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (mi.Name != "GetSkillEffectDesc") continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(int) &&
                        ps[1].ParameterType == typeof(AActor))
                    {
                        _skillEffectDescMethod = mi;
                        break;
                    }
                }
            }
            catch { }
            return _skillEffectDescMethod;
        }

        private static void EnsureSkillBaseTargetReflection()
        {
            if (_skillBaseTargetSearched) return;
            _skillBaseTargetSearched = true;
            try
            {
                Type t = FindLoadedType("b1.BGU_B1TargetFuncs");
                if (t != null)
                {
                    _effectBaseTargetFuncsField = t.GetField("EffectBaseTargetFuncs",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                Type trig = FindLoadedType("b1.BAN_GSTriggerEffect");
                if (trig != null)
                {
                    foreach (MethodInfo mi in trig.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (mi.Name == "GetEffectTarget" && mi.GetParameters().Length == 2)
                        {
                            _effectGetTargetMethod = mi;
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        private static AActor ResolveEffectInnerTarget(ABGUCharacter owner, int targetType)
        {
            if (targetType == 0) return null;
            EnsureSkillBaseTargetReflection();
            if (_effectGetTargetMethod == null) return null;
            try
            {
                ParameterInfo[] ps = _effectGetTargetMethod.GetParameters();
                if (ps.Length != 2) return null;
                object tv = Enum.ToObject(ps[1].ParameterType, targetType);
                return _effectGetTargetMethod.Invoke(null, new object[] { owner, tv }) as AActor;
            }
            catch { return null; }
        }

        private static AActor ResolveEffectBaseTarget(ABGUCharacter owner, int targetType, int targetBase)
        {
            if (targetBase == 0) return owner;
            EnsureSkillBaseTargetReflection();
            AActor inner = ResolveEffectInnerTarget(owner, targetType);
            try
            {
                if (_effectBaseTargetFuncsField != null)
                {
                    Array funcs = _effectBaseTargetFuncsField.GetValue(null) as Array;
                    if (funcs != null && targetBase >= 0 && targetBase < funcs.Length)
                    {
                        Delegate fn = funcs.GetValue(targetBase) as Delegate;
                        if (fn != null)
                        {
                            object[] args = new object[] { owner, inner, default(FVector), default(FVector) };
                            object result = fn.DynamicInvoke(args);
                            AActor a = result as AActor;
                            if (a != null) return a;
                        }
                    }
                }
            }
            catch { }
            if (targetBase == 1) return inner;
            return null;
        }

        private static List<int> ReadIntList(object value)
        {
            List<int> list = new List<int>();
            if (value == null) return list;
            IEnumerable en = value as IEnumerable;
            if (en == null) return list;
            foreach (object x in en)
            {
                try { list.Add(Convert.ToInt32(x)); } catch { }
            }
            return list;
        }

        private static bool SkillRingAlreadyDrawn(string geometry)
        {
            int now = Environment.TickCount;
            int last;
            if (_skillRingSeen.TryGetValue(geometry, out last) && now - last < 80) return true;
            _skillRingSeen[geometry] = now;
            if (_skillRingSeen.Count > 512)
            {
                List<string> stale = new List<string>();
                foreach (KeyValuePair<string, int> kv in _skillRingSeen)
                {
                    if (now - kv.Value > 2000) stale.Add(kv.Key);
                }
                for (int i = 0; i < stale.Count; i++) _skillRingSeen.Remove(stale[i]);
            }
            return false;
        }

        private static void AddSkillRing(UWorld world, FVector center, float radius,
                                         float startDeg, float endDeg, string keyBase,
                                         int dur, int tailMs)
        {
            if (world == null || radius <= 0f) return;
            bool full = Math.Abs(endDeg - startDeg) >= 359.0f;
            float sweep = full ? 360f : (endDeg - startDeg);
            int segments = full ? 32 : Math.Max(4, (int)Math.Ceiling(32.0 * sweep / 360.0));
            float baseDeg = full ? 0f : startDeg;
            for (int i = 0; i < segments; i++)
            {
                double a0 = (baseDeg + sweep * i / segments) * Math.PI / 180.0;
                double a1 = (baseDeg + sweep * (i + 1) / segments) * Math.PI / 180.0;
                FVector pa = new FVector
                {
                    mX = center.mX + (float)(Math.Cos(a0) * radius),
                    mY = center.mY + (float)(Math.Sin(a0) * radius),
                    mZ = center.mZ
                };
                FVector pb = new FVector
                {
                    mX = center.mX + (float)(Math.Cos(a1) * radius),
                    mY = center.mY + (float)(Math.Sin(a1) * radius),
                    mZ = center.mZ
                };
                AddLinePair(keyBase + ":" + i, pa, pb, world, false, dur, 1.15f,
                    null, default(FName), default(FVector), default(FVector), null, false, false,
                    tailMs, SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
            }
        }

        private static void AddSkillRadial(UWorld world, FVector center, float angleDeg,
                                           float inner, float outer, string keyBase,
                                           int dur, int tailMs)
        {
            if (world == null || outer <= inner) return;
            double a = angleDeg * Math.PI / 180.0;
            float c = (float)Math.Cos(a);
            float s = (float)Math.Sin(a);
            FVector pa = new FVector { mX = center.mX + c * inner, mY = center.mY + s * inner, mZ = center.mZ };
            FVector pb = new FVector { mX = center.mX + c * outer, mY = center.mY + s * outer, mZ = center.mZ };
            AddLinePair(keyBase, pa, pb, world, false, dur, 1.15f,
                null, default(FName), default(FVector), default(FVector), null, false, false,
                tailMs, SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
        }

        private static void AddSkillRingDedup(UWorld world, FVector center, float radius,
                                              string keyBase, string ownerAddr)
        {
            string geo = ownerAddr + "|" +
                ((int)Math.Round(center.mX)).ToString(CultureInfo.InvariantCulture) + "|" +
                ((int)Math.Round(center.mY)).ToString(CultureInfo.InvariantCulture) + "|" +
                ((int)Math.Round(center.mZ)).ToString(CultureInfo.InvariantCulture) + "|" +
                ((int)Math.Round(radius)).ToString(CultureInfo.InvariantCulture);
            if (SkillRingAlreadyDrawn(geo)) return;
            AddSkillRing(world, center, radius, 0f, 360f, keyBase, SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
        }

        private static void HandleSkillTrigger(string[] parts)
        {
            if (parts.Length < 5 || _worldLoading) return;
            int eid = 0;
            int targetType = 0;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out eid)) return;
            int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetType);
            string ownerAddr = parts[3];
            string ownerName = parts.Length > 4 ? parts[4] : "?";
            string worldAddr = parts.Length > 5 ? parts[5] : "0";
            string worldName = parts.Length > 6 ? parts[6] : "?";
            if (eid == 0) return;

            UWorld world = FindWorld(worldName, worldAddr);
            if (world == null) world = _lastWorld;
            if (world != null) _lastWorld = world;
            if (world == null) return;

            AActor ownerActor = ResolveOwnerActor(ownerAddr, ownerName);
            ABGUCharacter owner = ownerActor as ABGUCharacter;
            if (owner == null) return;
            MethodInfo getDesc = FindSkillEffectDescMethod();
            if (getDesc == null) return;
            object desc = null;
            try { desc = getDesc.Invoke(null, new object[] { eid, owner }); } catch { }
            if (desc == null)
            {
                if (_skillDescMissing.Add(eid))
                    Log("SKILLDESC MISSING eid=" + eid + " owner=" + ShortName(objname_safe(owner)));
                return;
            }
            Type dtype = desc.GetType();
            object etObj = GetField(dtype, desc, "EffectType");
            string effectType = etObj != null ? etObj.ToString() : "";
            if (effectType != "SkillDamage") return;
            object range = GetField(dtype, desc, "Range");
            if (range == null) return;
            Type rtype = range.GetType();
            object rtObj = GetField(rtype, range, "RangeType");
            object ctObj = GetField(rtype, range, "RangeCenterType");
            string rangeType = rtObj != null ? rtObj.ToString() : "";
            string centerType = ctObj != null ? ctObj.ToString() : "";
            List<int> rp = ReadIntList(GetField(rtype, range, "RangeParam"));
            int targetBase = -1;
            try { targetBase = Convert.ToInt32(GetField(dtype, desc, "TargetBase")); } catch { }
            if (targetBase < 0) return;
            float inner = 0f;
            float outer = 0f;
            int halfAngle = 180;
            if (rangeType == "AnnularSector")
            {
                if (rp.Count < 3) return;
                inner = Math.Min(rp[0], rp[1]);
                outer = Math.Max(rp[0], rp[1]);
                halfAngle = Math.Abs(rp[2]);
            }
            else if (rangeType == "Circle")
            {
                if (rp.Count < 1) return;
                outer = Math.Abs(rp[0]);
                halfAngle = 180;
            }
            else
            {
                string key = "skillrange:" + rangeType;
                if (_skillRangeUnsupported.Add(key))
                    Log("SKILLRANGE unsupported type=" + rangeType + " eid=" + eid);
                return;
            }
            if (outer <= 0f) return;

            AActor baseTarget = ResolveEffectBaseTarget(owner, targetType, targetBase);
            if (baseTarget == null) return;
            FVector center;
            FVector forward;
            try
            {
                center = centerType == "HitPosition" ? owner.GetActorLocation() : baseTarget.GetActorLocation();
                forward = baseTarget.GetActorForwardVector();
            }
            catch { return; }

            int seq = ++_skillRingSeq;
            string kb = "skill:" + eid.ToString(CultureInfo.InvariantCulture) + ":" +
                seq.ToString(CultureInfo.InvariantCulture) + ":" + targetBase.ToString(CultureInfo.InvariantCulture);
            float yawDeg = (float)(Math.Atan2(forward.mY, forward.mX) * 180.0 / Math.PI);
            if (halfAngle >= 180)
            {
                if (inner > 0f) AddSkillRingDedup(world, center, inner, kb + ":in", ownerAddr);
                AddSkillRingDedup(world, center, outer, kb + ":out", ownerAddr);
            }
            else
            {
                if (inner > 0f)
                    AddSkillRing(world, center, inner, yawDeg - halfAngle, yawDeg + halfAngle,
                        kb + ":in", SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
                AddSkillRing(world, center, outer, yawDeg - halfAngle, yawDeg + halfAngle,
                    kb + ":out", SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
                AddSkillRadial(world, center, yawDeg - halfAngle, inner, outer,
                    kb + ":left", SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
                AddSkillRadial(world, center, yawDeg + halfAngle, inner, outer,
                    kb + ":right", SKILL_HIT_GROW_MS, SKILL_HIT_FADE_MS);
            }
            Log("SKILLTRIGGER eid=" + eid + " owner=" + ShortName(objname_safe(owner)) +
                " range=" + rangeType + " base=" + targetBase +
                " centerType=" + centerType +
                " inner=" + ((int)inner).ToString(CultureInfo.InvariantCulture) +
                " outer=" + ((int)outer).ToString(CultureInfo.InvariantCulture) +
                " angle=" + halfAngle.ToString(CultureInfo.InvariantCulture) +
                " loc=" + Fmt(center));
        }

        private static void AddBody(string key, string owner, string ownerAddr, string worldName, string worldAddr, int dur)
        {
            if (IsPlayerName(owner)) return;
            AActor actor = FindByAddr<AActor>(ownerAddr);
            if (actor == null) actor = Find<AActor>(owner);
            if (actor == null) { Log("body no owner " + key); return; }
            ABGUCharacter bgu = actor as ABGUCharacter;
            if (bgu != null)
            {
                try { if (bgu.IsPlayerCharacterCS()) return; } catch { }
            }

            UWorld world = FindWorld(worldName, worldAddr);
            if (world == null) world = _lastWorld;
            if (world == null) { Log("body no world " + key); return; }

            ClearKey(key);
            ACharacter ch = actor as ACharacter;
            UCapsuleComponent cap = null;
            if (ch != null)
            {
                try { cap = ch.CapsuleComponent; } catch { }
            }
            if (cap != null && cap.IsValidLowLevel())
            {
                float r = cap.GetScaledCapsuleRadius();
                float h = cap.GetScaledCapsuleHalfHeight();
                if (r > 0.5f && h > 0.5f)
                {
                    AddCompCapsule(key, cap, r, h, default(FVector), world, false, dur, 1.5f, false);
                    return;
                }
            }
            Log("body no capsule " + key);
        }

        private static void AddCompSphere(string key, USceneComponent comp, float radius, FVector offset,
                                           UWorld world, bool warning, int dur, float thick, bool never)
        {
            if (comp == null || radius <= 0f) return;
            for (int plane = 0; plane < 3; plane++)
            {
                for (int i = 0; i < BULLET_SEGMENTS; i++)
                {
                    double a0 = Math.PI * 2.0 * i / BULLET_SEGMENTS;
                    double a1 = Math.PI * 2.0 * (i + 1) / BULLET_SEGMENTS;
                    FVector p0 = RingPoint(plane, radius, a0);
                    FVector p1 = RingPoint(plane, radius, a1);
                    AddCompLine(key, comp, AddVec(p0, offset), AddVec(p1, offset), world, warning, dur, thick, never, true);
                }
            }
        }

        // /Engine/BasicShapes/Cylinder 的真实碰撞体是圆柱，不是 AABB 方盒。
        // 局部 half-extent 对 Cylinder 来说：XY=半径，Z=半高；再由 CheckComp 世界缩放实时扩张。
        private static void AddCompCylinder(string key, USceneComponent comp, FVector extent, FVector offset,
                                            UWorld world, bool warning, int dur, float thick, bool never, bool scaleLocal)
        {
            if (comp == null) return;
            float rx = (float)Math.Abs(extent.mX);
            float ry = (float)Math.Abs(extent.mY);
            float hz = (float)Math.Abs(extent.mZ);
            if (rx <= 0.01f || ry <= 0.01f) return;
            // 偏平冲击波只画上层那一个环。薄圆柱上下两环半径相同、
            // 高度只差 2*hz，画两环只会把同一个波重复一遍。
            bool flat = hz <= Math.Min(rx, ry) * FLAT_CYLINDER_HEIGHT_RATIO;
            int firstLevel = flat ? 1 : -1;
            for (int level = firstLevel; level <= 1; level += 2)
            {
                float z = level * hz;
                for (int i = 0; i < CYLINDER_SEGMENTS; i++)
                {
                    double a0 = Math.PI * 2.0 * i / CYLINDER_SEGMENTS;
                    double a1 = Math.PI * 2.0 * (i + 1) / CYLINDER_SEGMENTS;
                    FVector p0 = new FVector
                    {
                        mX = (float)Math.Cos(a0) * rx,
                        mY = (float)Math.Sin(a0) * ry,
                        mZ = z
                    };
                    FVector p1 = new FVector
                    {
                        mX = (float)Math.Cos(a1) * rx,
                        mY = (float)Math.Sin(a1) * ry,
                        mZ = z
                    };
                    AddCompLine(key, comp, AddVec(p0, offset), AddVec(p1, offset),
                        world, warning, dur, thick, never, true, scaleLocal);
                }
            }
            if (!flat)
            {
                for (int k = 0; k < 4; k++)
                {
                    double a = Math.PI * 0.5 * k;
                    float x = (float)Math.Cos(a) * rx;
                    float y = (float)Math.Sin(a) * ry;
                    FVector pb = new FVector { mX = x, mY = y, mZ = -hz };
                    FVector pt = new FVector { mX = x, mY = y, mZ = hz };
                    AddCompLine(key, comp, AddVec(pb, offset), AddVec(pt, offset),
                        world, warning, dur, thick, never, true, scaleLocal);
                }
            }
        }

        // /Engine/BasicShapes/Sphere 的真实碰撞体是球/椭球（按世界缩放）。
        private static void AddCompEllipsoid(string key, USceneComponent comp, FVector extent, FVector offset,
                                             UWorld world, bool warning, int dur, float thick, bool never, bool scaleLocal)
        {
            if (comp == null) return;
            float rx = (float)Math.Abs(extent.mX);
            float ry = (float)Math.Abs(extent.mY);
            float rz = (float)Math.Abs(extent.mZ);
            if (rx <= 0.01f || ry <= 0.01f || rz <= 0.01f) return;
            for (int plane = 0; plane < 3; plane++)
            {
                for (int i = 0; i < SPHERE_SEGMENTS; i++)
                {
                    double a0 = Math.PI * 2.0 * i / SPHERE_SEGMENTS;
                    double a1 = Math.PI * 2.0 * (i + 1) / SPHERE_SEGMENTS;
                    FVector p0, p1;
                    if (plane == 0)
                    {
                        p0 = new FVector { mX = (float)Math.Cos(a0) * rx, mY = (float)Math.Sin(a0) * ry, mZ = 0 };
                        p1 = new FVector { mX = (float)Math.Cos(a1) * rx, mY = (float)Math.Sin(a1) * ry, mZ = 0 };
                    }
                    else if (plane == 1)
                    {
                        p0 = new FVector { mX = (float)Math.Cos(a0) * rx, mY = 0, mZ = (float)Math.Sin(a0) * rz };
                        p1 = new FVector { mX = (float)Math.Cos(a1) * rx, mY = 0, mZ = (float)Math.Sin(a1) * rz };
                    }
                    else
                    {
                        p0 = new FVector { mX = 0, mY = (float)Math.Cos(a0) * ry, mZ = (float)Math.Sin(a0) * rz };
                        p1 = new FVector { mX = 0, mY = (float)Math.Cos(a1) * ry, mZ = (float)Math.Sin(a1) * rz };
                    }
                    AddCompLine(key, comp, AddVec(p0, offset), AddVec(p1, offset),
                        world, warning, dur, thick, never, true, scaleLocal);
                }
            }
        }

        private static void AddActorBox(string key, AActor actor, FVector boundsOrigin, FVector extent, UWorld world, bool warning, int dur, float thick, bool never)
        {
            if (actor == null) return;
            float hx = (float)Math.Abs(extent.mX);
            float hy = (float)Math.Abs(extent.mY);
            float hz = (float)Math.Abs(extent.mZ);
            FVector actorLoc;
            try { actorLoc = actor.GetActorLocation(); } catch { return; }
            FVector centerOff = new FVector
            {
                mX = boundsOrigin.mX - actorLoc.mX,
                mY = boundsOrigin.mY - actorLoc.mY,
                mZ = boundsOrigin.mZ - actorLoc.mZ
            };
            FVector[] c = new FVector[8];
            int idx = 0;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                        c[idx++] = new FVector { mX = centerOff.mX + ix * hx, mY = centerOff.mY + iy * hy, mZ = centerOff.mZ + iz * hz };
            int[,] edges = new int[,] {
                {0,1},{1,3},{3,2},{2,0},
                {4,5},{5,7},{7,6},{6,4},
                {0,4},{1,5},{2,6},{3,7}
            };
            for (int i = 0; i < edges.GetLength(0); i++)
                AddActorLine(key, actor, c[edges[i, 0]], c[edges[i, 1]], world, warning, dur, thick, never);
        }

        private static void AddActorLine(string key, AActor actor, FVector offA, FVector offB,
                                          UWorld world, bool warning, int dur, float thick, bool never)
        {
            FVector c;
            try { c = actor.GetActorLocation(); } catch { return; }
            FVector pa = new FVector { mX = c.mX + offA.mX, mY = c.mY + offA.mY, mZ = c.mZ + offA.mZ };
            FVector pb = new FVector { mX = c.mX + offB.mX, mY = c.mY + offB.mY, mZ = c.mZ + offB.mZ };
            AddLinePair(key, pa, pb, world, warning, dur, thick, null, default(FName), offA, offB, null, false, never);
            if (Bindings.Count > 0)
            {
                Binding b = Bindings[Bindings.Count - 1];
                if (b != null && b.Key == key)
                {
                    b.Actor = actor;
                    b.UseActor = true;
                    b.Absolute = false;
                    b.OffA = offA;
                    b.OffB = offB;
                }
            }
        }

        private static void AddWorldSphere(string key, FVector center, float radius, UWorld world,
                                           bool warning, int dur, int segments, bool never)
        {
            if (radius <= 0f) return;
            for (int plane = 0; plane < 3; plane++)
            {
                for (int i = 0; i < segments; i++)
                {
                    double a0 = Math.PI * 2.0 * i / segments;
                    double a1 = Math.PI * 2.0 * (i + 1) / segments;
                    AddWorldLine(key, AddVec(center, RingPoint(plane, radius, a0)),
                                 AddVec(center, RingPoint(plane, radius, a1)),
                                 world, warning, dur, 1.4f, never);
                }
            }
        }

        private static float GetFloatMember(object obj, string name)
        {
            try
            {
                object v = GetMember(obj, name);
                if (v == null) return 0f;
                return Convert.ToSingle(v, CultureInfo.InvariantCulture);
            }
            catch { return 0f; }
        }

        private static FVector GetVectorMember(object obj, string name)
        {
            try
            {
                object v = GetMember(obj, name);
                if (v is FVector) return (FVector)v;
            }
            catch { }
            return default(FVector);
        }

        private static bool IsChuiLongBossOwner(string owner)
        {
            return !string.IsNullOrEmpty(owner) &&
                owner.IndexOf("Unit_LYS_ChuiLong", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 小骊龙「双锤互击」的雷电 AOE 不在 BANS_GSSweepCheck 里；游戏用
        // BANS_GSAISkillFeature 生成 Rect/Sector 技能区域。这里是该通知的可视化入口。
        private static void HandleSkillArea(string fullName, string addr, string owner, string worldName,
                                            string worldAddr, int dur, string ownerAddr)
        {
            if (IsPlayerName(owner)) return;
            if (!IsChuiLongBossOwner(owner))
            {
                if (_monitorEnabled && _skillAreaAnyLogged < 40)
                {
                    _skillAreaAnyLogged++;
                    Log("SKILLAREA other " + ShortName(fullName) + " owner=" + ShortName(owner));
                }
                return;
            }

            UObject sk = FindObjectSmart(addr, fullName);
            if (sk == null)
            {
                if (_skillAreaLogged < 20)
                {
                    _skillAreaLogged++;
                    Log("SKILLAREA notfound " + ShortName(fullName));
                }
                return;
            }

            object rp = GetMember(sk, "RectParam");
            object sp = GetMember(sk, "SectorParam");
            float rw = GetFloatMember(rp, "Width");
            float rh = GetFloatMember(rp, "Height");
            float rra = GetFloatMember(rp, "RotateAngle");
            float ryaw = GetFloatMember(rp, "Yaw");
            float smin = GetFloatMember(sp, "MinR");
            float smax = GetFloatMember(sp, "MaxR");
            float sl = GetFloatMember(sp, "LeftAngle");
            float sr = GetFloatMember(sp, "RightAngle");
            FVector notifyDir = GetVectorMember(sp, "BaseDir");

            AActor ownerActor = ResolveOwnerActor(ownerAddr, owner);
            if (ownerActor == null)
            {
                if (_skillAreaLogged < 20)
                {
                    _skillAreaLogged++;
                    Log("SKILLAREA owner-notfound " + ShortName(fullName) + " owner=" + ShortName(owner));
                }
                return;
            }
            FVector baseLoc = default(FVector);
            FRotator ownerRot = default(FRotator);
            if (ownerActor != null)
            {
                try { baseLoc = ownerActor.GetActorLocation(); } catch { }
                try { ownerRot = ownerActor.GetActorRotation(); } catch { }
            }
            FVector forward = RotateByRot(ownerRot, new FVector { mX = 1f, mY = 0f, mZ = 0f });
            if (Math.Abs(forward.mX) < 0.0001f && Math.Abs(forward.mY) < 0.0001f && Math.Abs(forward.mZ) < 0.0001f)
                forward = notifyDir;

            if (_skillAreaLogged < 60)
            {
                _skillAreaLogged++;
                Log("SKILLAREA " + ShortName(fullName) +
                    " owner=" + ShortName(owner) +
                    " dur=" + dur +
                    " rect=" + rw.ToString("0.#", CultureInfo.InvariantCulture) + "x" + rh.ToString("0.#", CultureInfo.InvariantCulture) +
                    " ra=" + rra.ToString("0.#", CultureInfo.InvariantCulture) +
                    " yaw=" + ryaw.ToString("0.#", CultureInfo.InvariantCulture) +
                    " sector=r" + smin.ToString("0.#", CultureInfo.InvariantCulture) + ".." + smax.ToString("0.#", CultureInfo.InvariantCulture) +
                    " a" + sl.ToString("0.#", CultureInfo.InvariantCulture) + ".." + sr.ToString("0.#", CultureInfo.InvariantCulture) +
                    " base=" + Fmt(baseLoc) +
                    " fwd=" + Fmt(forward));
            }

            UWorld world = FindWorld(worldName, worldAddr);
            if (world == null) world = _lastWorld;
            if (world == null) return;
            _lastWorld = world;
            int life = dur > 0 ? dur : 1000;
            string key = "skill:" + fullName;
            if (rh > 0f && rw > 0f)
                AddSkillAreaRect(key, baseLoc, (float)ownerRot.mYaw + rra, rw, rh, world, life);
            if (smin >= 0f && smax > smin && sr > sl)
                AddSkillAreaSector(key, baseLoc, forward, smin, smax, sl, sr, world, life);
        }

        private static void AddSkillAreaRect(string key, FVector baseLoc, float yawDeg, float width, float height,
                                             UWorld world, int dur)
        {
            float rad = yawDeg * (float)Math.PI / 180f;
            float c = (float)Math.Cos(rad), s = (float)Math.Sin(rad);
            float hw = width * 0.5f;
            FVector[] p = new FVector[4];
            p[0] = new FVector { mX = 0f, mY = -hw, mZ = 0f };
            p[1] = new FVector { mX = height, mY = -hw, mZ = 0f };
            p[2] = new FVector { mX = height, mY = hw, mZ = 0f };
            p[3] = new FVector { mX = 0f, mY = hw, mZ = 0f };
            for (int i = 0; i < 4; i++)
            {
                FVector a = RotateXY(p[i], c, s);
                FVector b = RotateXY(p[(i + 1) & 3], c, s);
                AddWorldLine(key, AddVec(baseLoc, a), AddVec(baseLoc, b), world, false, dur, 2.2f, false);
            }
        }

        private static void AddSkillAreaSector(string key, FVector baseLoc, FVector forward, float minR, float maxR,
                                               float leftDeg, float rightDeg, UWorld world, int dur)
        {
            float baseYaw = (float)(Math.Atan2(forward.mY, forward.mX) * 180.0 / Math.PI);
            bool full = (rightDeg - leftDeg) >= 359.0f;
            int segments = full ? 24 : Math.Max(6, (int)Math.Ceiling((rightDeg - leftDeg) / 360f * 24f));
            AddSkillAreaArc(key, baseLoc, maxR, baseYaw, leftDeg, rightDeg, full, segments, world, dur);
            if (minR > 0.01f)
                AddSkillAreaArc(key, baseLoc, minR, baseYaw, leftDeg, rightDeg, full, segments, world, dur);
            if (!full)
            {
                FVector a0 = AddVec(baseLoc, RingPoint(0, minR, (baseYaw + leftDeg) * (float)Math.PI / 180f));
                FVector a1 = AddVec(baseLoc, RingPoint(0, maxR, (baseYaw + leftDeg) * (float)Math.PI / 180f));
                FVector b0 = AddVec(baseLoc, RingPoint(0, minR, (baseYaw + rightDeg) * (float)Math.PI / 180f));
                FVector b1 = AddVec(baseLoc, RingPoint(0, maxR, (baseYaw + rightDeg) * (float)Math.PI / 180f));
                AddWorldLine(key, a0, a1, world, false, dur, 2.2f, false);
                AddWorldLine(key, b0, b1, world, false, dur, 2.2f, false);
            }
        }

        private static void AddSkillAreaArc(string key, FVector baseLoc, float radius, float baseYaw,
                                            float leftDeg, float rightDeg, bool full, int segments,
                                            UWorld world, int dur)
        {
            if (radius <= 0.01f) return;
            for (int i = 0; i < segments; i++)
            {
                float a0 = full ? (360f * i / segments) : leftDeg + (rightDeg - leftDeg) * i / segments;
                float a1 = full ? (360f * (i + 1) / segments) : leftDeg + (rightDeg - leftDeg) * (i + 1) / segments;
                FVector p0 = AddVec(baseLoc, RingPoint(0, radius, (baseYaw + a0) * (float)Math.PI / 180f));
                FVector p1 = AddVec(baseLoc, RingPoint(0, radius, (baseYaw + a1) * (float)Math.PI / 180f));
                AddWorldLine(key, p0, p1, world, false, dur, 2.2f, false);
            }
        }

        private static FVector RotateXY(FVector v, float c, float s)
        {
            return new FVector { mX = v.mX * c - v.mY * s, mY = v.mX * s + v.mY * c, mZ = v.mZ };
        }

        private static void AddWorldBox(string key, FVector center, FVector extent, UWorld world, bool warning, int dur, float thick, bool never)
        {
            float hx = (float)Math.Abs(extent.mX);
            float hy = (float)Math.Abs(extent.mY);
            float hz = (float)Math.Abs(extent.mZ);
            FVector[] c = new FVector[8];
            int idx = 0;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                        c[idx++] = new FVector
                        {
                            mX = center.mX + ix * hx,
                            mY = center.mY + iy * hy,
                            mZ = center.mZ + iz * hz
                        };
            int[,] edges = new int[,] {
                {0,1},{1,3},{3,2},{2,0},
                {4,5},{5,7},{7,6},{6,4},
                {0,4},{1,5},{2,6},{3,7}
            };
            for (int i = 0; i < edges.GetLength(0); i++)
                AddWorldLine(key, c[edges[i, 0]], c[edges[i, 1]], world, warning, dur, thick, never);
        }

        private static void AddCompBox(string key, USceneComponent comp, FVector extent, FVector offset,
                                        UWorld world, bool warning, int dur, float thick, bool never,
                                        bool scaleLocal = false)
        {
            if (comp == null) return;
            // v1.4：box 用“组件局部坐标 + 每帧按组件当前世界旋转”绘制。
            // 旧代码在创建时就把 8 个角旋成世界向量，之后只跟着组件平移；
            // 投射物/法术场一旦转向，角就不再跟着转，表现为方向略偏、XYZ 看着飘。
            FRotator rot = default(FRotator);
            try { rot = comp.GetWorldRotation(); } catch { }

            if (warning)
            {
                AActor owner = null;
                FRotator arot = default(FRotator);
                try { owner = comp.GetOwner(); } catch { }
                try { if (owner != null) arot = owner.GetActorRotation(); } catch { }
                Log("BOX comp=" + ShortName(objname_safe(comp)) +
                    " ext=" + (int)extent.mX + "," + (int)extent.mY + "," + (int)extent.mZ +
                    " compRot=" + (int)rot.mPitch + "," + (int)rot.mYaw + "," + (int)rot.mRoll +
                    " actorRot=" + (int)arot.mPitch + "," + (int)arot.mYaw + "," + (int)arot.mRoll +
                    " off=" + Fmt(offset) +
                    " owner=" + ShortName(objname_safe(owner)));
            }

            float hx = (float)Math.Abs(extent.mX), hy = (float)Math.Abs(extent.mY), hz = (float)Math.Abs(extent.mZ);
            FVector[] c = new FVector[8];
            int idx = 0;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        // 局部角点 + 局部 offset（例如 AttackWarningOffset），AddCompLine 会按当前旋转
                        FVector v = new FVector
                        {
                            mX = ix * hx,
                            mY = iy * hy,
                            mZ = iz * hz
                        };
                        c[idx++] = AddVec(v, offset);
                    }
            int[,] edges = new int[,] {
                {0,1},{1,3},{3,2},{2,0},
                {4,5},{5,7},{7,6},{6,4},
                {0,4},{1,5},{2,6},{3,7}
            };
            for (int i = 0; i < edges.GetLength(0); i++)
                AddCompLine(key, comp, c[edges[i, 0]], c[edges[i, 1]], world, warning, dur, thick, never, true, scaleLocal);
        }

        private static void AddCompCapsule(string key, USceneComponent comp, float radius, float half,
                                            FVector offset, UWorld world, bool warning, int dur, float thick, bool never)
        {
            if (comp == null || radius <= 0f) return;
            for (int i = 0; i < BULLET_SEGMENTS; i++)
            {
                double a0 = Math.PI * 2.0 * i / BULLET_SEGMENTS;
                double a1 = Math.PI * 2.0 * (i + 1) / BULLET_SEGMENTS;
                for (int s = -1; s <= 1; s += 2)
                {
                    FVector p0 = new FVector { mX = (float)Math.Cos(a0) * radius, mY = (float)Math.Sin(a0) * radius, mZ = s * half };
                    FVector p1 = new FVector { mX = (float)Math.Cos(a1) * radius, mY = (float)Math.Sin(a1) * radius, mZ = s * half };
                    AddCompLine(key, comp, AddVec(p0, offset), AddVec(p1, offset), world, warning, dur, thick, never, true);
                }
            }
            double[] ang = new double[] { 0, Math.PI * 0.5, Math.PI, Math.PI * 1.5 };
            for (int i = 0; i < ang.Length; i++)
            {
                FVector a = new FVector { mX = (float)Math.Cos(ang[i]) * radius, mY = (float)Math.Sin(ang[i]) * radius, mZ = -half };
                FVector b = new FVector { mX = a.mX, mY = a.mY, mZ = half };
                AddCompLine(key, comp, AddVec(a, offset), AddVec(b, offset), world, warning, dur, thick, never, true);
            }
        }

        private static void AddProjectile(string name, string addr, string worldName, string worldAddr)
        {
            if (IsPlayerName(name)) return;
            string key = "proj:" + name;
            UWorld world = FindWorld(worldName, worldAddr);
            if (world != null) _lastWorld = world;

            ProjectileRec old;
            if (Projectiles.TryGetValue(key, out old))
            {
                old.LastSeen = Environment.TickCount;
                if (!old.Built)
                {
                    Log("REBUILD " + ShortName(name));
                    BuildProjectileShapes(old);
                }
                return;
            }
            if (Projectiles.Count >= MAX_TRACKED_PROJECTILES && !TryEvictUnbuiltProjectile()) return;

            BGUProjectileBaseActor p = FindByAddr<BGUProjectileBaseActor>(addr);
            if (p == null) p = Find<BGUProjectileBaseActor>(name);
            if (p == null) { Log("PROJ null " + ShortName(name) + " addr=" + addr); return; }
            if (p.IsDead()) return;
            bool isBullet = p is BGUBulletBaseCS;
            bool isMagicField = p is BGUMagicFieldBaseCS;

            AActor owner = null;
            AActor parent = null;
            try { owner = p.GetOwner(); } catch { }
            try { parent = p.GetAttachParentActorCached(); } catch { }
            if (IsPlayerActor(owner) || IsPlayerActor(parent))
            {
                Log("PROJ player " + ShortName(name));
                return;
            }

            ProjectileRec rec = new ProjectileRec();
            rec.Key = key;
            rec.Name = name;
            rec.Actor = p;
            rec.Built = false;
            rec.LastSeen = Environment.TickCount;
            rec.BornMs = Environment.TickCount;
            rec.IsBullet = isBullet;
            rec.IsMagicField = isMagicField;
            Projectiles[key] = rec;
            _wantUpdates = true;
            BuildProjectileShapes(rec);
        }

        /// <summary>
        /// v0.852：取消固定 24 个“已跟踪”名额的饥饿。百眼魔君 P2 的 24 个 EyeBall 一直
        /// SWEEP WAIT valid=0（从未 Built，随 boss 阶段存活约112s），旧上限让之后的符箓连
        /// AddProjectile 都进不来，整段 bindings=0。名额满时先淘汰最老的未建成等待项给新
        /// 投射物让路；只淘汰 !Built 的，不碰已经画出的伤害/预警框。新上限仍保留以限制扫描成本。
        /// </summary>
        private static bool TryEvictUnbuiltProjectile()
        {
            string oldestKey = null;
            int oldestBorn = int.MaxValue;
            foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
            {
                ProjectileRec r = kv.Value;
                if (r == null || r.Built) continue;
                if (oldestKey == null || r.BornMs < oldestBorn)
                {
                    oldestKey = kv.Key;
                    oldestBorn = r.BornMs;
                }
            }
            if (oldestKey == null) return false;
            Log("PROJ EVICT WAIT " + ShortName(oldestKey));
            RemoveProjectile(oldestKey);
            return true;
        }

        /// <summary>把一个投射物的所有组件打出来：哪个 box、多大、什么朝向、相对 actor 在哪。</summary>
        private static void LogProjectileComps(ProjectileRec rec, BGUProjectileBaseActor p, List<UActorComponent> comps)
        {
            try
            {
                FVector al = default(FVector);
                FRotator ar = default(FRotator);
                try { al = p.GetActorLocation(); } catch { }
                try { ar = p.GetActorRotation(); } catch { }
                Log("PROJCOMP " + ShortName(rec.Name) + " actorLoc=" + Fmt(al) +
                    " actorRot=" + (int)ar.mPitch + "," + (int)ar.mYaw + "," + (int)ar.mRoll);
                for (int i = 0; i < comps.Count; i++)
                {
                    UActorComponent c = comps[i];
                    if (c == null) continue;
                    StringBuilder sb = new StringBuilder();
                    sb.Append("PROJCOMP ").Append(ShortName(rec.Name)).Append(" #").Append(i)
                      .Append(" ").Append(c.GetType().Name)
                      .Append(" name=").Append(ShortName(objname_safe(c)));
                    UBoxComponent bx = c as UBoxComponent;
                    if (bx != null)
                    {
                        FVector e = default(FVector);
                        FRotator r = default(FRotator);
                        FVector l = default(FVector);
                        try { e = bx.GetScaledBoxExtent(); } catch { }
                        try { r = bx.GetWorldRotation(); } catch { }
                        try { l = bx.GetWorldLocation(); } catch { }
                        sb.Append(" BOX ext=").Append((int)e.mX).Append(",").Append((int)e.mY).Append(",").Append((int)e.mZ)
                          .Append(" rot=").Append((int)r.mPitch).Append(",").Append((int)r.mYaw).Append(",").Append((int)r.mRoll)
                          .Append(" rel=").Append(Fmt(new FVector { mX = l.mX - al.mX, mY = l.mY - al.mY, mZ = l.mZ - al.mZ }));
                    }
                    else
                    {
                        USphereComponent sp = c as USphereComponent;
                        if (sp != null)
                        {
                            float rr = 0f;
                            try { rr = sp.GetScaledSphereRadius(); } catch { }
                            sb.Append(" SPHERE r=").Append((int)rr);
                        }
                    }
                    Log(sb.ToString());
                }
            }
            catch { }
        }

        // Boss 专用的非伤害/辅助弹体：
        //   小骊龙 slowmf_C（减速场）；
        //   小黄龙 DianLiZi_C（电离子层，充能视觉场）；
        //   白衣秀士 Bullet_07_C（50³ 攻击落点标记，dmgEffect=0）。
        // 小骊龙的 DonutBullet_C / DonutBullet_Big_C 的 dmgEffect=1，是实际电圈伤害，
        // 之前把它们当辅助标记过滤是错的，已经移除。
        // 石猿 anshen/fire_Outer、皓斧 db、二郎神 axe_donut 这类“中心 50³ + 外圈波”
        // 弹体不再按辅助标记过滤：它们的外圈伤害按 CheckComp 的世界缩放实时绘制。
        // 它们有 bHasDmgEffect=1 或 warn=True，但不作为玩家伤害框显示；
        // 只做精确类名匹配，不推广到其它 Boss 或通用 projectile。
        private static bool IsKnownNonDamageProjectile(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("BP_lys_chuilong_01a_slowmf_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_LYS_Dage_DianLiZi_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_GYCY_BaiYi_03_Bullet_07_C_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // v1.12.8：黄眉金身状态场。实机 monitor 日志里它在 Ct_02 命中之后才出现
        // （04:07:26.557 命中 sweep → 27.017 才建 JinShen，27.022 建了 48 条黄线），
        // 存活到 41.728，正好等于“金身后持续十几秒的大黄框”。它是金身 aura（warn=True
        // 但 dodgeWarn=False、dmgEffect=-1），既不是可闪 warning，也不是攻击/识破判定；
        // 本 Mod 只画闪身与攻击判定，所以整颗 r=1500 的 JinShen 场不创建任何线。
        private static bool IsKnownStateOnlyMagicField(string name)
        {
            return !string.IsNullOrEmpty(name)
                && name.IndexOf("MF_LYS_HuangMei_03_JinShen_C_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 只对已核实的 type=5 custom mesh 使用 CheckComp 世界缩放。
        //   - 中心 50³ + 外圈扩散波：石猿 anshen/fire_Outer、皓斧 db、二郎神 axe_donut；
        //   - 黄眉 AntiASS：SM_Tube_01 的 local bounds=10000,10000,2000，但 CheckComp WorldScale=0.04，
        //     真实半尺寸=400,400,80。旧代码漏掉缩放，按 20000cm 画成巨大黄框并随 actor 活 10.1s。
        //   - 夜叉王 Dao60MSector：SM_HongHaiEr_02A_Bullet_Shape local e=258,417,50、WorldScale=10,10,3，
        //     真实半尺寸=2580,4170,150。旧代码漏掉缩放，把整段大刀气画成只有约1/10大小的盒子。
        // 其它 type=5 custom check（黄风大圣 Bullet_06、二郎神 laser、石猿 iceblast 等）
        // 的 local bounds 本来就有各自含义，不能套用这套缩放，否则会凭空出现大方框。
        private static bool UseCustomMeshWorldScale(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("BP_mgd_yuan_anshen_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_mgd_yuan_MengHuanPY_fire_Outer_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_hys_niumo_01_db_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_mgd_yangjian_01_axe_donut_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("MF_LYS_HuangMei_03_AntiASS_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_HYS_HongHaiEr_02A_Dao60MSector_C_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string FormatIntArray(TArrayReadWrite<int> arr)
        {
            try
            {
                if (arr == null) return "null";
                List<int> list = arr.ToList();
                if (list == null) return "null";
                if (list.Count == 0) return "none";
                StringBuilder sb = new StringBuilder();
                int n = Math.Min(list.Count, 8);
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(list[i]);
                }
                if (list.Count > n) sb.Append("...");
                return sb.ToString();
            }
            catch { return "?"; }
        }

        // 小骊龙 / 赤髯龙的部分 BANS_GSSweepCheck 是身体碰撞、位置或运动触发：
        // 它们所有效果列表都为空，不造成玩家伤害，只是动画期间维持 sweep 状态。
        // 只针对这两只 LYS 龙判断；其它 Boss/普通小怪逻辑不变。
        private static bool IsLysDragonOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return false;
            return owner.IndexOf("Unit_LYS_WuDuLong", StringComparison.OrdinalIgnoreCase) >= 0
                || owner.IndexOf("Unit_LYS_ChuiLong", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int CountArrayMember(object obj, string name)
        {
            try
            {
                object v = GetMember(obj, name);
                if (v == null) return 0;
                MethodInfo toList = v.GetType().GetMethod("ToList", Type.EmptyTypes);
                if (toList != null)
                {
                    ICollection list = toList.Invoke(v, null) as ICollection;
                    if (list != null) return list.Count;
                }
                IEnumerable en = v as IEnumerable;
                if (en != null)
                {
                    int n = 0;
                    foreach (object _ in en) n++;
                    return n;
                }
                return -1;
            }
            catch { return -1; }
        }

        private static bool IsEffectlessSweep(BANS_GSSweepCheck sweep)
        {
            return CountArrayMember(sweep, "EffectIDList") == 0
                && CountArrayMember(sweep, "EffectIDListForSceneItem") == 0
                && CountArrayMember(sweep, "EffectsWithCondition_Before") == 0
                && CountArrayMember(sweep, "EffectsWithCondition_After") == 0
                && CountArrayMember(sweep, "AbnormalStateEffectList") == 0;
        }

        private static void BuildProjectileShapes(ProjectileRec rec)
        {
            if (rec == null || rec.Built) return;
            BGUProjectileBaseActor p = rec.Actor;
            if (p == null) return;
            UWorld world = _lastWorld;
            if (world == null) return;
            string customMeshName = "";

            // 只跳过列在 IsKnownNonDamageProjectile 里的 Boss 专有辅助/标记弹体
            // （小骊龙减速场、小黄龙电离子层、白衣秀士落点标记）；
            // 不按 socket 或通用类名过滤，避免误伤普通小怪和其它招式。
            // 小骊龙 DonutBullet 的 dmgEffect=1，是实际电圈伤害，不能当辅助标记过滤。
            if (IsKnownNonDamageProjectile(rec.Name))
            {
                if (_markerSkipLogged < 40)
                {
                    _markerSkipLogged++;
                    Log("SKIP utility projectile " + ShortName(rec.Name));
                }
                rec.Built = true;
                return;
            }
            if (IsKnownStateOnlyMagicField(rec.Name))
            {
                if (_markerSkipLogged < 40)
                {
                    _markerSkipLogged++;
                    Log("SKIP state-only field " + ShortName(rec.Name));
                }
                rec.Built = true;
                return;
            }

            BUS_ProjectileConfigInfoComp cfg = null;
            try { cfg = p.ProjectileConfigInfoComp; } catch { }
            rec.Cfg = cfg;
            bool sweepFound, sweepValid, sweepEnabled;
            float sweepDelay;
            bool sweepReady = ReadBulletSweepGate(p, out sweepFound, out sweepValid, out sweepEnabled, out sweepDelay);
            if (sweepFound && !sweepReady)
            {
                if (!rec.SweepWaitLogged)
                {
                    rec.SweepWaitLogged = true;
                    Log("SWEEP WAIT " + ShortName(rec.Name) +
                        " valid=" + (sweepValid ? 1 : 0) +
                        " enable=" + (sweepEnabled ? 1 : 0) +
                        " delay=" + sweepDelay.ToString("0.00", CultureInfo.InvariantCulture));
                }
                return;
            }

            int shapeType = 0;
            bool warning = false;
            float extend = 0f;
            FVector warnOffset = default(FVector);
            bool laser = false;
            float traceLength = 0f;
            if (cfg != null)
            {
                try { shapeType = (int)cfg.CheckShapeType; } catch { }
                try { warning = cfg.bEnableAttackWarning; } catch { }
                try { extend = cfg.AttackWarningExtendSize; } catch { }
                try { warnOffset = cfg.AttackWarningOffset; } catch { }
                try { laser = cfg.bDrawDebug_Laser; } catch { }
                try { traceLength = cfg.TraceLength; } catch { }
            }
            if (shapeType == 6) laser = true;

            // v1.8.3：攻击预警是否真的会触发闪身窗口。
            //   - 子弹(BGUBulletBaseCS)：BUS_BulletSweepCheckCompImpl.AttackWarningUpdate 命中后
            //     无条件发 SweepCheckInPreciseDodgeRange（bAttackWarningTriggerPreciseDodge 对它无效）；
            //   - 魔法场(BGUMagicFieldBaseCS)：只有 bAttackWarningTriggerPreciseDodge=true 才发。
            // bHasDmgEffect=false 的子弹不会走 AttackWarningUpdate，因此不画蓝。
            bool dodgeWarning = false;
            bool hasDmgEffect = false;
            if (rec.IsBullet)
            {
                // Both AttackWarningUpdate and TriggerHitEffectAndPlayFX in the game
                // treat bHasDmgEffect=false as "this bullet has no damage". Read it
                // for every bullet, not only warning-enabled ones. Non-damaging
                // bullets (e.g. BaiYi_03's 50x50x50 Bullet_07 marker) must not be
                // drawn as yellow damage boxes.
                hasDmgEffect = ReadBulletHasDmgEffect(p, true);
                dodgeWarning = warning && hasDmgEffect;
            }
            else if (warning && rec.IsMagicField)
            {
                try { dodgeWarning = cfg != null && cfg.bAttackWarningTriggerPreciseDodge; } catch { }
            }
            rec.HasDmgEffect = hasDmgEffect;
            rec.DodgeWarning = dodgeWarning;
            rec.WarningEnabled = warning;

            if (rec.IsBullet && !hasDmgEffect)
            {
                if (_noDmgBulletLogged < 40)
                {
                    _noDmgBulletLogged++;
                    Log("SKIP bullet no-dmg " + ShortName(rec.Name));
                }
                // Keep it tracked: bHasDmgEffect can be written after the actor is
                // first seen (SetSweepCheckData runs from Evt_OnProjectileIDChanged).
                // RefreshProjectiles re-reads the flag and rebuilds on transitions.
                rec.Built = true;
                return;
            }

            // v1.12.8：不可闪的 warning（dodgeWarn=False）本身已经按黄框绘制；若几何重合
            // 还执行 damage 第二遍，会把同一黄框画两次（黄眉裂缝 24→12 条，金身 48→24 条），
            // 所以只对这种非闪身 warning 去重。
            // v0.855：恢复“蓝黄完全重叠时蓝优先”的规则。v0.853 把同几何 warning+damage 两套
            // 全画出来，实测出现半黄半蓝的边且随视角变化抖动/发白；用户确认完全重叠且蓝开着
            // 只应显示蓝框，取消蓝显示时才显示黄 damage。非重叠的仍先画黄 damage 再画蓝 warning。
            bool sameAsDamage = Math.Abs(extend) < 0.01f &&
                Math.Abs(warnOffset.mX) < 0.01f && Math.Abs(warnOffset.mY) < 0.01f && Math.Abs(warnOffset.mZ) < 0.01f;
            bool skipDuplicateDamage = warning && sameAsDamage && (!dodgeWarning || _showWarn);

            if (laser)
            {
                FVector start = p.GetActorLocation();
                FVector dir = p.GetActorForwardVector();
                float len = traceLength > 1f ? traceLength : 2000f;
                FVector end = new FVector { mX = start.mX + dir.mX * len, mY = start.mY + dir.mY * len, mZ = start.mZ + dir.mZ * len };
                rec.LaserLength = len;
                if (!skipDuplicateDamage)
                {
                    AddWorldLine(rec.Key, start, end, world, false, 800, 2.2f, true);
                    if (Bindings.Count > 0)
                    {
                        Binding last = Bindings[Bindings.Count - 1];
                        if (last != null && last.Key == rec.Key) rec.LaserBind = last;
                    }
                }
                if (warning)
                {
                    AddWorldLine(rec.Key, start, end, world, dodgeWarning, 800, 3.4f, true);
                    if (Bindings.Count > 0)
                    {
                        Binding last = Bindings[Bindings.Count - 1];
                        if (last != null && last.Key == rec.Key) rec.LaserWarnBind = last;
                    }
                }
                rec.Built = true;
                return;
            }

            USceneComponent center = null;
            float radius = 0f;
            FVector extent = default(FVector);
            int shape = 0;

            List<UActorComponent> comps = GetProjectileComponents(p);
            USphereComponent sphere = null;
            UBoxComponent box = null;
            UCapsuleComponent capsule = null;
            float bestBoxVol = 0f;
            for (int i = 0; i < comps.Count; i++)
            {
                UActorComponent c = comps[i];
                USphereComponent sp = c as USphereComponent;
                if (sp != null)
                {
                    float r = 0f;
                    try { r = sp.GetScaledSphereRadius(); } catch { }
                    if (r > 0.5f && (sphere == null || r > radius)) { sphere = sp; radius = r; }
                }
                UBoxComponent bx = c as UBoxComponent;
                if (bx != null)
                {
                    FVector e = default(FVector);
                    try { e = bx.GetScaledBoxExtent(); } catch { }
                    if (e.mX > 0.5f || e.mY > 0.5f || e.mZ > 0.5f)
                    {
                        // v1.1：多个 box 时选体积最大的（小的是碰撞代理/占位）
                        float vol = (float)Math.Abs(e.mX * e.mY * e.mZ);
                        if (box == null || vol > bestBoxVol) { box = bx; bestBoxVol = vol; }
                    }
                }
                UCapsuleComponent cp = c as UCapsuleComponent;
                if (cp != null)
                {
                    float r = 0f;
                    try { r = cp.GetScaledCapsuleRadius(); } catch { }
                    if (r > 0.5f) capsule = cp;
                }
            }

            if (shapeType == 1 && box != null) shape = 2;
            else if (shapeType == 2 && sphere != null) shape = 1;
            else if (shapeType == 3 && capsule != null) shape = 3;
            else if (sphere != null) shape = 1;
            else if (box != null) shape = 2;
            else if (capsule != null) shape = 3;

            if (shape == 1)
            {
                center = sphere;
                radius = sphere.GetScaledSphereRadius();
            }
            else if (shape == 2)
            {
                center = box;
                try { extent = box.GetScaledBoxExtent(); } catch { }
            }
            else if (shape == 3)
            {
                center = capsule;
                try { radius = capsule.GetScaledCapsuleRadius(); } catch { }
            }

            // ProjectileCheckShapeType.CustomShape (5): the game has no UBox/USphere/UShape
            // component for these. Its AttackWarningUpdate builds a Box shape from the custom
            // StaticMeshComponent's local bounding-box extent. Falling back to actor bounds
            // includes the projectile's Niagara/FX and draws absurdly huge boxes (BaiYi_03's
            // multiple wave projectiles were the first obvious case).
            if (shapeType == 5)
            {
                center = null;
                shape = 0;
                radius = 0f;
                extent = default(FVector);
                UStaticMeshComponent custom = null;
                try { custom = p.GetCustomCollisionComp(); } catch { }
                if (custom != null)
                {
                    try
                    {
                        UStaticMesh sm = custom.StaticMesh;
                        if (sm != null) customMeshName = sm.GetFullName(null);
                    }
                    catch { }
                    FVector bmin = default(FVector);
                    FVector bmax = default(FVector);
                    bool gotBounds = false;
                    try { custom.GetLocalBounds(out bmin, out bmax); gotBounds = true; } catch { }
                    if (gotBounds)
                    {
                        FVector e = new FVector
                        {
                            mX = (float)Math.Abs(bmax.mX - bmin.mX) * 0.5f,
                            mY = (float)Math.Abs(bmax.mY - bmin.mY) * 0.5f,
                            mZ = (float)Math.Abs(bmax.mZ - bmin.mZ) * 0.5f
                        };
                        if (e.mX > 0.5f || e.mY > 0.5f || e.mZ > 0.5f)
                        {
                            center = custom;
                            extent = e;
                            shape = 2;
                        }
                    }
                    if (center != null && _customShapeLogged < 20)
                    {
                        FVector ws = new FVector { mX = 1f, mY = 1f, mZ = 1f };
                        try { ws = custom.GetWorldScale(); } catch { }
                        _customShapeLogged++;
                        Log("CUSTOM " + ShortName(rec.Name) +
                            " comp=" + ShortName(objname_safe(custom)) +
                            " e=" + extent.mX.ToString("F0", CultureInfo.InvariantCulture) + "," +
                            extent.mY.ToString("F0", CultureInfo.InvariantCulture) + "," +
                            extent.mZ.ToString("F0", CultureInfo.InvariantCulture) +
                            " ws=" + ws.mX.ToString("F2", CultureInfo.InvariantCulture) + "," +
                            ws.mY.ToString("F2", CultureInfo.InvariantCulture) + "," +
                            ws.mZ.ToString("F2", CultureInfo.InvariantCulture));
                    }
                }
            }
            rec.CustomMesh = customMeshName;
            rec.CustomIsCylinder = !string.IsNullOrEmpty(customMeshName) &&
                customMeshName.IndexOf("BasicShapes/Cylinder", StringComparison.OrdinalIgnoreCase) >= 0;
            rec.CustomIsSphere = !string.IsNullOrEmpty(customMeshName) &&
                customMeshName.IndexOf("BasicShapes/Sphere", StringComparison.OrdinalIgnoreCase) >= 0;
            rec.CheckComp = center;

            if (rec.BuildAttempts == 0)
            {
                rec.BuildAttempts = 1;
                Log("BUILD " + ShortName(rec.Name) + " type=" + shapeType + " comps=" + comps.Count +
                    " shape=" + shape + " r=" + radius.ToString("F1", CultureInfo.InvariantCulture) +
                    " e=" + extent.mX.ToString("F0", CultureInfo.InvariantCulture) + "," +
                    extent.mY.ToString("F0", CultureInfo.InvariantCulture) + "," +
                    extent.mZ.ToString("F0", CultureInfo.InvariantCulture) +
                    " warn=" + warning +
                    " kind=" + (rec.IsBullet ? "bullet" : (rec.IsMagicField ? "mf" : "other")) +
                    " dmgEffect=" + (rec.IsBullet ? (hasDmgEffect ? 1 : 0) : -1) +
                    " dodgeWarn=" + (dodgeWarning ? 1 : 0) +
                    " skipDupDmg=" + (skipDuplicateDamage ? 1 : 0));
                if (cfg != null)
                {
                    Log("CFG " + ShortName(rec.Name) + " type=" + (int)cfg.CheckShapeType +
                        " enable=" + cfg.bEnable + " size=" + cfg.Size.ToString("F1", CultureInfo.InvariantCulture) +
                        " warn=" + cfg.bEnableAttackWarning + " ext=" + cfg.AttackWarningExtendSize.ToString("F1", CultureInfo.InvariantCulture) +
                        " off=" + Fmt(cfg.AttackWarningOffset) + " trace=" + cfg.TraceLength.ToString("F1", CultureInfo.InvariantCulture) +
                        " warnDodge=" + cfg.bAttackWarningTriggerPreciseDodge +
                        " bornWarn=" + cfg.BornAttackWarningTime.ToString("F2", CultureInfo.InvariantCulture) +
                        " dodgeFilterTeam=" + cfg.bPreciseDodgeFilterTeammate +
                        " kind=" + (rec.IsBullet ? "bullet" : (rec.IsMagicField ? "mf" : "other")) +
                        " warnBlue=" + (dodgeWarning ? 1 : 0) +
                        " skipDupDmg=" + (skipDuplicateDamage ? 1 : 0));
                }
                if (_diagEnabled && shape == 2) LogProjectileComps(rec, p, comps);
                if (customMeshName.Length > 0)
                    Log("CHECKMESH " + ShortName(rec.Name) + " " + customMeshName);
            }

            // 魔法场的碰撞组件经常是 1~2cm 的占位球，直接用会用“看不见”。
            // 小于 3 的 shape 改走 ActorBounds 兜底。
            if (center != null)
            {
                float maxE = (float)Math.Max(Math.Abs(extent.mX), Math.Max(Math.Abs(extent.mY), Math.Abs(extent.mZ)));
                if ((shape == 1 && radius < 3f) || (shape == 2 && maxE < 3f) || (shape == 3 && radius < 3f))
                    center = null;
            }

            if (center == null)
            {
                if (shapeType == 5)
                {
                    // Never fall back to ActorBounds for CustomShape: those bounds include
                    // projectile FX and can cover the whole screen. The game's warning box is
                    // the custom StaticMeshComponent's local bounds.
                    if (rec.BuildAttempts <= 1) Log("proj custom missing " + rec.Name);
                    rec.BuildAttempts++;
                    if (rec.BuildAttempts >= 30) rec.Built = true;
                    return;
                }
                FVector origin = default(FVector);
                FVector aext = default(FVector);
                try { p.GetActorBounds(false, out origin, out aext, false); } catch { }
                if (Math.Abs(aext.mX) > 1.0 || Math.Abs(aext.mY) > 1.0 || Math.Abs(aext.mZ) > 1.0)
                {
                    if (!skipDuplicateDamage)
                        AddActorBox(rec.Key, p, origin, aext, world, false, 800, 1.3f, true);
                    if (warning)
                    {
                        FVector we = new FVector
                        {
                            mX = Math.Abs(aext.mX) + extend,
                            mY = Math.Abs(aext.mY) + extend,
                            mZ = Math.Abs(aext.mZ) + extend
                        };
                        AddActorBox(rec.Key, p, origin, we, world, dodgeWarning, 800, 1.2f, true);
                    }
                    rec.Built = true;
                    Log("BUILT " + ShortName(rec.Name) + " by actor-bounds bindings=" + Bindings.Count);
                    return;
                }
                rec.BuildAttempts++;
                if (rec.BuildAttempts == 1) Log("proj waiting shape " + rec.Name);
                if (rec.BuildAttempts >= 30) rec.Built = true;
                return;
            }

            float shownRadius = radius > 0.5f ? radius : (float)Math.Max(extent.mX, Math.Max(extent.mY, extent.mZ));
            if (!skipDuplicateDamage)
            {
                if (shape == 1) AddCompSphere(rec.Key, center, radius, default(FVector), world, false, 800, 1.3f, true);
                else if (shape == 2)
                {
                    if (shapeType == 5 && rec.CustomIsSphere)
                        AddCompEllipsoid(rec.Key, center, extent, default(FVector), world, false, 800, 1.3f, true, true);
                    else if (shapeType == 5 && rec.CustomIsCylinder)
                        AddCompCylinder(rec.Key, center, extent, default(FVector), world, false, 800, 1.3f, true, true);
                    else
                        AddCompBox(rec.Key, center, extent, default(FVector), world, false, 800, 1.3f, true,
                            shapeType == 5 && UseCustomMeshWorldScale(rec.Name));
                }
                else
                {
                    float h = 0f;
                    try { h = capsule.GetScaledCapsuleHalfHeight(); } catch { }
                    AddCompCapsule(rec.Key, center, radius, h, default(FVector), world, false, 800, 1.3f, true);
                }
            }

            if (warning)
            {
                float wr = shownRadius + Math.Max(0f, extend);
                FVector wo = warnOffset;
                if (shape == 1) AddCompSphere(rec.Key, center, wr, wo, world, dodgeWarning, 800, 1.2f, true);
                else if (shape == 2)
                {
                    FVector we = new FVector { mX = Math.Abs(extent.mX) + extend, mY = Math.Abs(extent.mY) + extend, mZ = Math.Abs(extent.mZ) + extend };
                    if (shapeType == 5 && rec.CustomIsSphere)
                        AddCompEllipsoid(rec.Key, center, we, wo, world, dodgeWarning, 800, 1.2f, true, true);
                    else if (shapeType == 5 && rec.CustomIsCylinder)
                        AddCompCylinder(rec.Key, center, we, wo, world, dodgeWarning, 800, 1.2f, true, true);
                    else
                        AddCompBox(rec.Key, center, we, wo, world, dodgeWarning, 800, 1.2f, true,
                            shapeType == 5 && UseCustomMeshWorldScale(rec.Name));
                }
                else
                {
                    float h = 0f;
                    try { h = capsule.GetScaledCapsuleHalfHeight() + extend; } catch { }
                    AddCompCapsule(rec.Key, center, wr, h, wo, world, dodgeWarning, 800, 1.2f, true);
                }
            }

            rec.Built = true;
            Log("BUILT " + ShortName(rec.Name) + " bindings=" + Bindings.Count);
        }

        private static void CheckPlayerDamage(int now)
        {
            if (_lastWorld == null) return;
            ACharacter player = null;
            try { player = UGameplayStatics.GetPlayerCharacter(_lastWorld, 0); } catch { }
            if (player == null) return;
            string pn = "";
            try { pn = player.GetName(); } catch { }
            if (pn != _lastPlayerName)
            {
                _lastPlayerName = pn;
                _lastPlayerHp = -1f;
            }
            float hp = ReadHp(player);
            if (hp < 0f)
            {
                if (!_hpFailLogged) { _hpFailLogged = true; Log("HP read failed"); }
                return;
            }
            _hpFailLogged = false;
            if (_lastPlayerHp < 0f) Log("HP init " + hp.ToString("F0", CultureInfo.InvariantCulture));
            if (_lastPlayerHp >= 0f && hp < _lastPlayerHp - 0.01f)
            {
                LogDamage(player, _lastPlayerHp - hp, hp);
            }
            _lastPlayerHp = hp;
        }

        private static float ReadHp(AActor actor)
        {
            if (actor == null) return -1f;
            List<UActorComponent> comps = GetActorComponents(actor);
            if (!_hpDiagLogged)
            {
                _hpDiagLogged = true;
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] == null) continue;
                    if (sb.Length > 0) sb.Append(",");
                    sb.Append(comps[i].GetType().Name);
                }
                Log("HP comps=" + sb.ToString());
            }
            for (int i = 0; i < comps.Count; i++)
            {
                float v = ReadHpFromComp(comps[i]);
                if (v >= 0f) return v;
            }
            return -1f;
        }

        private static float ReadHpFromComp(UActorComponent c)
        {
            if (c == null) return -1f;
            Type t = c.GetType();
            if (t.Name.IndexOf("BeAttackedComp", StringComparison.Ordinal) < 0) return -1f;
            try
            {
                FieldInfo f = t.GetField("VictimAttrCon", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return -1f;
                object attr = f.GetValue(c);
                if (attr == null) return -1f;
                MethodInfo m = attr.GetType().GetMethod("GetFloatValue");
                if (m == null)
                {
                    Type[] ifaces = attr.GetType().GetInterfaces();
                    for (int j = 0; j < ifaces.Length && m == null; j++)
                        m = ifaces[j].GetMethod("GetFloatValue");
                }
                if (m == null) return -1f;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 1) return -1f;
                object enumValue = Enum.ToObject(ps[0].ParameterType, 151); // EBGUAttrFloat.Hp
                object r = m.Invoke(attr, new object[] { enumValue });
                if (r == null) return -1f;
                return Convert.ToSingle(r, CultureInfo.InvariantCulture);
            }
            catch { }
            return -1f;
        }

        private static void LogDamage(AActor player, float delta, float hp)
        {
            try
            {
                FVector p = player.GetActorLocation();
                StringBuilder sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("HH:mm:ss.fff"));
                sb.Append("\tdmg=").Append(delta.ToString("F0", CultureInfo.InvariantCulture));
                sb.Append("\thp=").Append(hp.ToString("F0", CultureInfo.InvariantCulture));
                sb.Append("\tpos=").Append(p.mX.ToString("F0", CultureInfo.InvariantCulture)).Append(",")
                  .Append(p.mY.ToString("F0", CultureInfo.InvariantCulture)).Append(",")
                  .Append(p.mZ.ToString("F0", CultureInfo.InvariantCulture));
                sb.Append("\tboss=").Append(GetBossInfo(player));
                sb.Append("\tproj=");
                bool first = true;
                foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
                {
                    ProjectileRec rec = kv.Value;
                    if (rec == null || rec.Actor == null) continue;
                    FVector ap;
                    try { ap = rec.Actor.GetActorLocation(); } catch { continue; }
                    float dx = (float)(ap.mX - p.mX);
                    float dy = (float)(ap.mY - p.mY);
                    float dz = (float)(ap.mZ - p.mZ);
                    float d = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (!first) sb.Append(";");
                    first = false;
                    sb.Append(rec.Name).Append("@").Append(d.ToString("F0", CultureInfo.InvariantCulture));
                }
                string line = sb.ToString();
                File.AppendAllText(_damageLog, line + "\r\n", new UTF8Encoding(false));
                Log("DAMAGE " + line);
            }
            catch { }
        }

        private static bool ReadBoolMember(object obj, string name, bool def)
        {
            object v = GetMember(obj, name);
            if (v == null) return def;
            try { return Convert.ToBoolean(v); } catch { return def; }
        }

        private static string GetBossInfo(AActor player)
        {
            try
            {
                if (player == null) return "?";
                FVector pp = player.GetActorLocation();
                TObjectIterator<ABGUCharacter> it = UObject.GetObjects<ABGUCharacter>(
                    EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                ABGUCharacter best = null;
                float bestD = 8000f;
                float bestDX = 0, bestDY = 0, bestDZ = 0;
                foreach (ABGUCharacter c in it)
                {
                    if (c == null || c.IsPendingKill || IsPlayerActor(c)) continue;
                    FVector cp;
                    try { cp = c.GetActorLocation(); } catch { continue; }
                    float dx = (float)(cp.mX - pp.mX);
                    float dy = (float)(cp.mY - pp.mY);
                    float dz = (float)(cp.mZ - pp.mZ);
                    float d = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d < bestD) { best = c; bestD = d; bestDX = dx; bestDY = dy; bestDZ = dz; }
                }
                if (best == null) return "?";
                string mont = "?";
                try
                {
                    UAnimMontage m = best.GetCurrentMontage();
                    if (m != null) mont = m.GetFullName(null);
                }
                catch { }
                return best.GetName() + "@" + bestD.ToString("F0", CultureInfo.InvariantCulture) + ":" + mont;
            }
            catch { return "?"; }
        }

        /// <summary>在 UActorCompContainerCS.CompCSs 里找指定类型的 C# 组件（不依赖 UObject 组件表）。</summary>
        private static object FindActorCsComponent(AActor actor, string typeName)
        {
            try
            {
                List<UActorComponent> comps = GetActorComponents(actor);
                for (int i = 0; i < comps.Count; i++)
                {
                    UActorComponent c = comps[i];
                    if (c == null) continue;
                    if (c.GetType().Name != "UActorCompContainerCS") continue;
                    object listObj = GetMember(c, "CompCSs");
                    if (listObj == null) listObj = GetMember(c, "CompsRef");
                    IEnumerable list = listObj as IEnumerable;
                    if (list == null) continue;
                    foreach (object o in list)
                    {
                        if (o == null) continue;
                        if (o.GetType().Name == typeName) return o;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>子弹 warning 是否真的会触发闪身：BUC_BulletSweepCheckData.bHasDmgEffect。</summary>
        private static bool ReadBulletHasDmgEffect(AActor actor, bool fallback)
        {
            object comp = FindActorCsComponent(actor, "BUS_BulletSweepCheckCompImpl");
            if (comp == null) return fallback;
            object data = GetMember(comp, "BulletSweepCheckData");
            if (data == null) return fallback;
            return ReadBoolMember(data, "bHasDmgEffect", fallback);
        }

        // BUS_BulletSweepCheckCompImpl.OnTickWithGroup 的真实门控：
        //   CheckShapeIsValid && EnableSweepCheck && SweepDelayTimer <= 0
        // 才调用 AttackWarningUpdate / SweepCheckUpdate。SweepDelayTimer 来自
        // FUStBulletExpandDesc.BulletSweepCheckDelayTime；龙卷风这类先出生、
        // 后进入伤害/闪身窗口的投射物会先停在延迟计时里。
        private static bool ReadBulletSweepGate(AActor actor, out bool found, out bool shapeValid,
                                                out bool enabled, out float delayTimer)
        {
            found = false;
            shapeValid = true;
            enabled = true;
            delayTimer = 0f;
            try
            {
                object comp = FindActorCsComponent(actor, "BUS_BulletSweepCheckCompImpl");
                if (comp == null) return true;
                object data = GetMember(comp, "BulletSweepCheckData");
                if (data == null) return true;
                found = true;
                shapeValid = ReadBoolMember(data, "CheckShapeIsValid", true);
                enabled = ReadBoolMember(data, "EnableSweepCheck", true);
                delayTimer = ReadFloatMember(data, "SweepDelayTimer", 0f);
                return shapeValid && enabled && delayTimer <= 0f;
            }
            catch { return true; }
        }

        private static List<UActorComponent> GetActorComponents(AActor actor)
        {
            List<UActorComponent> list = new List<UActorComponent>();
            if (actor == null) return list;
            EnsureCompClass();
            if (_actorCompSubclass.Value == null) return list;
            try
            {
                TArrayUnsafe<UActorComponent> comps = actor.GetComponentsByClass(_actorCompSubclass);
                if (comps == null) return list;
                foreach (UActorComponent c in comps)
                    if (c != null) list.Add(c);
            }
            catch { }
            return list;
        }

        private static List<UActorComponent> GetProjectileComponents(BGUProjectileBaseActor p)
        {
            List<UActorComponent> list = new List<UActorComponent>();
            EnsureCompClass();
            if (_actorCompSubclass.Value == null) return list;
            try
            {
                TArrayUnsafe<UActorComponent> comps = p.GetComponentsByClass(_actorCompSubclass);
                if (comps == null) return list;
                foreach (UActorComponent c in comps)
                {
                    if (c != null) list.Add(c);
                }
            }
            catch { }
            return list;
        }

        private static void EnsureCompClass()
        {
            if (_compClassReady) return;
            _compClassReady = true;
            try
            {
                UClass cls = UObject.FindObject<UClass>(null, "/Script/Engine.ActorComponent", false);
                _actorCompSubclass = new TSubclassOf<UActorComponent>();
                _actorCompSubclass.SetClass(cls);
            }
            catch { }
        }

        // The TriggerEffect debug path only handles Circle/Rect/etc.; AnnularSector
        // is drawn inside SelectUnitsInAnnularSector when this global is enabled.
        private static void SetSelectRangeDebug(bool on)
        {
            try
            {
                Type type = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        type = a.GetType("b1.SelectRangeDebugInfo");
                        if (type != null) break;
                    }
                    catch { }
                }
                if (type == null) return;
                PropertyInfo p = type.GetProperty("EnableDebugForSelectRange",
                    BindingFlags.Public | BindingFlags.Static);
                if (p == null) return;
                p.SetValue(null, on, null);
                if (on && !_selectRangeDebugLogged)
                {
                    _selectRangeDebugLogged = true;
                    Log("SELECTRANGEDEBUG on");
                }
            }
            catch { }
        }

        // Turn on the game's own skill-effect range debug draw for a boss.
        // This is the same switch used by BUS_TriggerEffectCompSvr.DebugDrawLogic.
        private static void EnableBossSkillEffectDebug(ABGUCharacter c)
        {
            try
            {
                Type util = null;
                Type udType = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (util == null) util = asm.GetType("b1.BGU_DataUtil");
                        if (udType == null) udType = asm.GetType("b1.BUC_UnitDebugData");
                    }
                    catch { }
                    if (util != null && udType != null) break;
                }
                if (util == null || udType == null) return;
                foreach (MethodInfo mi in util.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (mi.Name != "GetReadOnlyData" || !mi.IsGenericMethodDefinition) continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(AActor) ||
                        mi.GetGenericArguments().Length != 1) continue;
                    MethodInfo getter = mi.MakeGenericMethod(udType);
                    object ud = getter.Invoke(null, new object[] { c });
                    if (ud == null) return;
                    PropertyInfo dp = udType.GetProperty("DrawSkillEffectArea",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (dp != null) dp.SetValue(ud, true, null);
                    if (!_unitDebugLogged)
                    {
                        _unitDebugLogged = true;
                        Log("UNITDEBUG skillEffectArea=on char=" + ShortName(objname_safe(c)));
                    }
                    return;
                }
            }
            catch { }
        }

        // Diagnostic only: reliably report the boss's current montage from C#,
        // because Lua FindAllOf does not see the streamed BossRush actors.
        private static void LogBossMontages()
        {
            int now = Environment.TickCount;
            if (now - _lastBossMontageLogMs < 1000) return;
            _lastBossMontageLogMs = now;
            try
            {
                TObjectIterator<ABGUCharacter> it = UObject.GetObjects<ABGUCharacter>(
                    EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                foreach (ABGUCharacter c in it)
                {
                    if (c == null || c.IsPendingKill || IsPlayerActor(c)) continue;
                    string cn = objname_safe(c);
                    if (string.IsNullOrEmpty(cn) ||
                        cn.IndexOf("ChuiLong", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    UAnimMontage m = null;
                    try
                    {
                        ACharacter ac = c as ACharacter;
                        if (ac != null) m = ac.GetCurrentMontage();
                    }
                    catch { }
                    Log("BOSSMONT char=" + ShortName(cn) +
                        " montage=" + (m != null ? ShortName(objname_safe(m)) : "none"));
                }
            }
            catch (Exception e)
            {
                Log("BOSSMONT ERR " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static string SkillDescValue(object v)
        {
            if (v == null) return "null";
            if (v is string) return (string)v;
            Type vt = v.GetType();
            if (vt.IsEnum) return v.ToString();
            if (vt.FullName != null && vt.FullName == "BtlShare.FUStRange")
            {
                object rt = GetField(vt, v, "RangeType");
                object rp = GetField(vt, v, "RangeParam");
                return "{type=" + (rt == null ? "null" : rt.ToString()) +
                    ",param=" + SkillDescValue(rp) + "}";
            }
            IEnumerable en = v as IEnumerable;
            if (en != null)
            {
                StringBuilder esb = new StringBuilder();
                esb.Append("[");
                bool first = true;
                foreach (object x in en)
                {
                    if (!first) esb.Append(",");
                    first = false;
                    esb.Append(x == null ? "null" : x.ToString());
                }
                esb.Append("]");
                return esb.ToString();
            }
            try { return v.ToString(); } catch { return "?"; }
        }

        // Dump the SkillEffect descriptors used by LYS attack_08/09
        // (BAN_GSTriggerEffect). These drive the lightning hit area.
        private static void DumpSkillEffectDescs()
        {
            if (_skillDescLogged) return;
            try
            {
                Type dbType = BGUFunctionLibraryCS_BgwType();
                if (dbType == null) return;
                MethodInfo getDesc = null;
                foreach (MethodInfo mi in dbType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (mi.Name != "GetSkillEffectDesc") continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(int) &&
                        ps[1].ParameterType == typeof(AActor))
                    {
                        getDesc = mi;
                        break;
                    }
                }
                if (getDesc == null) return;
                ABGUCharacter target = null;
                try
                {
                    TObjectIterator<ABGUCharacter> it = UObject.GetObjects<ABGUCharacter>(
                        EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                    foreach (ABGUCharacter c in it)
                    {
                        if (c == null || c.IsPendingKill || IsPlayerActor(c)) continue;
                        string nm = objname_safe(c);
                        if (!string.IsNullOrEmpty(nm) &&
                            nm.IndexOf("ChuiLong", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            target = c;
                            break;
                        }
                    }
                }
                catch { }
                if (target == null) target = FindFocusPlayer();
                if (target == null) return;

                int[] ids = { 30250801, 30250802, 30250803, 30250901, 30250902, 30250903,
                              30250904, 30250905, 30250906 };
                int got = 0;
                foreach (int id in ids)
                {
                    object desc = null;
                    try { desc = getDesc.Invoke(null, new object[] { id, target }); }
                    catch (Exception e) { Log("SKILLDESC invoke id=" + id + " " + e.GetType().Name + ": " + e.Message); }
                    if (desc == null) continue;
                    got++;
                    Type dt = desc.GetType();
                    StringBuilder sb = new StringBuilder();
                    sb.Append("SKILLDESC id=").Append(id).Append(" target=").Append(ShortName(objname_safe(target)));
                    string[] fields = { "EffectType", "EffectCategory", "TargetBase", "TargetCount",
                                        "TargetFilter", "TargetTypeFilter", "AffiliationTypeFilter",
                                        "Range", "EffectParamsInt", "EffectParamsFloat", "EffectParamsStr" };
                    foreach (string fn in fields)
                    {
                        object v = GetField(dt, desc, fn);
                        sb.Append(" ").Append(fn).Append("=").Append(SkillDescValue(v));
                    }
                    Log(sb.ToString());
                    try
                    {
                        string raw = desc.ToString();
                        if (!string.IsNullOrEmpty(raw) && raw.Length < 4000)
                            Log("SKILLDESC_RAW id=" + id + " " + raw);
                    }
                    catch { }
                }
                if (got > 0) _skillDescLogged = true;
            }
            catch (Exception e)
            {
                Log("SKILLDESC ERR " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void ScanProjectiles(bool force = false)
        {
            if (_lastWorld == null) return;
            int now = Environment.TickCount;
            if (force)
            {
                // 多个 spawn notify 可能同一毫秒到达；25ms 合并一次足够抓到刚生成的 actor。
                if (unchecked(now - _lastForcedScanMs) < 25) return;
                _lastForcedScanMs = now;
            }
            else
            {
                if (now - _lastScanMs < 400) return;
                _lastScanMs = now;
            }
            try
            {
                TObjectIterator<BGUProjectileBaseActor> it = UObject.GetObjects<BGUProjectileBaseActor>(
                    EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                int found = 0;
                foreach (BGUProjectileBaseActor p in it)
                {
                    if (p == null || p.IsPendingKill) continue;
                    try { if (p.IsDead()) continue; } catch { }
                    string name = p.GetFullName(null);
                    if (string.IsNullOrEmpty(name) || name.IndexOf("Default__", StringComparison.Ordinal) >= 0) continue;
                    found++;
                    string addr = p.GetAddress().ToInt64().ToString(CultureInfo.InvariantCulture);
                    AddProjectile(name, addr, "", "");
                    if (Projectiles.Count >= MAX_TRACKED_PROJECTILES) break;
                }
                Log("scan projectiles=" + found + " tracked=" + Projectiles.Count);
            }
            catch (Exception e)
            {
                Log("scan " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void RefreshProjectiles()
        {
            if (Projectiles.Count == 0) return;
            ABGUCharacter player = GetPlayerCharacter();
            FVector ppos = default(FVector);
            bool hasPlayer = player != null;
            if (hasPlayer) ppos = player.GetActorLocation();

            List<string> remove = new List<string>();
            foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
            {
                ProjectileRec rec = kv.Value;
                if (rec == null || rec.Actor == null || !rec.Actor.IsValidLowLevel() || rec.Actor.IsPendingKill)
                {
                    remove.Add(kv.Key);
                    continue;
                }
                try { if (rec.Actor.IsDead()) { remove.Add(kv.Key); continue; } } catch { }
                // v1.5.2：撤销 v1.4 的 bEnable/可见性/45 秒自动撤框——
                // 裂地/地面火这类 actor 的 bEnable 本来就是 false，撤了会把正常判定框全删掉。
                // 只在 actor 失效/IsDead/projend 时撤框。
                rec.LastSeen = Environment.TickCount;
                if (!rec.Built) BuildProjectileShapes(rec);
                else if (rec.IsBullet && !IsKnownNonDamageProjectile(rec.Name))
                {
                    // BUC_BulletSweepCheckData.bHasDmgEffect is written by SetSweepCheckData on
                    // Evt_OnProjectileIDChanged. If we catch the actor immediately at spawn it can
                    // still be the default false. Reading it only once at build made the bullet's
                    // warning shape stay yellow forever (dodgeable but no blue box). It is also
                    // the gate for drawing damage (non-damaging bullets like BaiYi Bullet_07 must
                    // stay hidden), so re-check it for every bullet.
                    bool nowHas = ReadBulletHasDmgEffect(rec.Actor, rec.HasDmgEffect);
                    if (nowHas != rec.HasDmgEffect)
                    {
                        if (_projectileReclassLogged < 20)
                        {
                            _projectileReclassLogged++;
                            Log("PROJ RECLASS " + ShortName(rec.Name) +
                                " dmgEffect=" + (nowHas ? 1 : 0));
                        }
                        ClearKey(rec.Key);
                        rec.Built = false;
                        BuildProjectileShapes(rec);
                    }
                }

                if (rec.LaserBind != null)
                {
                    FVector start = rec.Actor.GetActorLocation();
                    FVector dir = rec.Actor.GetActorForwardVector();
                    float len = rec.LaserLength > 1f ? rec.LaserLength : 2000f;
                    FVector end = new FVector { mX = start.mX + dir.mX * len, mY = start.mY + dir.mY * len, mZ = start.mZ + dir.mZ * len };
                    rec.LaserBind.WorldA = start;
                    rec.LaserBind.WorldB = end;
                    if (rec.LaserWarnBind != null)
                    {
                        rec.LaserWarnBind.WorldA = start;
                        rec.LaserWarnBind.WorldB = end;
                    }
                }
            }

            for (int i = 0; i < remove.Count; i++) RemoveProjectile(remove[i]);
        }

        private static void RemoveProjectile(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            ProjectileRec rec;
            if (Projectiles.TryGetValue(key, out rec))
            {
                Projectiles.Remove(key);
                if (rec != null)
                {
                    try
                    {
                        FVector cl = default(FVector);
                        FRotator cr = default(FRotator);
                        if (rec.CheckComp != null)
                        {
                            cl = rec.CheckComp.GetWorldLocation();
                            cr = rec.CheckComp.GetWorldRotation();
                        }
                        Log("PROJ END " + ShortName(rec.Name) +
                            " loc=" + Fmt(cl) +
                            " rot=" + (int)cr.mPitch + "," + (int)cr.mYaw + "," + (int)cr.mRoll +
                            " age=" + (Environment.TickCount - rec.BornMs));
                    }
                    catch { }
                }
            }
            ClearKey(key);
            if (Bindings.Count == 0 && Projectiles.Count == 0) _wantUpdates = false;
        }

        private static ABGUCharacter GetPlayerCharacter()
        {
            UWorld world = _lastWorld;
            if (world == null) return null;
            try
            {
                ACharacter ch = UGameplayStatics.GetPlayerCharacter(world, 0);
                return ch as ABGUCharacter;
            }
            catch { return null; }
        }

        private static ABGUCharacter FindFocusPlayer()
        {
            if (_focusPlayer != null)
            {
                try
                {
                    if (_focusPlayer.IsValidLowLevel() && !_focusPlayer.IsPendingKill) return _focusPlayer;
                }
                catch { }
                _focusPlayer = null;
            }
            ABGUCharacter p = GetPlayerCharacter();
            if (p != null) { _focusPlayer = p; return p; }
            int now = Environment.TickCount;
            if (now - _lastFocusFind < 1000) return null;
            _lastFocusFind = now;
            try
            {
                TObjectIterator<ABGUCharacter> it = UObject.GetObjects<ABGUCharacter>(
                    EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                foreach (ABGUCharacter c in it)
                {
                    if (c == null || c.IsPendingKill) continue;
                    if (IsPlayerActor(c)) { _focusPlayer = c; return c; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// v1.7.2：保持满棍势（风灵“无限棍势”对应）。
        /// 棍势 = EBGUAttrFloat.Pevalue(191)，上限 = PevalueMax(39)。
        /// 每 50ms 读一次，只有低于上限才写回上限；大圣模式的 880 会自动按当前上限走。
        /// </summary>
        private static void UpdateFocusLock()
        {
            if (!_focusLock) return;
            int now = Environment.TickCount;
            if (now - _lastFocusApply < 50) return;
            _lastFocusApply = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            try
            {
                float max = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.PevalueMax);
                float cur = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Pevalue);
                if (!_focusInitLogged)
                {
                    _focusInitLogged = true;
                    string pn = "?";
                    try { pn = p.GetName(); } catch { }
                    Log("FOCUS player=" + pn + " cur=" + cur.ToString("F1", CultureInfo.InvariantCulture) +
                        " max=" + max.ToString("F1", CultureInfo.InvariantCulture));
                }
                if (max > 0.5f && cur >= 0f && cur < max - 0.5f)
                {
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.Pevalue, max);
                    if (now - _lastFocusLog > 1000)
                    {
                        _lastFocusLog = now;
                        Log("FOCUS refill cur=" + cur.ToString("F1", CultureInfo.InvariantCulture) +
                            " max=" + max.ToString("F1", CultureInfo.InvariantCulture));
                    }
                }
                _focusFailLogged = false;
            }
            catch (Exception e)
            {
                if (!_focusFailLogged)
                {
                    _focusFailLogged = true;
                    Log("FOCUS fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// v1.10.0/v1.11.0：真正的无敌 = 游戏原生 ImmueDamage(1) 状态，所有普通伤害在
        /// IsDamageValid 处判无效。自定义减伤与 DmgDef 写入已删除（实测 BGUSetAttrValue
        /// 对 DmgDef 不落地，真免伤来自 ImmueDamage，且 DmgDef 最高只能减 80%）。
        /// </summary>
        private static void UpdateInvincibleLock()
        {
            if (!_invincible && !_invincibleRestore) return;
            int now = Environment.TickCount;
            if (now - _lastInvincibleApply < 50) return;
            _lastInvincibleApply = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            try
            {
                if (_invincible)
                {
                    bool immune = BGUFunctionLibraryCS.BGUHasUnitSimpleState(p, EBGUSimpleState.ImmueDamage);
                    if (!immune)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueDamage, false);
                        _invincibleImmuneOwned = true;
                        if (now - _lastInvincibleLog > 1000)
                        {
                            _lastInvincibleLog = now;
                            Log("INVINCIBLE add ImmueDamage (1)");
                        }
                    }
                    if (!_invincibleImmuneLogged)
                    {
                        _invincibleImmuneLogged = true;
                        bool after = BGUFunctionLibraryCS.BGUHasUnitSimpleState(p, EBGUSimpleState.ImmueDamage);
                        Log("INVINCIBLE immune=" + (after ? "1 (ImmueDamage active)" : "0 (ImmueDamage missing)"));
                    }
                    _invincibleFailLogged = false;
                }
                else if (_invincibleRestore)
                {
                    if (_invincibleImmuneOwned)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueDamage, true);
                        _invincibleImmuneOwned = false;
                        Log("INVINCIBLE remove ImmueDamage");
                    }
                    _invincibleRestore = false;
                    Log("INVINCIBLE off done");
                }
            }
            catch (Exception e)
            {
                if (!_invincibleFailLogged)
                {
                    _invincibleFailLogged = true;
                    Log("INVINCIBLE fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// v1.11.0：霸体改为游戏原生 EBGUSimpleState.ImmueStiff(17)。
        /// 原因：实机日志显示 Tenacity 经 BGUSetAttrValue 写入后立即读回仍为 0.00，属性写不落地；
        /// ImmueStiff 在 CalcStiffLevel 中直接返回 -1，且与 ImmueDamage 同走
        /// Evt_UnitSetSimpleState，不依赖属性计算。只移除本 Mod 自己加上的状态。
        /// </summary>
        private static void UpdatePoiseLock()
        {
            if (!_poiseEnabled && !_poiseRestore) return;
            int now = Environment.TickCount;
            if (now - _lastPoiseApply < 50) return;
            _lastPoiseApply = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            try
            {
                if (_poiseEnabled)
                {
                    bool has = BGUFunctionLibraryCS.BGUHasUnitSimpleState(p, EBGUSimpleState.ImmueStiff);
                    if (!_poiseChecked)
                    {
                        _poiseChecked = true;
                        if (!has)
                        {
                            BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueStiff, false);
                            _poiseImmueOwned = true;
                            Log("POISE add ImmueStiff (17)");
                        }
                        else
                        {
                            Log("POISE ImmueStiff already=1");
                        }
                    }
                    else if (!has)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueStiff, false);
                        _poiseImmueOwned = true;
                        if (now - _lastPoiseLog > 1000)
                        {
                            _lastPoiseLog = now;
                            Log("POISE re-add ImmueStiff (17)");
                        }
                    }
                    if (!_poiseImmueLogged)
                    {
                        _poiseImmueLogged = true;
                        bool after = BGUFunctionLibraryCS.BGUHasUnitSimpleState(p, EBGUSimpleState.ImmueStiff);
                        Log("POISE immuneStiff=" + (after ? "1" : "0"));
                    }
                    _poiseFailLogged = false;
                }
                else if (_poiseRestore)
                {
                    if (_poiseImmueOwned)
                    {
                        BGUFunctionLibraryCS.BGUSetUnitSimpleState(p, EBGUSimpleState.ImmueStiff, true);
                        _poiseImmueOwned = false;
                        Log("POISE remove ImmueStiff");
                    }
                    _poiseRestore = false;
                    _poiseChecked = false;
                    _poiseImmueLogged = false;
                    Log("POISE off done");
                }
            }
            catch (Exception e)
            {
                if (!_poiseFailLogged)
                {
                    _poiseFailLogged = true;
                    Log("POISE fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// v1.12.4：法术无冷却不再只加 CancelSkillCD(33)（05:46 实测法术仍冷却），
        /// 改为直接把 BUS_SkillInstsCompSvr.SkillInstsData.SkillCanCastCooldownRemainingTime
        /// 里的剩余冷却时间写成 0（每个游戏帧清零新产生的条目），并把
        /// BeginCalcSkillPreCDTime 重置为 -1 清除预冷却窗口。
        /// IL：TickForSkillCD 对字典中每个 >0 的值减去 DeltaTime；GetSkillCooldownTime 从
        /// 同一个字典取 RemainingCooldownTime，并用 BeginCalcSkillPreCDTime 计算 PreCD。
        /// </summary>
        private static void UpdateSpellNoCdLock()
        {
            if (!_spellNoCdEnabled && !_spellNoCdRestore) return;
            int now = Environment.TickCount;
            if (now == _lastSpellNoCdApply) return; // 每毫秒最多处理一次（实际=每游戏帧）
            _lastSpellNoCdApply = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            try
            {
                if (_spellNoCdEnabled)
                {
                    long addr = 0;
                    try { addr = p.GetAddress().ToInt64(); } catch { }
                    if (addr != 0 && addr != _spellCdPlayerAddr)
                    {
                        _spellCdComp = null; _spellCdData = null; _spellCdNextFind = 0;
                        _spellCdMissingLogged = false; _spellCdPlayerAddr = addr;
                    }
                    if (_spellCdData == null)
                    {
                        if (now < _spellCdNextFind) return;
                        _spellCdNextFind = now + 1000;
                        object comp = null; string compName = null;
                        string[] names = new string[] { "BUS_SkillInstsCompSvr", "BUS_SkillInstsComp" };
                        for (int i = 0; i < names.Length; i++)
                        {
                            comp = FindActorCsComponent(p, names[i]);
                            if (comp != null) { compName = names[i]; break; }
                        }
                        if (comp == null)
                        {
                            if (!_spellCdMissingLogged)
                            {
                                _spellCdMissingLogged = true;
                                Log("SPELLNOCD skill comp missing: tried BUS_SkillInstsCompSvr/BUS_SkillInstsComp on player");
                            }
                            return;
                        }
                        object data = GetMember(comp, "SkillInstsData");
                        if (data == null)
                        {
                            if (!_spellCdMissingLogged)
                            {
                                _spellCdMissingLogged = true;
                                Log("SPELLNOCD " + compName + " SkillInstsData null");
                            }
                            return;
                        }
                        _spellCdComp = comp; _spellCdData = data;
                        Log("SPELLNOCD hooked " + compName + " SkillInstsData=" + data.GetType().Name);
                    }

                    object dictObj = GetMember(_spellCdData, "SkillCanCastCooldownRemainingTime");
                    IDictionary dict = dictObj as IDictionary;
                    if (dict == null)
                    {
                        if (!_spellCdFailLogged)
                        {
                            _spellCdFailLogged = true;
                            Log("SPELLNOCD cooldown dict null/unexpected type=" + (dictObj == null ? "null" : dictObj.GetType().FullName));
                        }
                        return;
                    }
                    List<int> keys = new List<int>();
                    foreach (object k in dict.Keys) keys.Add(Convert.ToInt32(k, CultureInfo.InvariantCulture));
                    int zeroed = 0;
                    float maxBefore = 0f;
                    for (int i = 0; i < keys.Count; i++)
                    {
                        int k = keys[i];
                        object v = dict[k];
                        if (v == null) continue;
                        float remain = Convert.ToSingle(v, CultureInfo.InvariantCulture);
                        if (remain > 0f)
                        {
                            if (remain > maxBefore) maxBefore = remain;
                            dict[k] = 0f;
                            zeroed++;
                        }
                    }
                    bool preReset = false;
                    float pre = -1f;
                    try
                    {
                        object pv = GetMember(_spellCdData, "BeginCalcSkillPreCDTime");
                        if (pv != null) pre = Convert.ToSingle(pv, CultureInfo.InvariantCulture);
                    }
                    catch { }
                    if (pre > 0f)
                    {
                        if (SetMember(_spellCdData, "BeginCalcSkillPreCDTime", -1f)) preReset = true;
                    }
                    if (zeroed > 0 || preReset)
                    {
                        _spellCdTotalZeroed += zeroed;
                        if (now - _spellCdLastLogMs >= 100)
                        {
                            _spellCdLastLogMs = now;
                            Log("SPELLNOCD zeroed remaining cooldown entries=" + zeroed +
                                " maxBefore=" + maxBefore.ToString("0.###", CultureInfo.InvariantCulture) + "s" +
                                " preCDReset=" + (preReset ? 1 : 0) + " dictKeys=" + keys.Count +
                                " totalZeroed=" + _spellCdTotalZeroed);
                        }
                    }
                    _spellNoCdFailLogged = false;
                }
                else if (_spellNoCdRestore)
                {
                    _spellNoCdRestore = false;
                    _spellCdComp = null; _spellCdData = null; _spellCdNextFind = 0;
                    Log("SPELLNOCD off done; stopped zeroing; cooldown values will tick normally again");
                }
            }
            catch (Exception e)
            {
                _spellCdComp = null; _spellCdData = null; _spellCdNextFind = 0;
                if (!_spellCdFailLogged)
                {
                    _spellCdFailLogged = true;
                    Log("SPELLNOCD fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// v1.12.0：箭头判定修改。
        /// ↑=识破（劈棍破棍式）+退寸（戳棍）共用一键，↓=法术无冷却，
        /// ←=翻滚必闪身，→=定身法必出瞬击（技能映射 10518）。
        /// 识破/退寸（v1.12.1）：重棍起手 0.1s（游戏时间）后触发游戏自身的伤害效果命中玩家一次，
        /// 交给游戏“化解攻击”规则处理；0.2s 仅为逻辑窗口记录，无持续危险实体。
        /// 翻滚/定身仍用事件钩子只在单次输入事件内临时打开 PreciseDodgeData 窗口。
        /// </summary>
        private static void UpdateJudgeMods()
        {
            try
            {
                ABGUCharacter p = FindFocusPlayer();
                if (p == null) return;
                long addr = 0;
                try { addr = p.GetAddress().ToInt64(); } catch { }
                if (addr != 0 && addr != _judgePlayerAddr)
                {
                    RemoveJudgeHooks();
                    ResetJudgeState();
                    _judgePlayerAddr = addr;
                }
                int now = Environment.TickCount;
                EnsureJudgeHooks(p, now);
                UpdateJudgeGp(p, now);
                UpdateGpHitTimer(p, now);
            }
            catch (Exception e)
            {
                if (!_judgeHookFailLogged)
                {
                    _judgeHookFailLogged = true;
                    Log("JUDGE fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static void ResetJudgeState()
        {
            _judgeArmorComp = null;
            _judgeArmorData = null;
            _judgeNextFind = 0;
            _judgeCompMissingLogged = false;
            _judgePdComp = null;
            _judgePdData = null;
            _judgePdNextFind = 0;
            _judgePdMissingLogged = false;
            _judgeLastMontage = "";
            _judgePreHRSet = false;
            _gpHitPending = false;
            _gpHitWindowActive = false;
            _gpHpWatchUntil = 0;
            _gpHitCaster = null;
            _gpHitCasterNextScan = 0;
            _gpHitFailLogged = false;
            _judgeHooksInstalled = false;
            _judgeRollEvent = null;
            _judgeMapEvent = null;
            _judgeRollPre = null;
            _judgeRollPost = null;
            _judgeMapPre = null;
            _judgeMapPost = null;
            _judgeRollHookSeen = false;
            _judgeMapHookSeen = false;
            _judgeHookLastCheck = 0;
            _stCompObj = null;
            _stNextFind = 0;
            _stMissingLogged = false;
            _judgeRollSaves.Clear();
            _judgeMapSaves.Clear();
        }

        private static bool ChainHas(Delegate chain, string typeName, string methodName)
        {
            if (chain == null) return false;
            try
            {
                Delegate[] list = chain.GetInvocationList();
                for (int i = 0; i < list.Length; i++)
                {
                    MethodInfo mi = list[i].Method;
                    if (mi != null && mi.Name == methodName && mi.DeclaringType != null &&
                        mi.DeclaringType.Name == typeName)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool ChainHasMethod(Delegate chain, string methodName)
        {
            if (chain == null) return false;
            try
            {
                Delegate[] list = chain.GetInvocationList();
                for (int i = 0; i < list.Length; i++)
                {
                    if (list[i].Method != null && list[i].Method.Name == methodName) return true;
                }
            }
            catch { }
            return false;
        }

        private static void EnsureJudgeHooks(ABGUCharacter p, int now)
        {
            if (_judgeHooksInstalled) return;
            if (now - _judgeHookLastCheck < 250) return;
            _judgeHookLastCheck = now;
            try
            {
                if (_judgeRollEvent == null)
                {
                    object pd = GetJudgePreciseData(p);
                    if (pd == null || _judgePdComp == null) return;
                    object pdEvents = GetMember(_judgePdComp, "BUSEventCollection");
                    if (pdEvents == null) return;
                    _judgeRollEvent = GetMember(pdEvents, "Evt_BeginPreciseDodge");
                    if (_judgeRollEvent == null) return;
                }
                if (_judgeMapEvent == null)
                {
                    object smComp = FindActorCsComponent(p, "BUS_SkillMappingComp");
                    if (smComp == null) return;
                    object smEvents = GetMember(smComp, "BUSEventCollection");
                    if (smEvents == null) return;
                    _judgeMapEvent = GetMember(smEvents, "Evt_OnSkillMappingStart");
                    if (_judgeMapEvent == null) return;
                }

                Delegate rollChain = GetMember(_judgeRollEvent, "_MultiCastDel") as Delegate;
                Delegate mapChain = GetMember(_judgeMapEvent, "_MultiCastDel") as Delegate;
                // 等游戏自己的组件完成订阅后再插到链首/链尾，保证 pre 在 TryPreciseDodge/
                // OnSkillMappingStart 之前、post 在它们之后。
                if (!ChainHas(rollChain, "BUS_PreciseDodgeComp", "TryPreciseDodge")) return;
                if (!ChainHas(mapChain, "BUS_SkillMappingComp", "OnSkillMappingStart")) return;
                if (ChainHasMethod(rollChain, "JudgeOnRollPre") ||
                    ChainHasMethod(mapChain, "JudgeOnMapPre"))
                {
                    _judgeHooksInstalled = true;
                    return;
                }

                _judgeRollPre = new b1.EventDelDefine.Del_TriggerRollSkill(JudgeOnRollPre);
                _judgeRollPost = new b1.EventDelDefine.Del_TriggerRollSkill(JudgeOnRollPost);
                _judgeMapPre = new b1.EventDelDefine.Del_OnSkillMappingStart(JudgeOnMapPre);
                _judgeMapPost = new b1.EventDelDefine.Del_OnSkillMappingStart(JudgeOnMapPost);

                Delegate newRoll = Delegate.Combine(_judgeRollPre, rollChain);
                newRoll = Delegate.Combine(newRoll, _judgeRollPost);
                Delegate newMap = Delegate.Combine(_judgeMapPre, mapChain);
                newMap = Delegate.Combine(newMap, _judgeMapPost);
                if (!SetMember(_judgeRollEvent, "_MultiCastDel", newRoll) ||
                    !SetMember(_judgeMapEvent, "_MultiCastDel", newMap))
                {
                    Log("JUDGE hook install failed (delegate field)");
                    return;
                }
                _judgeHooksInstalled = true;
                _judgeRollHookSeen = false;
                _judgeMapHookSeen = false;
                Log("JUDGE hooks installed rollHandlers=" + rollChain.GetInvocationList().Length +
                    " mapHandlers=" + mapChain.GetInvocationList().Length);
            }
            catch (Exception e)
            {
                if (!_judgeHookFailLogged)
                {
                    _judgeHookFailLogged = true;
                    Log("JUDGE hook fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static void RemoveJudgeHooks()
        {
            try
            {
                if (_judgeRollEvent != null && _judgeRollPre != null && _judgeRollPost != null)
                {
                    Delegate ch = GetMember(_judgeRollEvent, "_MultiCastDel") as Delegate;
                    if (ch != null)
                    {
                        ch = Delegate.Remove(ch, _judgeRollPre);
                        ch = Delegate.Remove(ch, _judgeRollPost);
                        SetMember(_judgeRollEvent, "_MultiCastDel", ch);
                    }
                }
                if (_judgeMapEvent != null && _judgeMapPre != null && _judgeMapPost != null)
                {
                    Delegate ch = GetMember(_judgeMapEvent, "_MultiCastDel") as Delegate;
                    if (ch != null)
                    {
                        ch = Delegate.Remove(ch, _judgeMapPre);
                        ch = Delegate.Remove(ch, _judgeMapPost);
                        SetMember(_judgeMapEvent, "_MultiCastDel", ch);
                    }
                }
            }
            catch { }
            _judgeHooksInstalled = false;
        }

        private static void JudgeOnRollPre(b1.ESkillDirection dir)
        {
            JudgeSave save = new JudgeSave();
            try
            {
                if (!_judgeRollHookSeen)
                {
                    _judgeRollHookSeen = true;
                    Log("JUDGE hook roll event seen");
                }
                if (_judgeLeft)
                {
                    ABGUCharacter p = FindFocusPlayer();
                    object data = p == null ? null : GetJudgePreciseData(p);
                    if (data != null)
                    {
                        float t = ReadFloatMember(data, "CurrentPreciseDodgeTimeSeconds", float.NaN);
                        bool can = ReadBoolMember(data, "CanPreciseDodge", false);
                        if (!float.IsNaN(t))
                        {
                            const float forced = 0.03f;
                            save.Active = true;
                            save.Time = t;
                            save.Can = can;
                            save.ForcedTime = forced;
                            SetMember(data, "CurrentPreciseDodgeTimeSeconds", forced);
                            SetMember(data, "CanPreciseDodge", true);
                            int now = Environment.TickCount;
                            if (now - _judgeLastHookLogMs > 1000)
                            {
                                _judgeLastHookLogMs = now;
                                Log("JUDGE left(shanShen) force roll t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                                    " can=" + (can ? 1 : 0));
                            }
                        }
                    }
                }
            }
            catch { }
            _judgeRollSaves.Push(save);
        }

        private static void JudgeOnRollPost(b1.ESkillDirection dir)
        {
            try
            {
                if (_judgeRollSaves.Count == 0) return;
                JudgeSave save = _judgeRollSaves.Pop();
                if (!save.Active) return;
                ABGUCharacter p = FindFocusPlayer();
                object data = p == null ? null : GetJudgePreciseData(p);
                if (data == null) return;
                float cur = ReadFloatMember(data, "CurrentPreciseDodgeTimeSeconds", float.NaN);
                bool curCan = ReadBoolMember(data, "CanPreciseDodge", false);
                if (!float.IsNaN(cur) && Math.Abs(cur - save.ForcedTime) < 1e-4f &&
                    Math.Abs(cur - save.Time) > 1e-4f)
                    SetMember(data, "CurrentPreciseDodgeTimeSeconds", save.Time);
                if (curCan && !save.Can) SetMember(data, "CanPreciseDodge", false);
            }
            catch { }
        }

        private static void JudgeOnMapPre(int skillId, b1.ESkillDirection dir)
        {
            JudgeSave save = new JudgeSave();
            try
            {
                if (!_judgeMapHookSeen)
                {
                    _judgeMapHookSeen = true;
                    Log("JUDGE hook map event seen");
                }
                if (_judgeRight && skillId == 10518)
                {
                    ABGUCharacter p = FindFocusPlayer();
                    object data = p == null ? null : GetJudgePreciseData(p);
                    if (data != null)
                    {
                        float t = ReadFloatMember(data, "CurrentPreciseDodgeTimeSeconds", float.NaN);
                        bool can = ReadBoolMember(data, "CanPreciseDodge", false);
                        if (!float.IsNaN(t))
                        {
                            const float forced = 0.03f;
                            save.Active = true;
                            save.Time = t;
                            save.Can = can;
                            save.ForcedTime = forced;
                            SetMember(data, "CurrentPreciseDodgeTimeSeconds", forced);
                            SetMember(data, "CanPreciseDodge", true);
                            int now = Environment.TickCount;
                            if (now - _judgeLastHookLogMs > 1000)
                            {
                                _judgeLastHookLogMs = now;
                                Log("JUDGE right(dingShen) force map skill=" + skillId +
                                    " t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                                    " can=" + (can ? 1 : 0));
                            }
                        }
                    }
                }
            }
            catch { }
            _judgeMapSaves.Push(save);
        }

        private static void JudgeOnMapPost(int skillId, b1.ESkillDirection dir)
        {
            try
            {
                if (_judgeMapSaves.Count == 0) return;
                JudgeSave save = _judgeMapSaves.Pop();
                if (!save.Active) return;
                ABGUCharacter p = FindFocusPlayer();
                object data = p == null ? null : GetJudgePreciseData(p);
                if (data == null) return;
                float cur = ReadFloatMember(data, "CurrentPreciseDodgeTimeSeconds", float.NaN);
                bool curCan = ReadBoolMember(data, "CanPreciseDodge", false);
                if (!float.IsNaN(cur) && Math.Abs(cur - save.ForcedTime) < 1e-4f &&
                    Math.Abs(cur - save.Time) > 1e-4f)
                    SetMember(data, "CurrentPreciseDodgeTimeSeconds", save.Time);
                if (curCan && !save.Can) SetMember(data, "CanPreciseDodge", false);
            }
            catch { }
        }

        private static object GetJudgePreciseData(ABGUCharacter p)
        {
            if (_judgePdData != null) return _judgePdData;
            int now = Environment.TickCount;
            if (now < _judgePdNextFind) return null;
            if (_judgePdComp == null)
            {
                _judgePdComp = FindActorCsComponent(p, "BUS_PreciseDodgeComp");
                if (_judgePdComp == null) _judgePdComp = FindActorCsComponent(p, "BUS_PreciseDodgeCompImpl");
                if (_judgePdComp == null)
                {
                    _judgePdNextFind = now + 1000;
                    if (!_judgePdMissingLogged)
                    {
                        _judgePdMissingLogged = true;
                        Log("JUDGE PDCOMP missing");
                    }
                    return null;
                }
            }
            _judgePdData = GetMember(_judgePdComp, "PreciseDodgeData");
            if (_judgePdData == null)
            {
                _judgePdComp = null;
                _judgePdNextFind = now + 1000;
            }
            return _judgePdData;
        }

        private static object GetJudgeArmorData(ABGUCharacter p)
        {
            if (_judgeArmorData != null) return _judgeArmorData;
            int now = Environment.TickCount;
            if (now < _judgeNextFind) return null;
            if (_judgeArmorComp == null)
            {
                _judgeArmorComp = FindActorCsComponent(p, "BUS_ArmorCompImpl");
                if (_judgeArmorComp == null)
                {
                    _judgeNextFind = now + 1000;
                    if (!_judgeCompMissingLogged)
                    {
                        _judgeCompMissingLogged = true;
                        Log("JUDGE ARMORCOMP missing");
                    }
                    return null;
                }
            }
            _judgeArmorData = GetMember(_judgeArmorComp, "ArmorData");
            if (_judgeArmorData == null)
            {
                _judgeArmorComp = null;
                _judgeNextFind = now + 1000;
            }
            return _judgeArmorData;
        }

        private static void UpdateJudgeGp(ABGUCharacter p, int now)
        {
            if (!_judgeUp)
            {
                _judgeLastMontage = "";
                return;
            }
            string mont = MontageName(p);
            if (mont == _judgeLastMontage) return;
            _judgeLastMontage = mont;
            if (string.IsNullOrEmpty(mont) || mont == "?") return;
            string low = mont.ToLowerInvariant();
            // ShortName 是 "AM_x.AM_x" 形式；只认第一段切手技的基名，不认 _start/_loop/_end 等阶段。
            // 避免一次退寸在 start/loop/main 各触发一次（v1.12.0 的日志里曾出现多次音效）。
            int dot = low.IndexOf('.');
            if (dot > 0) low = low.Substring(0, dot);
            low = low.Trim('\'', ' ');
            bool isShiPo = low == "am_wukong_comboa_z_01" || low == "am_wukong_comboa_z_01_weak";
            bool isTuiCun = low == "am_wukong_combob_z_01" || low == "am_wukong_qiang_combob_z_01";
            if (!isShiPo && !isTuiCun) return;
            if (_gpHitPending) return;
            _gpHitPending = true;
            _gpHitPendingElapsedMs = 0f;
            _gpHitPendingKind = isShiPo ? "shiPo" : "tuiCun";
            _gpHitPendingMont = mont;
            _gpHitLastRealMs = now;
            Log("JUDGE gp(" + _gpHitPendingKind + ") arm self-hit delay=0.100s game-time window=0.200s mont=" + mont +
                " stance=" + StanceName(p));
        }

        /// <summary>
        /// 累计游戏时间（按全局倍速折算）到 0.1s 时触发一次原生伤害效果；0.2s 后逻辑窗口关闭。
        /// v1.12.3：0.2s 到点主动 ClearKey 回收 12 条临时黄框（不依赖 UpdateBindings 的过期分支）；
        /// 黄框是纯视觉，从不是世界碰撞体/弹射物。
        /// </summary>
        private static void UpdateGpHitTimer(ABGUCharacter p, int now)
        {
            if (!_gpHitPending && !_gpHitWindowActive && _gpHpWatchUntil == 0) return;
            int dt = now - _gpHitLastRealMs;
            _gpHitLastRealMs = now;
            if (dt < 0) dt = 0;
            if (dt > 250) dt = 250; // 暂停/长卡顿不累计巨量延迟
            float speed = _globalSpeed;
            if (speed <= 0.01f) speed = 1f;
            if (speed > 20f) speed = 20f;
            float gdt = dt * speed;
            if (_gpHitPending)
            {
                _gpHitPendingElapsedMs += gdt;
                if (_gpHitPendingElapsedMs >= GP_SELF_HIT_DELAY_MS)
                {
                    _gpHitPending = false;
                    _gpHitWindowActive = true;
                    _gpHitWindowElapsedMs = 0f;
                    FireGpHit(p, now);
                }
            }
            if (_gpHitWindowActive)
            {
                _gpHitWindowElapsedMs += gdt;
                if (_gpHitWindowElapsedMs >= GP_SELF_HIT_WINDOW_MS)
                {
                    _gpHitWindowActive = false;
                    int id = _gpHitBoxId;
                    for (int i = 0; i < 12; i++) ClearKey("gp:selfhit#" + id + ":" + i);
                    Log("JUDGE gp(" + _gpHitPendingKind + ") self-hit window end; cleared 12 yellow box lines id=" + id +
                        " bindings=" + Bindings.Count + " (0.200s game-time bookkeeping; no lingering visual/entity)");
                }
            }
            if (_gpHpWatchUntil != 0) CheckGpHpHit(p, now);
        }

        private static void FireGpHit(ABGUCharacter p, int now)
        {
            string kind = _gpHitPendingKind;
            string mont = _gpHitPendingMont;
            try
            {
                int eid = SelectGpHitEffect(p);
                if (eid <= 0)
                {
                    Log("JUDGE gp(" + kind + ") self-hit ABORT: no valid SkillDamage effect (nothing sent, no damage risk)");
                    return;
                }
                string casterName = "?";
                try { casterName = p.GetName(); } catch { }
                _gpHitCount++;
                _gpHitBoxId = _gpHitCount;
                bool had288 = false;
                try { had288 = BGUFunctionLibraryCS.BGUHasBuffByID(p, 288); } catch { }
                float hpBefore = ReadGpHpValue(p);
                _gpHpHpBefore = hpBefore;
                _gpHpLastSeen = hpBefore;
                _gpHpWatchUntil = now + 1500;
                Log("JUDGE gp(" + kind + ") self-hit FIRE #" + _gpHitCount + " effect=" + eid +
                    " caster=SELF(" + casterName + ") target=SELF(玩家) mont=" + mont +
                    " had288=" + (had288 ? 1 : 0) + " hpBefore=" + FmtHp(hpBefore) +
                    " -> direct Evt_TriggerNormalDamageEffect on local player (same event BUEffectNormalDamage sends), 1-point-damage-style semantic test; draw yellow box at player CENTER");
                try { DrawGpSelfHitBox(p); } catch (Exception ex) { Log("JUDGE gp box fail " + ex.GetType().Name + ": " + ex.Message); }
                // v1.12.4：TriggerEffectToTarget(p,20280704,p) 实测 HP 仍完全不变（空炮），
                // 说明该 SkillEffectID 没被技能效果派发到正常伤害。直接触发
                // BUEffectNormalDamage 命中时最终发出的同一事件 Evt_TriggerNormalDamageEffect：
                // 目标=本地玩家自己，Attacker=玩家自己，DmgReason=Skill(2)，DmgReasonEffectID=20280704。
                bool eventFired = TryFireDirectNormalDamageEvent(p, eid);
                float hpAfter = ReadGpHpValue(p);
                bool has288 = false;
                try { has288 = BGUFunctionLibraryCS.BGUHasBuffByID(p, 288); } catch { }
                Log("JUDGE gp(" + kind + ") self-hit sent caster=SELF target=SELF; immediate has288=" + (has288 ? 1 : 0) +
                    " hpBefore=" + FmtHp(hpBefore) + " hpAfter=" + FmtHp(hpAfter) +
                    " delta=" + ((hpBefore >= 0f && hpAfter >= 0f) ? (hpBefore - hpAfter).ToString("0.###", CultureInfo.InvariantCulture) : "?") +
                    " directEventFired=" + (eventFired ? 1 : 0));
                CheckGpHpHit(p, now);
                _gpHitFailLogged = false;
            }
            catch (Exception e)
            {
                if (!_gpHitFailLogged)
                {
                    _gpHitFailLogged = true;
                    Log("JUDGE gp(" + kind + ") self-hit fail " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// v1.12.4：跳过 TriggerEffectToTarget 的 SkillEffect 路由，直接对玩家的事件集合调用
        /// Evt_TriggerNormalDamageEffect(Attacker=玩家, cfg{DmgReason=Skill, DmgReasonEffectID}, req, snapshot)，
        /// 这正是 BUEffectNormalDamage.ApplyBySkill_Implement 在普通伤害命中时发出的事件。
        /// 它进入 BUS_BeAttackedComp.OnHandleNormalDamageEffect，从而经过完整的原生受击/化解流程。
        /// 用反射拿事件集合与委托，避免 AOT 对新增泛型/委托类型 JIT 的风险。
        /// </summary>
        private static bool TryFireDirectNormalDamageEvent(ABGUCharacter p, int eid)
        {
            try
            {
                FSkillDamageConfig cfg = new FSkillDamageConfig();
                cfg.DmgReason = EDamageReason.Skill;
                cfg.DmgReasonEffectID = eid;
                cfg.DmgReasonEffectIdx = 0;
                cfg.BuffOwner = null;
                cfg.DamageCalcType = (EDamageCalcType)0;
                cfg.DamageImmueLevel = 0;
                cfg.HPMaxINV10000Damage_Abs = 0f;
                cfg.CameraShakeDA = "";

                FEffectInstReq req = new FEffectInstReq(p);
                try { req.HitLocation = p.GetActorLocation(); } catch { }
                try { req.HitPointNormalDir = p.GetActorRotation(); } catch { }
                try { req.Attacker = p; } catch { }
                FBattleAttrSnapShot snap = new FBattleAttrSnapShot(p, false);

                // 优先：直接找事件集合上的 Evt_TriggerNormalDamageEffect 多播委托。
                // v1.12.4 实机（06:03）日志：玩家的事件集合里该 delegate=null（没有从静态 Get 拿到订阅者），
                // 因此必须允许回退到直接调用唯一的订阅者 BUS_BeAttackedComp.OnHandleNormalDamageEffect。
                object ec = null;
                try
                {
                    Type ecType = FindLoadedType("b1.BUS_EventCollectionCS");
                    if (ecType != null)
                    {
                        MethodInfo get = null;
                        foreach (MethodInfo m in ecType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                        {
                            if (m.Name != "Get") continue;
                            ParameterInfo[] ps = m.GetParameters();
                            if (ps.Length == 1 && ps[0].ParameterType == typeof(AActor)) { get = m; break; }
                        }
                        if (get != null) ec = get.Invoke(null, new object[] { p });
                    }
                }
                catch { ec = null; }
                Delegate del = null;
                int listenerCount = 0;
                if (ec != null)
                {
                    try { del = GetMember(ec, "Evt_TriggerNormalDamageEffect") as Delegate; } catch { del = null; }
                    if (del != null) { try { listenerCount = del.GetInvocationList().Length; } catch { } }
                }
                if (del == null)
                {
                    Log("JUDGE gp direct event: Evt_TriggerNormalDamageEffect delegate null on static Get(actor) collection -> fallback direct invoke BUS_BeAttackedComp.OnHandleNormalDamageEffect");
                    return TryInvokeBeAttackedCompDirect(p, cfg, req, snap, eid);
                }
                object[] args = new object[] { p, cfg, req, snap };
                MethodInfo invoke = del.GetType().GetMethod("Invoke");
                if (invoke == null) { Log("JUDGE gp direct event: delegate Invoke not found"); return false; }
                Log("JUDGE gp direct event -> Evt_TriggerNormalDamageEffect listeners=" + listenerCount +
                    " eid=" + eid + " DmgReason=Skill(2) Attacker=SELF Target=SELF");
                invoke.Invoke(del, args);
                Log("JUDGE gp direct event returned normally");
                return true;
            }
            catch (Exception e)
            {
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                Log("JUDGE gp direct event fail " + inner.GetType().Name + ": " + inner.Message);
                return false;
            }
        }

        private static bool TryInvokeBeAttackedCompDirect(ABGUCharacter p, FSkillDamageConfig cfg, FEffectInstReq req,
                                                          FBattleAttrSnapShot snap, int eid)
        {
            try
            {
                object be = FindActorCsComponent(p, "BUS_BeAttackedComp");
                if (be == null) { Log("JUDGE gp direct invoke: BUS_BeAttackedComp not found on player"); return false; }
                MethodInfo mi = null;
                foreach (MethodInfo m in be.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "OnHandleNormalDamageEffect") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 4 && ps[0].ParameterType == typeof(AActor)) { mi = m; break; }
                }
                if (mi == null) { Log("JUDGE gp direct invoke: OnHandleNormalDamageEffect(4 args) not found"); return false; }
                int subs = 0;
                if (mi != null) { subs = 1; } // 唯一订阅者就是该组件自身（ScanIL refs 确认）
                Log("JUDGE gp direct invoke -> BUS_BeAttackedComp.OnHandleNormalDamageEffect target=" + SafeShortActorName(p) +
                    " eid=" + eid + " DmgReason=Skill(2) Attacker=SELF Target=SELF subscribers=" + subs);
                object[] args = new object[] { p, cfg, req, snap };
                mi.Invoke(be, args);
                Log("JUDGE gp direct invoke returned normally");
                return true;
            }
            catch (Exception e)
            {
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                Log("JUDGE gp direct invoke fail " + inner.GetType().Name + ": " + inner.Message);
                return false;
            }
        }

        private static string SafeShortActorName(AActor a)
        {
            try { return a == null ? "null" : a.GetName(); } catch { return "?"; }
        }

        private static float ReadGpHpValue(ABGUCharacter p)
        {
            try { return BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Hp); }
            catch { return -1f; }
        }

        private static string FmtHp(float v)
        {
            return v < 0f ? "?" : v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 读玩家 HP 判断这次自发伤害有没有落下：HP 不变=要么被识破/退寸化解，要么效果未落地；
        /// HP 下降=命中了但没有被化解。v1.12.5：绝不回血/限幅，就让伤害落地（用户明确要求）。
        /// </summary>
        private static void CheckGpHpHit(ABGUCharacter p, int now)
        {
            if (_gpHpWatchUntil == 0) return;
            float hp = ReadGpHpValue(p);
            if (hp < 0f || _gpHpHpBefore < 0f)
            {
                if (now >= _gpHpWatchUntil)
                {
                    Log("JUDGE gp self-hit HP unreadable; cannot tell damage from success (hp=" + FmtHp(hp) + ")");
                    _gpHpWatchUntil = 0;
                }
                return;
            }
            float delta = _gpHpHpBefore - hp;
            if (delta > 0.01f)
            {
                Log("JUDGE gp self-hit HP DROPPED delta=" + delta.ToString("0.###", CultureInfo.InvariantCulture) +
                    " hp=" + FmtHp(_gpHpHpBefore) + "->" + FmtHp(hp) +
                    " (NO restore/no clamp: let the damage stand) => hit landed but was NOT neutralized (no 识破/退寸 success)");
                _gpHpWatchUntil = 0;
                _gpHpLastSeen = hp;
                return;
            }
            if (now >= _gpHpWatchUntil)
            {
                Log("JUDGE gp self-hit HP unchanged after 1500ms hp=" + FmtHp(hp) +
                    " => either 识破/退寸 neutralized the hit, or the effect did not reach damage (check other logs/visual)");
                _gpHpWatchUntil = 0;
            }
        }

        /// <summary>
        /// 在游戏自己的 SkillDamage 表里挑一个有效的普通伤害效果。
        /// v1.12.1 实机：所有候选的 CanTriggerFightBackCounter 都是 0（包括虎先锋等普通攻击），
        /// 说明这个 flag 不是“可否识破”的判据；v1.12.2 改为选第一个 GetSkillDamageExpandDesc 非空的
        /// SkillDamage 效果，真正让“化解攻击”由受击流程判定。flag 仍记录到日志供分析。
        /// </summary>
        private static int SelectGpHitEffect(ABGUCharacter p)
        {
            if (_gpHitEffectSearched) return _gpHitEffectId;
            _gpHitEffectSearched = true;
            try
            {
                Type db = BGUFunctionLibraryCS_BgwType();
                if (db == null) return 0;
                MethodInfo mi = null;
                foreach (MethodInfo m in db.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "GetSkillDamageExpandDesc") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 3 && ps[0].ParameterType == typeof(int))
                    {
                        mi = m; break;
                    }
                }
                if (mi == null)
                {
                    // 后备：无目标版本的原始表（标志本身是静态数据）
                    foreach (MethodInfo m in db.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name != "GetOriginalSkillDamageExpandDesc") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType == typeof(int)) { mi = m; break; }
                    }
                    if (mi != null) Log("JUDGE gp effect probe: using GetOriginalSkillDamageExpandDesc");
                }
                if (mi == null) { Log("JUDGE gp effect probe: GetSkillDamageExpandDesc not found"); return 0; }
                StringBuilder diag = new StringBuilder();
                for (int i = 0; i < GpHitEffectCandidates.Length; i++)
                {
                    int id = GpHitEffectCandidates[i];
                    object desc = null;
                    try
                    {
                        desc = mi.GetParameters().Length == 3
                            ? mi.Invoke(null, new object[] { id, p, 0 })
                            : mi.Invoke(null, new object[] { id });
                    }
                    catch { }
                    if (desc == null) continue;
                    int can = 0;
                    try
                    {
                        object v = GetField(desc.GetType(), desc, "CanTriggerFightBackCounter");
                        if (v != null) can = Convert.ToInt32(v, CultureInfo.InvariantCulture);
                    }
                    catch { }
                    if (diag.Length > 0) diag.Append(',');
                    diag.Append(id).Append(':').Append(can);
                    _gpHitEffectId = id;
                    Log("JUDGE gp effect pick id=" + id + " CanTriggerFightBackCounter=" + can + " (valid SkillDamage desc; flag not used as 识破 gate)");
                    return id;
                }
                Log("JUDGE gp effect probe: no valid SkillDamage desc among " + GpHitEffectCandidates.Length + " candidates diag=" + diag.ToString());
            }
            catch (Exception e)
            {
                Log("JUDGE gp effect probe fail " + e.GetType().Name + ": " + e.Message);
            }
            return 0;
        }

        private static ABGUCharacter FindGpHitCaster(ABGUCharacter p)
        {
            if (_gpHitCaster != null)
            {
                try
                {
                    if (_gpHitCaster.IsValidLowLevel() && !_gpHitCaster.IsPendingKill && !IsPlayerActor(_gpHitCaster))
                        return _gpHitCaster;
                }
                catch { }
                _gpHitCaster = null;
            }
            int now = Environment.TickCount;
            if (now < _gpHitCasterNextScan) return null;
            _gpHitCasterNextScan = now + 1000;
            try
            {
                FVector pp = p.GetActorLocation();
                TObjectIterator<ABGUCharacter> it = UObject.GetObjects<ABGUCharacter>(
                    EObjectFlags.NoFlags, true, EInternalObjectFlags.None);
                ABGUCharacter best = null;
                float bestD = 8000f;
                foreach (ABGUCharacter c in it)
                {
                    if (c == null || c.IsPendingKill || IsPlayerActor(c)) continue;
                    FVector cp;
                    try { cp = c.GetActorLocation(); } catch { continue; }
                    float dx = (float)(cp.mX - pp.mX);
                    float dy = (float)(cp.mY - pp.mY);
                    float dz = (float)(cp.mZ - pp.mZ);
                    float d = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d < bestD) { best = c; bestD = d; }
                }
                if (best != null)
                {
                    _gpHitCaster = best;
                    string cn = "?";
                    try { cn = best.GetName(); } catch { }
                    Log("JUDGE gp caster pick " + cn + " dist=" + bestD.ToString("F0", CultureInfo.InvariantCulture));
                    return best;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 仅在 UMG 上画一个 0.2s（_animMs 按全局倍速走）的黄色立方体线框，中心就是
        /// AActor.GetActorLocation()（不是相机/屏幕坐标）。用 alwaysShow=true 绕过 show_dmg=0 隐藏。
        /// 这不是游戏碰撞体，只做视觉提示；真正受击由 FireGpHit 的 TriggerEffectToTarget 完成。
        /// </summary>
        private static void DrawGpSelfHitBox(ABGUCharacter p)
        {
            UWorld world = null;
            try { world = p.World; } catch { }
            if (world == null) world = _lastWorld;
            if (world == null) { Log("JUDGE gp box skip: world null"); return; }
            FVector c = p.GetActorLocation();
            float h = 55f;
            FVector[] v = new FVector[8];
            for (int i = 0; i < 8; i++)
            {
                v[i] = new FVector
                {
                    mX = c.mX + ((i & 1) != 0 ? h : -h),
                    mY = c.mY + ((i & 2) != 0 ? h : -h),
                    mZ = c.mZ + ((i & 4) != 0 ? h : -h)
                };
            }
            int[,] edges = new int[,]
            {
                {0,1},{2,3},{4,5},{6,7},
                {0,2},{1,3},{4,6},{5,7},
                {0,4},{1,5},{2,6},{3,7}
            };
            string key = "gp:selfhit#" + _gpHitCount;
            for (int i = 0; i < 12; i++)
            {
                int a = edges[i, 0], b = edges[i, 1];
                AddLinePair(key + ":" + i, v[a], v[b], world, false, 200, 2.4f,
                    null, default(FName), default(FVector), default(FVector), null, false, false,
                    0, 0, 0, true);
            }
            Log("JUDGE gp self-hit yellow box drawn at player CENTER x=" + c.mX.ToString("F0", CultureInfo.InvariantCulture) +
                " y=" + c.mY.ToString("F0", CultureInfo.InvariantCulture) + " z=" + c.mZ.ToString("F0", CultureInfo.InvariantCulture) +
                " half=" + h.ToString("F0", CultureInfo.InvariantCulture) + " dur=200ms(gamescale) lines=12 alwaysShow=1");
        }

        private static bool ApplyFallbackDilation()
        {
            int now = Environment.TickCount;
            // v0.84：回 1x 的复位不能被 500ms 节流吞掉。以前刚加速不到 500ms 就按 Num. 时，
            // 这里直接 return，调用方却已清掉 _fallbackDilationActive，游戏会永久停在旧 dilation。
            bool restoring = Math.Abs(_globalSpeed - 1f) <= 0.0001f;
            if (!restoring && now - _lastFallbackDilation < 500) return false;
            _lastFallbackDilation = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return false;
            try { UGameplayStatics.SetGlobalTimeDilation(p, _globalSpeed); return true; } catch { return false; }
        }

        /// <summary>
        /// v1.12.15（公开 0.83）：恢复正常攻击力。
        /// 0.82 只发 Evt_AttrRefreshReq；2026-12-24 实机收到 sent 后 AtkBase 仍是 Mod 写入后的值（999→1024），
        /// 游戏并未替我们撤销基础攻击的绝对写，因此不能依赖它。
        /// 改为撤销 Mod 自己的写入：目标 = 编辑前原始值 +（当前值 − Mod 最后一次写入值），
        /// 这样编辑期间游戏自然加/减的基础攻击会保留（本次实测期间 +25）。
        /// 只通过游戏 setter 写 AtkBase，由游戏重算派生 Atk；不写 Atk / AtkMul / DmgAddition。
        /// </summary>
        private static void RestoreNormalAttack(ABGUCharacter p, string source)
        {
            float curBase = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkBase);
            float curMul = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkMul);
            float curAtk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Atk);
            float curDmgAdd = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgAddition);
            long addr = 0;
            try { addr = p.GetAddress().ToInt64(); } catch { }
            bool ownerChanged = _baseAtkEditActive && addr != 0 && _baseAtkEditOwnerAddr != 0 && addr != _baseAtkEditOwnerAddr;
            if (!_baseAtkEditActive || float.IsNaN(_baseAtkEditOriginal) || float.IsNaN(_baseAtkEditWritten) || ownerChanged)
            {
                Log("MENU restore normalAtk skipped source=" + source + " reason=" + (ownerChanged ? "player-changed" : "no-active-edit") +
                    " current[base=" + curBase.ToString("0.###", CultureInfo.InvariantCulture) +
                    " mul=" + curMul.ToString("0.###", CultureInfo.InvariantCulture) +
                    " atk=" + curAtk.ToString("0.###", CultureInfo.InvariantCulture) +
                    " dmgAdd=" + curDmgAdd.ToString("0.###", CultureInfo.InvariantCulture) + "]");
                if (ownerChanged)
                {
                    _baseAtkEditActive = false;
                    _baseAtkEditOriginal = float.NaN;
                    _baseAtkEditWritten = float.NaN;
                    _baseAtkEditOwnerAddr = 0;
                }
                return;
            }
            float naturalDelta = curBase - _baseAtkEditWritten;
            float target = _baseAtkEditOriginal + naturalDelta;
            if (target < 0f) target = 0f;
            Log("MENU restore normalAtk source=" + source + " via=preEditSnapshot+delta before[base=" +
                curBase.ToString("0.###", CultureInfo.InvariantCulture) +
                " mul=" + curMul.ToString("0.###", CultureInfo.InvariantCulture) +
                " atk=" + curAtk.ToString("0.###", CultureInfo.InvariantCulture) +
                " dmgAdd=" + curDmgAdd.ToString("0.###", CultureInfo.InvariantCulture) +
                "] saved[orig=" + _baseAtkEditOriginal.ToString("0.###", CultureInfo.InvariantCulture) +
                " written=" + _baseAtkEditWritten.ToString("0.###", CultureInfo.InvariantCulture) +
                "] naturalDelta=" + naturalDelta.ToString("0.###", CultureInfo.InvariantCulture) +
                " target=" + target.ToString("0.###", CultureInfo.InvariantCulture));
            BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.AtkBase, target);
            float afterBase = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkBase);
            float afterMul = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkMul);
            float afterAtk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Atk);
            float afterDmgAdd = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgAddition);
            bool ok = Math.Abs(afterBase - target) <= 0.01f;
            Log("MENU restore normalAtk result=" + (ok ? "restored" : "failed") +
                " after[base=" + afterBase.ToString("0.###", CultureInfo.InvariantCulture) +
                " mul=" + afterMul.ToString("0.###", CultureInfo.InvariantCulture) +
                " atk=" + afterAtk.ToString("0.###", CultureInfo.InvariantCulture) +
                " dmgAdd=" + afterDmgAdd.ToString("0.###", CultureInfo.InvariantCulture) +
                "] source=preEditSnapshot+delta gameSetter=1");
            if (ok)
            {
                _baseAtkEditActive = false;
                _baseAtkEditOriginal = float.NaN;
                _baseAtkEditWritten = float.NaN;
                _baseAtkEditOwnerAddr = 0;
            }
        }

        private static void ApplyMenuCommand()
        {
            if (_atkRestorePending)
            {
                _atkRestorePending = false;
                ABGUCharacter hp = FindFocusPlayer();
                if (hp == null) Log("MENU restore normalAtk skipped source=NumDivide reason=no-player");
                else RestoreNormalAttack(hp, "NumDivide");
            }
            if (_hpPresetApplyPending)
            {
                _hpPresetApplyPending = false;
                ABGUCharacter hp = FindFocusPlayer();
                if (hp == null) Log("HP preset hotkey skipped reason=no-player");
                else
                {
                    float maxHp = BGUFunctionLibraryCS.GetAttrValue(hp, EBGUAttrFloat.HpMax);
                    if (maxHp <= 0f) Log("HP preset hotkey skipped reason=max<=0 max=" + maxHp.ToString("0.###", CultureInfo.InvariantCulture));
                    else
                    {
                        float targetHp = _hpPreset;
                        if (targetHp > maxHp) targetHp = maxHp;
                        if (targetHp < 1f) targetHp = 1f;
                        float beforeHp = BGUFunctionLibraryCS.GetAttrValue(hp, EBGUAttrFloat.Hp);
                        BGUFunctionLibraryCS.BGUSetAttrValue(hp, EBGUAttrFloat.Hp, targetHp);
                        float afterHp = BGUFunctionLibraryCS.GetAttrValue(hp, EBGUAttrFloat.Hp);
                        Log("HP preset hotkey key=NumMultiply target=" + targetHp.ToString("0.###", CultureInfo.InvariantCulture) +
                            " before=" + beforeHp.ToString("0.###", CultureInfo.InvariantCulture) +
                            " max=" + maxHp.ToString("0.###", CultureInfo.InvariantCulture) +
                            " after=" + afterHp.ToString("0.###", CultureInfo.InvariantCulture) + " one-shot");
                    }
                }
            }
            int kind;
            float value;
            if (!TrainerMenu.ConsumeCommand(out kind, out value)) return;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) { Log("MENU cmd no player kind=" + kind); return; }
            try
            {
                if (kind == 1)
                {
                    float max = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.PevalueMax);
                    if (max > 0f && value > max) value = max;
                    if (value < 0f) value = 0f;
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.Pevalue, value);
                    _focusPreset = value;
                    SaveFocusPreset();
                    Log("MENU set focus=" + value.ToString("F1", CultureInfo.InvariantCulture) +
                        " / " + max.ToString("F1", CultureInfo.InvariantCulture) + " preset saved");
                }
                else if (kind == 2)
                {
                    // 面板攻击 Atk 是 AtkBase 与 AtkMul 的派生值；直接写 Atk 会被后续重算覆盖。
                    // 只写基础攻击 AtkBase，让游戏按自身公式重算面板，不改攻击加成/伤害加成。
                    float oldBase = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkBase);
                    float oldMul = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkMul);
                    float oldAtk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Atk);
                    float oldDmgAdd = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgAddition);
                    long atkOwnerAddr = 0;
                    try { atkOwnerAddr = p.GetAddress().ToInt64(); } catch { }
                    if (!_baseAtkEditActive || (atkOwnerAddr != 0 && _baseAtkEditOwnerAddr != 0 && atkOwnerAddr != _baseAtkEditOwnerAddr))
                    {
                        _baseAtkEditOriginal = oldBase;
                        _baseAtkEditWritten = float.NaN;
                        _baseAtkEditOwnerAddr = atkOwnerAddr;
                        _baseAtkEditActive = true;
                    }
                    else if (!float.IsNaN(_baseAtkEditWritten))
                    {
                        // 上一次 Mod 绝对写之后，游戏可能又自然加减了基础攻击（实机见过 +25）。
                        // 再次覆盖前先把这段自然增量并入“原始基线”，否则这次绝对写会把它抹掉。
                        float naturalDelta = oldBase - _baseAtkEditWritten;
                        if (naturalDelta != 0f)
                        {
                            float carried = _baseAtkEditOriginal + naturalDelta;
                            if (carried < 0f) carried = 0f;
                            Log("MENU atk edit carry naturalDelta=" + naturalDelta.ToString("0.###", CultureInfo.InvariantCulture) +
                                " orig=" + _baseAtkEditOriginal.ToString("0.###", CultureInfo.InvariantCulture) +
                                " -> " + carried.ToString("0.###", CultureInfo.InvariantCulture) +
                                " (written=" + _baseAtkEditWritten.ToString("0.###", CultureInfo.InvariantCulture) +
                                " current=" + oldBase.ToString("0.###", CultureInfo.InvariantCulture) + ")");
                            _baseAtkEditOriginal = carried;
                        }
                    }
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.AtkBase, value);
                    float newBase = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkBase);
                    float newMul = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkMul);
                    float newAtk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Atk);
                    float newDmgAdd = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgAddition);
                    _baseAtkEditWritten = newBase;
                    Log("MENU set baseAtk=" + value.ToString("0.###", CultureInfo.InvariantCulture) +
                        " before[base=" + oldBase.ToString("0.###", CultureInfo.InvariantCulture) +
                        " mul=" + oldMul.ToString("0.###", CultureInfo.InvariantCulture) +
                        " atk=" + oldAtk.ToString("0.###", CultureInfo.InvariantCulture) +
                        " dmgAdd=" + oldDmgAdd.ToString("0.###", CultureInfo.InvariantCulture) +
                        "] after[base=" + newBase.ToString("0.###", CultureInfo.InvariantCulture) +
                        " mul=" + newMul.ToString("0.###", CultureInfo.InvariantCulture) +
                        " atk=" + newAtk.ToString("0.###", CultureInfo.InvariantCulture) +
                        " dmgAdd=" + newDmgAdd.ToString("0.###", CultureInfo.InvariantCulture) +
                        "] saved[orig=" + _baseAtkEditOriginal.ToString("0.###", CultureInfo.InvariantCulture) +
                        " written=" + _baseAtkEditWritten.ToString("0.###", CultureInfo.InvariantCulture) + "]");
                }
                else if (kind == 4)
                {
                    RestoreNormalAttack(p, "F9");
                }
                else if (kind == 3)
                {
                    // 只一次性设置当前血量：直接写 Hp；不锁、不改 HpMax，后续受伤/回血由游戏照常处理。
                    float hpMax = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.HpMax);
                    if (hpMax <= 0f)
                    {
                        Log("MENU set hp fail max=" + hpMax.ToString("0.###", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        if (value > hpMax) value = hpMax;
                        if (value < 1f) value = 1f;
                        float oldHp = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Hp);
                        BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.Hp, value);
                        float newHp = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Hp);
                        _hpPreset = value;
                        SaveHpPreset();
                        Log("MENU set hp=" + value.ToString("0.###", CultureInfo.InvariantCulture) +
                            " before=" + oldHp.ToString("0.###", CultureInfo.InvariantCulture) +
                            " max=" + hpMax.ToString("0.###", CultureInfo.InvariantCulture) +
                            " after=" + newHp.ToString("0.###", CultureInfo.InvariantCulture) + " one-shot preset saved");
                    }
                }
                // 2026-12-16：F9 的“应用”也给出声音反馈；此前只有 Lua 热键开关有叮声，容易误判没生效。
                PlaySfx(true);
            }
            catch (Exception e)
            {
                Log("MENU apply fail " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void UpdateMenuReadout()
        {
            int now = Environment.TickCount;
            if (now - _lastMenuRead < 250) return;
            _lastMenuRead = now;
            if (!TrainerMenu.Visible) return;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null)
            {
                TrainerMenu.SetCurrent(float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, _focusLock, _invincible, _poiseEnabled,
                    _globalSpeed, _slowPreset, _fastPreset, _focusPreset,
                    _modEnabled, _showWarn, _showDamage, _showBpod);
                return;
            }
            try
            {
                float f = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Pevalue);
                float fm = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.PevalueMax);
                float atk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.AtkBase);
                float hp = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Hp);
                float hpMax = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.HpMax);
                TrainerMenu.SetCurrent(f, fm, atk, hp, hpMax, _focusLock, _invincible, _poiseEnabled,
                    _globalSpeed, _slowPreset, _fastPreset, _focusPreset,
                    _modEnabled, _showWarn, _showDamage, _showBpod);
            }
            catch { }
        }

        private static bool IsPlayerActor(AActor a)
        {
            if (a == null) return false;
            string n = "";
            try { n = a.GetName(); } catch { }
            // CDO/默认对象（Default__BGUPlayerCharacterCS）也会 IsPlayerCharacterCS()==true，
            // 不能当玩家；否则 focus/invincible 会写到 CDO 上，值全是 -1。
            if (string.IsNullOrEmpty(n) || n.StartsWith("Default__", StringComparison.Ordinal)) return false;
            if (IsPlayerName(n)) return true;
            ABGUCharacter ch = a as ABGUCharacter;
            if (ch != null)
            {
                try { if (ch.IsPlayerCharacterCS()) return true; } catch { }
            }
            return false;
        }

        private static bool IsPlayerName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.IndexOf("unit_player", StringComparison.Ordinal) >= 0
                || n.IndexOf("player_wukong", StringComparison.Ordinal) >= 0
                || n.IndexOf("bp_player", StringComparison.Ordinal) >= 0;
        }

        private static UWorld FindWorld(string name, string addr)
        {
            UWorld w = FindByAddr<UWorld>(addr);
            if (w == null) w = Find<UWorld>(name);
            if (w != null) _lastWorld = w;
            return w;
        }

        private static UObject FindObjectSmart(string addr, string fullName)
        {
            UObject o = FindByAddr<UObject>(addr);
            if (o != null && o.GetType() != typeof(UObject)) return o;
            UObject byName = Find<UObject>(fullName);
            if (byName != null) return byName;
            return o;
        }

        private static T FindByAddr<T>(string s) where T : UObject
        {
            long a = ParseAddr(s);
            if (a == 0) return null;
            try { return GCHelper.Find<T>(new IntPtr(a)); }
            catch { return null; }
        }

        private static T Find<T>(string fullName) where T : UObject
        {
            if (string.IsNullOrEmpty(fullName) || fullName == "?") return null;
            T o = null;
            try { o = UObject.FindObject<T>(null, fullName, false); } catch { }
            if (o == null && fullName.IndexOf(' ') >= 0)
            {
                string path = fullName.Substring(fullName.IndexOf(' ') + 1);
                try { o = UObject.FindObject<T>(null, path, false); } catch { }
            }
            return o;
        }

        private static long ParseAddr(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "?") return 0;
            s = s.Trim();
            try
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return Convert.ToInt64(s.Substring(2), 16);
                long v;
                if (long.TryParse(s, out v)) return v;
            }
            catch { }
            return 0;
        }

        private static object GetMember(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                Type t = obj.GetType();
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) return p.GetValue(obj, null);
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(obj);
                Type bt = t.BaseType;
                while (bt != null)
                {
                    p = bt.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic |
                                             BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (p != null) return p.GetValue(obj, null);
                    f = bt.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                          BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (f != null) return f.GetValue(obj);
                    bt = bt.BaseType;
                }
            }
            catch { }
            return null;
        }

        private static bool SetMember(object obj, string name, object value)
        {
            if (obj == null) return false;
            try
            {
                Type t = obj.GetType();
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanWrite)
                {
                    p.SetValue(obj, value, null);
                    return true;
                }
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null)
                {
                    f.SetValue(obj, value);
                    return true;
                }
                Type bt = t.BaseType;
                while (bt != null)
                {
                    p = bt.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic |
                                             BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (p != null && p.CanWrite)
                    {
                        p.SetValue(obj, value, null);
                        return true;
                    }
                    f = bt.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                          BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (f != null)
                    {
                        f.SetValue(obj, value);
                        return true;
                    }
                    bt = bt.BaseType;
                }
            }
            catch { }
            return false;
        }

        private static FVector RingPoint(int plane, float radius, double angle)
        {
            float c = (float)Math.Cos(angle) * radius;
            float s = (float)Math.Sin(angle) * radius;
            if (plane == 0) return new FVector { mX = c, mY = s, mZ = 0 };
            if (plane == 1) return new FVector { mX = c, mY = 0, mZ = s };
            return new FVector { mX = 0, mY = c, mZ = s };
        }

        private static FVector AddVec(FVector a, FVector b)
        {
            return new FVector { mX = a.mX + b.mX, mY = a.mY + b.mY, mZ = a.mZ + b.mZ };
        }

        private static FLinearColor Lerp(FLinearColor a, FLinearColor b, float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return new FLinearColor
            {
                R = a.R + (b.R - a.R) * t,
                G = a.G + (b.G - a.G) * t,
                B = a.B + (b.B - a.B) * t,
                A = a.A + (b.A - a.A) * t
            };
        }

        private static void ClearKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            for (int i = Bindings.Count - 1; i >= 0; i--)
            {
                Binding b = Bindings[i];
                if (b == null || b.Key != key) continue;
                RemoveAt(i);
            }
        }

        private static void ClearBindingsFast()
        {
            // 关卡卸载时不要碰 UMG（控件可能已经跟着页面销毁），只丢引用
            Bindings.Clear();
            Projectiles.Clear();
            ClearDirectWarnState();
            _bindingCount = 0;
            _wantUpdates = false;
        }

        /// <summary>v0.85：画布换代时旧 Binding 仍指向旧 UBorder。先全丢引用（不调 Destroy，避免旧控件进新池），
        /// 再让 UpdateDirectWarnings/事件路径在当前画布上重新建框。调用方须先 GetCanvas 触发换代。</summary>
        private static void CheckWidgetGeneration(string where)
        {
            long gen = HitboxWidgetFactory.Generation;
            if (gen == _widgetGeneration) return;
            long old = _widgetGeneration;
            _widgetGeneration = gen;
            int oldBindings = Bindings.Count;
            int oldProjectiles = Projectiles.Count;
            if (oldBindings > 0 || oldProjectiles > 0)
            {
                Log("CANVAS REBUILD gen=" + old + "->" + gen + " at=" + where +
                    " drop stale bindings=" + oldBindings + " projectiles=" + oldProjectiles +
                    " pool=" + HitboxWidgetFactory.FreeCount);
                ClearBindingsFast();
            }
            else
            {
                Log("CANVAS GENERATION gen=" + old + "->" + gen + " at=" + where + " pool reset");
            }
        }

        private static void SyncWidgetGeneration(string where)
        {
            if (_lastWorld == null) return;
            try
            {
                if (!_lastWorld.IsValidLowLevel()) return;
                // GetCanvas 在旧画布失效/换新画布时会重置池并递增 Generation。
                HitboxWidgetFactory.GetCanvas(_lastWorld);
                CheckWidgetGeneration(where);
            }
            catch { }
        }

        private static void ClearBindings()
        {
            for (int i = Bindings.Count - 1; i >= 0; i--) RemoveAt(i);
            Bindings.Clear();
            Projectiles.Clear();
            ClearDirectWarnState();
            _bindingCount = 0;
            _wantUpdates = false;
        }

        private static void ClearDirectWarnState()
        {
            _warnAttackers.Clear();
            _directWarnActive.Clear();
            _directWarnOwners.Clear();
            _luaWarnKeysByOwner.Clear();
            _lastWarnCacheMs = 0;
        }

        private static string ShortName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            int i = s.LastIndexOf('/');
            string n = i >= 0 ? s.Substring(i + 1) : s;
            int c = n.IndexOf(' ');
            if (c > 0) n = n.Substring(0, c);
            return n;
        }

        private static void Log(string msg)
        {
            try
            {
                string line = DateTime.Now.ToString("HH:mm:ss.fff") + "\t" + msg + "\r\n";
                lock (Lock)
                {
                    if (_logQueue.Count > 5000)
                    {
                        _logDropped++;
                        return;
                    }
                    if (_logDropped > 0 && _logQueue.Count == 0)
                    {
                        _logQueue.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff") + "\tLOG DROPPED " + _logDropped + "\r\n");
                        _logDropped = 0;
                    }
                    _logQueue.Enqueue(line);
                }
            }
            catch { }
        }

        /// <summary>诊断：把一个 Binding 的完整来源打出来（socket/actor/bounds/可见性）。</summary>
        private static void ProbeBinding(Binding b, int idx)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("PROBE #").Append(idx).Append(" key=").Append(ShortName(b.Key ?? "?"));
                sb.Append(" warn=").Append(b.Warning ? 1 : 0);
                sb.Append(" age=").Append(((int)(_animMs - b.BornMs)).ToString(CultureInfo.InvariantCulture));
                sb.Append(" expire=").Append(b.NeverExpire ? -1 : (int)(b.ExpireMs - _animMs));
                if (b.UseSocket && b.Mesh != null)
                {
                    sb.Append(" mesh=").Append(ShortName(objname_safe(b.Mesh)));
                    AActor owner = null;
                    try { owner = b.Mesh.GetOwner(); } catch { }
                    sb.Append(" owner=").Append(ShortName(objname_safe(owner)));
                    FVector sl = default(FVector);
                    FRotator sr = default(FRotator);
                    try { sl = b.Mesh.GetSocketLocation(b.Socket); } catch { }
                    try { sr = b.Mesh.GetSocketRotation(b.Socket); } catch { }
                    sb.Append(" sock=").Append(b.Socket.ToString());
                    sb.Append(" sockLoc=").Append(Fmt(sl));
                    sb.Append(" sockRot=").Append((int)sr.mPitch).Append(",").Append((int)sr.mYaw).Append(",").Append((int)sr.mRoll);
                    if (owner != null)
                    {
                        FVector al = default(FVector);
                        try { al = owner.GetActorLocation(); } catch { }
                        sb.Append(" actor=").Append(ShortName(objname_safe(owner)));
                        sb.Append(" actorLoc=").Append(Fmt(al));
                        FVector bo = default(FVector), be = default(FVector);
                        try { owner.GetActorBounds(false, out bo, out be, false); } catch { }
                        sb.Append(" bounds=").Append(Fmt(bo));
                    }
                }
                else if (b.UseActor && b.Actor != null) sb.Append(" actor=").Append(ShortName(objname_safe(b.Actor)));
                else if (b.UseComp && b.Comp != null)
                {
                    sb.Append(" comp=").Append(ShortName(objname_safe(b.Comp)));
                    FVector cl = default(FVector);
                    FRotator cr = default(FRotator);
                    try { cl = b.Comp.GetWorldLocation(); cr = b.Comp.GetWorldRotation(); } catch { }
                    sb.Append(" loc=").Append(Fmt(cl));
                    sb.Append(" rot=").Append((int)cr.mPitch).Append(",").Append((int)cr.mYaw).Append(",").Append((int)cr.mRoll);
                    UBoxComponent bx = b.Comp as UBoxComponent;
                    if (bx != null)
                    {
                        FVector e = default(FVector);
                        try { e = bx.GetScaledBoxExtent(); } catch { }
                        sb.Append(" ext=").Append((int)e.mX).Append(",").Append((int)e.mY).Append(",").Append((int)e.mZ);
                    }
                    sb.Append(" local=").Append(b.LocalComp ? 1 : 0);
                }
                else sb.Append(" world=").Append(Fmt(b.WorldA));
                Log(sb.ToString());
            }
            catch { }
        }

        private static void DumpProbe()
        {
            Log("PROBE DUMP bindings=" + Bindings.Count + " projectiles=" + Projectiles.Count +
                " widgets=" + HitboxWidgetFactory.LiveCount + " created=" + HitboxWidgetFactory.CreatedCount +
                " pool=" + HitboxWidgetFactory.FreeCount + " skipped=" + _shapesSkipped);
            int n = 0;
            HashSet<string> seen = new HashSet<string>();
            for (int i = 0; i < Bindings.Count && n < 120; i++)
            {
                Binding b = Bindings[i];
                if (b == null) continue;
                string k = (b.Key ?? "?") + "|" + (b.Warning ? 1 : 0);
                if (!seen.Add(k)) continue;
                ProbeBinding(b, i);
                n++;
            }
            foreach (KeyValuePair<string, ProjectileRec> kv in Projectiles)
            {
                ProjectileRec rec = kv.Value;
                if (rec == null) continue;
                Log("PROBE PROJ " + ShortName(rec.Name) + " built=" + rec.Built + " attempts=" + rec.BuildAttempts);
            }
        }

        private static string Fmt(FVector v)
        {
            return v.mX.ToString("F1", CultureInfo.InvariantCulture) + ","
                 + v.mY.ToString("F1", CultureInfo.InvariantCulture) + ","
                 + v.mZ.ToString("F1", CultureInfo.InvariantCulture);
        }

        private static string objname_safe(UObject o)
        {
            if (o == null) return "?";
            try { return o.GetFullName(null); } catch { return "?"; }
        }
    }
}
