using System;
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

        public static bool Init(Action<string> log)
        {
            if (_tried) return _ready;
            _tried = true;
            try
            {
                string dir = Path.GetDirectoryName(typeof(NativeSpeed).Assembly.Location);
                string path = Path.Combine(dir, "BMWSpeed.dll");
                if (!File.Exists(path))
                {
                    log("SPEEDHACK missing " + path);
                    return false;
                }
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
