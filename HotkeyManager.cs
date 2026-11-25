using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SimpleVideo
{
    // 全局钩子：键盘(扫描码) + 鼠标侧键(mouse4/5) + 组合键
    internal class HotkeyManager : IDisposable
    {
        private IntPtr _hookKb = IntPtr.Zero;
        private IntPtr _hookMs = IntPtr.Zero;
        private volatile bool _enabled = true;
        // FIX-20260916d/e: 沉浸 + 视频全屏时屏蔽 ESC —— 视频原生全屏下按 ESC 退全屏是 Chromium /
        // Fullscreen API 的强制行为，页面 JS 的 preventDefault 拦不住；唯一能在浏览器之前截住的位置
        // 就是这里（低级钩子）。打开时吞掉 ESC 的 KEYDOWN/KEYUP：不传给浏览器（不退全屏），也不触发动作。
        // 本开关由 MainForm 按「沉浸 && 全屏」同步（SyncEscapeSuppress）；钩子回调里**还要**再要求
        // 前台窗口是播播熊（IsSelfForeground），否则用户切到别的程序后 ESC 也会被吞（FIX-20260916e）。
        private volatile bool _suppressEsc = false;
        private const uint VK_ESCAPE = 0x1B;

        /// <summary>沉浸模式下吞掉 ESC（只吞，不触发动作）。</summary>
        internal bool SuppressEscape { get => _suppressEsc; set => _suppressEsc = value; }
        private NativeMethods.LowLevelKeyboardProc _procKb;
        private NativeMethods.LowLevelKeyboardProc _procMs;
        // H6：钩子回调在系统钩子线程读这些集合，UI 线程热重载会重填——改为不可变快照整引用交换，
        // 回调读到的永远是完整旧表或完整新表，不会撞上 Clear()/resize 中间态
        private volatile Dictionary<uint, string> _scanToAction = new Dictionary<uint, string>();
        private volatile List<Combo> _combos = new List<Combo>();
        private volatile Dictionary<string, string> _mouseToAction = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // RegisterHotKey 回退（钩子被杀软拦截时）
        private System.Windows.Forms.Form _fallbackForm;
        private Dictionary<int, string> _fallbackIdToAction = new Dictionary<int, string>();
        private bool _fallbackActive = false;

        private class Combo
        {
            public string Action;
            public bool Ctrl;
            public bool Alt;
            public bool Shift;
            public bool Win;
            public uint Vk;
            public uint Scan;
            public string Raw;
        }

        public event Action<string> OnAction;

        // FIX-20260915h: 鼠标点在宿主窗口之外时触发（供 UI 收起浮层）。回调跑在钩子线程，
        // 订阅方需自行 BeginInvoke 到 UI 线程；这里只发信号，不做任何重活。
        public event Action OutsideClick;

        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_NCLBUTTONDOWN = 0x00A1;

        // FIX-20260915b: 低级钩子回调（WH_KEYBOARD_LL/WH_MOUSE_LL）由安装线程的消息泵驱动，
        // 也就是跑在 UI 线程上，且系统对回调有 LowLevelHooksTimeout（默认 300ms）限制：
        // 回调里做重活（写日志/改窗口样式/RunJs/隐藏窗口）会让按键延迟、甚至被系统摘除钩子。
        // 因此所有动作统一 BeginInvoke 异步派发到 UI 线程消息队列后立刻返回，回调本身只查字典。
        private System.Windows.Forms.Control _ui;

        public HotkeyManager(Dictionary<string, string> hotkeys) : this(hotkeys, null) { }

        public HotkeyManager(Dictionary<string, string> hotkeys, System.Windows.Forms.Control ui)
        {
            _ui = ui;
            _procKb = HookCallbackKb;
            _procMs = HookCallbackMs;
            _hookKb = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL, _procKb,
                NativeMethods.GetModuleHandle(null), 0);
            _hookMs = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _procMs,
                NativeMethods.GetModuleHandle(null), 0);
            // 钩子失败回退 RegisterHotKey（杀软拦截场景）
            if (_hookKb == IntPtr.Zero)
            {
                try { InitLog.Write("hotkey hook KB failed err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + " fallback RegisterHotKey"); } catch {}
                TryInitFallback();
            }
            if (_hookMs == IntPtr.Zero)
            {
                try { InitLog.Write("hotkey hook MS failed err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + " mouse hotkeys unavailable"); } catch {}
            }
            SetHotkeys(hotkeys);
            if (_fallbackActive) TryRegisterFallback(hotkeys);
        }

        private void TryInitFallback()
        {
            try
            {
                _fallbackForm = new FallbackForm(this);
                // 创建句柄但不显示
                var h = _fallbackForm.Handle;
                _fallbackActive = h != IntPtr.Zero;
            } catch (Exception ex) { try { InitLog.Write("fallback init ERR: " + ex.Message); } catch {} }
        }

        private void TryRegisterFallback(Dictionary<string, string> hotkeys)
        {
            if (!_fallbackActive || _fallbackForm == null || _fallbackForm.IsDisposed) return;
            // FIX-20260915m: 快捷键允许为空，兜底一层，避免底层直接 NRE
            if (hotkeys == null) hotkeys = new Dictionary<string, string>();
            // 先清理旧注册
            foreach (var id in new List<int>(_fallbackIdToAction.Keys))
            {
                try { NativeMethods.UnregisterHotKey(_fallbackForm.Handle, id); } catch {}
            }
            _fallbackIdToAction.Clear();
            int nextId = 0x1000;
            foreach (var kv in hotkeys)
            {
                string action = kv.Key;
                string key = (kv.Value ?? "").Trim();
                if (key.Length == 0) continue;
                string lower = key.ToLowerInvariant();
                // 鼠标键不支持 RegisterHotKey
                if (lower == "mouse4" || lower == "mouse5" || lower == "middle" || lower.Contains("mouse")) continue;
                uint vk = 0; uint mod = 0;
                bool cMod, aMod, sMod, wMod; string baseKey;
                if (SplitComboKey(lower, out cMod, out aMod, out sMod, out wMod, out baseKey))
                {
                    if (string.IsNullOrEmpty(baseKey)) continue;
                    if (cMod) mod |= NativeMethods.MOD_CONTROL;
                    if (aMod) mod |= NativeMethods.MOD_ALT;
                    if (sMod) mod |= NativeMethods.MOD_SHIFT;
                    if (wMod) mod |= NativeMethods.MOD_WIN;
                    vk = MapVkCode(baseKey);
                    if (vk == 0) continue;
                }
                else
                {
                    vk = MapVkCode(lower);
                    if (vk == 0) continue;
                    mod = 0;
                }
                mod |= NativeMethods.MOD_NOREPEAT;
                int id = nextId++;
                try
                {
                    if (NativeMethods.RegisterHotKey(_fallbackForm.Handle, id, mod, vk))
                    {
                        _fallbackIdToAction[id] = action;
                    }
                    else
                    {
                        // 常见失败：已占用或不支持，忽略（钩子已无，能注册多少算多少）
                    }
                } catch {}
                if (nextId > 0x1FFF) break;
            }
            try { InitLog.Write("fallback registered " + _fallbackIdToAction.Count + " hotkeys"); } catch {}
        }

        private void OnFallbackHotkey(int id)
        {
            if (!_enabled) return;
            if (_fallbackIdToAction.TryGetValue(id, out var act))
            {
                FireAction(act);
            }
        }

        private class FallbackForm : System.Windows.Forms.Form
        {
            private HotkeyManager _owner;
            public FallbackForm(HotkeyManager o) { _owner = o; this.ShowInTaskbar = false; this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None; this.Size = new System.Drawing.Size(0,0); this.Opacity = 0; this.Load += (s,e)=> { this.Visible = false; }; }
            protected override void WndProc(ref System.Windows.Forms.Message m)
            {
                if (m.Msg == NativeMethods.WM_HOTKEY)
                {
                    int id = m.WParam.ToInt32();
                    _owner?.OnFallbackHotkey(id);
                }
                base.WndProc(ref m);
            }
            protected override System.Windows.Forms.CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }
            }
        }

        public void SetHotkeys(Dictionary<string, string> hotkeys)
        {
            // H6：先在局部集合中构建完整快照，最后一次性换引用；钩子线程不会读到半成品
            var scanMap = new Dictionary<uint, string>();
            var combos = new List<Combo>();
            var mouse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // FIX-20260915m: 快捷键允许为空（合法配置）。这里是分发最底层，
            // null 会直接崩在启动路径上，兜一层比依赖上层保证更可靠。
            if (hotkeys == null) hotkeys = new Dictionary<string, string>();
            foreach (var kv in hotkeys)
            {
                string action = kv.Key;
                string key = (kv.Value ?? "").Trim();
                if (key.Length == 0) continue; // 空=禁用
                string lower = NormalizeKeyName(key);

                // 鼠标键
                if (lower == "mouse4" || lower == "xbutton1" || lower == "side1")
                {
                    mouse["mouse4"] = action;
                    continue;
                }
                if (lower == "mouse5" || lower == "xbutton2" || lower == "side2")
                {
                    mouse["mouse5"] = action;
                    continue;
                }
                if (lower == "mouse3" || lower == "middle" || lower == "mbutton" || lower == "mouse_middle")
                {
                    mouse["middle"] = action;
                    continue;
                }

                bool ctrl, alt, shift, win; string baseKey;
                if (SplitComboKey(lower, out ctrl, out alt, out shift, out win, out baseKey))
                {
                    if (string.IsNullOrEmpty(baseKey)) continue;
                    // 组合键里若含鼠标键，同样走鼠标映射（暂不支持 ctrl+鼠标 组合，仅单鼠标）
                    if (baseKey == "mouse4" || baseKey == "xbutton1") { mouse["mouse4"] = action; continue; }
                    if (baseKey == "mouse5" || baseKey == "xbutton2") { mouse["mouse5"] = action; continue; }
                    if (baseKey == "mouse3" || baseKey == "middle" || baseKey == "mbutton") { mouse["middle"] = action; continue; }
                    uint vk = MapVkCode(baseKey);
                    uint scan = MapScanCode(baseKey);
                    if (vk == 0 && scan == 0) continue;
                    combos.Add(new Combo { Action = action, Ctrl = ctrl, Alt = alt, Shift = shift, Win = win, Vk = vk, Scan = scan, Raw = lower });
                }
                else
                {
                    uint sc = MapScanCode(lower);
                    if (sc > 0)
                    {
                        scanMap[sc] = action;
                        // 手写 "+" 时兼容无小键盘机器：若主键盘 =/+ (0x0D) 未被占用则一并映射
                        if (lower == "+" && !scanMap.ContainsKey(0x0D)) scanMap[0x0D] = action;
                    }
                    else
                    {
                        uint vk = MapVkCode(lower);
                        if (vk > 0)
                        {
                            uint scan2 = MapScanFromVk(vk);
                            if (scan2 != 0) scanMap[scan2] = action;
                        }
                    }
                }
            }
            // H6：整体换引用（volatile 写），钩子线程此后读到完整新快照
            _scanToAction = scanMap; _combos = combos; _mouseToAction = mouse;
            // 同步刷新 RegisterHotKey 回退
            if (_fallbackActive) TryRegisterFallback(hotkeys);
        }

        public void Suspend() { _enabled = false; StopMouseRepeat(); }
        public void Resume() { _enabled = true; }

        // FIX-20260915: 钩子自愈。低级钩子若被系统摘除(故障现象:全部快捷键失灵且只能重启),
        // 仅靠启动时安装无法恢复。此方法幂等,可被看门狗定时器/页面导航调用(UI 线程)。
        private readonly object _hookLock = new object();
        public void EnsureHooks(bool force) { EnsureHooks(force, null); }

        // PROBE-20261005: reason 只影响日志文本，便于区分是谁触发的重装（看门狗 / 导航 / 缺失自愈）。
        public void EnsureHooks(bool force, string reason)
        {
            string why = reason ?? (force ? "watchdog" : "missing");
            // PIT-156：看门狗每 90s 的例行成功重装不再写两行日志（10h 约 800 行），
            // 失败/导航重装仍照常落盘；重装次数保留在 Metrics 指标里。
            bool routineWatchdog = force && why == "watchdog";
            lock (_hookLock)
            {
                IntPtr oldKb = _hookKb;
                IntPtr oldMs = _hookMs;
                if (force)
                {
                    // 强制重装会短暂摘钩；若用户正按着侧键，WM_XBUTTONUP 可能落在空档里。
                    // 先停掉连发定时器，否则它会一直 FireAction（视频快进退停不下来）。
                    StopMouseRepeat();
                    try { if (_hookKb != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hookKb); } catch { }
                    _hookKb = IntPtr.Zero;
                    try { if (_hookMs != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hookMs); } catch { }
                    _hookMs = IntPtr.Zero;
                }
                if (_hookKb == IntPtr.Zero)
                {
                    _hookKb = NativeMethods.SetWindowsHookEx(
                        NativeMethods.WH_KEYBOARD_LL, _procKb,
                        NativeMethods.GetModuleHandle(null), 0);
                    // lasterr 必须紧跟着取：InitLog.Write 自己会做文件 IO，会把 LastWin32Error 冲掉
                    int kbe = _hookKb == IntPtr.Zero ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
                    try { if (!routineWatchdog || kbe != 0) InitLog.Write("hotkey rehook[" + why + "] KB h=" + _hookKb + " old=" + oldKb + (kbe != 0 ? " FAILED lasterr=" + kbe : "")); } catch { }
                    if (force) System.Threading.Interlocked.Increment(ref Metrics.HotkeyRehooks);
                    // FIX-20260916: 卸载/重装的空档里 KEYUP 可能丢失，清掉按下表，避免残留记录把某个键
                    // 一直判成「长按中」而失效（清了最多多触发一次，留着则可能整键失灵）。
                    _kbHeldAt.Clear();
                    if (_hookKb == IntPtr.Zero) TryInitFallback();
                }
                if (_hookMs == IntPtr.Zero)
                {
                    _hookMs = NativeMethods.SetWindowsHookEx(
                        NativeMethods.WH_MOUSE_LL, _procMs,
                        NativeMethods.GetModuleHandle(null), 0);
                    int mbe = _hookMs == IntPtr.Zero ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
                    // PROBE-20261005: 装失败不再静默过关（侧键会整段失灵而日志一行不写）
                    try { if (!routineWatchdog || mbe != 0) InitLog.Write("hotkey rehook[" + why + "] MS h=" + _hookMs + " old=" + oldMs + (mbe != 0 ? " FAILED lasterr=" + mbe : "")); } catch { }
                }
            }
        }

        // FIX-20260915: 钩子回调内触发动作统一走此方法,异常只记日志不向上传播。
        // 异常逃出低级钩子回调会导致钩子被系统永久摘除(全部快捷键失灵,只能重启)。
        // FIX-20260915b: 改为异步派发到 UI 线程再执行,回调内只做入队,保证 300ms 超时内返回。
        private void FireAction(string act)
        {
            var ui = _ui;
            if (ui != null)
            {
                try
                {
                    if (ui.IsHandleCreated && !ui.IsDisposed)
                    {
                        ui.BeginInvoke((Action)(() => InvokeAction(act)));
                        return;
                    }
                }
                catch { }
            }
            InvokeAction(act);
        }

        private void InvokeAction(string act)
        {
            try { OnAction?.Invoke(act); }
            catch (Exception ex) { try { InitLog.Write("hotkey action ERR " + act + ": " + ex.Message); } catch { } }
        }

        // ============ 长按侧键连续快进/快退（加速重复）============
        private System.Threading.Timer _repeatTimer;
        private readonly object _repeatLock = new object();

        private static bool IsSeekAction(string act)
        {
            return act == "seek_back" || act == "seek_forward";
        }

        private void StartMouseRepeat(string act)
        {
            if (!IsSeekAction(act)) return; // 仅 seek 动作支持长按连发
            lock (_repeatLock)
            {
                StopMouseRepeatUnsafe();
                int n = 0;
                long started = Environment.TickCount64;
                _repeatTimer = new System.Threading.Timer(_ =>
                {
                    // 兜底：KEYUP 丢失或热键被挂起时，连发最多持续 30 秒
                    if (!_enabled || Environment.TickCount64 - started > 30000)
                    {
                        lock (_repeatLock) { StopMouseRepeatUnsafe(); }
                        return;
                    }
                    n++;
                    FireAction(act);
                    // 加速：260ms 起步，每次 -25ms，下限 95ms
                    int interval = Math.Max(95, 285 - n * 25);
                    lock (_repeatLock)
                    {
                        try { _repeatTimer?.Change(interval, System.Threading.Timeout.Infinite); } catch { }
                    }
                });
                _repeatTimer.Change(350, System.Threading.Timeout.Infinite); // 长按 350ms 后才开始连发
            }
        }

        private void StopMouseRepeat()
        {
            lock (_repeatLock) { StopMouseRepeatUnsafe(); }
        }

        private void StopMouseRepeatUnsafe()
        {
            try { _repeatTimer?.Dispose(); } catch { }
            _repeatTimer = null;
        }

        /// <summary>把用户写的键名归一成同一套规范形式，供 SetHotkeys 与重复键校验共用。</summary>
        internal static string NormalizeKeyName(string key)
        {
            string lower = (key ?? "").Trim().ToLowerInvariant();
            lower = System.Text.RegularExpressions.Regex.Replace(lower, @"\s+", " ").Trim();
            lower = lower.Replace("pageup", "page up").Replace("pagedown", "page down");
            lower = lower.Replace("xbutton1", "mouse4").Replace("side1", "mouse4")
                         .Replace("xbutton2", "mouse5").Replace("side2", "mouse5")
                         .Replace("mbutton", "middle").Replace("mouse_middle", "middle");
            if (lower == "pgup") lower = "page up";
            if (lower == "pgdn") lower = "page down";
            if (lower == "numpadadd" || lower == "numadd") lower = "num+";
            if (lower == "numpadsubtract" || lower == "numsub") lower = "num-";
            return lower;
        }

        /// <summary>
        /// 从左向右剥离修饰键前缀（ctrl+/alt+/shift+/win+），保留尾部基准键原样，
        /// 避免直接 Split('+') 把单键 "+"、"num+" 或组合键 "ctrl++"、"ctrl+num+" 拆坏。
        /// </summary>
        internal static bool SplitComboKey(string lower, out bool ctrl, out bool alt, out bool shift, out bool win, out string baseKey)
        {
            ctrl = alt = shift = win = false;
            baseKey = lower ?? "";
            bool hasMod = false;
            while (true)
            {
                string s = baseKey.TrimStart();
                if (s.Length > 5 && s.StartsWith("ctrl+", StringComparison.Ordinal)) { ctrl = true; hasMod = true; baseKey = s.Substring(5); continue; }
                if (s.Length > 8 && s.StartsWith("control+", StringComparison.Ordinal)) { ctrl = true; hasMod = true; baseKey = s.Substring(8); continue; }
                if (s.Length > 4 && s.StartsWith("alt+", StringComparison.Ordinal)) { alt = true; hasMod = true; baseKey = s.Substring(4); continue; }
                if (s.Length > 6 && s.StartsWith("shift+", StringComparison.Ordinal)) { shift = true; hasMod = true; baseKey = s.Substring(6); continue; }
                if (s.Length > 4 && s.StartsWith("win+", StringComparison.Ordinal)) { win = true; hasMod = true; baseKey = s.Substring(4); continue; }
                if (s.Length > 8 && s.StartsWith("windows+", StringComparison.Ordinal)) { win = true; hasMod = true; baseKey = s.Substring(8); continue; }
                if (s.Length > 5 && s.StartsWith("meta+", StringComparison.Ordinal)) { win = true; hasMod = true; baseKey = s.Substring(5); continue; }
                baseKey = s.Trim();
                break;
            }
            return hasMod;
        }

        private static uint MapVkCode(string key)
        {
            string k = key.ToLowerInvariant().Trim();
            if (k.Length == 1)
            {
                char c = k[0];
                if (c >= 'a' && c <= 'z') return (uint)(c - 'a' + 0x41);
                if (c >= '0' && c <= '9') return (uint)(c - '0' + 0x30);
                if (c == '`') return 0xC0;
                if (c == '-') return 0xBD;
                if (c == '=') return 0xBB;
                if (c == '+') return 0x6B;
                if (c == '[') return 0xDB;
                if (c == ']') return 0xDD;
                if (c == '\\') return 0xDC;
                if (c == ';') return 0xBA;
                if (c == '\'') return 0xDE;
                if (c == ',') return 0xBC;
                if (c == '.') return 0xBE;
                if (c == '/') return 0xBF;
            }
            switch (k)
            {
                case "space": return 0x20;
                case "enter": return 0x0D;
                case "esc": return 0x1B;
                case "escape": return 0x1B;
                case "tab": return 0x09;
                case "backspace": return 0x08;
                case "delete": return 0x2E;
                case "insert": return 0x2D;
                case "home": return 0x24;
                case "end": return 0x23;
                case "page up": return 0x21;
                case "page down": return 0x22;
                case "up": return 0x26;
                case "down": return 0x28;
                case "left": return 0x25;
                case "right": return 0x27;
                case "f1": return 0x70;
                case "f2": return 0x71;
                case "f3": return 0x72;
                case "f4": return 0x73;
                case "f5": return 0x74;
                case "f6": return 0x75;
                case "f7": return 0x76;
                case "f8": return 0x77;
                case "f9": return 0x78;
                case "f10": return 0x79;
                case "f11": return 0x7A;
                case "f12": return 0x7B;
                case "num+": return 0x6B;
                case "num-": return 0x6D;
                case "num*": return 0x6A;
                case "num/": return 0x6F;
                case "num.": return 0x6E;
            }
            return 0;
        }

        private static uint MapScanFromVk(uint vk)
        {
            try { return NativeMethods.MapVirtualKey(vk, 0); } catch { return 0; }
        }

        private static uint MapScanCode(string key)
        {
            string k = key.ToLowerInvariant().Trim();
            if (k.Length == 1)
            {
                char c = k[0];
                if (c >= '1' && c <= '9') return (uint)(c - '1' + 2);
                if (c == '0') return 0x0B;
                if (c >= 'a' && c <= 'z') return (uint)(c - 'a' + 0x1E);
                if (c >= 'A' && c <= 'Z') return (uint)(c - 'A' + 0x1E);
                int cc = (int)c;
                if (cc == 96) return 0x29;
                if (cc == 45) return 0x0C;
                if (cc == 61) return 0x0D;
                if (cc == 43) return 0x4E;
                if (cc == 91) return 0x1A;
                if (cc == 93) return 0x1B;
                if (cc == 92) return 0x2B;
                if (cc == 59) return 0x27;
                if (cc == 39) return 0x28;
                if (cc == 44) return 0x33;
                if (cc == 46) return 0x34;
                if (cc == 47) return 0x35;
                if (cc == 32) return 0x39;
            }
            switch (k)
            {
                case "space": return 0x39;
                case "enter": return 0x1C;
                case "esc": return 0x01;
                case "escape": return 0x01;
                case "tab": return 0x0F;
                case "backspace": return 0x0E;
                case "delete": return 0x53;
                case "insert": return 0x52;
                case "home": return 0x47;
                case "end": return 0x4F;
                case "page up": return 0x49;
                case "page down": return 0x51;
                case "up": return 0x48;
                case "down": return 0x50;
                case "left": return 0x4B;
                case "right": return 0x4D;
                case "f1": return 0x3B;
                case "f2": return 0x3C;
                case "f3": return 0x3D;
                case "f4": return 0x3E;
                case "f5": return 0x3F;
                case "f6": return 0x40;
                case "f7": return 0x41;
                case "f8": return 0x42;
                case "f9": return 0x43;
                case "f10": return 0x44;
                case "f11": return 0x57;
                case "f12": return 0x58;
                case "num+": return 0x4E;
                case "num-": return 0x4A;
                case "num*": return 0x37;
                case "num.": return 0x53;
            }
            return 0;
        }

        // 识别 OS 自动重复（长按）产生的 KEYDOWN —— 只为拦住「长按播放/暂停键把动作刷成连发」。
        //
        // FIX-20260916（连续按快捷键不生效）：旧实现用「同一个 vk 在 400ms 内的第二次 down」判定自动重复，
        // 把人的正常快速连按（100~250ms 一次）也一并当成自动重复吞掉 —— 表现就是「连按只有第一次生效」，
        // 而且被吞掉的那几次没被吞键、漏给了网页（B 站自己的空格=播放/暂停 被误触发）。
        //
        // 现在唯一的判据是「该键是否仍处于按下状态」：KEYUP 会把它从表里摘掉，
        // 因此快速连按的每一次都算新按下、必定触发；只有真正的长按（中间没有 KEYUP）才算自动重复。
        // 时间戳只作自愈兜底：万一 KEYUP 丢失导致某个键残留在表里，停手 KbHeldStaleMs 后再按一次即可自解。
        //
        // 线程约定：_kbHeldAt 只在低级钩子回调与 UI 线程（EnsureHooks）里访问，二者同线程，无需加锁。
        private const int KbHeldStaleMs = 2000;
        private readonly Dictionary<uint, int> _kbHeldAt = new Dictionary<uint, int>();

        private bool IsKbAutoRepeat(uint vk)
        {
            int now = unchecked(Environment.TickCount);
            int last;
            bool stillHeld = _kbHeldAt.TryGetValue(vk, out last)
                && unchecked(now - last) >= 0 && unchecked(now - last) < KbHeldStaleMs;
            _kbHeldAt[vk] = now;
            return stillHeld;
        }

        // 收到 KEYUP 即表示这一次「按下」已结束，之后同名 KEYDOWN 一定是新的一次按键。
        // 注意：挂起（_enabled=false）期间也必须记，否则挂起中松开的键会被误判成长按残留。
        private void NoteKbUp(uint vk)
        {
            try { _kbHeldAt.Remove(vk); } catch { }
        }

        private IntPtr HookCallbackKb(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                // FIX-20260916d/e: 沉浸 + 视频全屏 + 前台是播播熊 时屏蔽 ESC —— 必须在浏览器之前吞掉，
                // 否则 Chromium 会按 Fullscreen API 的强制行为退出视频全屏（页面 JS 的 preventDefault 拦不住）。
                // 三个条件缺一不可：只看「沉浸 + 全屏」会把用户切走后别的程序的 ESC 一起吞掉（FIX-20260916e）。
                // 只吞、不触发动作；开关由 MainForm 按「沉浸 && 全屏」同步，非该场景时 ESC 全放行。
                // 短路顺序：先读开关（非该场景零开销）→ 再比 msg → 解结构体比 vk（最便宜的先来）
                // → 最后才是查前台窗口的两个 Win32 调用，且只对 ESC 一个键生效。
                if (_suppressEsc
                    && (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN
                        || msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
                    && Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam).vkCode == VK_ESCAPE
                    && IsSelfForeground())
                {
                    return (IntPtr)1;
                }
                // FIX-20260916: KEYUP 无条件处理（不受 _enabled 影响）——挂起期间漏记一次松开，
                // 恢复后这个键就会被一直当成「长按重复」而彻底失效。这里只做一次字典删除，开销可忽略。
                if (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
                {
                    NoteKbUp(Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam).vkCode);
                }
                else if (_enabled && (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN))
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    uint scan = info.scanCode;
                    string action = null;
                    if (_scanToAction.TryGetValue(scan, out action))
                    {
                        // 长按自动重复不重复触发动作；未绑定的键完全放行，不影响其它应用
                        if (!IsKbAutoRepeat(info.vkCode))
                        {
                            FireAction(action);
                            if (IsDesktopForeground()) return (IntPtr)1;
                        }
                    }
                    else if (_combos.Count > 0)
                    {
                        bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
                        bool alt = (GetKeyState(0x12) & 0x8000) != 0;
                        bool shift = (GetKeyState(0x10) & 0x8000) != 0;
                        bool win = (GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0;
                        uint vk = info.vkCode;
                        foreach (var c in _combos)
                        {
                            if (c.Ctrl != ctrl) continue;
                            if (c.Alt != alt) continue;
                            if (c.Shift != shift) continue;
                            if (c.Win != win) continue;
                            // 自动重复（长按）不触发动作、也不吞键
                            if (c.Vk != 0 && c.Vk == vk) { if (!IsKbAutoRepeat(vk)) { FireAction(c.Action); if (IsDesktopForeground()) return (IntPtr)1; } break; }
                            if (c.Scan != 0 && c.Scan == scan) { if (!IsKbAutoRepeat(vk)) { FireAction(c.Action); if (IsDesktopForeground()) return (IntPtr)1; } break; }
                        }
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_hookKb, nCode, wParam, lParam);
        }

        private IntPtr HookCallbackMs(int nCode, IntPtr wParam, IntPtr lParam)
        {
            // FIX-20260915h: 点到播播熊窗口「外面」时通知 UI 收起浮层（更多菜单/收藏下拉）。
            // 网页里那个 document mousedown 监听只能收到页面内的点击；点到桌面/游戏/别的程序时，
            // WebView2 页面根本收不到事件，菜单就一直挂着关不掉。这里借已有的低级鼠标钩子补上信号。
            // 注意：只发通知、绝不吞事件（必须继续 CallNextHookEx），否则会影响正常点击。
            try
            {
                if (nCode >= 0)
                {
                    int m = wParam.ToInt32();
                    if (m == WM_LBUTTONDOWN || m == WM_RBUTTONDOWN || m == WM_NCLBUTTONDOWN)
                    {
                        if (_ui != null && _ui.IsHandleCreated)
                        {
                            var hit = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                            if (NativeMethods.GetWindowRect(_ui.Handle, out NativeMethods.RECT orc))
                            {
                                bool ins = hit.pt.x >= orc.Left && hit.pt.x < orc.Right
                                        && hit.pt.y >= orc.Top && hit.pt.y < orc.Bottom;
                                if (!ins) { var h2 = OutsideClick; if (h2 != null) h2(); }
                            }
                        }
                    }
                }
            }
            catch { }

            // PROBE-20261005：侧键静默路径取证。下面整块侧键逻辑被 `_enabled` 挡在前面，
            // 一旦「钩子被系统摘掉」或「处于挂起」或「映射里没有这个键」，回调不留任何痕迹。
            // v2026.10.5.1 先用这行证明了链路是通的（物理按压 46 次全部 msprobe+seek flush 成对出现，
            // 说明钩子/映射/派发都正常，问题在页面写入侧），因此 v2026.10.5.2 起**只在异常分支说话**：
            // 挂起中、或映射里没有这个键时才记一行，正常按键不再刷日志。
            if (nCode >= 0)
            {
                int pm = wParam.ToInt32();
                if (pm == NativeMethods.WM_XBUTTONDOWN || pm == NativeMethods.WM_XBUTTONUP)
                {
                    try
                    {
                        var pi = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                        int xb = (int)((pi.mouseData >> 16) & 0xFFFF);
                        string pk = xb == 1 ? "mouse4" : (xb == 2 ? "mouse5" : ("x" + xb));
                        bool mapped;
                        try { mapped = _mouseToAction.ContainsKey(pk); } catch { mapped = false; }
                        if (!_enabled || !mapped)
                        {
                            InitLog.Write("msprobe " + (pm == NativeMethods.WM_XBUTTONDOWN ? "dn" : "up") + " " + pk
                                + " en=" + _enabled
                                + " map=" + (mapped ? "y" : "n")
                                + " hk=" + (_hookKb != IntPtr.Zero ? 1 : 0) + (_hookMs != IntPtr.Zero ? 1 : 0));
                        }
                    }
                    catch { }
                }
            }

            if (nCode >= 0 && _enabled && _mouseToAction.Count > 0)
            {
                int msg = wParam.ToInt32();
                bool down = msg == NativeMethods.WM_XBUTTONDOWN || msg == NativeMethods.WM_MBUTTONDOWN;
                bool up = msg == NativeMethods.WM_XBUTTONUP || msg == NativeMethods.WM_MBUTTONUP;
                if (down || up)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    string key = null;
                    if (msg == NativeMethods.WM_XBUTTONDOWN || msg == NativeMethods.WM_XBUTTONUP)
                    {
                        int xbtn = (int)((info.mouseData >> 16) & 0xFFFF);
                        if (xbtn == 1) key = "mouse4";
                        else if (xbtn == 2) key = "mouse5";
                    }
                    else key = "middle";

                    if (key != null && _mouseToAction.ContainsKey(key))
                    {
                        string act = null;
                        if (down)
                        {
                            act = _mouseToAction[key];
                            FireAction(act);
                            StartMouseRepeat(act);
                        }
                        else StopMouseRepeat();
                        // P3-4: 侧键已绑定动作，down/up 均吞掉事件，防止浏览器前进/后退（XButton 导航由 mouseup 触发）
                        // 注：早期「屏幕全白」为吞普通鼠标事件所致；此处仅吞已绑定侧键，不影响左键/滚轮等
                        return (IntPtr)1;
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_hookMs, nCode, wParam, lParam);
        }

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        private static bool IsDesktopForeground()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var sb = new System.Text.StringBuilder(256);
            GetClassName(fg, sb, 256);
            string c = sb.ToString();
            return c == "Progman" || c == "WorkerW";
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

        // FIX-20260916e: 本进程 PID（只取一次），用于判断「前台窗口是不是播播熊自己的窗口」
        private static readonly int _selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        /// <summary>
        /// FIX-20260916e: 前台窗口是否属于播播熊（主窗口 / WebView2 / 工具栏 / 弹窗都是本进程窗口）。
        /// 用途：把「沉浸 + 全屏时屏蔽 ESC」再收一层。
        ///
        /// 起因（用户实测反馈）：只用「沉浸 + 全屏」两个条件时，用户 Alt+Tab 去别的程序后这两个条件
        /// **依然成立**（页面还全屏着、窗口还浸沉着），于是他把别处的 ESC 也一起吞了 —— 现象是
        /// 「沉浸模式下其他地方的 ESC 都不生效」。
        /// 加上这一层后：前台不是我们 → 放行。此时 ESC 本来也送不到 WebView2（键盘事件只给前台窗口），
        /// 视频不会因它退出全屏，属于安全放行。
        /// 只在按 ESC 时才会调到（两个轻量 Win32 调用），不增加其它按键的开销。
        /// </summary>
        private static bool IsSelfForeground()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                int pid;
                GetWindowThreadProcessId(fg, out pid);
                return pid == _selfPid;
            }
            catch { return false; }
        }

        public void Dispose()
        {
            StopMouseRepeat();
            lock (_hookLock)
            {
                if (_hookKb != IntPtr.Zero) { try { NativeMethods.UnhookWindowsHookEx(_hookKb); } catch { } _hookKb = IntPtr.Zero; }
                if (_hookMs != IntPtr.Zero) { try { NativeMethods.UnhookWindowsHookEx(_hookMs); } catch { } _hookMs = IntPtr.Zero; }
            }
            // 清理 RegisterHotKey 回退
            if (_fallbackActive && _fallbackForm != null && !_fallbackForm.IsDisposed)
            {
                foreach (var id in new List<int>(_fallbackIdToAction.Keys))
                {
                    try { NativeMethods.UnregisterHotKey(_fallbackForm.Handle, id); } catch {}
                }
                _fallbackIdToAction.Clear();
                try { _fallbackForm.Close(); _fallbackForm.Dispose(); } catch {}
                _fallbackActive = false;
            }
        }
    }
}
