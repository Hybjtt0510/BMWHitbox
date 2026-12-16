using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

// 在不启动游戏的情况下，强制 JIT 编译 BMWShapeBridge 的关键方法，
// 用于提前发现「引用了不存在的类型/方法/构造函数」这类只在运行时才炸的错误。
//
// Usage: VerifyBindings.exe <BMWShapeBridge.dll> <embeddedDir> <csharpLoaderDir>
class VerifyBindings
{
    static string[] _dirs;
    static readonly System.Collections.Generic.Dictionary<string, Assembly> _cache =
        new System.Collections.Generic.Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

    static void Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.WriteLine("usage: VerifyBindings.exe <BMWShapeBridge.dll> <embeddedDir> <csharpLoaderDir>");
            return;
        }
        string dll = args[0];
        _dirs = new string[] { Path.GetDirectoryName(dll), args[1], args[2] };
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs ue)
        {
            Exception ex = ue.ExceptionObject as Exception;
            Console.WriteLine("UNHANDLED " + (ex == null ? ue.ExceptionObject.GetType().FullName : ex.GetType().FullName + ": " + ex.Message));
        };

        try
        {
            Console.WriteLine("step 1: load BMWShapeBridge");
            Assembly asm = Assembly.LoadFrom(dll);
            Console.WriteLine("loaded: " + asm.FullName + " @ " + asm.Location);
            Console.WriteLine("step 2: get type");
            Type t = asm.GetType("BMWShapeBridge.ShapeBridgeMod");
            if (t == null) { Console.WriteLine("FAIL type not found"); Environment.Exit(2); }
            Console.WriteLine("type: " + t.FullName + " base=" + (t.BaseType == null ? "-" : t.BaseType.FullName));
            Console.WriteLine("step 3: PrepareMethod");
            string[] methods = new string[] { "Init", "DeInit", "TryRegisterNativeTicker", "TryUnregisterNativeTicker", "OnTickerNative", "FallbackLoop", "FallbackTick", "TryAddTicker", "OnGameThreadTick", "UpdateAll", "UpdateBindings", "DumpProjectilePState", "DumpBodyPState", "Handle", "AddBans", "AddProjectile", "RefreshProjectiles", "RemoveProjectile", "AddLinePair", "AddCompBox", "LogProjectileComps", "BuildProjectileShapes", "DumpProbe", "ProbeBinding", "FindActorCsComponent", "ReadBulletHasDmgEffect", "ReadBoolMember", "UpdatePrewarm", "SetFastPollTimer", "TrackPerf", "LoadFocusPreset", "SaveFocusPreset", "ApplyFocusPresetIfPending", "UpdatePreciseMonitor", "CountWarningBindings", "ReadFloatMember", "ReadIntMember", "TryEvictOneDamageBinding", "AddShape", "HasSocketOrBone", "ReadShapesObject", "ReadSweepShapes", "AddSocketSphere", "AddSocketBox", "AddSocketCapsule", "ClearKey", "LogMissingSocketDiag", "BoneMatches", "AddSocketLine", "UpdateDirectWarnings", "EnsureWarnAttacker", "RefreshWarnAttackerCache", "AddDirectWarningConfig", "RegisterLuaWarnKey", "RemoveLuaWarnKeysForOwner", "FindWarnAttacker", "ClearDirectWarnState", "ResolveOwnerActor", "ResolveWeaponMesh", "BGUFunctionLibraryCS_BgwType", "IsEnemyHitReactionKey", "IsBodyVolumeSocket", "IsPhysicalBodySocket", "IsPhysicalBodyListChild", "ReadBulletSweepGate", "UpdateInvincibleLock", "UpdatePoiseLock", "UpdateSpellNoCdLock", "UpdateJudgeMods", "UpdateJudgeGp", "UpdateGpHitTimer", "FireGpHit", "SelectGpHitEffect", "FindGpHitCaster", "DrawGpSelfHitBox", "CheckGpHpHit", "ReadGpHpValue", "TryFireDirectNormalDamageEvent", "TryInvokeBeAttackedCompDirect", "EnsureJudgeHooks" };
            int fail = 0;
            foreach (string name in methods)
            {
                MethodInfo m = t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                if (m == null) { Console.WriteLine("MISS " + name); continue; }
                try
                {
                    RuntimeHelpers.PrepareMethod(m.MethodHandle);
                    Console.WriteLine("OK   " + name);
                }
                catch (Exception e)
                {
                    fail++;
                    Console.WriteLine("FAIL " + name + " -> " + e.GetType().FullName + ": " + e.Message);
                }
            }
            Console.WriteLine(fail == 0 ? "ALL OK" : ("FAILED " + fail));
            Environment.Exit(fail == 0 ? 0 : 1);
        }
        catch (Exception e)
        {
            Console.WriteLine("FATAL " + e.GetType().FullName + ": " + e.Message);
            Exception inner = e.InnerException;
            while (inner != null)
            {
                Console.WriteLine("  inner " + inner.GetType().FullName + ": " + inner.Message);
                inner = inner.InnerException;
            }
            Environment.Exit(3);
        }
    }

    static Assembly Resolve(object sender, ResolveEventArgs e)
    {
        string n = new AssemblyName(e.Name).Name;
        Assembly cached;
        if (_cache.TryGetValue(n, out cached)) return cached;
        string file = n + ".dll";
        foreach (string d in _dirs)
        {
            try
            {
                string p = Path.Combine(d, file);
                if (File.Exists(p))
                {
                    Console.WriteLine("resolve " + e.Name + " -> " + p);
                    // 这台机器上 LoadFrom 会因 Mark-of-the-Web 报 0x80131515；用字节加载绕过。
                    // 必须缓存：Assembly.Load(byte[]) 不会按名字去重，加载两次会出现两套类型身份。
                    Assembly a = Assembly.Load(File.ReadAllBytes(p));
                    _cache[n] = a;
                    return a;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("resolve " + e.Name + " FAILED: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        Console.WriteLine("resolve " + e.Name + " -> NOT FOUND in " + string.Join(";", _dirs));
        return null;
    }
}
