using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace BMWShapeBridge
{
    /// <summary>
    /// v1.8.0：现代深色浮层。F9 呼出/隐藏；只在游戏在前台时显示，Alt+Tab 后自动隐藏。
    /// 数值属性由 C# ticker 写；速度/开关通过 menu_cmd.txt 转给 Lua。
    /// </summary>
    public static class TrainerMenu
    {
        private static Action<string> _log;
        private static Thread _thread;
        private static volatile bool _visible;
        private static volatile bool _started;
        private static IntPtr _hwnd;
        private static IntPtr _gameHwnd;
        private static WndProcDelegate _wndProc;

        private static readonly object Sync = new object();
        private static float _curFocus = float.NaN;
        private static float _curFocusMax = float.NaN;
        private static float _curAtk = float.NaN;
        private static float _curSpeed = float.NaN;
        private static float _curSlowPreset = 0.1f;
        private static float _curFastPreset = 10f;
        private static float _curFocusPreset = float.NaN;
        private static bool _curFocusLock;
        private static bool _curInvincible;
        private static bool _curPoise;
        private static string _status = "就绪";

        // v1.8.2：只在数值/开关真的变化时重绘，避免 200ms 定时器导致整个窗口闪烁。
        private static float _shownFocus = float.NaN;
        private static float _shownFocusMax = float.NaN;
        private static float _shownAtk = float.NaN;
        private static float _shownSpeed = float.NaN;
        private static float _shownSlowPreset = float.NaN;
        private static float _shownFastPreset = float.NaN;
        private static float _shownFocusPreset = float.NaN;
        private static bool _shownFocusLock;
        private static bool _shownInvincible;
        private static bool _shownPoise;
        private static bool _readoutReady;

        private static bool _cmdPending;
        private static int _cmdKind;
        private static float _cmdValue;

        private static string _luaCmdPath;
        private static int _luaSeq;

        // GDI resources
        private static IntPtr _brushBg, _brushCard, _brushInput, _brushAccent, _brushAccentDark, _brushSecondary, _brushSecondaryDark, _brushBorder;
        private static IntPtr _fontTitle, _fontH1, _fontLabel, _fontSmall, _fontButton, _fontEdit, _fontLegendKey, _fontLegend, _fontClose;

        private static readonly int ColBg = RGB(20, 20, 24);
        private static readonly int ColCard = RGB(32, 32, 38);
        private static readonly int ColInput = RGB(48, 48, 56);
        private static readonly int ColAccent = RGB(74, 144, 255);
        private static readonly int ColAccentDark = RGB(45, 105, 200);
        private static readonly int ColSecondary = RGB(56, 56, 64);
        private static readonly int ColSecondaryDark = RGB(38, 38, 44);
        private static readonly int ColBorder = RGB(68, 68, 78);
        private static readonly int ColText = RGB(235, 235, 240);
        private static readonly int ColMuted = RGB(150, 150, 162);

        public static bool Visible { get { return _visible; } }

        public static void Start(Action<string> log)
        {
            if (_started) return;
            _started = true;
            _log = log;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "b1", "shape_bridge");
                _luaCmdPath = Path.Combine(dir, "menu_cmd.txt");
                if (File.Exists(_luaCmdPath))
                {
                    string s = File.ReadAllText(_luaCmdPath);
                    int idx = s.IndexOf('\t');
                    int seq;
                    if (int.TryParse(idx > 0 ? s.Substring(0, idx) : s, out seq)) _luaSeq = seq;
                }
            }
            catch { }
            try
            {
                _thread = new Thread(MenuThread);
                _thread.IsBackground = true;
                _thread.Name = "BMWTrainerMenu";
                _thread.Start();
                Log("MENU thread started");
            }
            catch (Exception e)
            {
                Log("MENU start fail " + e.GetType().Name + ": " + e.Message);
            }
        }

        public static void SetCurrent(float focus, float focusMax, float atk, bool focusLock, bool invincible, bool poise, float speed, float slowPreset, float fastPreset, float focusPreset)
        {
            lock (Sync)
            {
                _curFocus = focus;
                _curFocusMax = focusMax;
                _curAtk = atk;
                _curFocusLock = focusLock;
                _curInvincible = invincible;
                _curPoise = poise;
                _curSpeed = speed;
                _curSlowPreset = slowPreset;
                _curFastPreset = fastPreset;
                _curFocusPreset = focusPreset;
            }
        }

        public static bool ConsumeCommand(out int kind, out float value)
        {
            lock (Sync)
            {
                if (!_cmdPending)
                {
                    kind = 0;
                    value = 0f;
                    return false;
                }
                kind = _cmdKind;
                value = _cmdValue;
                _cmdPending = false;
                return true;
            }
        }

        private static void SendCommand(int kind, float value)
        {
            lock (Sync)
            {
                _cmdKind = kind;
                _cmdValue = value;
                _cmdPending = true;
            }
            Log("MENU cmd kind=" + kind + " value=" + value.ToString("F2", CultureInfo.InvariantCulture));
        }

        private static void SendLuaCommand(string cmd)
        {
            lock (Sync)
            {
                _luaSeq++;
                int seq = _luaSeq;
                try
                {
                    if (!string.IsNullOrEmpty(_luaCmdPath))
                        File.WriteAllBytes(_luaCmdPath, Encoding.ASCII.GetBytes(seq.ToString(CultureInfo.InvariantCulture) + "\t" + cmd));
                }
                catch (Exception e)
                {
                    Log("MENU lua cmd write fail " + e.GetType().Name + ": " + e.Message);
                }
            }
            Log("MENU lua cmd " + cmd);
        }

        /// <summary>
        /// v1.10.0：C# 自动安全回 1x 时复用同一份 menu_cmd 通道通知 Lua；
        /// 调用可能来自后台轮询线程，SendLuaCommand 内部已有锁和序号保护。
        /// </summary>
        public static void SendSafeSpeedReset()
        {
            SendLuaCommand("speed_safe");
        }

        private static void Log(string s)
        {
            try { if (_log != null) _log(s); } catch { }
        }

        private static void SetStatus(string s)
        {
            lock (Sync) { _status = s; }
            if (_hwnd != IntPtr.Zero) InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private static void MenuThread()
        {
            try
            {
                CreateResources();
                IntPtr hInstance = GetModuleHandleW(null);
                _wndProc = WndProc;
                WNDCLASSEX wc = new WNDCLASSEX();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
                wc.style = CS_HREDRAW | CS_VREDRAW | CS_DROPSHADOW;
                wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc);
                wc.hInstance = hInstance;
                wc.hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(IDC_ARROW));
                wc.hbrBackground = _brushBg;
                wc.lpszClassName = "BMWTrainerMenuClass";
                ushort atom = RegisterClassExW(ref wc);
                if (atom == 0 && Marshal.GetLastWin32Error() != 1410)
                {
                    Log("MENU RegisterClassEx failed err=" + Marshal.GetLastWin32Error());
                    return;
                }

                int sw = GetSystemMetrics(0);
                int sh = GetSystemMetrics(1);
                int x = Math.Max(0, (sw - 900) / 2);
                int y = Math.Max(0, (sh - 620) / 2);
                IntPtr hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
                    "BMWTrainerMenuClass", "黑神话 Mod 菜单",
                    WS_POPUP | WS_CLIPCHILDREN,
                    x, y, 900, 620, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero)
                {
                    Log("MENU CreateWindowEx failed err=" + Marshal.GetLastWin32Error());
                    return;
                }
                _hwnd = hwnd;
                try
                {
                    IntPtr rgn = CreateRoundRectRgn(0, 0, 901, 621, 30, 30);
                    if (rgn != IntPtr.Zero) SetWindowRgn(hwnd, rgn, true);
                }
                catch { }

                // 输入框（无标准边框；背景/边框由父窗口自绘）
                CreateChild(hwnd, "EDIT", "", 328, 146, 90, 28, 102, _fontEdit, ES_NUMBER | ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 328, 188, 90, 28, 105, _fontEdit, ES_NUMBER | ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 212, 348, 84, 28, 116, _fontEdit, ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 252, 386, 84, 28, 120, _fontEdit, ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 252, 424, 84, 28, 122, _fontEdit, ES_AUTOHSCROLL);

                // 按钮（owner-draw）
                CreateChild(hwnd, "BUTTON", "应用", 430, 146, 70, 28, 103, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 430, 188, 70, 28, 106, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 304, 348, 62, 28, 117, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "慢速", 374, 348, 54, 28, 118, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "快速", 436, 348, 54, 28, 119, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 344, 386, 62, 28, 121, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 344, 424, 62, 28, 123, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "满棍势 · 关", 40, 504, 218, 32, 113, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "无敌 · 关", 268, 504, 218, 32, 114, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "霸体 · 关", 496, 504, 218, 32, 115, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "×", 844, 14, 36, 34, 112, _fontClose, BS_OWNERDRAW);

                SendMessageW(GetDlgItem(hwnd, 102), EM_SETLIMITTEXT, new IntPtr(6), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 105), EM_SETLIMITTEXT, new IntPtr(6), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 116), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 120), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 122), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);

                if (!RegisterHotKey(hwnd, 1, 0, VK_F9))
                    Log("MENU RegisterHotKey F9 failed err=" + Marshal.GetLastWin32Error());
                SetTimer(hwnd, new UIntPtr(1), 200, IntPtr.Zero);
                UpdateGameWindow();
                ShowWindow(hwnd, SW_HIDE);
                Log("MENU window ready (F9)");

                MSG msg;
                while (GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    // Esc 关闭浮窗；在消息循环里拦截，编辑框持有焦点时也能生效。
                    if (_visible && msg.message == WM_KEYDOWN && msg.wParam.ToInt64() == VK_ESCAPE)
                    {
                        HideMenu(true);
                        continue;
                    }
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch (Exception e)
            {
                Log("MENU thread " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void CreateResources()
        {
            _brushBg = CreateSolidBrush(ColBg);
            _brushCard = CreateSolidBrush(ColCard);
            _brushInput = CreateSolidBrush(ColInput);
            _brushAccent = CreateSolidBrush(ColAccent);
            _brushAccentDark = CreateSolidBrush(ColAccentDark);
            _brushSecondary = CreateSolidBrush(ColSecondary);
            _brushSecondaryDark = CreateSolidBrush(ColSecondaryDark);
            _brushBorder = CreateSolidBrush(ColBorder);

            _fontTitle = CreateFontW(-26, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontH1 = CreateFontW(-18, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontLabel = CreateFontW(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontSmall = CreateFontW(-13, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontButton = CreateFontW(-14, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontEdit = CreateFontW(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontLegendKey = CreateFontW(-13, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontLegend = CreateFontW(-13, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _fontClose = CreateFontW(-22, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");

            if (_brushBg == IntPtr.Zero) _brushBg = CreateSolidBrush(ColBg);
            if (_fontTitle == IntPtr.Zero) _fontTitle = GetStockObject(DEFAULT_GUI_FONT);
        }

        private static void CreateChild(IntPtr parent, string cls, string text, int x, int y, int w, int h,
                                         int id, IntPtr font, uint style)
        {
            IntPtr hwndChild = CreateWindowExW(0, cls, text, WS_CHILD | WS_VISIBLE | style, x, y, w, h,
                parent, new IntPtr(id), GetModuleHandleW(null), IntPtr.Zero);
            if (hwndChild != IntPtr.Zero) SendMessageW(hwndChild, WM_SETFONT, font, new IntPtr(1));
        }

        private static void UpdateGameWindow()
        {
            if (_gameHwnd != IntPtr.Zero) return;
            try { _gameHwnd = FindWindowW("UnrealWindow", null); } catch { }
            if (_gameHwnd == IntPtr.Zero)
            {
                try { _gameHwnd = Process.GetCurrentProcess().MainWindowHandle; } catch { }
            }
        }

        private static void ToggleVisible()
        {
            if (_visible)
            {
                HideMenu(true);
                return;
            }
            UpdateGameWindow();
            IntPtr fg = GetForegroundWindow();
            if (_gameHwnd != IntPtr.Zero && fg != _gameHwnd)
            {
                Log("MENU ignored: game is not foreground");
                return;
            }
            ShowWindow(_hwnd, SW_SHOWNORMAL);
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(_hwnd);
            _visible = true;
            _readoutReady = false;
            UpdateReadout();
            Log("MENU shown");
        }

        private static void HideMenu(bool restoreGame)
        {
            if (!_visible) return;
            ShowWindow(_hwnd, SW_HIDE);
            _visible = false;
            _readoutReady = false;
            if (restoreGame && _gameHwnd != IntPtr.Zero) SetForegroundWindow(_gameHwnd);
            Log("MENU hidden");
        }

        private static bool Diff(float a, float b)
        {
            if (float.IsNaN(a) && float.IsNaN(b)) return false;
            if (float.IsNaN(a) || float.IsNaN(b)) return true;
            return Math.Abs(a - b) > 0.0001f;
        }

        private static void UpdateReadout()
        {
            if (!_visible) return;
            float f, fm, atk, speed, slowPreset, fastPreset, focusPreset;
            bool fl, inv, poise;
            lock (Sync)
            {
                f = _curFocus; fm = _curFocusMax; atk = _curAtk; speed = _curSpeed;
                slowPreset = _curSlowPreset; fastPreset = _curFastPreset; focusPreset = _curFocusPreset;
                fl = _curFocusLock; inv = _curInvincible; poise = _curPoise;
            }
            bool changed = !_readoutReady ||
                Diff(f, _shownFocus) || Diff(fm, _shownFocusMax) || Diff(atk, _shownAtk) ||
                Diff(speed, _shownSpeed) ||
                Diff(slowPreset, _shownSlowPreset) || Diff(fastPreset, _shownFastPreset) ||
                Diff(focusPreset, _shownFocusPreset) ||
                fl != _shownFocusLock || inv != _shownInvincible || poise != _shownPoise;
            if (!changed) return;

            if (!_readoutReady || fl != _shownFocusLock)
                SetWindowTextW(GetDlgItem(_hwnd, 113), "满棍势 · " + (fl ? "开" : "关"));
            if (!_readoutReady || inv != _shownInvincible)
                SetWindowTextW(GetDlgItem(_hwnd, 114), "无敌 · " + (inv ? "开" : "关"));
            if (!_readoutReady || poise != _shownPoise)
                SetWindowTextW(GetDlgItem(_hwnd, 115), "霸体 · " + (poise ? "开" : "关"));

            _shownFocus = f; _shownFocusMax = fm; _shownAtk = atk; _shownSpeed = speed;
            _shownSlowPreset = slowPreset; _shownFastPreset = fastPreset; _shownFocusPreset = focusPreset;
            _shownFocusLock = fl; _shownInvincible = inv; _shownPoise = poise; _readoutReady = true;
            InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private static string GetText(int id)
        {
            StringBuilder sb = new StringBuilder(64);
            GetWindowTextW(GetDlgItem(_hwnd, id), sb, sb.Capacity);
            return sb.ToString();
        }

        private static void ApplyEdit(int editId, int kind, float min, float max)
        {
            string s = GetText(editId);
            float v;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                SetStatus("请输入数字。");
                return;
            }
            if (v < min) v = min;
            if (v > max) v = max;
            bool fl;
            lock (Sync) { fl = _curFocusLock; }
            if (kind == 1 && fl)
            {
                SetStatus("满棍势正在开启；先点“满棍势”关掉再设。");
                return;
            }
            SendCommand(kind, v);
            if (kind == 1)
                SetStatus("已应用当前棍势并保存预设: " + v.ToString("0.##", CultureInfo.InvariantCulture) + "（Num6 可再次回到该值）");
            else
                SetStatus("已应用: " + v.ToString("0.##", CultureInfo.InvariantCulture));
        }

        private static void ApplySpeedEdit()
        {
            string s = GetText(116);
            float v;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                SetStatus("请输入速度，例如 0.5 或 3。");
                return;
            }
            if (v < 0.05f) v = 0.05f;
            if (v > 20f) v = 20f;
            SendLuaCommand("speed=" + v.ToString("0.###", CultureInfo.InvariantCulture));
            SetStatus("已发送速度: " + v.ToString("0.###", CultureInfo.InvariantCulture) + "x");
        }

        private static void ApplyPresetEdit(int editId, bool slow)
        {
            string s = GetText(editId);
            float v;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                SetStatus("请输入预设速度，例如 " + (slow ? "0.2" : "5") + "。");
                return;
            }
            if (v < 0.05f) v = 0.05f;
            if (v > 20f) v = 20f;
            SendLuaCommand((slow ? "slow_speed=" : "fast_speed=") + v.ToString("0.###", CultureInfo.InvariantCulture));
            SetStatus("已发送预设: " + (slow ? "Num1 慢速 " : "Ctrl+Num5 快速 ") +
                      v.ToString("0.###", CultureInfo.InvariantCulture) + "x");
        }

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_HOTKEY:
                        if (wParam.ToInt64() == 1) ToggleVisible();
                        return IntPtr.Zero;
                    case WM_TIMER:
                        if (wParam.ToInt64() == 1)
                        {
                            if (_visible)
                            {
                                IntPtr fg = GetForegroundWindow();
                                if (fg != _hwnd && fg != _gameHwnd)
                                {
                                    HideMenu(false);
                                }
                                else
                                {
                                    UpdateReadout();
                                }
                            }
                            else if (_gameHwnd == IntPtr.Zero)
                            {
                                UpdateGameWindow();
                            }
                        }
                        return IntPtr.Zero;
                    case WM_KEYDOWN:
                        if (_visible && wParam.ToInt64() == VK_ESCAPE)
                        {
                            HideMenu(true);
                            return IntPtr.Zero;
                        }
                        break;
                    case WM_NCHITTEST:
                        {
                            long lp = lParam.ToInt64();
                            int y = (short)((lp >> 16) & 0xFFFF);
                            int x = (short)(lp & 0xFFFF);
                            POINT pt;
                            pt.X = x;
                            pt.Y = y;
                            ScreenToClient(hWnd, ref pt);
                            if (pt.Y < 64) return new IntPtr(2); // HTCAPTION
                            return DefWindowProcW(hWnd, msg, wParam, lParam);
                        }
                    case WM_ERASEBKGND:
                        return new IntPtr(1);
                    case WM_CTLCOLOREDIT:
                        {
                            IntPtr hdc = wParam;
                            SetBkColor(hdc, ColInput);
                            SetTextColor(hdc, ColText);
                            return _brushInput;
                        }
                    case WM_PAINT:
                        Paint(hWnd);
                        return IntPtr.Zero;
                    case WM_DRAWITEM:
                        DrawButton(lParam);
                        return new IntPtr(1);
                    case WM_COMMAND:
                        {
                            int id = (int)(wParam.ToInt64() & 0xFFFF);
                            int code = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                            if (code == 0)
                            {
                                if (id == 103) ApplyEdit(102, 1, 0f, 100000f);
                                else if (id == 106) ApplyEdit(105, 2, 0f, 100000f);
                                else if (id == 117) ApplySpeedEdit();
                                else if (id == 118) { SendLuaCommand("slow_toggle"); SetStatus("已发送: 慢速切换"); }
                                else if (id == 119) { SendLuaCommand("fast_toggle"); SetStatus("已发送: 快速切换"); }
                                else if (id == 121) ApplyPresetEdit(120, true);
                                else if (id == 123) ApplyPresetEdit(122, false);
                                else if (id == 113) { SendLuaCommand("focus_lock=toggle"); SetStatus("已发送: 满棍势切换"); }
                                else if (id == 114) { SendLuaCommand("invincible=toggle"); SetStatus("已发送: 无敌切换"); }
                                else if (id == 115) { SendLuaCommand("poise=toggle"); SetStatus("已发送: 霸体切换"); }
                                else if (id == 112) HideMenu(true);
                            }
                            return IntPtr.Zero;
                        }
                    case WM_CLOSE:
                        HideMenu(true);
                        return IntPtr.Zero;
                    case WM_DESTROY:
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                }
            }
            catch (Exception e)
            {
                Log("MENU wndproc " + e.GetType().Name + ": " + e.Message);
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static void Paint(IntPtr hWnd)
        {
            // v1.8.2：内存 DC 双缓冲，避免父窗口重绘时整块面板闪烁。
            IntPtr screenDc = GetDCEx(hWnd, IntPtr.Zero, DCX_CACHE | DCX_CLIPCHILDREN);
            if (screenDc == IntPtr.Zero) screenDc = GetDC(hWnd);
            if (screenDc == IntPtr.Zero) return;
            RECT rc;
            GetClientRect(hWnd, out rc);
            int pw = rc.Right - rc.Left;
            int ph = rc.Bottom - rc.Top;
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            IntPtr hdc = screenDc;
            if (memDc != IntPtr.Zero)
            {
                bmp = CreateCompatibleBitmap(screenDc, pw, ph);
                if (bmp != IntPtr.Zero)
                {
                    oldBmp = SelectObject(memDc, bmp);
                    hdc = memDc;
                }
                else
                {
                    DeleteDC(memDc);
                    memDc = IntPtr.Zero;
                }
            }
            FillRect(hdc, ref rc, _brushBg);

            // Cards
            DrawCard(hdc, 24, 104, 512, 196);
            DrawCard(hdc, 24, 312, 512, 156);
            DrawCard(hdc, 24, 480, 512, 80);
            DrawCard(hdc, 552, 104, 324, 392);
            // Field borders (draw before child edit windows; parent is clipped to child rects but border shows)
            DrawField(hdc, 326, 144, 94, 32);
            DrawField(hdc, 326, 186, 94, 32);
            DrawField(hdc, 210, 346, 88, 32);
            DrawField(hdc, 250, 384, 88, 32);
            DrawField(hdc, 250, 422, 88, 32);

            // Header / titles
            DrawTextAt(hdc, "黑神话 Mod 菜单", 28, 10, 600, 32, _fontTitle, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "F9 / Esc 开关 · 数值设置 · 速度预设/开关直连游戏", 30, 40, 700, 20, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            FillRectColor(hdc, 24, 76, 852, 1, _brushBorder);

            DrawTextAt(hdc, "数值设置", 40, 110, 300, 22, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "游戏速度", 40, 318, 300, 22, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "开关", 40, 486, 300, 22, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "快捷键", 572, 110, 300, 22, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "只显示在游戏前台 · Alt+Tab 自动隐藏", 572, 486, 300, 18, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            float f, fm, atk, speed, slowPreset, fastPreset, focusPreset;
            bool fl, inv;
            string status;
            lock (Sync)
            {
                f = _curFocus; fm = _curFocusMax; atk = _curAtk; speed = _curSpeed;
                slowPreset = _curSlowPreset; fastPreset = _curFastPreset; focusPreset = _curFocusPreset;
                fl = _curFocusLock; inv = _curInvincible; status = _status;
            }
            string fs = float.IsNaN(f) || float.IsNaN(fm) ? "-- / --" :
                f.ToString("0.#", CultureInfo.InvariantCulture) + " / " + fm.ToString("0.#", CultureInfo.InvariantCulture);
            string as_ = float.IsNaN(atk) ? "--" : atk.ToString("0.##", CultureInfo.InvariantCulture);
            string ss = float.IsNaN(speed) ? "--" : speed.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string slo = float.IsNaN(slowPreset) ? "--" : slowPreset.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string fst = float.IsNaN(fastPreset) ? "--" : fastPreset.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string fp = float.IsNaN(focusPreset) ? "--" : focusPreset.ToString("0.#", CultureInfo.InvariantCulture);

            DrawTextAt(hdc, "棍势 " + fs + "   预设 " + fp, 40, 146, 280, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "攻击   当前 " + as_, 40, 188, 280, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "↑识破  ↓退寸  ←翻滚闪身  →定身瞬击", 40, 230, 468, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "当前 " + ss, 40, 348, 165, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "Num1 慢速值  " + slo, 40, 386, 205, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "Ctrl+Num5 快速值  " + fst, 40, 424, 205, 22, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            string[] keys = { "F9", "Num5", "Num6", "Ctrl+Alt+F8", "Num1", "Num4 / Ctrl+Num5", "Num.", "Num+ / Num-", "Ctrl+Num1", "Num2 / Num3", "Ctrl+Num3", "Ctrl+Num/", "Num7" };
            string[] acts = { "打开 / 关闭（Esc）", "保持满棍势", "回到预设棍势", "真·无敌（免伤）", "慢速切换 / 复原", "快速切换", "复原 1.0x", "加速 / 减速", "检测开关", "闪身判定框 / 攻击判定框", "BPOD 身体框", "暂停 / 恢复", "霸体（免硬直）" };
            for (int i = 0; i < keys.Length; i++)
            {
                int y = 146 + i * 28;
                DrawTextAt(hdc, keys[i], 572, y, 154, 20, _fontLegendKey, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
                DrawTextAt(hdc, acts[i], 726, y, 146, 20, _fontLegend, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            }

            DrawTextAt(hdc, status, 24, 580, 852, 20, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            if (memDc != IntPtr.Zero && bmp != IntPtr.Zero)
            {
                BitBlt(screenDc, 0, 0, pw, ph, memDc, 0, 0, SRCCOPY);
                SelectObject(memDc, oldBmp);
                DeleteObject(bmp);
                DeleteDC(memDc);
            }
            ReleaseDC(hWnd, screenDc);
            ValidateRect(hWnd, IntPtr.Zero);
        }

        private static void DrawCard(IntPtr hdc, int x, int y, int w, int h)
        {
            IntPtr oldPen = SelectObject(hdc, GetStockObject(NULL_PEN));
            IntPtr oldBrush = SelectObject(hdc, _brushCard);
            RoundRect(hdc, x, y, x + w, y + h, 18, 18);
            SelectObject(hdc, oldBrush);
            SelectObject(hdc, oldPen);
        }

        private static void DrawField(IntPtr hdc, int x, int y, int w, int h)
        {
            IntPtr oldPen = SelectObject(hdc, GetStockObject(NULL_PEN));
            IntPtr oldBrush = SelectObject(hdc, _brushBorder);
            RoundRect(hdc, x, y, x + w, y + h, 8, 8);
            SelectObject(hdc, oldBrush);
            SelectObject(hdc, oldPen);
        }

        private static void FillRectColor(IntPtr hdc, int x, int y, int w, int h, IntPtr brush)
        {
            RECT rc;
            rc.Left = x; rc.Top = y; rc.Right = x + w; rc.Bottom = y + h;
            FillRect(hdc, ref rc, brush);
        }

        private static void DrawTextAt(IntPtr hdc, string text, int x, int y, int w, int h, IntPtr font, int color, uint fmt)
        {
            if (text == null) text = "";
            IntPtr oldFont = SelectObject(hdc, font);
            SetBkMode(hdc, 1);
            SetTextColor(hdc, color);
            RECT rc;
            rc.Left = x; rc.Top = y; rc.Right = x + w; rc.Bottom = y + h;
            DrawTextW(hdc, text, text.Length, ref rc, fmt | DT_NOPREFIX);
            SelectObject(hdc, oldFont);
        }

        private static void DrawButton(IntPtr lParam)
        {
            DRAWITEMSTRUCT dis = (DRAWITEMSTRUCT)Marshal.PtrToStructure(lParam, typeof(DRAWITEMSTRUCT));
            int id = (int)dis.CtlID;
            bool pressed = (dis.itemState & ODS_SELECTED) != 0;
            bool on = false;
            if (id == 113 || id == 114)
            {
                lock (Sync) { on = id == 113 ? _curFocusLock : _curInvincible; }
            }
            int bg;
            if (id == 103 || id == 106 || id == 117 || id == 121 || id == 123)
                bg = pressed ? ColAccentDark : ColAccent;
            else if (id == 113 || id == 114)
                bg = on ? (pressed ? ColAccentDark : ColAccent) : (pressed ? ColSecondaryDark : ColSecondary);
            else
                bg = pressed ? ColSecondaryDark : ColSecondary;

            IntPtr cardBrush = (id == 112) ? _brushBg : _brushCard;
            FillRect(dis.hDC, ref dis.rcItem, cardBrush);

            IntPtr brush = CreateSolidBrush(bg);
            IntPtr oldPen = SelectObject(dis.hDC, GetStockObject(NULL_PEN));
            IntPtr oldBrush = SelectObject(dis.hDC, brush);
            int radius = (id == 112) ? 6 : 9;
            RoundRect(dis.hDC, dis.rcItem.Left, dis.rcItem.Top, dis.rcItem.Right, dis.rcItem.Bottom, radius, radius);
            SelectObject(dis.hDC, oldBrush);
            SelectObject(dis.hDC, oldPen);
            DeleteObject(brush);

            StringBuilder sb = new StringBuilder(64);
            GetWindowTextW(dis.hwndItem, sb, sb.Capacity);
            IntPtr font = (id == 112) ? _fontClose : _fontButton;
            DrawTextAt(dis.hDC, sb.ToString(), dis.rcItem.Left, dis.rcItem.Top, dis.rcItem.Right - dis.rcItem.Left, dis.rcItem.Bottom - dis.rcItem.Top,
                font, ColText, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // constants
        private const uint CS_HREDRAW = 0x0002;
        private const uint CS_VREDRAW = 0x0001;
        private const uint CS_DROPSHADOW = 0x00020000;
        private const int IDC_ARROW = 32512;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_CLIPCHILDREN = 0x02000000;
        private const uint WS_EX_TOPMOST = 0x00000008;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint BS_OWNERDRAW = 0x0000000B;
        private const uint ES_NUMBER = 0x00002000;
        private const uint ES_AUTOHSCROLL = 0x00000080;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNORMAL = 1;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint WM_SETFONT = 0x0030;
        private const uint WM_SETTEXT = 0x000C;
        private const uint WM_COMMAND = 0x0111;
        private const uint WM_HOTKEY = 0x0312;
        private const uint WM_TIMER = 0x0113;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_PAINT = 0x000F;
        private const uint WM_NCHITTEST = 0x0084;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_CTLCOLOREDIT = 0x0133;
        private const uint WM_DRAWITEM = 0x002B;
        private const uint EM_SETLIMITTEXT = 0x00C5;
        private const int DEFAULT_GUI_FONT = 17;
        private const int NULL_PEN = 8;
        private const uint VK_F9 = 0x78;
        private const uint VK_ESCAPE = 0x1B;
        private const int ODS_SELECTED = 0x0001;
        private const uint DT_CENTER = 0x0001;
        private const uint DT_VCENTER = 0x0004;
        private const uint DT_SINGLELINE = 0x0020;
        private const uint DT_LEFT = 0x0000;
        private const uint DT_NOPREFIX = 0x0800;
        private const uint DCX_CACHE = 0x00000002;
        private const uint DCX_CLIPCHILDREN = 0x00000008;
        private const uint SRCCOPY = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DRAWITEMSTRUCT
        {
            public uint CtlType;
            public uint CtlID;
            public uint itemID;
            public uint itemAction;
            public uint itemState;
            public IntPtr hwndItem;
            public IntPtr hDC;
            public RECT rcItem;
            public IntPtr itemData;
        }

        private static int RGB(int r, int g, int b)
        {
            return (r & 0xFF) | ((g & 0xFF) << 8) | ((b & 0xFF) << 16);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")]
        private static extern IntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint timeout, IntPtr proc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SetWindowTextW(IntPtr hWnd, string text);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr hWnd, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursor);
        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int code);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDCEx(IntPtr hWnd, IntPtr hrgnClip, uint flags);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("user32.dll")]
        private static extern bool ValidateRect(IntPtr hWnd, IntPtr rect);
        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr hWnd, IntPtr rect, bool erase);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int DrawTextW(IntPtr hdc, string text, int count, ref RECT rect, uint fmt);
        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
        [DllImport("user32.dll")]
        private static extern bool SetWindowRgn(IntPtr hWnd, IntPtr rgn, bool redraw);
        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int obj);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern bool RoundRect(IntPtr hdc, int left, int top, int right, int bottom, int width, int height);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
            uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision,
            uint iQuality, uint iPitchAndFamily, string pszFaceName);
        [DllImport("gdi32.dll")]
        private static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")]
        private static extern int SetTextColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll")]
        private static extern int SetBkColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    }
}
