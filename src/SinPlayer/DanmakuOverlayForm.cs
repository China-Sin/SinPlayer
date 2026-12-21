using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SimpleVideo
{
    internal class DanmakuOverlayForm : Form
    {
        private readonly AppConfig config;
        private int _laneCount = AppConfig.DefDmLanes;
        private int _fontScale = AppConfig.DefDmFontScale;
        private int _dmOpacity = AppConfig.DefDmOpacity;
        private int _screenIndex = AppConfig.DefDmScreen;
        private int _lastFontPx = 0;
        private string _lastScreenDeviceName = "";
        private Func<Screen> _hostScreenProvider;
        private const int PADDING_V = 6;
        private const int LANE_GAP = 10;
        private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
        private const string POSITION_TOP = "top";
        private const string POSITION_MIDDLE = "middle";
        private const string POSITION_BOTTOM = "bottom";
        private string _position = POSITION_TOP;
        private readonly List<ActiveItem> _items = new List<ActiveItem>();
        private readonly List<DanmakuItem> _rawItems = new List<DanmakuItem>();
        private readonly List<DanmakuItem> _allItems = new List<DanmakuItem>();
        private int _nextIndex = 0;
        private double _videoTime = 0;
        // FIX-20260916c: 进度采样时间戳 —— 用于区分「真跳转」与「采样变慢」
        private DateTime _lastSampleAt = DateTime.MinValue;
        private bool _hasSample = false;
        private bool _lastPaused = false;
        private DateTime _lastLiveDequeue = DateTime.MinValue;
        private readonly List<LivePending> _liveQueue = new List<LivePending>();
        private readonly System.Windows.Forms.Timer _tickTimer;
        private readonly System.Windows.Forms.Timer _keepTopTimer;
        private readonly object _lock = new object();
        // GDI+ 兜底模式专用：透明色键不能是纯黑（会把黑描边/黑字键控成透明）
        private static readonly Color OverlayKeyColor = Color.FromArgb(1, 2, 3);
        private Font _font;
        private FontFamily _gdiFontFamily;
        private int _fontHeight;
        private bool _paused = false;
        private bool _isLiveMode = false;
        public bool IsLiveMode => _isLiveMode;
        // 横穿屏幕用时（秒）：所有弹幕共用同一像素速度 = 屏宽 / 秒数，与字数无关
        private int _durSec = 8;
        private DateTime _lastTickAt = DateTime.MinValue; // M4：真实帧间隔
        private int _spawnSeq = 0;

        // Direct2D + DirectComposition 硬件加速渲染器（默认启用；极端无 D3D/WARP 环境自动回退 GDI+）
        private DanmakuD2DRenderer _d2d;
        private DanmakuD2DRenderer.DrawInstance[] _drawBuf = new DanmakuD2DRenderer.DrawInstance[128];
        internal bool IsHardwareAccelerated => _d2d != null && _d2d.IsBound;

        // GDI+ 兜底共享画笔
        private static readonly Brush SharedWhite = Brushes.White;
        private static readonly Brush SharedGold = new SolidBrush(Color.FromArgb(255, 255, 215, 0));
        private static readonly Brush SharedSys = new SolidBrush(Color.FromArgb(255, 127, 224, 255));
        private static readonly Brush SharedSc = new SolidBrush(Color.FromArgb(255, 255, 107, 129));
        private static readonly System.Drawing.Pen SharedStrokePen =
            new System.Drawing.Pen(Color.Black, 3f)
            { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
        private static readonly System.Drawing.Pen SharedStrokePenLight =
            new System.Drawing.Pen(Color.White, 3f)
            { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
        private readonly System.Drawing.Drawing2D.GraphicsPath _dmPath =
            new System.Drawing.Drawing2D.GraphicsPath();

        private const uint ArgbWhite = 0xFFFFFFFF;
        private const uint ArgbGold = 0xFFFFD700;
        private const uint ArgbSys = 0xFF7FE0FF;
        private const uint ArgbSc = 0xFFFF6B81;
        private const uint ArgbOpaque = 0xFF000000;
        private static readonly object _brushLock = new object();
        private static readonly Dictionary<uint, Brush> _brushCache = new Dictionary<uint, Brush>(64);
        private static Brush BrushForColor(uint argb)
        {
            if (argb == ArgbWhite) return SharedWhite;
            if (argb == ArgbGold) return SharedGold;
            if (argb == ArgbSys) return SharedSys;
            if (argb == ArgbSc) return SharedSc;
            lock (_brushLock)
            {
                if (_brushCache.TryGetValue(argb, out var b)) return b;
                if (_brushCache.Count >= 96) return SharedWhite;
                try
                {
                    b = new SolidBrush(Color.FromArgb(255, (int)((argb >> 16) & 0xFF), (int)((argb >> 8) & 0xFF), (int)(argb & 0xFF)));
                    _brushCache[argb] = b;
                    return b;
                }
                catch { return SharedWhite; }
            }
        }

        private static uint DanmakuColor(DanmakuItem di)
            => di.Color.HasValue ? (ArgbOpaque | di.Color.Value) : ArgbWhite;

        // 深色判定（ITU-R BT.601 亮度）：决定用黑描边还是白描边
        private static bool IsDark(uint argb)
        {
            int r = (int)((argb >> 16) & 0xFF), g = (int)((argb >> 8) & 0xFF), b = (int)(argb & 0xFF);
            return (r * 299 + g * 587 + b * 114) / 1000 < 110;
        }

        private class ActiveItem
        {
            public string text;
            public Brush brush;      // GDI+ 兜底引用
            public DanmakuD2DRenderer.Sprite sprite; // D2D 显存精灵纹理（引用计数管理）
            public float x, y, speed;
            public int lane;
            public float width;
            public bool dark;
        }
        private class LivePending
        {
            public string text;
            public string type;
            public string mergeKey;
            public string baseText;
            public int count;
            public DateTime enqueuedAt;
        }

        public DanmakuOverlayForm(AppConfig cfg, Func<Screen> hostScreenProvider = null)
        {
            config = cfg;
            _hostScreenProvider = hostScreenProvider;
            _position = cfg.danmaku.position ?? "top";
            _durSec = Math.Max(5, Math.Min(15, cfg.danmaku != null && cfg.danmaku.duration > 0 ? cfg.danmaku.duration : 8));
            _laneCount = AppConfig.Clamp(cfg.danmaku?.lanes ?? AppConfig.DefDmLanes, AppConfig.MinDmLanes, AppConfig.MaxDmLanes, AppConfig.DefDmLanes);
            _fontScale = AppConfig.Clamp(cfg.danmaku?.font_scale ?? AppConfig.DefDmFontScale, AppConfig.MinDmFontScale, AppConfig.MaxDmFontScale, AppConfig.DefDmFontScale);
            _dmOpacity = AppConfig.Clamp(cfg.danmaku?.opacity ?? AppConfig.DefDmOpacity, AppConfig.MinDmOpacity, AppConfig.MaxDmOpacity, AppConfig.DefDmOpacity);
            _screenIndex = cfg.danmaku != null && cfg.danmaku.screen_index >= AppConfig.DefDmScreen ? cfg.danmaku.screen_index : AppConfig.DefDmScreen;
            // 4K 百分比字体 × 用户字号倍率（先于创建窗口句柄初始化字体与 D2D 设备，以便 CreateParams 决定是否启用 NOREDIRECTIONBITMAP）
            var initScr = ResolveTargetScreen();
            int dynFont = CalcFontPixels(initScr.Bounds.Height, _fontScale);
            _lastFontPx = dynFont;
            _font = new Font("Microsoft YaHei", dynFont, FontStyle.Bold, GraphicsUnit.Pixel);
            _gdiFontFamily = _font.FontFamily;
            _fontHeight = _font.Height;
            _d2d = DanmakuD2DRenderer.TryCreate(_font, cfg != null && cfg.cpu_render_mode);

            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            if (_d2d == null)
            {
                this.BackColor = OverlayKeyColor;
                this.TransparencyKey = OverlayKeyColor;
                this.DoubleBuffered = true;
            }
            // D2D 硬件合成单帧 CPU <0.3ms，可稳跑 ~60fps(16ms)；GDI+ 兜底维持 ~30fps
            _tickTimer = new System.Windows.Forms.Timer { Interval = _d2d != null ? 16 : 33 };
            _tickTimer.Tick += OnTick;
            _keepTopTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _keepTopTimer.Tick += (s, e) => { bool en = _isLiveMode ? config.live_danmaku.enabled : config.danmaku.enabled; if (en && this.Visible) try { NativeMethods.SetWindowPos(this.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE); } catch { } };
            _keepTopTimer.Start();
            UpdateGeometry();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | 0x80 | 0x08000000;
                if (_d2d != null) cp.ExStyle |= WS_EX_NOREDIRECTIONBITMAP;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            EnsureD2DBound();
        }

        private void EnsureD2DBound()
        {
            if (_d2d == null || !IsHandleCreated || Width <= 0 || Height <= 0) return;
            if (!_d2d.BindOrResize(this.Handle, this.Width, this.Height))
            {
                InitLog.Write("danmaku d2d bind failed -> fallback GDI+");
                lock (_lock)
                {
                    for (int i = 0; i < _items.Count; i++) _items[i].sprite = null;
                }
                try { _d2d.Dispose(); } catch { }
                _d2d = null;
                _tickTimer.Interval = 33;
                this.BackColor = OverlayKeyColor;
                this.TransparencyKey = OverlayKeyColor;
                this.DoubleBuffered = true;
                try { RecreateHandle(); } catch { }
            }
        }

        internal void ShowNoActivate()
        {
            if (IsDisposed) return;
            if (!this.Visible)
            {
                NativeMethods.ShowWindow(this.Handle, NativeMethods.SW_SHOWNOACTIVATE);
                ApplyTransparent();
                EnsureD2DBound();
            }
            bool en = _isLiveMode ? config.live_danmaku.enabled : config.danmaku.enabled;
            if (en && !_tickTimer.Enabled) _tickTimer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ApplyTransparent();
            EnsureD2DBound();
            bool en = _isLiveMode ? config.live_danmaku.enabled : config.danmaku.enabled;
            if (en) _tickTimer.Start();
        }

        private void ApplyTransparent()
        {
            if (!IsHandleCreated) return;
            var hwnd = Handle;
            int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            int ns = style | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_LAYERED | 0x08000000 | 0x80;
            if (_d2d != null) ns |= WS_EX_NOREDIRECTIONBITMAP;
            if (ns != style)
            {
                NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ns);
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        }

        private int LaneHeight => _fontHeight + PADDING_V * 2 + LANE_GAP;
        private int CalcWinHeight => LaneHeight * _laneCount;
        // 统一像素速度：屏宽 / 横穿秒数，与单条弹幕字数无关（修复长弹幕滑得快的问题）
        private float BaseSpeed => Math.Max(60f, this.Width / (float)_durSec);

        private static int CalcFontPixels(int screenHeight, int fontScalePercent)
        {
            double basePx = Math.Max(28.0, Math.Min(72.0, screenHeight * 0.026));
            int scaled = (int)Math.Round(basePx * (fontScalePercent / 100.0));
            return Math.Max(18, Math.Min(108, scaled));
        }

        private Screen ResolveTargetScreen()
        {
            try
            {
                var all = Screen.AllScreens;
                if (all != null && all.Length > 0)
                {
                    if (_screenIndex >= 0 && _screenIndex < all.Length)
                        return all[_screenIndex];
                    if (_hostScreenProvider != null)
                    {
                        var hs = _hostScreenProvider();
                        if (hs != null) return hs;
                    }
                    return Screen.PrimaryScreen ?? all[0];
                }
            }
            catch { }
            return Screen.PrimaryScreen;
        }

        private void RebuildFontIfNeeded(int screenHeight)
        {
            int px = CalcFontPixels(screenHeight, _fontScale);
            if (px == _lastFontPx && _font != null) return;
            _lastFontPx = px;
            var oldFont = _font;
            var oldFamily = _gdiFontFamily;
            _font = new Font("Microsoft YaHei", px, FontStyle.Bold, GraphicsUnit.Pixel);
            _gdiFontFamily = _font.FontFamily;
            _fontHeight = _font.Height;
            lock (_lock)
            {
                ClearItemsLocked();
            }
            if (_d2d != null)
            {
                _d2d.SetFont(_font);
                _d2d.InvalidateSprites();
            }
            if (oldFamily != null && !ReferenceEquals(oldFamily, _gdiFontFamily))
            {
                try { oldFamily.Dispose(); } catch { }
            }
            try { oldFont?.Dispose(); } catch { }
        }

        public void SyncHostScreen()
        {
            if (_screenIndex >= 0) return; // 用户指定了固定显示器，不随主窗口切换
            var scr = ResolveTargetScreen();
            string dev = scr?.DeviceName ?? "";
            if (dev != _lastScreenDeviceName)
            {
                UpdateGeometry();
            }
        }

        public void SetStyle(int opacity, int fontScale, int lanes, int screenIndex)
        {
            _dmOpacity = AppConfig.Clamp(opacity, AppConfig.MinDmOpacity, AppConfig.MaxDmOpacity, AppConfig.DefDmOpacity);
            _fontScale = AppConfig.Clamp(fontScale, AppConfig.MinDmFontScale, AppConfig.MaxDmFontScale, AppConfig.DefDmFontScale);
            _laneCount = AppConfig.Clamp(lanes, AppConfig.MinDmLanes, AppConfig.MaxDmLanes, AppConfig.DefDmLanes);
            _screenIndex = screenIndex >= AppConfig.DefDmScreen ? screenIndex : AppConfig.DefDmScreen;
            if (_d2d == null && IsHandleCreated)
            {
                try { this.Opacity = _dmOpacity / 100.0; } catch { }
            }
            UpdateGeometry();
        }

        public void SetPreferWarp(bool preferWarp)
        {
            try
            {
                if (_d2d != null)
                {
                    _d2d.SetPreferWarp(preferWarp);
                    if (IsHandleCreated) RenderCurrentSnapshot();
                }
            }
            catch { }
        }

        public void SetMergeDuplicates(bool enabled)
        {
            config.danmaku.merge_duplicates = enabled;
            config.live_danmaku.merge_duplicates = enabled;
            if (!_isLiveMode && _rawItems.Count > 0)
            {
                RebuildVodItemsLocked();
            }
        }

        public void UpdateGeometry()
        {
            var targetScr = ResolveTargetScreen();
            _lastScreenDeviceName = targetScr?.DeviceName ?? "";
            var scr = targetScr.Bounds;
            RebuildFontIfNeeded(scr.Height);
            int w = scr.Width;
            int h = Math.Min(scr.Height - 40, CalcWinHeight);
            int x = scr.Left;
            int y;
            if (_position == POSITION_TOP) y = scr.Top + 30;
            else if (_position == POSITION_MIDDLE) y = scr.Top + (scr.Height - h) / 2;
            else y = scr.Top + scr.Height - h - 30;
            this.Bounds = new Rectangle(x, y, w, h);
            if (_d2d != null && IsHandleCreated)
            {
                EnsureD2DBound();
                RenderCurrentSnapshot();
            }
            else
            {
                this.Invalidate();
            }
            ApplyTransparent();
        }

        public void SetEnabled(bool enabled)
        {
            config.danmaku.enabled = enabled;
            if (_isLiveMode) return;
            if (enabled) { UpdateGeometry(); ShowNoActivate(); _tickTimer.Start(); }
            else { _tickTimer.Stop(); ClearAll(); this.Hide(); }
        }

        public void SetPaused(bool paused) { _paused = paused; }

        public void SetPosition(string pos)
        {
            if (pos != POSITION_TOP && pos != POSITION_MIDDLE && pos != POSITION_BOTTOM) return;
            config.danmaku.position = pos;
            if (_isLiveMode) return;
            _position = pos;
            if (config.danmaku.enabled || this.Visible) UpdateGeometry();
        }

        public void SetDuration(int sec)
        {
            sec = Math.Max(5, Math.Min(15, sec));
            config.danmaku.duration = sec;
            if (!_isLiveMode)
            {
                if (sec == _durSec) return;
                _durSec = sec;
                lock (_lock) { float v = BaseSpeed; foreach (var it in _items) it.speed = v; }
            }
        }

        public void SetLiveEnabled(bool enabled, bool isLive)
        {
            config.live_danmaku.enabled = enabled;
            _isLiveMode = isLive;
            if (!isLive) return;
            _position = config.live_danmaku.position ?? "top";
            _durSec = Math.Max(5, Math.Min(15, config.live_danmaku.duration > 0 ? config.live_danmaku.duration : 8));
            if (enabled) { UpdateGeometry(); ShowNoActivate(); _tickTimer.Start(); }
            else { _tickTimer.Stop(); ClearAll(); this.Hide(); }
        }

        public void SetLivePosition(string pos)
        {
            if (pos != POSITION_TOP && pos != POSITION_MIDDLE && pos != POSITION_BOTTOM) return;
            config.live_danmaku.position = pos;
            if (_isLiveMode) { _position = pos; UpdateGeometry(); }
        }

        public void SetLiveDuration(int sec)
        {
            sec = Math.Max(5, Math.Min(15, sec));
            config.live_danmaku.duration = sec;
            if (!_isLiveMode) return;
            if (sec == _durSec) return;
            _durSec = sec;
            lock (_lock) { float v = BaseSpeed; foreach (var it in _items) it.speed = v; }
        }

        public void SetLiveMode(bool isLive)
        {
            _isLiveMode = isLive;
            if (isLive)
            {
                _position = config.live_danmaku.position ?? "top";
                _durSec = Math.Max(5, Math.Min(15, config.live_danmaku.duration > 0 ? config.live_danmaku.duration : 8));
            }
            else
            {
                _position = config.danmaku.position ?? "top";
                _durSec = Math.Max(5, Math.Min(15, config.danmaku.duration > 0 ? config.danmaku.duration : 8));
            }
            UpdateGeometry();
            bool en = isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
            if (en) { ShowNoActivate(); _tickTimer.Start(); }
            else { _tickTimer.Stop(); ClearAll(); this.Hide(); }
            lock (_lock) { float v = BaseSpeed; foreach (var it in _items) it.speed = v; }
        }

        public void PushLiveDanmaku(string text, string type = "comment")
        {
            if (!config.live_danmaku.enabled) return;
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();
            if (text.Length == 0 || text.Length > 250) return;
            string tp = type ?? "comment";
            bool mergeOn = config.live_danmaku.merge_duplicates;
            var now = DateTime.UtcNow;

            lock (_lock)
            {
                if (mergeOn && (tp == "comment" || tp == "gift"))
                {
                    string mKey = "";
                    string bText = text;
                    int addCount = 1;
                    if (tp == "comment")
                    {
                        mKey = "c:" + DanmakuMerger.ExtractLiveCommentBody(text, out bText);
                    }
                    else
                    {
                        var parsed = DanmakuMerger.ParseLiveGift(text);
                        mKey = "g:" + parsed.Key;
                        bText = parsed.BaseText;
                        addCount = Math.Max(1, parsed.Count);
                    }

                    if (mKey.Length > 2)
                    {
                        double winSec = tp == "gift" ? 3.5 : 3.0;
                        for (int i = _liveQueue.Count - 1; i >= 0; i--)
                        {
                            var q = _liveQueue[i];
                            if (q.type == tp && q.mergeKey == mKey && (now - q.enqueuedAt).TotalSeconds <= winSec)
                            {
                                q.count += addCount;
                                q.text = q.baseText + " ×" + q.count;
                                q.enqueuedAt = now;
                                return;
                            }
                        }
                    }

                    if (_liveQueue.Count >= 150) _liveQueue.RemoveAt(0);
                    _liveQueue.Add(new LivePending
                    {
                        text = text,
                        type = tp,
                        mergeKey = mKey,
                        baseText = bText,
                        count = addCount,
                        enqueuedAt = now,
                    });
                    return;
                }

                if (_liveQueue.Count >= 150) _liveQueue.RemoveAt(0);
                _liveQueue.Add(new LivePending
                {
                    text = text,
                    type = tp,
                    mergeKey = "",
                    baseText = text,
                    count = 1,
                    enqueuedAt = now,
                });
            }
        }

        private void DequeueLiveIfDue(DateTime now, float winW)
        {
            if (_liveQueue.Count == 0) return;
            if ((now - _lastLiveDequeue).TotalMilliseconds < 45) return; // 平滑间隔 45ms，支撑同屏 100 条
            var pend = _liveQueue[0];
            _liveQueue.RemoveAt(0);
            string txt = pend.text;
            string tp = pend.type;
            uint fore = ArgbWhite;
            if (tp == "gift") { fore = ArgbGold; txt = "[礼物] " + txt; }
            else if (tp == "sys") { fore = ArgbSys; txt = "[系统] " + txt; }
            else if (tp == "sc") { fore = ArgbSc; txt = "[SC] " + txt; }
            int lane;
            var it = MakeItem(txt, fore, winW, out lane);
            _items.Add(it);
            _lastLiveDequeue = now;
        }

        private ActiveItem MakeItem(string text, uint argb, float winW, out int lane)
        {
            bool dark = IsDark(argb);
            DanmakuD2DRenderer.Sprite sp = null;
            float spriteW;
            if (_d2d != null)
            {
                sp = _d2d.AcquireSprite(text, argb, dark);
                spriteW = sp != null && sp.Width > 0 ? sp.Width : (text.Length * (_fontHeight * 0.6f + 4));
            }
            else
            {
                spriteW = text.Length * (_fontHeight * 0.6f + 4);
            }

            int ln = PickLane(spriteW, winW);
            if (ln < 0) ln = 0;
            float right = float.MinValue;
            foreach (var it in _items)
            {
                if (it.lane != ln) continue;
                float r = it.x + it.width;
                if (r > right) right = r;
            }
            float startX = winW;
            if (right > float.MinValue)
            {
                float queued = right + 14f;
                if (queued <= winW) startX = winW;
                else if (queued - winW > 420) startX = winW + 40 + ((unchecked(_spawnSeq++) * 37) % 160); // 高密度防远端积压延迟，错位入场不完全叠字
                else startX = queued;
            }
            float laneH = (float)this.Height / Math.Max(1, _laneCount);
            if (laneH < 10) laneH = _fontHeight + PADDING_V * 2 + LANE_GAP;
            int itemH = sp != null && sp.Height > 0 ? sp.Height : _fontHeight;
            float y = ln * laneH + (laneH - itemH) / 2f;
            lane = ln;
            return new ActiveItem
            {
                text = text,
                x = startX,
                y = y,
                lane = ln,
                width = spriteW,
                speed = BaseSpeed,
                brush = _d2d == null ? BrushForColor(argb) : null,
                sprite = sp,
                dark = dark,
            };
        }

        private void RemoveItemAtLocked(int idx)
        {
            var sp = _items[idx].sprite;
            if (sp != null) _d2d?.ReleaseSprite(sp);
            _items.RemoveAt(idx);
        }

        private void ClearItemsLocked()
        {
            if (_d2d != null)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].sprite != null) _d2d.ReleaseSprite(_items[i].sprite);
                }
            }
            _items.Clear();
        }

        private void ClearAll()
        {
            lock (_lock)
            {
                ClearItemsLocked();
                _liveQueue.Clear();
            }
            if (_d2d != null)
            {
                if (InvokeRequired) { try { BeginInvoke((Action)(() => _d2d?.ClearFrame())); } catch { } }
                else _d2d.ClearFrame();
            }
            else
            {
                this.Invalidate();
            }
        }

        private int PickLane(float spriteW, float winW)
        {
            int lanes = Math.Max(1, _laneCount);
            float[] rightmost = new float[lanes];
            for (int l = 0; l < lanes; l++) rightmost[l] = float.MinValue;
            foreach (var it in _items)
            {
                if (it.lane < 0 || it.lane >= lanes) continue;
                float r = it.x + it.width;
                if (r > rightmost[it.lane]) rightmost[it.lane] = r;
            }
            int best = 0; float bestR = float.MaxValue;
            for (int l = 0; l < lanes; l++)
            {
                float r = rightmost[l] == float.MinValue ? 0 : rightmost[l];
                if (r < bestR) { bestR = r; best = l; }
            }
            return best;
        }

        private bool _frameActive = false;
        private bool _wasActive = false;

        private void RenderCurrentSnapshot()
        {
            if (_d2d == null || !_d2d.IsBound) { this.Invalidate(); return; }
            int count;
            lock (_lock)
            {
                count = _items.Count;
                if (_drawBuf.Length < count)
                    _drawBuf = new DanmakuD2DRenderer.DrawInstance[Math.Max(count + 32, _drawBuf.Length * 2)];
                for (int i = 0; i < count; i++)
                {
                    var it = _items[i];
                    _drawBuf[i].Sprite = it.sprite;
                    _drawBuf[i].X = it.x;
                    _drawBuf[i].Y = it.y;
                }
            }
            _d2d.Render(_drawBuf, count, _dmOpacity / 100f);
        }

        private void OnTick(object s, EventArgs e)
        {
            bool en = _isLiveMode ? config.live_danmaku.enabled : config.danmaku.enabled;
            int maxCnt = _isLiveMode ? config.live_danmaku.max_count : config.danmaku.max_count;
            maxCnt = AppConfig.ClampOnly(maxCnt, AppConfig.MinMaxCount, AppConfig.MaxMaxCount);
            var now = DateTime.Now;
            float dt = _lastTickAt == DateTime.MinValue
                ? 0.016f
                : (float)Math.Min(0.10, Math.Max(0.002, (now - _lastTickAt).TotalSeconds));
            _lastTickAt = now;

            if (!en) return;
            if (_paused && !_isLiveMode) return;

            float winW = this.Width;
            int drawCount = 0;
            lock (_lock)
            {
                // 1. 移动 + 回收
                for (int i = _items.Count - 1; i >= 0; i--)
                {
                    var it = _items[i];
                    it.x -= it.speed * dt;
                    if (it.x + it.width < 0) RemoveItemAtLocked(i);
                }

                // 1.5 直播队列平滑出队
                DequeueLiveIfDue(now, winW);

                // 2. VOD 投放：时间窗 ±1.2s（大于 500ms 进度采样间隔，无盲区）
                while (_nextIndex < _allItems.Count && _allItems[_nextIndex].Time < _videoTime - 1.2) _nextIndex++;
                int spawnedThisTick = 0;
                while (_nextIndex < _allItems.Count)
                {
                    var di = _allItems[_nextIndex];
                    if (di.Time > _videoTime) break;
                    if (di.Time < _videoTime - 1.2) { _nextIndex++; continue; }
                    int lane;
                    var it = MakeItem(di.Text, DanmakuColor(di), winW, out lane);
                    _items.Add(it);
                    _nextIndex++;
                    spawnedThisTick++;
                    // 单帧突发上限保护：避免切回前台瞬间上百条同帧挤入，余量留给随后几帧自然滑入
                    if (spawnedThisTick >= 16) break;
                }

                // 3. 按同屏上限 max_count 淘汰最旧条目（归还显存纹理引用计数）
                if (_items.Count > maxCnt)
                {
                    int drop = _items.Count - maxCnt;
                    for (int i = 0; i < drop; i++) RemoveItemAtLocked(0);
                }

                _frameActive = (_items.Count > 0 || _liveQueue.Count > 0);
                if (_d2d != null && (_frameActive || _wasActive))
                {
                    drawCount = _items.Count;
                    if (_drawBuf.Length < drawCount)
                        _drawBuf = new DanmakuD2DRenderer.DrawInstance[Math.Max(drawCount + 32, _drawBuf.Length * 2)];
                    for (int i = 0; i < drawCount; i++)
                    {
                        var it = _items[i];
                        _drawBuf[i].Sprite = it.sprite;
                        _drawBuf[i].X = it.x;
                        _drawBuf[i].Y = it.y;
                    }
                }
            }

            if (_frameActive || _wasActive)
            {
                if (_d2d != null && _d2d.IsBound)
                    _d2d.Render(_drawBuf, drawCount, _dmOpacity / 100f);
                else
                    this.Invalidate();
            }
            _wasActive = _frameActive;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (_d2d != null && _d2d.IsBound) return;
            base.OnPaintBackground(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_d2d != null && _d2d.IsBound) return;
            base.OnPaint(e);
            if (_items.Count == 0) return;
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighSpeed;
            g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;
            float em = _font.SizeInPoints * g.DpiY / 72f;
            int fs = (int)_font.Style;
            lock (_lock)
            {
                foreach (var it in _items)
                {
                    _dmPath.Reset();
                    _dmPath.AddString(it.text, _gdiFontFamily, fs, em, new PointF(it.x, it.y), StringFormat.GenericDefault);
                    g.DrawPath(it.dark ? SharedStrokePenLight : SharedStrokePen, _dmPath);
                    g.FillPath(it.brush ?? SharedWhite, _dmPath);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _tickTimer?.Stop(); _tickTimer?.Dispose(); } catch { }
                try { _keepTopTimer?.Stop(); _keepTopTimer?.Dispose(); } catch { }
                try { _d2d?.Dispose(); _d2d = null; } catch { }
                try { _dmPath?.Dispose(); } catch { }
                try { _gdiFontFamily?.Dispose(); _gdiFontFamily = null; } catch { }
                try { _font?.Dispose(); _font = null; } catch { }
            }
            base.Dispose(disposing);
        }

        public void ClearFrame() { ClearAll(); lock (_lock) { _rawItems.Clear(); _allItems.Clear(); _nextIndex = 0; } }

        private void RebuildVodItemsLocked()
        {
            bool hasActive = _items.Count > 0;
            _allItems.Clear();
            var source = config.danmaku.merge_duplicates
                ? DanmakuMerger.MergeVodItems(_rawItems, 4.0)
                : _rawItems;
            _allItems.AddRange(source);
            _nextIndex = 0;
            if (hasActive)
            {
                while (_nextIndex < _allItems.Count && _allItems[_nextIndex].Time <= _videoTime) _nextIndex++;
            }
            else
            {
                while (_nextIndex < _allItems.Count && _allItems[_nextIndex].Time < _videoTime) _nextIndex++;
            }
        }

        public void LoadDanmaku(List<DanmakuItem> items)
        {
            lock (_lock)
            {
                _rawItems.Clear();
                if (items != null)
                    foreach (var it in items)
                    {
                        // 云屏蔽：与播放器默认行为一致（weight<3 隐藏）
                        if (it.Weight >= 0 && it.Weight < 3) continue;
                        _rawItems.Add(it);
                    }
                _rawItems.Sort((a, b) => a.Time.CompareTo(b.Time));
                RebuildVodItemsLocked();
            }
            if (_d2d == null) this.Invalidate();
        }

        public void UpdateVideoState(double t, bool p, double rate = 1.0)
        {
            var now = DateTime.UtcNow;
            double dVideo = t - _videoTime;
            double dWall = _hasSample ? (now - _lastSampleAt).TotalSeconds : 0.0;
            bool wasPaused = _lastPaused;
            double r = (rate >= 0.25 && rate <= 16.0) ? rate : 1.0;

            bool jump = false;
            if (p || wasPaused)
            {
                jump = Math.Abs(dVideo) > 1.5;
            }
            else
            {
                // 按当前倍速换算预期推进量 dWall * r，避免高倍速播放（如 2.5x~4x）被误判成拖动进度条而反复清弹幕
                double drift = Math.Abs(dVideo - dWall * r);
                double tol = Math.Max(1.5, 1.0 * r);
                jump = drift > tol && Math.Abs(dVideo) > tol;
            }

            _videoTime = t; SetPaused(p);
            _lastSampleAt = now; _hasSample = true; _lastPaused = p;

            if (jump)
            {
                try { InitLog.Write("danmaku jump dVideo=" + dVideo.ToString("F1") + "s dWall=" + dWall.ToString("F1") + "s -> reseek " + (int)t + "s"); } catch { }
                lock (_lock)
                {
                    ClearItemsLocked();
                    _nextIndex = 0;
                    while (_nextIndex < _allItems.Count && _allItems[_nextIndex].Time < t) _nextIndex++;
                }
                if (_d2d != null)
                {
                    if (InvokeRequired) { try { BeginInvoke((Action)(() => _d2d?.ClearFrame())); } catch { } }
                    else _d2d.ClearFrame();
                }
                else
                {
                    this.Invalidate();
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try { _tickTimer?.Stop(); } catch { }
            try { _keepTopTimer?.Stop(); } catch { }
            base.OnFormClosing(e);
        }
    }
}
