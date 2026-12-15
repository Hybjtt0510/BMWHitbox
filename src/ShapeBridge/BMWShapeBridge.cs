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
        public string Version { get { return "0.7-beta"; } }

        // v1.1：段数下调（几何精度略降，控件数直接降 1/3）
        private const int SPHERE_SEGMENTS = 16;
        private const int BULLET_SEGMENTS = 8;
        private const int CYLINDER_SEGMENTS = 16;
        // v1.1：每帧最多允许多少条线（一条线 = 一个 Binding）
        private const int MAX_BINDINGS = 600;
        // v1.8.6：一次 warning/sweep Notify 最多读取多少条 shape；warning 优先。
        private const int MAX_WARN_SHAPES_PER_NOTIFY = 16;
        private const int MAX_SWEEP_SHAPES_PER_NOTIFY = 8;
        // v1.1：投射物/激光这类“永不超时”的框，最多活 20 秒（防止 actor 复用导致常驻）
        private const int NEVER_LIFETIME_MS = 20000;
        // 瞬间伤害没有持续判定：20ms 点亮 + 120ms 衰减后立即消失。
        private const int SKILL_HIT_GROW_MS = 20;
        private const int SKILL_HIT_FADE_MS = 120;
        private const float FLAT_CYLINDER_HEIGHT_RATIO = 0.15f;
        // v1.1：身体 socket 锚点：0=socket 原值（默认），1=actor 中心，2=actor bounds 中心
        private static readonly int BODY_ANCHOR = 0;

        private class Binding
        {
            public UBorder Core;
            public UBorder Glow;
            public UBorder Glow2;
            public UBorder Glow3;
            public UBorder Glow4;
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
        private static UWorld _lastWorld;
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
        private static int _bpodSkipLogged;
        private static string _lastCalib = "";
        private static double _animMs;
        private static int _lastRealMs;
        private static int _lastProjRefresh;
        private static int _lastScanMs;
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
        private static int _lastTickMs;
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
        private static int _warnEvicted;
        private static int _warnDropped;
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
        // ---- v1.7.2 无敌（伤害减免 100%）与菜单读值 ----
        private static bool _invincible;
        private static bool _invincibleInit;
        private static bool _invincibleRestore;
        private static bool _invincibleFailLogged;
        private static float _savedDmgDef;
        private static int _lastInvincibleApply;
        private static int _lastInvincibleLog;
        private static float _globalSpeed = 1f;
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

        public void Init()
        {
            try
            {
                _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "b1", "shape_bridge");
                Directory.CreateDirectory(_dir);
                _events = Path.Combine(_dir, "events.tsv");
                _log = Path.Combine(_dir, "bridge.log");
                _control = Path.Combine(_dir, "control.tsv");
                _damageLog = Path.Combine(_dir, "damage.tsv");
                try { if (File.Exists(_events)) _eventsPos = new FileInfo(_events).Length; } catch { }
                Log("init v" + Version);
                try { LoadFocusPreset(); } catch { }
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
                if (_invincibleInit)
                {
                    ABGUCharacter p = FindFocusPlayer();
                    if (p != null) BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.DmgDef, _savedDmgDef);
                }
            }
            catch { }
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
                // 显示框开启时 2ms 轮询（平均 1ms），Mod 关着/不显示时回到 8ms，减少空闲开销。
                Thread.Sleep(_pollFast ? 1 : 8);
                try { PollEvents(); }
                catch (Exception e) { Log("poll " + e.GetType().Name + ": " + e.Message); }
                try { FlushLog(); } catch { }

                // 启动 3 秒后还没有任何 tick：启用降级驱动
                if (!_fallbackStarted)
                {
                    int now = Environment.TickCount;
                    bool noTick = _lastTickMs == 0 || now - _lastTickMs > 5000;
                    if (noTick && now - _driverStartMs > 3000) StartFallbackDriver();
                }
                // native ticker 注册失败时每 3 秒重试（最多 10 次，避免 TryRunOnGameThread 堆桩）
                if (!_nativeTickerRegistered && _nativeTries < 10)
                {
                    int now = Environment.TickCount;
                    if (now - _lastNativeTry > 3000)
                    {
                        _lastNativeTry = now;
                        QueueNativeRegister();
                    }
                }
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
        /// v1.8.5：蓝/黄框显示时，预先分批创建 2400 个隐藏 UBorder（600 条线 × 4 层），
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
            if (!File.Exists(_events)) return;
            using (FileStream fs = new FileStream(_events, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                if (len < _eventsPos)
                {
                    _eventsPos = 0;
                    _pending = "";
                }
                if (len <= _eventsPos) return;

                fs.Seek(_eventsPos, SeekOrigin.Begin);
                int toRead = (int)Math.Min(len - _eventsPos, 4 * 1024 * 1024);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                _eventsPos += read;
                string txt = Encoding.UTF8.GetString(buf, 0, read);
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
        }

        /// <summary>
        /// v1.2：游戏线程每帧回调（FTicker）。事件处理和 UMG 更新都在这里做，
        /// 后台 PollLoop 只负责读文件、入队、写日志。
        /// </summary>
        private static bool OnGameThreadTick(float deltaTime)
        {
            _lastTickMs = Environment.TickCount;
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
                if (_worldLoading) return true;
                UpdateDirectWarnings(Environment.TickCount);
                TrackPerf();
                UpdatePrewarm();
                UpdateFocusLock();
                UpdateInvincibleLock();
                ApplyMenuCommand();
                ApplyFocusPresetIfPending();
                UpdateMenuReadout();
                if (!NativeSpeed.Ok)
                {
                    // 仅当 native 安装失败且确实处于变速时才回退到 SetGlobalTimeDilation；
                    // 1x 默认不碰 dilation，避免覆盖游戏自己的慢动作。
                    if (Math.Abs(_globalSpeed - 1f) > 0.0001f)
                    {
                        ApplyFallbackDilation();
                        _fallbackDilationActive = true;
                    }
                    else if (_fallbackDilationActive)
                    {
                        ApplyFallbackDilation();
                        _fallbackDilationActive = false;
                    }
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
            return true;
        }

        /// <summary>
        /// v1.8.8：记录真实帧间隔；非 1x 时总是记录，1x 时仅在 monitor.on 时记录，
        /// 用于同时判断降速/加速以及正常 1x 小黄龙等场景的帧率抖动。
        /// 不走被钩住的 QueryPerformanceCounter，直接调用 ntdll 原始接口。
        /// </summary>
        private static void TrackPerf()
        {
            if (_perfUnavailable) return;
            try
            {
                bool slow = Math.Abs(_globalSpeed - 1f) > 0.0001f;
                if (!slow && !_monitorEnabled)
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

                if (!_pdInitLogged)
                {
                    _pdInitLogged = true;
                    Log("MON PD INIT t=" + t.ToString("0.000", CultureInfo.InvariantCulture) +
                        " tol=" + tol.ToString("0.000", CultureInfo.InvariantCulture) +
                        " can=" + (can ? 1 : 0) + " award=" + award + " idx=" + idx);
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
                        " keys=" + keys + " lastWarn=" + lastWarn + " ageMs=" + warnAge);
                }
                else if (!inWin && _pdInWindow)
                {
                    _pdInWindow = false;
                    string lastWarn2 = string.IsNullOrEmpty(_lastWarnKey) ? "none" : ShortName(_lastWarnKey);
                    int warnAge2 = _lastWarnAtMs == 0 ? -1 : (now - _lastWarnAtMs);
                    Log("MON PD end durMs=" + (now - _pdWindowStartMs) + " warnMax=" + _pdWarnMax +
                        " lastWarn=" + lastWarn2 + " ageMs=" + warnAge2);
                }
                else if (inWin)
                {
                    string keys;
                    int wc = CountWarningBindings(out keys);
                    if (_pdWarnMax == 0 && wc > 0)
                        Log("MON PD warnAppear warn=" + wc + " keys=" + keys);
                    if (wc > _pdWarnMax) _pdWarnMax = wc;
                }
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
                string sfxKind = null;
                bool focusLock = _focusLock;
                bool invincible = _invincible;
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
                    else if (s.StartsWith("show_warn=", StringComparison.Ordinal))
                    {
                        bool v = s.EndsWith("1", StringComparison.Ordinal);
                        if (v != _showWarn)
                        {
                            _showWarn = v;
                            // Rebuild projectiles once the game thread next runs: whether
                            // damage bindings exist is decided at build time (duplicate
                            // warning/damage geometry), so in-flight projectiles must be
                            // rebuilt when the warning display changes.
                            _projectileVisibilityDirty = true;
                        }
                    }
                    else if (s.StartsWith("show_dmg=", StringComparison.Ordinal)) _showDamage = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("show_bpod=", StringComparison.Ordinal)) _showBpod = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("focus_lock=", StringComparison.Ordinal)) focusLock = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("invincible=", StringComparison.Ordinal)) invincible = s.EndsWith("1", StringComparison.Ordinal);
                    else if (s.StartsWith("global=", StringComparison.Ordinal))
                    {
                        float g;
                        if (float.TryParse(s.Substring(7), NumberStyles.Float, CultureInfo.InvariantCulture, out g) && g > 0f)
                            _globalSpeed = g;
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
                }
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
                // v1.8.1：SetSpeed 内部按需安装 native 钩子；1x 时这里什么都不装。
                NativeSpeed.SetSpeed(_globalSpeed, Log);
                if (invincible != _invincible)
                {
                    _invincible = invincible;
                    _invincibleFailLogged = false;
                    if (_invincible)
                    {
                        _invincibleInit = false;
                        _invincibleRestore = false;
                        _lastInvincibleLog = 0;
                        Log("INVINCIBLE ON");
                    }
                    else
                    {
                        _invincibleRestore = _invincibleInit;
                        _invincibleInit = false;
                        Log("INVINCIBLE OFF" + (_invincibleRestore ? " (restore pending)" : ""));
                    }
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
                    Log("PROJ REBUILD showWarn=" + (_showWarn ? 1 : 0));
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
                Log("STAT bindings=" + Bindings.Count + " projectiles=" + Projectiles.Count +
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
            if (now - _lastPStateProj > 100)
            {
                _lastPStateProj = now;
                DumpProjectilePState();
            }
            if (now - _lastPStateBody > 500)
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
            int now = Environment.TickCount;
            for (int i = Bindings.Count - 1; i >= 0; i--)
            {
                Binding b = Bindings[i];
                if (b == null) { Bindings.RemoveAt(i); _bindingCount = Bindings.Count; continue; }
                if (b.Warning && !_showWarn) { SetVisible(b, false); continue; }
                if (!b.Warning && !_showDamage) { SetVisible(b, false); continue; }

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
                    pa = new FVector { mX = c.mX + b.OffA.mX, mY = c.mY + b.OffA.mY, mZ = c.mZ + b.OffA.mZ };
                    pb = new FVector { mX = c.mX + b.OffB.mX, mY = c.mY + b.OffB.mY, mZ = c.mZ + b.OffB.mZ };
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
                if (!HitboxWidgetFactory.ProjectToCanvas(world, pa, out a) ||
                    !HitboxWidgetFactory.ProjectToCanvas(world, pb, out e))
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

                if (b.Glow4 != null) SetLine(b.Glow4, mx, my, len, glow3Thick * 1.35f, angle, glow3C);
                if (b.Glow3 != null) SetLine(b.Glow3, mx, my, len, glow3Thick, angle, glow3C);
                if (b.Glow2 != null) SetLine(b.Glow2, mx, my, len, glow2Thick, angle, glow2C);
                if (b.Glow != null) SetLine(b.Glow, mx, my, len, glowThick, angle, glowC);
                SetLine(b.Core, mx, my, len, coreThick, angle, coreC);
                SetVisible(b, true);
            }
        }

        private static void SetLine(UBorder box, float x, float y, float len, float thick, float angle, FLinearColor color)
        {
            if (box == null) return;
            UCanvasPanelSlot slot = box.Slot as UCanvasPanelSlot;
            if (slot == null) return;
            slot.SetPosition(new FVector2D { mX = x, mY = y });
            slot.SetSize(new FVector2D { mX = len, mY = thick });
            box.SetRenderTransformAngle(angle);
            box.SetBrushColor(color);
        }

        private static void SetVisible(Binding b, bool visible)
        {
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
                    ScanProjectiles();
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
                    && radius >= 3000f)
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

        private static FRotator ShapeRotation(USkeletalMeshComponent mesh, FName socket, FVector shapeRot)
        {
            FRotator sock = default(FRotator);
            try { sock = mesh.GetSocketRotation(socket); } catch { }
            FRotator shape = new FRotator
            {
                mPitch = shapeRot.mX,
                mYaw = shapeRot.mY,
                mRoll = shapeRot.mZ
            };
            try { return UMathLibrary.ComposeRotators(sock, shape); } catch { return sock; }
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
            FRotator rot = ShapeRotation(mesh, socket, shapeRot);
            FVector worldOff = RotateByRot(rot, fixedOffset);
            FVector[] c = new FVector[8];
            int idx = 0;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        FVector local = new FVector { mX = ix * hx, mY = iy * hy, mZ = iz * hz };
                        c[idx++] = AddVec(RotateByRot(rot, local), worldOff);
                    }
            int[,] edges = new int[,] {
                {0,1},{1,3},{3,2},{2,0},
                {4,5},{5,7},{7,6},{6,4},
                {0,4},{1,5},{2,6},{3,7}
            };
            for (int i = 0; i < edges.GetLength(0); i++)
                AddSocketLine(key, mesh, socket, c[edges[i, 0]], c[edges[i, 1]], world, warning, dur, 1.3f);
        }

        private static void AddSocketCapsule(string key, USkeletalMeshComponent mesh, FName socket, float radius,
                                              FVector scale, FVector shapeRot, FVector fixedOffset,
                                              UWorld world, bool warning, int dur, int segments)
        {
            float half = (float)Math.Abs(scale.mZ);
            if (half < radius) half = radius;
            if (half <= radius + 0.5f)
            {
                AddSocketSphere(key, mesh, socket, radius, fixedOffset, world, warning, dur, segments);
                return;
            }
            FRotator rot = ShapeRotation(mesh, socket, shapeRot);
            FVector worldOff = RotateByRot(rot, fixedOffset);
            for (int i = 0; i < segments; i++)
            {
                double a0 = Math.PI * 2.0 * i / segments;
                double a1 = Math.PI * 2.0 * (i + 1) / segments;
                for (int s = -1; s <= 1; s += 2)
                {
                    FVector p0 = new FVector { mX = (float)Math.Cos(a0) * radius, mY = (float)Math.Sin(a0) * radius, mZ = s * half };
                    FVector p1 = new FVector { mX = (float)Math.Cos(a1) * radius, mY = (float)Math.Sin(a1) * radius, mZ = s * half };
                    AddSocketLine(key, mesh, socket, AddVec(RotateByRot(rot, p0), worldOff),
                                  AddVec(RotateByRot(rot, p1), worldOff), world, warning, dur, 1.3f);
                }
            }
            double[] ang = new double[] { 0, Math.PI * 0.5, Math.PI, Math.PI * 1.5 };
            for (int i = 0; i < ang.Length; i++)
            {
                FVector a = new FVector { mX = (float)Math.Cos(ang[i]) * radius, mY = (float)Math.Sin(ang[i]) * radius, mZ = -half };
                FVector b = new FVector { mX = a.mX, mY = a.mY, mZ = half };
                AddSocketLine(key, mesh, socket, AddVec(RotateByRot(rot, a), worldOff),
                              AddVec(RotateByRot(rot, b), worldOff), world, warning, dur, 1.3f);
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

        private static bool TryEvictOneDamageBinding()
        {
            for (int i = 0; i < Bindings.Count; i++)
            {
                Binding b = Bindings[i];
                if (b == null || b.Warning) continue;
                RemoveAt(i);
                return true;
            }
            return false;
        }

        private static void AddLinePair(string key, FVector pa, FVector pb, UWorld world, bool warning, int dur, float thick,
                                         USkeletalMeshComponent mesh, FName socket, FVector offA, FVector offB,
                                         USceneComponent comp, bool useComp, bool never, int tailMs = 150,
                                         int growMs = 0, int fadeMs = 0)
        {
            if (world == null) return;
            if (warning && !_showWarn)
            {
                if (_monitorEnabled && _warnSkipShowCount < 20)
                {
                    _warnSkipShowCount++;
                    Log("WARN SKIP showWarn=0 key=" + ShortName(key));
                }
                return;
            }
            if (!warning && !_showDamage) return;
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
                        return;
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
                    return;
                }
            }
            FVector2D a, e;
            bool okA = HitboxWidgetFactory.ProjectToCanvas(world, pa, out a);
            bool okB = HitboxWidgetFactory.ProjectToCanvas(world, pb, out e);
            if (!okA || !okB)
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
            UBorder glow3Box = HitboxWidgetFactory.TryCreateScreenLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(3f, thick * 7.8f), glowFarC);
            UBorder glow2Box = HitboxWidgetFactory.TryCreateScreenLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(2f, thick * 4.2f), glowMidC);
            UBorder glowBox = HitboxWidgetFactory.TryCreateScreenLineColored(world, (float)a.mX, (float)a.mY,
                (float)e.mX, (float)e.mY, Math.Max(1.2f, thick * 2.1f), glowNearC);
            UBorder core = HitboxWidgetFactory.TryCreateScreenLineColored(world, (float)a.mX, (float)a.mY,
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
                return;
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
            _wantUpdates = true;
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
            if (Projectiles.Count >= 24) return;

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

        // 只对已经确认属于“中心 50³ + 外圈扩散波”的几个 actor 使用 CheckComp 世界缩放。
        // 其它 type=5 custom check（黄风大圣 Bullet_06、二郎神 laser、石猿 iceblast 等）
        // 的 local bounds 本来就有各自含义，不能套用这套缩放，否则会凭空出现大方框。
        private static bool UseWaveCheckWorldScale(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("BP_mgd_yuan_anshen_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_mgd_yuan_MengHuanPY_fire_Outer_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_hys_niumo_01_db_C_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("BP_mgd_yangjian_01_axe_donut_C_", StringComparison.OrdinalIgnoreCase) >= 0;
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

            // v1.8.4：可闪身子弹的 warning 几何与伤害体完全重合时（atk0601/0602 等
            // extend=0、offset=0），原先会先画蓝 warning、再画黄 damage，黄色叠在上面把蓝框盖住。
            // 两框完全重合时只保留蓝框；若蓝框显示关着，则仍保留黄 damage（黄框模式仍可用）。
            bool sameAsDamage = Math.Abs(extend) < 0.01f &&
                Math.Abs(warnOffset.mX) < 0.01f && Math.Abs(warnOffset.mY) < 0.01f && Math.Abs(warnOffset.mZ) < 0.01f;
            bool skipDuplicateDamage = _showWarn && warning && dodgeWarning && sameAsDamage;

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
                if (shape == 2) LogProjectileComps(rec, p, comps);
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
                            shapeType == 5 && UseWaveCheckWorldScale(rec.Name));
                }
                else
                {
                    float h = 0f;
                    try { h = capsule.GetScaledCapsuleHalfHeight() + extend; } catch { }
                    AddCompCapsule(rec.Key, center, wr, h, wo, world, dodgeWarning, 800, 1.2f, true);
                }
            }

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
                            shapeType == 5 && UseWaveCheckWorldScale(rec.Name));
                }
                else
                {
                    float h = 0f;
                    try { h = capsule.GetScaledCapsuleHalfHeight(); } catch { }
                    AddCompCapsule(rec.Key, center, radius, h, default(FVector), world, false, 800, 1.3f, true);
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

        private static void ScanProjectiles()
        {
            if (_lastWorld == null) return;
            int now = Environment.TickCount;
            if (now - _lastScanMs < 400) return;
            _lastScanMs = now;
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
                    if (Projectiles.Count >= 24) break;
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

        /// <summary>v1.7.2：无敌 = 伤害减免当前值 100%（DmgDef=10000）。关闭时恢复原值。</summary>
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
                    float cur = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgDef);
                    if (!_invincibleInit)
                    {
                        _savedDmgDef = cur;
                        _invincibleInit = true;
                        Log("INVINCIBLE save dmgdef=" + cur.ToString("F1", CultureInfo.InvariantCulture));
                    }
                    if (cur < 9999.5f)
                    {
                        BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.DmgDef, 10000f);
                        if (now - _lastInvincibleLog > 1000)
                        {
                            _lastInvincibleLog = now;
                            Log("INVINCIBLE set dmgdef " + cur.ToString("F1", CultureInfo.InvariantCulture) + " -> 10000");
                        }
                    }
                    _invincibleFailLogged = false;
                }
                else if (_invincibleRestore)
                {
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.DmgDef, _savedDmgDef);
                    _invincibleRestore = false;
                    _invincibleInit = false;
                    Log("INVINCIBLE restored dmgdef=" + _savedDmgDef.ToString("F1", CultureInfo.InvariantCulture));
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

        private static void ApplyFallbackDilation()
        {
            int now = Environment.TickCount;
            if (now - _lastFallbackDilation < 500) return;
            _lastFallbackDilation = now;
            ABGUCharacter p = FindFocusPlayer();
            if (p == null) return;
            try { UGameplayStatics.SetGlobalTimeDilation(p, _globalSpeed); } catch { }
        }

        private static void ApplyMenuCommand()
        {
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
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.Atk, value);
                    Log("MENU set atk=" + value.ToString("F1", CultureInfo.InvariantCulture));
                }
                else if (kind == 3)
                {
                    float raw = value * 100f;
                    if (raw < 0f) raw = 0f;
                    if (raw > 10000f) raw = 10000f;
                    BGUFunctionLibraryCS.BGUSetAttrValue(p, EBGUAttrFloat.DmgDef, raw);
                    Log("MENU set dmgdef=" + value.ToString("F1", CultureInfo.InvariantCulture) + "% (raw " + raw.ToString("F0", CultureInfo.InvariantCulture) + ")");
                }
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
                TrainerMenu.SetCurrent(float.NaN, float.NaN, float.NaN, float.NaN, _focusLock, _invincible, _globalSpeed, _slowPreset, _fastPreset, _focusPreset);
                return;
            }
            try
            {
                float f = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Pevalue);
                float fm = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.PevalueMax);
                float atk = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.Atk);
                float dmg = BGUFunctionLibraryCS.GetAttrValue(p, EBGUAttrFloat.DmgDef);
                TrainerMenu.SetCurrent(f, fm, atk, dmg, _focusLock, _invincible, _globalSpeed, _slowPreset, _fastPreset, _focusPreset);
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
            }
            catch { }
            return null;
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
