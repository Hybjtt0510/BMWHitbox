using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
        private static bool _cloakUnsupported;

        private static readonly object Sync = new object();
        private static float _curFocus = float.NaN;
        private static float _curFocusMax = float.NaN;
        private static float _curAtk = float.NaN;
        private static float _curHp = float.NaN;
        private static float _curHpMax = float.NaN;
        private static float _curSpeed = float.NaN;
        private static float _curSlowPreset = 0.1f;
        private static float _curFastPreset = 10f;
        private static float _curFocusPreset = float.NaN;
        private static bool _curFocusLock;
        private static bool _curInvincible;
        private static bool _curPoise;
        private static bool _curModEnabled;
        private static bool _curShowWarn;
        private static bool _curShowDmg;
        private static bool _curShowBpod;
        private static string _status = "就绪";

        // v1.8.2：只在数值/开关真的变化时重绘，避免 200ms 定时器导致整个窗口闪烁。
        private static float _shownFocus = float.NaN;
        private static float _shownFocusMax = float.NaN;
        private static float _shownAtk = float.NaN;
        private static float _shownHp = float.NaN;
        private static float _shownHpMax = float.NaN;
        private static float _shownSpeed = float.NaN;
        private static float _shownSlowPreset = float.NaN;
        private static float _shownFastPreset = float.NaN;
        private static float _shownFocusPreset = float.NaN;
        private static bool _shownFocusLock;
        private static bool _shownInvincible;
        private static bool _shownPoise;
        private static bool _shownModEnabled;
        private static bool _shownShowWarn;
        private static bool _shownShowDmg;
        private static bool _shownShowBpod;
        private static bool _readoutReady;

        private static bool _cmdPending;
        private static int _cmdKind;
        private static float _cmdValue;

        private static string _luaCmdPath;
        private static int _luaSeq;

        // GDI resources (v1.12.6 "墨色行旅": black-ink wash, pine-soot green + bone white + one cinnabar dot)
        private static IntPtr _brushBg, _brushCard, _brushInput, _brushAccent, _brushAccentDark, _brushSecondary, _brushSecondaryDark, _brushBorder;
        private static IntPtr _fontTitle, _fontH1, _fontLabel, _fontSmall, _fontButton, _fontEdit, _fontLegendKey, _fontLegend, _fontClose, _fontEyebrow, _fontValue;
        private static Image _menuBg;
        private static bool _menuBgTried;
        private const int MenuW = 1320;
        private const int MenuH = 920;

        private static readonly int ColBg = RGB(7, 12, 11);
        private static readonly int ColCard = RGB(12, 19, 17);
        private static readonly int ColInput = RGB(7, 14, 12);
        private static readonly int ColAccent = RGB(153, 177, 163);          // 雨过天青的灰绿，不是金色
        private static readonly int ColAccentDark = RGB(82, 106, 92);
        private static readonly int ColSecondary = RGB(23, 34, 30);
        private static readonly int ColSecondaryDark = RGB(14, 23, 20);
        private static readonly int ColBorder = RGB(74, 91, 82);
        private static readonly int ColText = RGB(236, 234, 223);             // 骨白/宣纸白
        private static readonly int ColMuted = RGB(158, 169, 159);
        private static readonly int ColHighlight = RGB(209, 220, 208);
        private static readonly int ColValue = RGB(224, 229, 216);
        private static readonly int ColOnText = RGB(10, 18, 15);
        private static readonly int ColFaint = RGB(112, 127, 117);
        private static readonly int ColSeal = RGB(164, 83, 67);               // 唯一一点朱砂：页脚状态点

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

        public static void SetCurrent(float focus, float focusMax, float atk, float hp, float hpMax, bool focusLock, bool invincible, bool poise,
                                      float speed, float slowPreset, float fastPreset, float focusPreset,
                                      bool modEnabled, bool showWarn, bool showDmg, bool showBpod)
        {
            lock (Sync)
            {
                _curFocus = focus;
                _curFocusMax = focusMax;
                _curAtk = atk;
                _curHp = hp;
                _curHpMax = hpMax;
                _curFocusLock = focusLock;
                _curInvincible = invincible;
                _curPoise = poise;
                _curSpeed = speed;
                _curSlowPreset = slowPreset;
                _curFastPreset = fastPreset;
                _curFocusPreset = focusPreset;
                _curModEnabled = modEnabled;
                _curShowWarn = showWarn;
                _curShowDmg = showDmg;
                _curShowBpod = showBpod;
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
                int x = Math.Max(0, (sw - MenuW) / 2);
                int y = Math.Max(0, (sh - MenuH) / 2);
                IntPtr hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
                    "BMWTrainerMenuClass", "黑神话：悟空 · 行旅绘卷",
                    WS_POPUP | WS_CLIPCHILDREN,
                    x, y, MenuW, MenuH, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero)
                {
                    Log("MENU CreateWindowEx failed err=" + Marshal.GetLastWin32Error());
                    return;
                }
                _hwnd = hwnd;
                try
                {
                    IntPtr rgn = CreateRoundRectRgn(0, 0, MenuW + 1, MenuH + 1, 34, 34);
                    if (rgn != IntPtr.Zero) SetWindowRgn(hwnd, rgn, true);
                }
                catch { }

                // 输入框（无标准边框；背景/边框由父窗口自绘）
                CreateChild(hwnd, "EDIT", "", 560, 410, 130, 34, 102, _fontEdit, ES_NUMBER | ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 560, 448, 130, 34, 105, _fontEdit, ES_NUMBER | ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 560, 486, 130, 34, 124, _fontEdit, ES_NUMBER | ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 334, 574, 124, 42, 116, _fontEdit, ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 334, 624, 124, 38, 120, _fontEdit, ES_AUTOHSCROLL);
                CreateChild(hwnd, "EDIT", "", 334, 670, 124, 38, 122, _fontEdit, ES_AUTOHSCROLL);

                // 按钮（owner-draw）
                CreateChild(hwnd, "BUTTON", "检测总开关 · 关", 76, 310, 172, 44, 130, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "闪身判定框 · 关", 256, 310, 172, 44, 131, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "攻击判定框 · 关", 436, 310, 172, 44, 132, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "BPOD 身体框 · 关", 616, 310, 172, 44, 133, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 706, 410, 90, 34, 103, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 706, 448, 90, 34, 106, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "应用", 706, 486, 90, 34, 125, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "设定", 470, 574, 88, 42, 117, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "切到慢速", 572, 574, 112, 42, 118, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "切到快速", 696, 574, 112, 42, 119, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "保存并应用", 470, 624, 130, 38, 121, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "保存并应用", 470, 670, 130, 38, 123, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "满棍势 · 关", 76, 770, 170, 48, 113, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "无敌 · 关", 260, 770, 170, 48, 114, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "霸体 · 关", 444, 770, 170, 48, 115, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "恢复正常攻击力", 628, 770, 170, 48, 126, _fontButton, BS_OWNERDRAW);
                CreateChild(hwnd, "BUTTON", "×", 1258, 30, 36, 36, 112, _fontClose, BS_OWNERDRAW);

                SendMessageW(GetDlgItem(hwnd, 102), EM_SETLIMITTEXT, new IntPtr(6), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 105), EM_SETLIMITTEXT, new IntPtr(6), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 124), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 116), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 120), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);
                SendMessageW(GetDlgItem(hwnd, 122), EM_SETLIMITTEXT, new IntPtr(8), IntPtr.Zero);

                if (!RegisterHotKey(hwnd, 1, 0, VK_F9))
                    Log("MENU RegisterHotKey F9 failed err=" + Marshal.GetLastWin32Error());
                SetTimer(hwnd, new UIntPtr(1), 200, IntPtr.Zero);
                UpdateGameWindow();
                ShowWindow(hwnd, SW_HIDE);
                // First GDI+ paint (JPG decode/font raster) is the slow one. Warm it at
                // startup while hidden so the first real F9 only has to present a ready frame.
                long warmStart = Environment.TickCount;
                Paint(hwnd);
                Log("MENU surface warmed ms=" + (Environment.TickCount - warmStart));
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
            LoadMenuBackground();
            _brushBg = CreateSolidBrush(ColBg);
            _brushCard = CreateSolidBrush(ColCard);
            _brushInput = CreateSolidBrush(ColInput);
            _brushAccent = CreateSolidBrush(ColAccent);
            _brushAccentDark = CreateSolidBrush(ColAccentDark);
            _brushSecondary = CreateSolidBrush(ColSecondary);
            _brushSecondaryDark = CreateSolidBrush(ColSecondaryDark);
            _brushBorder = CreateSolidBrush(ColBorder);

            // 书卷气：主标题用行楷，栏目用楷体，正文用等线（细而透气）；数字用 Segoe UI 軽字重。
            _fontTitle = CreateFontW(-54, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "STXingkai");
            _fontH1 = CreateFontW(-27, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "STKaiti");
            _fontLabel = CreateFontW(-20, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontSmall = CreateFontW(-16, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontButton = CreateFontW(-18, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontEdit = CreateFontW(-20, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontLegendKey = CreateFontW(-17, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontLegend = CreateFontW(-17, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontClose = CreateFontW(-26, 0, 0, 0, 300, 0, 0, 0, 1, 0, 0, 5, 0, "DengXian");
            _fontEyebrow = CreateFontW(-18, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "STKaiti");
            _fontValue = CreateFontW(-24, 0, 0, 0, 300, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

            if (_brushBg == IntPtr.Zero) _brushBg = CreateSolidBrush(ColBg);
            if (_fontTitle == IntPtr.Zero) _fontTitle = GetStockObject(DEFAULT_GUI_FONT);
        }

        private static void LoadMenuBackground()
        {
            if (_menuBgTried) return;
            _menuBgTried = true;
            string asmDir = "";
            try
            {
                string loc = typeof(TrainerMenu).Assembly.Location;
                if (!string.IsNullOrEmpty(loc)) asmDir = Path.GetDirectoryName(loc);
            }
            catch { }
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "b1", "shape_bridge");
            string[] candidates = new string[] {
                Path.Combine(asmDir ?? "", "menu_bg.jpg"),
                Path.Combine(dataDir, "menu_bg.jpg"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? "", "menu_bg.jpg")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    if (string.IsNullOrEmpty(candidates[i]) || !File.Exists(candidates[i])) continue;
                    using (Image src = Image.FromFile(candidates[i]))
                    {
                        // Copy pixels so the file is not locked while the game is running.
                        _menuBg = new Bitmap(src);
                    }
                    Log("MENU background loaded " + candidates[i] + " " + _menuBg.Width + "x" + _menuBg.Height);
                    return;
                }
                catch (Exception e)
                {
                    Log("MENU background load fail " + candidates[i] + " " + e.GetType().Name + ": " + e.Message);
                }
            }
            Log("MENU background missing; using ink-green gradient fallback");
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
            bool cloaked = SetMenuCloaked(true);
            ShowWindow(_hwnd, SW_SHOWNORMAL);
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(_hwnd);
            _visible = true;
            _readoutReady = false;
            UpdateReadout();
            if (cloaked)
            {
                // A top-level HWND and each child HWND are separate paint surfaces.
                // Showing first exposed the owner-drawn buttons while the parent backdrop
                // and the remaining controls were still white/unpainted. Keep the whole
                // menu cloaked by DWM, finish parent + all children synchronously, then
                // reveal the composed frame in one step.
                RedrawWindow(_hwnd, IntPtr.Zero, IntPtr.Zero,
                    RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN);
                SetMenuCloaked(false);
            }
            Log("MENU shown");
        }

        private static bool SetMenuCloaked(bool cloaked)
        {
            if (_cloakUnsupported || _hwnd == IntPtr.Zero) return false;
            try
            {
                int value = cloaked ? 1 : 0;
                int hr = DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref value, sizeof(int));
                if (hr == 0) return cloaked;
            }
            catch { }
            _cloakUnsupported = true;
            Log("MENU DWM cloak unavailable, using warm-painted first frame");
            return false;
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
            float f, fm, atk, hp, hpMax, speed, slowPreset, fastPreset, focusPreset;
            bool fl, inv, poise, modOn, showWarn, showDmg, showBpod;
            lock (Sync)
            {
                f = _curFocus; fm = _curFocusMax; atk = _curAtk; hp = _curHp; hpMax = _curHpMax; speed = _curSpeed;
                slowPreset = _curSlowPreset; fastPreset = _curFastPreset; focusPreset = _curFocusPreset;
                fl = _curFocusLock; inv = _curInvincible; poise = _curPoise;
                modOn = _curModEnabled; showWarn = _curShowWarn; showDmg = _curShowDmg; showBpod = _curShowBpod;
            }
            bool changed = !_readoutReady ||
                Diff(f, _shownFocus) || Diff(fm, _shownFocusMax) || Diff(atk, _shownAtk) ||
                Diff(hp, _shownHp) || Diff(hpMax, _shownHpMax) ||
                Diff(speed, _shownSpeed) ||
                Diff(slowPreset, _shownSlowPreset) || Diff(fastPreset, _shownFastPreset) ||
                Diff(focusPreset, _shownFocusPreset) ||
                fl != _shownFocusLock || inv != _shownInvincible || poise != _shownPoise ||
                modOn != _shownModEnabled || showWarn != _shownShowWarn || showDmg != _shownShowDmg || showBpod != _shownShowBpod;
            if (!changed) return;

            if (!_readoutReady || fl != _shownFocusLock)
                SetWindowTextW(GetDlgItem(_hwnd, 113), "满棍势 · " + (fl ? "开" : "关"));
            if (!_readoutReady || inv != _shownInvincible)
                SetWindowTextW(GetDlgItem(_hwnd, 114), "无敌 · " + (inv ? "开" : "关"));
            if (!_readoutReady || poise != _shownPoise)
                SetWindowTextW(GetDlgItem(_hwnd, 115), "霸体 · " + (poise ? "开" : "关"));
            if (!_readoutReady || modOn != _shownModEnabled)
                SetWindowTextW(GetDlgItem(_hwnd, 130), "检测总开关 · " + (modOn ? "开" : "关"));
            if (!_readoutReady || showWarn != _shownShowWarn)
                SetWindowTextW(GetDlgItem(_hwnd, 131), "闪身判定框 · " + (showWarn ? "开" : "关"));
            if (!_readoutReady || showDmg != _shownShowDmg)
                SetWindowTextW(GetDlgItem(_hwnd, 132), "攻击判定框 · " + (showDmg ? "开" : "关"));
            if (!_readoutReady || showBpod != _shownShowBpod)
                SetWindowTextW(GetDlgItem(_hwnd, 133), "BPOD 身体框 · " + (showBpod ? "开" : "关"));

            _shownFocus = f; _shownFocusMax = fm; _shownAtk = atk; _shownHp = hp; _shownHpMax = hpMax; _shownSpeed = speed;
            _shownSlowPreset = slowPreset; _shownFastPreset = fastPreset; _shownFocusPreset = focusPreset;
            _shownFocusLock = fl; _shownInvincible = inv; _shownPoise = poise;
            _shownModEnabled = modOn; _shownShowWarn = showWarn; _shownShowDmg = showDmg; _shownShowBpod = showBpod;
            _readoutReady = true;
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
            else if (kind == 2)
                SetStatus("已应用基础攻击: " + v.ToString("0.##", CultureInfo.InvariantCulture));
            else
                SetStatus("已设置当前血量: " + v.ToString("0.##", CultureInfo.InvariantCulture));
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
                            if (pt.Y < 232) return new IntPtr(2); // HTCAPTION：整个标题区（卡片从246开始）都可拖动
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
                                else if (id == 125) ApplyEdit(124, 3, 1f, 100000f);
                                else if (id == 126) { SendCommand(4, 0f); SetStatus("已发送: 恢复正常攻击力"); }
                                else if (id == 117) ApplySpeedEdit();
                                else if (id == 118) { SendLuaCommand("slow_toggle"); SetStatus("已发送: 慢速切换"); }
                                else if (id == 119) { SendLuaCommand("fast_toggle"); SetStatus("已发送: 快速切换"); }
                                else if (id == 121) ApplyPresetEdit(120, true);
                                else if (id == 123) ApplyPresetEdit(122, false);
                                else if (id == 113) { SendLuaCommand("focus_lock=toggle"); SetStatus("已发送: 满棍势切换"); }
                                else if (id == 114) { SendLuaCommand("invincible=toggle"); SetStatus("已发送: 无敌切换"); }
                                else if (id == 115) { SendLuaCommand("poise=toggle"); SetStatus("已发送: 霸体切换"); }
                                else if (id == 130) { SendLuaCommand("mod_toggle"); SetStatus("已发送: 检测总开关切换"); }
                                else if (id == 131) { SendLuaCommand("show_warn=toggle"); SetStatus("已发送: 闪身判定框切换"); }
                                else if (id == 132) { SendLuaCommand("show_dmg=toggle"); SetStatus("已发送: 攻击判定框切换"); }
                                else if (id == 133) { SendLuaCommand("show_bpod=toggle"); SetStatus("已发送: BPOD 身体框切换"); }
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
            // 内存 DC 双缓冲，避免父窗口整块重绘时闪烁。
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

            // v1.12.7：功能优先。左面板是一个整体（判定框 → 数值调节 → 时间流速 → 状态开关），
            // 右面板是真正分组清楚的快捷键表；全部去包边/去编号/去花哨底纹。
            using (Graphics g = Graphics.FromHdc(hdc))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                DrawMenuBackdrop(g, pw, ph);

                // 只有两块薄墨底板：左=功能，右=快捷键。无描边、无包边。
                DrawGlassPanel(g, 44, 246, 784, 628);
                DrawGlassPanel(g, 848, 246, 428, 628);

                // 无边框输入槽（只靠较深的纯色块表示可输入区）。
                DrawInputFrame(g, 556, 420, 138, 52);
                DrawInputFrame(g, 556, 470, 138, 52);
                DrawInputFrame(g, 330, 570, 132, 50);
                DrawInputFrame(g, 330, 621, 132, 44);
                DrawInputFrame(g, 330, 667, 132, 44);

                // 组间只用极淡发丝线分隔，不是框。
                using (Pen sep = new Pen(Color.FromArgb(34, 158, 179, 165), 1f))
                {
                    g.DrawLine(sep, 76, 368, 796, 368);
                    g.DrawLine(sep, 76, 528, 796, 528);
                    g.DrawLine(sep, 76, 718, 796, 718);
                    g.DrawLine(sep, 876, 308, 1248, 308);
                }
                using (Pen rule = new Pen(Color.FromArgb(40, 150, 172, 159), 1f))
                    g.DrawLine(rule, 48, 879, 1272, 879);
                using (SolidBrush dot = new SolidBrush(ARGB(ColSeal, 225)))
                    g.FillEllipse(dot, 52, 893, 7, 7);
            }

            float f, fm, atk, hp, hpMax, speed, slowPreset, fastPreset, focusPreset;
            bool fl, inv, poise;
            string status;
            lock (Sync)
            {
                f = _curFocus; fm = _curFocusMax; atk = _curAtk; hp = _curHp; hpMax = _curHpMax; speed = _curSpeed;
                slowPreset = _curSlowPreset; fastPreset = _curFastPreset; focusPreset = _curFocusPreset;
                fl = _curFocusLock; inv = _curInvincible; poise = _curPoise; status = _status;
            }
            string fs = float.IsNaN(f) || float.IsNaN(fm) ? "-- / --" :
                f.ToString("0.#", CultureInfo.InvariantCulture) + " / " + fm.ToString("0.#", CultureInfo.InvariantCulture);
            string as_ = float.IsNaN(atk) ? "--" : atk.ToString("0.##", CultureInfo.InvariantCulture);
            string hs = float.IsNaN(hp) || float.IsNaN(hpMax) ? "-- / --" :
                hp.ToString("0.#", CultureInfo.InvariantCulture) + " / " + hpMax.ToString("0.#", CultureInfo.InvariantCulture);
            string ss = float.IsNaN(speed) ? "--" : speed.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string slo = float.IsNaN(slowPreset) ? "--" : slowPreset.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string fst = float.IsNaN(fastPreset) ? "--" : fastPreset.ToString("0.###", CultureInfo.InvariantCulture) + "x";
            string fp = float.IsNaN(focusPreset) ? "--" : focusPreset.ToString("0.#", CultureInfo.InvariantCulture);

            // ---------- 标题区：不造词、不编号。 ----------
            DrawTextAt(hdc, "判 定 框  MOD", 57, 25, 720, 24, _fontEyebrow, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "F9 呼出  ·  Esc 收起", 860, 27, 370, 24, _fontSmall, ColMuted, DT_RIGHT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "黑神话：悟空", 58, 49, 800, 72, _fontTitle, RGB(2, 5, 4), DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "黑神话：悟空", 56, 47, 800, 72, _fontTitle, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "判定框与辅助功能", 57, 118, 580, 34, _fontH1, ColHighlight, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "开启检测后显示判定框；数值、时间与状态调整即时生效。", 57, 166, 790, 26, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            // ---------- 左面板：功能（不再分 01/02/03 小卡片） ----------
            DrawTextAt(hdc, "判定框", 76, 264, 220, 36, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "蓝色：闪身时机  ·  黄色：攻击判定", 480, 268, 316, 28, _fontSmall, ColMuted, DT_RIGHT | DT_SINGLELINE | DT_VCENTER);

            DrawTextAt(hdc, "数值调节", 76, 376, 260, 36, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "当前棍势", 76, 410, 145, 34, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, fs, 230, 410, 200, 34, _fontValue, ColValue, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "预设 " + fp, 440, 415, 108, 24, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "基础攻击", 76, 448, 145, 34, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, as_, 230, 448, 200, 34, _fontValue, ColValue, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "当前血量", 76, 486, 145, 34, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, hs, 230, 486, 200, 34, _fontValue, ColValue, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            DrawTextAt(hdc, "时间流速", 76, 530, 260, 36, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "当前流速", 76, 579, 110, 38, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, ss, 190, 576, 132, 40, _fontValue, ColValue, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "慢速预设  " + slo, 76, 627, 242, 32, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "按 Num1 切换，再按复原", 610, 626, 186, 30, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "快速预设  " + fst, 76, 673, 242, 32, _fontLabel, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "按 Num4 / Ctrl+Num5 切换", 610, 672, 186, 30, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            DrawTextAt(hdc, "状态开关", 76, 726, 260, 36, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            // ---------- 右面板：快捷键，按键盘区域分组，不分 04、不铺花底 ----------
            DrawTextAt(hdc, "快捷键", 880, 262, 220, 38, _fontH1, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            DrawTextAt(hdc, "方向键", 880, 336, 300, 22, _fontEyebrow, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            string[] dirKeys = { "↑", "↓", "←", "→" };
            string[] dirActs = { "识破 / 退寸", "法术无冷却", "翻滚必闪身", "定身必瞬击" };
            for (int i = 0; i < dirKeys.Length; i++)
            {
                int top = 360 + i * 22;
                DrawTextAt(hdc, dirKeys[i], 880, top - 1, 174, 24, _fontLabel, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
                DrawTextAt(hdc, dirActs[i], 1060, top, 190, 22, _fontLegend, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            }

            DrawTextAt(hdc, "Num 数字键", 880, 450, 300, 22, _fontEyebrow, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            string[] numKeys = { "Num1", "Num4", "Num5", "Num6", "Num7", "Num8", "Num+ / Num-", "Num.", "Num/", "Num*", "Num2", "Num3" };
            string[] numActs = { "慢速预设切换 / 复原", "快速预设切换 / 复原", "保持满棍势", "回到预设棍势", "霸体（免硬直）", "真实无敌（免伤）", "加速 / 减速", "复原 1.0x", "恢复正常攻击力", "将当前血量设为预设", "闪身判定框（蓝）", "攻击判定框（黄）" };
            for (int i = 0; i < numKeys.Length; i++)
            {
                int top = 468 + i * 18;
                DrawTextAt(hdc, numKeys[i], 880, top, 174, 20, _fontLegendKey, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
                DrawTextAt(hdc, numActs[i], 1060, top, 190, 20, _fontLegend, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            }

            DrawTextAt(hdc, "Ctrl 组合", 880, 692, 300, 22, _fontEyebrow, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            string[] ctrlKeys = { "Ctrl+Num1", "Ctrl+Num5", "Ctrl+Num3", "Ctrl+Num/", "Ctrl+Num." };
            string[] ctrlActs = { "检测总开关", "快速预设（同 Num4）", "BPOD 身体框", "暂停 / 恢复", "全部重置" };
            for (int i = 0; i < ctrlKeys.Length; i++)
            {
                int top = 714 + i * 18;
                DrawTextAt(hdc, ctrlKeys[i], 880, top, 174, 20, _fontLegendKey, ColAccent, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
                DrawTextAt(hdc, ctrlActs[i], 1060, top, 190, 20, _fontLegend, ColText, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            }
            DrawTextAt(hdc, "只显示在游戏前台 · Alt+Tab 自动隐藏", 880, 838, 368, 24, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);

            // ---------- 页脚 ----------
            DrawTextAt(hdc, status, 68, 884, 760, 26, _fontSmall, ColMuted, DT_LEFT | DT_SINGLELINE | DT_VCENTER);
            DrawTextAt(hdc, "v0.852", 1040, 884, 232, 26, _fontSmall, ColFaint, DT_RIGHT | DT_SINGLELINE | DT_VCENTER);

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
        private static Color ARGB(int rgb, int alpha)
        {
            return Color.FromArgb(alpha & 0xFF, rgb & 0xFF, (rgb >> 8) & 0xFF, (rgb >> 16) & 0xFF);
        }

        private static void DrawMenuBackdrop(Graphics g, int pw, int ph)
        {
            if (_menuBg != null)
            {
                g.DrawImage(_menuBg, new Rectangle(0, 0, pw, ph));
            }
            else
            {
                using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, pw), Math.Max(1, ph)),
                    Color.FromArgb(255, 24, 38, 32), Color.FromArgb(255, 6, 11, 10), 90f))
                    g.FillRectangle(bg, 0, 0, pw, ph);
            }
        }

        private static GraphicsPath RoundPath(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180f, 90f);
            p.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            p.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        private static void FillRounded(Graphics g, RectangleF r, float radius, Color color)
        {
            using (GraphicsPath p = RoundPath(r, radius))
            using (SolidBrush b = new SolidBrush(color))
                g.FillPath(b, p);
        }

        private static void DrawGlassPanel(Graphics g, int x, int y, int w, int h)
        {
            // v1.12.7：整张卡片不画包边/描边，只靠半透明墨色与背景分层（用户明确要求去包边）。
            using (GraphicsPath shadow = RoundPath(new RectangleF(x, y + 5, w, h), 14f))
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(38, 0, 4, 3)))
                g.FillPath(sb, shadow);
            using (GraphicsPath p = RoundPath(new RectangleF(x, y, w, h), 14f))
            {
                using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(x, y, w, h),
                    Color.FromArgb(200, 19, 29, 26), Color.FromArgb(206, 8, 15, 13), 90f))
                    g.FillPath(bg, p);
            }
        }

        private static void DrawInputFrame(Graphics g, int x, int y, int w, int h)
        {
            using (GraphicsPath p = RoundPath(new RectangleF(x, y, w, h), 8f))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(238, 6, 13, 11))) g.FillPath(b, p);
            }
        }

        private static void DrawCard(IntPtr hdc, int x, int y, int w, int h)
        {
            // 旧版 GDI 卡片的兼容入口；新版 Paint 用 DrawGlassPanel(GDI+)。
            using (Graphics g = Graphics.FromHdc(hdc)) DrawGlassPanel(g, x, y, w, h);
        }

        private static void DrawField(IntPtr hdc, int x, int y, int w, int h)
        {
            using (Graphics g = Graphics.FromHdc(hdc)) DrawInputFrame(g, x, y, w, h);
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
            lock (Sync)
            {
                if (id == 113) on = _curFocusLock;
                else if (id == 114) on = _curInvincible;
                else if (id == 115) on = _curPoise;
                else if (id == 130) on = _curModEnabled;
                else if (id == 131) on = _curShowWarn;
                else if (id == 132) on = _curShowDmg;
                else if (id == 133) on = _curShowBpod;
            }
            bool primary = (id == 103 || id == 106 || id == 117 || id == 121 || id == 123 || id == 126);
            bool toggle = ((id >= 113 && id <= 115) || (id >= 130 && id <= 133));
            bool close = (id == 112);
            int w = dis.rcItem.Right - dis.rcItem.Left;
            int h = dis.rcItem.Bottom - dis.rcItem.Top;
            RectangleF rr = new RectangleF(dis.rcItem.Left, dis.rcItem.Top, w, h);
            Color top, bottom;
            int fg;
            if (close)
            {
                top = Color.FromArgb(255, 19, 31, 26);
                bottom = Color.FromArgb(255, 10, 18, 15);
                fg = ColMuted;
            }
            else if (primary)
            {
                // 不用亮金/亮色按钮：青墨底、骨白字、发丝浅边，只靠明度和留白分级。
                top = pressed ? Color.FromArgb(255, 30, 48, 41) : Color.FromArgb(255, 45, 66, 57);
                bottom = pressed ? Color.FromArgb(255, 20, 34, 28) : Color.FromArgb(255, 31, 50, 42);
                fg = ColText;
            }
            else if (toggle && on)
            {
                top = pressed ? Color.FromArgb(255, 116, 139, 125) : Color.FromArgb(255, 143, 166, 151);
                bottom = pressed ? Color.FromArgb(255, 78, 101, 88) : Color.FromArgb(255, 103, 128, 113);
                fg = ColOnText;
            }
            else
            {
                top = pressed ? Color.FromArgb(255, 15, 26, 22) : Color.FromArgb(255, 29, 43, 37);
                bottom = pressed ? Color.FromArgb(255, 10, 18, 15) : Color.FromArgb(255, 17, 28, 24);
                fg = ColText;
            }

            using (Graphics g = Graphics.FromHdc(dis.hDC))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // v1.12.7：全边框撤掉，只用纯色块/明度区分；关闭键是干净的实心方形（直角，无描边）。
                if (close)
                {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(255, 24, 37, 31)))
                        g.FillRectangle(b, 0, 0, w, h);
                }
                else
                {
                    // Child HDC is its own surface: erase with an opaque card-like tint first.
                    using (SolidBrush baseBrush = new SolidBrush(Color.FromArgb(255, 10, 18, 15)))
                        g.FillRectangle(baseBrush, 0, 0, w, h);
                    using (GraphicsPath path = RoundPath(rr, 9f))
                    using (LinearGradientBrush bg = new LinearGradientBrush(rr, top, bottom, 90f))
                        g.FillPath(bg, path);
                }
            }

            StringBuilder sb = new StringBuilder(64);
            GetWindowTextW(dis.hwndItem, sb, sb.Capacity);
            IntPtr font = close ? _fontClose : _fontButton;
            DrawTextAt(dis.hDC, sb.ToString(), dis.rcItem.Left, dis.rcItem.Top + (pressed ? 1 : 0), w, h,
                font, fg, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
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
        private const int DWMWA_CLOAK = 13;
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;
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
        private const uint DT_RIGHT = 0x0002;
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
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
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
