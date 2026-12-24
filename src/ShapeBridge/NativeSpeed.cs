using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace BMWShapeBridge
{
    /// <summary>
    /// v1.8.1：QPC speedhack 的托管入口。默认 1x 不安装 QPC 钩子（零空载开销）；
    /// 第一次把速度设为非 1x 时才安装，之后由 native 的 1x 快路径处理。
    /// </summary>
    public static class NativeSpeed
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int InstallFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SetSpeedFn(float speed);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float GetSpeedFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PatchedFn();

        private static IntPtr _module;
        private static InstallFn _install;
        private static SetSpeedFn _set;
        private static GetSpeedFn _get;
        private static PatchedFn _patched;
        private static bool _tried;
        private static bool _ready;
        private static bool _installTried;
        private static bool _installed;
        private static volatile bool _ok;
        private static float _lastSpeed = 1f;
        private static readonly object _speedLock = new object();

        /// <summary>已安装并对非 1x 速度可用。</summary>
        public static bool Ok { get { return _ok; } }

        /// <summary>
        /// 找同目录的 BMWSpeed.dll。
        /// v0.84：新版官方 CSharpLoader 在 Develop=1 时把 Mod 程序集按字节加载，Assembly.Location 为空，
        /// 直接 Path.GetDirectoryName("") 会抛 ArgumentException，导致整个倍速功能退回到很不可靠的 dilation 兜底。
        /// Assembly.Location 只在非空时才用；无论它是否可用，都从游戏 exe 所在目录 / AppDomain.BaseDirectory
        /// 尝试 CSharpLoader\Mods\&lt;程序集名&gt;\BMWSpeed.dll，并保留 CodeBase 路径作候选。
        /// </summary>
        private static string FindSpeedDll()
        {
            string asmName = typeof(NativeSpeed).Assembly.GetName().Name;
            List<string> candidates = new List<string>();
            try
            {
                string loc = typeof(NativeSpeed).Assembly.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string d = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(d)) candidates.Add(Path.Combine(d, "BMWSpeed.dll"));
                }
            }
            catch { }
            try
            {
                string cb = typeof(NativeSpeed).Assembly.CodeBase;
                if (!string.IsNullOrEmpty(cb))
                {
                    Uri u = new Uri(cb);
                    if (u.IsFile)
                    {
                        string d = Path.GetDirectoryName(u.LocalPath);
                        if (!string.IsNullOrEmpty(d)) candidates.Add(Path.Combine(d, "BMWSpeed.dll"));
                    }
                }
            }
            catch { }
            try
            {
                string d = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
                if (!string.IsNullOrEmpty(d))
                {
                    candidates.Add(Path.Combine(d, "CSharpLoader", "Mods", asmName, "BMWSpeed.dll"));
                    candidates.Add(Path.Combine(d, "CSharpLoader", "Mods", "BMWShapeBridge", "BMWSpeed.dll"));
                }
            }
            catch { }
            try
            {
                string d = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(d))
                {
                    candidates.Add(Path.Combine(d, "CSharpLoader", "Mods", asmName, "BMWSpeed.dll"));
                    candidates.Add(Path.Combine(d, "CSharpLoader", "Mods", "BMWShapeBridge", "BMWSpeed.dll"));
                }
            }
            catch { }
            foreach (string cand in candidates)
            {
                try { if (File.Exists(cand)) return cand; } catch { }
            }
            return null;
        }

        public static bool Init(Action<string> log)
        {
            if (_tried) return _ready;
            _tried = true;
            try
            {
                string path = FindSpeedDll();
                if (string.IsNullOrEmpty(path))
                {
                    log("SPEEDHACK missing BMWSpeed.dll (searched Assembly.Location, CodeBase, game dir CSharpLoader\\Mods\\BMWShapeBridge, BaseDirectory)");
                    return false;
                }
                log("SPEEDHACK dll=" + path);
                _module = LoadLibraryW(path);
                if (_module == IntPtr.Zero)
                {
                    log("SPEEDHACK LoadLibrary fail err=" + Marshal.GetLastWin32Error());
                    return false;
                }
                _install = GetDelegate<InstallFn>(_module, "BMWSpeed_Install");
                _set = GetDelegate<SetSpeedFn>(_module, "BMWSpeed_SetSpeed");
                _get = GetDelegate<GetSpeedFn>(_module, "BMWSpeed_GetSpeed");
                _patched = GetDelegate<PatchedFn>(_module, "BMWSpeed_PatchedCount");
                if (_install == null || _set == null || _get == null)
                {
                    log("SPEEDHACK exports missing");
                    return false;
                }
                _ready = true;
                log("SPEEDHACK loaded (lazy; QPC hook installed on first non-1x speed)");
                return true;
            }
            catch (Exception e)
            {
                log("SPEEDHACK init " + e.GetType().Name + ": " + e.Message);
            }
            return false;
        }

        private static T GetDelegate<T>(IntPtr module, string name) where T : class
        {
            IntPtr p = GetProcAddress(module, name);
            if (p == IntPtr.Zero) return null;
            try { return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T; }
            catch { return null; }
        }

        public static void SetSpeed(float speed, Action<string> log)
        {
            lock (_speedLock)
            {
                if (!_ready || _set == null) return;
                if (float.IsNaN(speed) || speed <= 0f) return;
                if (speed < 0.0001f) speed = 0.0001f;
                if (speed > 20f) speed = 20f;

                if (speed > 0.9999f && speed < 1.0001f)
                {
                    // 默认 1x：不装钩子。用过变速后回到 1x，则让 native 走快路径。
                    if (_installed && Math.Abs(_lastSpeed - speed) > 0.00001f)
                    {
                        _lastSpeed = speed;
                        try { _set(speed); }
                        catch (Exception e) { log("SPEEDHACK set fail " + e.GetType().Name + ": " + e.Message); }
                    }
                    return;
                }

                if (!_installed)
                {
                    if (_installTried) return;
                    _installTried = true;
                    int n = _install();
                    log("SPEEDHACK install patched=" + n);
                    if (n <= 0)
                    {
                        log("SPEEDHACK install failed/patched=0; fallback dilation will be used");
                        return;
                    }
                    _installed = true;
                    _ok = true;
                }

                if (Math.Abs(speed - _lastSpeed) < 0.00001f) return;
                _lastSpeed = speed;
                try { _set(speed); }
                catch (Exception e) { log("SPEEDHACK set fail " + e.GetType().Name + ": " + e.Message); }
            }
        }

        public static float GetLastSpeed()
        {
            lock (_speedLock)
            {
                return _lastSpeed < 0f ? 1f : _lastSpeed;
            }
        }
    }
}
