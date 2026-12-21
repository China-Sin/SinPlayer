using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    public partial class MainForm : Form
    {
        private WebView2 webView;
        private AppConfig config;
        private List<LabelItem> labels;
        private HotkeyManager hotkeys;
        private bool immersive = false;
        private bool hidden = false;
        private bool maximized = false;
        private int selectedLabel = -1;
        // FIX-20260915n(P1-13): 定时器字段不再 readonly —— 构造已被拆成 SafeInit + InitXxx()，
        // 赋值发生在 InitTimer()/InitWatchdogs() 等方法内而非构造函数体，readonly 会编译不过。
        private System.Windows.Forms.Timer configSaveTimer;
        private System.Windows.Forms.Timer holeTimer;
        private bool holeActive = false;
        private int lastHoleX = int.MinValue;
        private int lastHoleY = int.MinValue;
        private FileSystemWatcher configWatcher;
        private System.Windows.Forms.Timer configReloadTimer;
        private EventWaitHandle showEvent;
        private System.Windows.Forms.Timer showEventTimer;
        private DanmakuOverlayForm danmakuOverlay;
        private DanmakuProjectionManager projectionManager;
        private DanmakuFetchCoordinator fetchCoordinator;
        private ToolbarRenderer toolbarRenderer;
        private System.Windows.Forms.Timer danmakuSyncTimer;
        private string currentBvid = null;
        private string currentDanmakuKey = null;
        private NotifyIcon trayIcon;
        private EdgeAnchorForm edgeAnchor;
        private bool trayBalloonShown = false;
        private DateTime lastImmersiveToggle = DateTime.MinValue;
        private int lastHoleRadius = 120;
        // 工具栏反向缩放系数（1/页面zoom）：让工具栏大小只跟系统缩放、不随页面缩放变化
        private double _tbZoomComp = 1.0;
        // 全屏时页面缩到 75%（原生 ZoomFactor，非 CSS zoom）：修 B 站小窗口全屏播放栏不出现；
        // 用原生缩放保证页内点击坐标（进度条跳转等）与视觉位置一致（CSS zoom 会把坐标算错一半）
        private bool _fsShrink = false;
        // 导航位置自跟踪（Web 查不到历史栈）：C# 主动导航 +1，后退 -1；用于后退/前进按钮亮灭
        private int _navPos = 0;
        private int _navMax = 0;
        private bool _navBusy;              // P3-5: 后退/前进防抖，导航进行中忽略重复点击
        // 直播间弹幕
        private string currentLiveRoom = null;
        private bool _isLive = false;
        private DateTime _liveEnterAt = DateTime.MinValue;
        private System.Windows.Forms.Timer livePollTimer;
        private readonly HashSet<string> _liveSeen = new HashSet<string>();
        // FIX-20260915n(P1-9): 标准 FIFO 淘汰窗口。原来靠 `new List<string>(_liveSeen)` 取
        // 「枚举顺序的最后 400 个」，而 HashSet 的枚举顺序不保证是插入顺序 —— 淘汰掉的不是最旧的，
        // 最近发过的 key 反而可能被丢，导致同一条弹幕重复投屏。现在 Queue + HashSet 成对淘汰。
        private readonly Queue<string> _liveSeenQueue = new Queue<string>();
        private const int LiveSeenCap = 800;
        private bool _lastVideoPaused = false;
        private double _lastVideoT = 0;
        private DateTime _suppressCloseUntil = DateTime.MinValue;
        private bool _toolbarHoverHidden = false;
        private DateTime _lastToolbarHoverAt = DateTime.MinValue;
        private bool _modalOpen = false;
        private System.Windows.Forms.Timer overlayWatchdogTimer;
        // FIX-20260915n(P1-10): 弹幕拉取取消令牌。切视频/切分P/离开视频页时取消上一轮拉取，
        // 否则连按「下一集」会同时跑多套 seg.so 轮询（旧的只是结果被丢弃，网络与 CPU 照跑）。
        private System.Threading.CancellationTokenSource _dmFetchCts;
        // FIX-20261003: 拉取状态跟踪。同一次 SPA 跳转会连着触发多次刷新（SourceChanged +
        // NavigationCompleted，B 站导航后还会 replaceState 补 &vd_source=），必须靠这两个标志
        // 区分「这一条正在拉 / 已经拉到」与「上一轮被取消或失败」，前者不动在飞请求、后者重开一轮。
        private string _dmInflightKey;
        private string _dmLoadedKey;
        // FIX-20260915: 钩子看门狗,90s 强制重装一次低级钩子。钩子被系统静默摘除后
        // (全部快捷键失灵、只能重启),此前无任何自愈手段,重装后 60s 内自动恢复。
        private System.Windows.Forms.Timer hotkeyWatchdogTimer;
        // PIT-154 补充：置顶状态会被 WinForms 重写样式、其它 WinForms 窗口激活等路径静默抹掉；
        // 每 1.5s 仅做一次 GetWindowLong，发现丢了才补回（与弹幕投影的 keep-top 同思路）。
        private System.Windows.Forms.Timer topMostWatchdogTimer;
        // FIX-20260915b: UI 线程卡顿探针。快捷键延迟 / 网页点不动，根因都是 UI 线程被卡住
        // （消息泵不转 → 钩子回调延迟、WebView2 输入与 ExecuteScriptAsync 都不返回）。
        // 用 250ms 心跳实测间隔，超过阈值记一行 ui stall，便于下次直接定位是谁卡的。
        private System.Windows.Forms.Timer uiStallTimer;
        private long _uiTickAt = 0;

        private static readonly string[] HIDE_SELECTORS = new string[]
        {
            ".bpx-player-top-left",
            ".bpx-player-top-issue",
            ".bpx-player-ctrl-pip",
        };
        // ImmersiveManager 依赖的 Form 接口（Step3）
        internal AppConfig Config => config;
        internal WebView2 WebView => webView;
        internal System.Windows.Forms.Timer HoleTimer => holeTimer;
        internal bool HoleActive { get => holeActive; set => holeActive = value; }
        internal int LastHoleX { get => lastHoleX; set => lastHoleX = value; }
        internal int LastHoleY { get => lastHoleY; set => lastHoleY = value; }
        internal int LastHoleRadius { get => lastHoleRadius; set => lastHoleRadius = value; }
        // FIX-20260916d: 进/出沉浸时同步「ESC 是否屏蔽」（条件 = 沉浸 && 视频全屏，见 SyncEscapeSuppress）
        internal bool Immersive { get => immersive; set { immersive = value; SyncEscapeSuppress(); } }
        internal bool Hidden { get => hidden; set => hidden = value; }
        internal bool Maximized { get => maximized; set => maximized = value; }

        /// <summary>
        /// FIX-20260916d: 沉浸 + 视频全屏时让 ESC「不生效」—— 不退沉浸，也不退视频全屏。
        ///
        /// 背景：视频**原生全屏**下按 ESC 退出全屏是 Chromium / Fullscreen API 的强制行为，
        /// 页面里 `preventDefault()` 拦不住（浏览器安全设计）；能截住它的唯一位置是 C# 侧的
        /// 低级键盘钩子（在浏览器之前拿到按键）。详见 HotkeyManager.SuppressEscape。
        ///
        /// 判据是**两个条件同时成立**，刻意收窄影响面：只在「沉浸 + 全屏」这段窗口期屏蔽 ESC，
        /// 其它任何情况 ESC 一切照旧 —— 普通模式按 ESC 照常退出视频全屏、页面里 ESC 照常关我们自己的弹窗。
        /// 全屏状态取自 _fsShrink（页面 fullscreenchange → 桥接 fs_zoom 同步过来）。
        ///
        /// FIX-20260916e：钩子回调里**还要**再要求「前台窗口是播播熊」才会真的吞（HotkeyManager.IsSelfForeground）。
        /// 只靠开关时，用户 Alt+Tab 去别的程序后「沉浸 + 全屏」依然成立，会把别处的 ESC 一起吞掉
        /// （用户实测反馈：「沉浸模式下其他地方的 ESC 都不生效」）。
        /// </summary>
        private void SyncEscapeSuppress()
        {
            try { if (hotkeys != null) hotkeys.SuppressEscape = immersive && _fsShrink; } catch { }
        }
        internal DateTime LastImmersiveToggle { get => lastImmersiveToggle; set => lastImmersiveToggle = value; }
        internal NotifyIcon TrayIcon => trayIcon;
        internal bool TrayBalloonShown { get => trayBalloonShown; set => trayBalloonShown = value; }
        internal static string[] HideSelectors => HIDE_SELECTORS;
        // ToolbarRenderer 依赖（Step5）
        internal List<LabelItem> Labels => labels;
        internal int SelectedLabel { get => selectedLabel; set => selectedLabel = value; }
        internal int NavPos => _navPos;
        internal int NavMax => _navMax;
        internal double TbZoomComp => _tbZoomComp;
        internal string GetCurrentUrl() => CurrentUrl();

        public MainForm(EventWaitHandle showEvt = null)
        {
            // FIX-20260915n(P1-13): 构造函数原来把配置、窗口、WebView、钩子、托盘、9 个 Timer、
            // 弹幕栈、直播栈全堆在一个 ~200 行的方法里，任何一步抛未捕获异常都会让
            // Application.Run 直接失败（此时托盘图标、钩子、Timer 等资源已经创建，留下半初始化状态）。
            // 现按职责拆成 InitXxx，每步独立隔离异常：单个子系统初始化失败不再拖垮整个启动。
            SafeInit("InitConfigState", InitConfigState);
            SafeInit("InitWindowChrome", InitWindowChrome);
            SafeInit("InitWebViewHost", InitWebViewHost);
            SafeInit("InitHotkeys", InitHotkeys);
            SafeInit("InitTrayIcon", InitTrayIcon);
            SafeInit("InitConfigWatcher", InitConfigWatcher);
            SafeInit("InitShowEvent", () => InitShowEvent(showEvt));
            SafeInit("InitDanmakuStack", InitDanmakuStack);
            SafeInit("InitLiveStack", InitLiveStack);
            SafeInit("InitWatchdogs", InitWatchdogs);
            SafeInit("InitWindowEvents", InitWindowEvents);
        }

        /// <summary>初始化步骤隔离：单步失败只记日志，不再让整个构造（进而整个进程启动）失败。</summary>
        private void SafeInit(string name, Action init)
        {
            try { init(); }
            catch (Exception ex)
            {
                try { InitLog.Write("ctor " + name + " ERR: " + ex); } catch { }
                Log("ctor " + name + " ERR: " + ex.Message);
            }
        }

        /// <summary>加载 config.json / labels.json / 断点续播表。</summary>
        private void InitConfigState()
        {
            config = AppConfig.Load();
            if (config.mouse_hole_radius > 0) lastHoleRadius = config.mouse_hole_radius;
            else lastHoleRadius = 120;
            labels = AppConfig.LoadLabels();
            ResumeStore.Load();
        }

        /// <summary>窗口几何 / 标题 / 图标 / 分层窗口状态订阅。</summary>
        private void InitWindowChrome()
        {
            var g = config.geometry;
            this.StartPosition = FormStartPosition.Manual;
            this.Location = new Point(g[0], g[1]);
            this.Size = new Size(g[2], g[3]);
            // TopMost 不能在 ctor 设置：WinForms 显示前会被静默丢弃，改为 OnShown 后 EnsureTopMost
            this.Text = "SinPlayer  v" + AppVersion.Number;
            this.MinimumSize = new Size(300, 200);
            this.BackColor = Color.White;
            // 显式设置窗口图标，确保标题栏/任务栏使用新熊图标（而非默认应用图标）
            try { this.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { try { this.Icon = new System.Drawing.Icon(System.IO.Path.Combine(AppContext.BaseDirectory, "bobobear.ico")); } catch {} }
        }

        /// <summary>创建宿主 WebView2 控件、启动缓存清理、初始化 WebView2。</summary>
        private void InitWebViewHost()
        {
            webView = new WebView2();
            webView.Dock = DockStyle.Fill;
            this.Controls.Add(webView);
            webView.BringToFront();
            webView.DefaultBackgroundColor = Color.White;

            // 自动清理 WebView2 缓存（阈值化：仅当缓存总大小超过 1GB 时才清一次，避免每次启动清空缓存导致页面全量重载、启动慢）
            try { System.Threading.Tasks.Task.Run(async () => { try { await System.Threading.Tasks.Task.Delay(800); if (config.auto_clear_cache) { long szMB; bool cleaned = CacheCleaner.CleanIfOverThreshold(1024, out szMB); InitLog.Write(cleaned ? "cache cleaned on startup (>=" + szMB + "MB, threshold 1024MB)" : "cache kept on startup (" + szMB + "MB)"); } else InitLog.Write("cache auto_clear disabled, skip scan"); } catch {} }); } catch {}
            // 关键：延迟 800ms 后台清理，避开 InitWebView 文件占用窗口；平时保留缓存以复用资源加速启动

            InitWebView();

            // 直播日志：每次启动清空（若存在），需在 InitWebView 截断 init.log 之后
            try { ClearLiveLogs(); } catch {}

            // 分层窗口状态统一由 SyncLayeredState() 维护（PIT-117：100% 且不穿透时必须非分层），
            // 这里不再直接调 EnsureLayered，避免状态被两处各自改写
            this.HandleCreated += (s, e) =>
            {
                SyncLayeredState();
                ApplyOpacity();
                // 深色标题栏 + #00AEEC 文本（不影响分层窗口透明度，Win11 22H2+ 生效）
                try
                {
                    int darkMode = 1;
                    NativeMethods.DwmSetWindowAttribute(this.Handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, 4);
                    int caption = NativeMethods.ColorToCOLORREF(Color.FromArgb(30, 34, 48));
                    try { NativeMethods.DwmSetWindowAttribute(this.Handle, NativeMethods.DWMWA_CAPTION_COLOR, ref caption, 4); } catch {}
                    int text = NativeMethods.ColorToCOLORREF(Color.FromArgb(0, 174, 236));
                    try { NativeMethods.DwmSetWindowAttribute(this.Handle, NativeMethods.DWMWA_TEXT_COLOR, ref text, 4); } catch {}
                }
                catch { }
            };
        }

        /// <summary>全局钩子管理器 + 配置保存去抖定时器 + 鼠标挖空轮询定时器。</summary>
        private void InitHotkeys()
        {
            // FIX-20260915b: 传入 this，让钩子回调把动作异步派发到 UI 线程（回调内只入队，
            // 避免回调超 300ms 被系统摘钩 → 快捷键延迟/连按只生效一次）
            hotkeys = new HotkeyManager(config.hotkeys, this);
            hotkeys.OnAction += OnHotkey;

            configSaveTimer = new System.Windows.Forms.Timer { Interval = 500 };
            configSaveTimer.Tick += (s, e) => { configSaveTimer.Stop(); config.Save(); };

            // 沉浸模式鼠标挖空：按需启动，33ms (~30fps) 轮询，兼顾丝滑与 DWM 合成压力
            holeTimer = new System.Windows.Forms.Timer { Interval = 33 };
            holeTimer.Tick += (s, e) => ApplyMouseHole();
        }

        /// <summary>外部修改 config.json 时热更新（FileSystemWatcher + 300ms 去抖）。</summary>
        private void InitConfigWatcher()
        {
            try
            {
                configReloadTimer = new System.Windows.Forms.Timer { Interval = 300 };
                configReloadTimer.Tick += (s, e) => { configReloadTimer.Stop(); ReloadExternalConfig(); };
                // 很多编辑器用 temp→rename 原子保存，只监听 LastWrite/Changed 会完全收不到热重载事件
                configWatcher = new FileSystemWatcher(AppConfig.DataDir, "config.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
                };
                configWatcher.Changed += OnConfigFileChanged;
                configWatcher.Created += (s, e) => OnConfigFileChanged(s, e);
                configWatcher.Renamed += (s, e) => OnConfigFileChanged(s, e);
                configWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Log("watcher init ERR: " + ex); }
        }

        /// <summary>单实例唤回：Program 传入的 EventWaitHandle 被置位时恢复窗口。</summary>
        private void InitShowEvent(EventWaitHandle showEvt)
        {
            if (showEvt != null)
            {
                showEvent = showEvt;
                showEventTimer = new System.Windows.Forms.Timer { Interval = 400 };
                showEventTimer.Tick += (s, e) =>
                {
                    try { if (showEvent.WaitOne(0)) RestoreWindow("second"); } catch { }
                };
                showEventTimer.Start();
            }
        }

        /// <summary>弹幕投影栈：overlay + 拉取协调器 + 工具栏渲染器 + 500ms 同步轮询。</summary>
        private void InitDanmakuStack()
        {
            // 弹幕投影：Step2 抽离为 DanmakuProjectionManager，仅依赖 overlay+config
            try
            {
                projectionManager = new DanmakuProjectionManager(config);
                projectionManager.Create(this);
                danmakuOverlay = projectionManager.Overlay;
                fetchCoordinator = new DanmakuFetchCoordinator(this, config, projectionManager);
                toolbarRenderer = new ToolbarRenderer(this, config);
                danmakuSyncTimer = new System.Windows.Forms.Timer { Interval = 500 };
                danmakuSyncTimer.Tick += async (s, e) => await SyncDanmakuVideoState();
                danmakuSyncTimer.Start();
            }
            catch (Exception ex) { Log("danmaku init ERR: " + ex); }
        }

        /// <summary>直播栈：2s 健康检查/重连定时器（数据来源是纯 DOM 观察器，不做 HTTP 轮询）。</summary>
        private void InitLiveStack()
        {
            try
            {
                livePollTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                livePollTimer.Tick += async (s, e) => await PollLiveDanmaku();
            }
            catch (Exception ex) { Log("livePoll init ERR: " + ex); }
        }

        /// <summary>三个看门狗：投影显隐兜底(1.5s) / 钩子重装(90s) / UI 卡顿探针(250ms)。</summary>
        private void InitWatchdogs()
        {
            // 悬停隐藏看门狗：若因 toolbar_hover Hide 后未收到 leave 且已超时 1.5s，自动恢复投影（修点设置后无弹幕）
            try
            {
                overlayWatchdogTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                overlayWatchdogTimer.Tick += (s, e) =>
                {
                    try
                    {
                        if (danmakuOverlay == null) return;
                        bool en = _isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
                        if (!en) return;
                        // 非视频/非直播页（搜索页、首页等）本就应隐藏弹幕层，看门狗不要把刚藏掉的层拉回来
                        bool hasMedia = _isLive || !string.IsNullOrEmpty(currentDanmakuKey);
                        if (!hasMedia) return;
                        if (_toolbarHoverHidden && (DateTime.Now - _lastToolbarHoverAt).TotalMilliseconds > 1500)
                        {
                            if (_modalOpen) return;
                            // 仅当鼠标已不在工具栏悬停区域才恢复，避免与正常悬停冲突
                            Log("overlay watchdog: restore after hover timeout");
                            _toolbarHoverHidden = false;
                            try
                            {
                                if (!danmakuOverlay.Visible) danmakuOverlay.ShowNoActivate();
                            } catch {}
                            // 同时兜底：若 C# livePoll 检测到 DOM 丢失，也触发一次 Poll
                            if (_isLive) _ = PollLiveDanmaku();
                        }
                        else if (en && !danmakuOverlay.Visible && !_toolbarHoverHidden && !_modalOpen)
                        {
                            // 非悬停却隐藏（如异常 Hide），2s 后自动恢复（无焦点显示，不抢游戏前台）
                            if ((DateTime.Now - _lastToolbarHoverAt).TotalMilliseconds > 2000)
                            {
                                Log("overlay watchdog: restore visible");
                                try { danmakuOverlay.ShowNoActivate(); } catch {}
                            }
                        }
                    } catch {}
                };
                overlayWatchdogTimer.Start();
            } catch (Exception ex) { Log("watchdog init ERR: " + ex); }
            // FIX-20260915: 钩子看门狗启动(见字段注释)
            try
            {
                hotkeyWatchdogTimer = new System.Windows.Forms.Timer { Interval = 90000 };
                hotkeyWatchdogTimer.Tick += (s, e) => { try { hotkeys?.EnsureHooks(true); } catch (Exception ex) { Log("hotkey watchdog ERR: " + ex.Message); } };
                hotkeyWatchdogTimer.Start();
            } catch (Exception ex) { Log("hotkey watchdog init ERR: " + ex); }
            // PIT-154：主窗置顶兜底（1.5s 一次只读 GetWindowLong，丢了才 SetWindowPos）
            try
            {
                topMostWatchdogTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                topMostWatchdogTimer.Tick += (s, e) => { try { ReassertTopMost(); } catch { } };
                topMostWatchdogTimer.Start();
            } catch (Exception ex) { Log("topmost watchdog init ERR: " + ex); }
            // FIX-20260915b: UI 线程卡顿探针（见字段注释）
            try
            {
                _uiTickAt = System.Environment.TickCount64;
                uiStallTimer = new System.Windows.Forms.Timer { Interval = 250 };
                uiStallTimer.Tick += (s, e) =>
                {
                    try
                    {
                        long now = System.Environment.TickCount64;
                        long dt = now - _uiTickAt;
                        _uiTickAt = now;
                        if (dt > 600)
                        {
                            InitLog.Write("ui stall " + dt + "ms (UI 线程被阻塞)");
                            System.Threading.Interlocked.Increment(ref Metrics.UiStalls);
                            if (dt > Metrics.MaxUiStallMs) Metrics.MaxUiStallMs = dt;
                        }
                        // FIX-20260915c: 投递往返探针。BeginInvoke 走的正是 RunJs 排队那条消息队列，
                        // 这里量到的延迟就是「按键后脚本还没开始执行」的那段积压时间。
                        long posted = System.Environment.TickCount64;
                        try
                        {
                            BeginInvoke((Action)(() =>
                            {
                                try
                                {
                                    long d2 = System.Environment.TickCount64 - posted;
                                    if (d2 > 150) InitLog.Write("post backlog " + d2 + "ms (消息泵积压)");
                                }
                                catch { }
                            }));
                        }
                        catch { }
                    }
                    catch { }
                };
                uiStallTimer.Start();
            } catch (Exception ex) { Log("ui stall watchdog init ERR: " + ex); }
        }

        /// <summary>窗体事件订阅（关闭 / 移动 / 缩放 / 失焦）。</summary>
        private void InitWindowEvents()
        {
            this.FormClosing += MainForm_FormClosing;
            this.Move += (s, e) =>
            {
                SaveGeometry();
                try { projectionManager?.SyncHostScreen(); } catch { }
            };
            this.Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Maximized) maximized = true;
                else if (WindowState == FormWindowState.Normal) maximized = false;
                SaveGeometry();
            };
            // 焦点移出软件（点击其它窗口/桌面）时关闭所有设置弹层；地址栏聚焦后点外部导致 blur 丢失时在此兜底恢复热键
            this.Deactivate += (s, e) => { if (DateTime.Now < _suppressCloseUntil) return; CloseAllPopups(); _modalOpen = false; try { hotkeys?.Resume(); } catch {} };
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_MOVING && config != null && config.snap_to_edge && !immersive && this.WindowState == FormWindowState.Normal)
            {
                try
                {
                    var rc = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.RECT>(m.LParam);
                    var rect = Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
                    var scr = Screen.FromRectangle(rect);
                    var snapped = WindowGeometryHelper.SnapToWorkArea(rect, scr.WorkingArea, WindowGeometryHelper.DefaultSnapThreshold);
                    rc.Left = snapped.Left; rc.Top = snapped.Top; rc.Right = snapped.Right; rc.Bottom = snapped.Bottom;
                    System.Runtime.InteropServices.Marshal.StructureToPtr(rc, m.LParam, true);
                }
                catch { }
            }
            else if (m.Msg == NativeMethods.WM_SIZING && config != null && !immersive && this.WindowState == FormWindowState.Normal)
            {
                bool lockRatio = config.lock_aspect_ratio || (Control.ModifierKeys & Keys.Shift) != 0;
                if (lockRatio)
                {
                    try
                    {
                        var rc = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.RECT>(m.LParam);
                        var rect = Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
                        int ncW = Math.Max(0, this.Width - this.ClientSize.Width);
                        int ncH = Math.Max(0, this.Height - this.ClientSize.Height);
                        var fitted = WindowGeometryHelper.EnforceAspectRatio(rect, (int)m.WParam, ncW, ncH);
                        rc.Left = fitted.Left; rc.Top = fitted.Top; rc.Right = fitted.Right; rc.Bottom = fitted.Bottom;
                        System.Runtime.InteropServices.Marshal.StructureToPtr(rc, m.LParam, true);
                    }
                    catch { }
                }
            }
            base.WndProc(ref m);
        }

        internal void ShowEdgeAnchorIfEnabled()
        {
            if (config == null || !config.edge_anchor_enabled) return;
            try
            {
                if (edgeAnchor == null || edgeAnchor.IsDisposed)
                {
                    edgeAnchor = new EdgeAnchorForm(() =>
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke((Action)(() => RestoreWindow("anchor")));
                    });
                }
                Screen scr = Screen.PrimaryScreen;
                try { if (IsHandleCreated) scr = Screen.FromHandle(this.Handle); } catch { }
                edgeAnchor.ShowAtEdge(scr);
            }
            catch (Exception ex) { Log("edgeAnchor show ERR: " + ex.Message); }
        }

        internal void HideEdgeAnchor()
        {
            try { if (edgeAnchor != null && !edgeAnchor.IsDisposed && edgeAnchor.Visible) edgeAnchor.Hide(); } catch { }
        }

        /// <summary>
        /// 跨多显示器（含混合 DPI）精准定位与缩放窗口：
        /// WinForms 的 this.Bounds 在跨不同 DPI 屏幕移动时会触发 WM_DPICHANGED 自动缩放宽高，
        /// 导致位置/尺寸漂移。这里直接使用物理像素 SetWindowPos 并在跨屏后二次锁定目标矩形。
        /// </summary>
        private void SetWindowBoundsExact(int x, int y, int w, int h)
        {
            if (w < AppConfig.MinWinW) w = AppConfig.MinWinW;
            if (h < AppConfig.MinWinH) h = AppConfig.MinWinH;
            if (IsHandleCreated)
            {
                NativeMethods.SetWindowPos(this.Handle, IntPtr.Zero, x, y, w, h,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                // 若刚才跨越了不同 DPI 显示器，WM_DPICHANGED 可能已改写尺寸，二次校正锁定精确像素
                if (NativeMethods.GetWindowRect(this.Handle, out NativeMethods.RECT cur) &&
                    (cur.Left != x || cur.Top != y || (cur.Right - cur.Left) != w || (cur.Bottom - cur.Top) != h))
                {
                    NativeMethods.SetWindowPos(this.Handle, IntPtr.Zero, x, y, w, h,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                }
            }
            else
            {
                this.Bounds = new Rectangle(x, y, w, h);
            }
        }

        internal void ApplyScenePreset(int index)
        {
            try
            {
                if (config?.presets == null || index < 0 || index >= config.presets.Count) return;
                var p = config.presets[index];
                if (p == null) return;

                // 0) 先关闭设置模态弹窗并恢复全局热键：
                // 否则切到带 immersive=true 的预设时，窗口立刻进入鼠标穿透，设置弹窗仍糊在画面上且热键被挂起，导致完全无法操作。
                _modalOpen = false;
                try { hotkeys?.Resume(); } catch { }
                CloseAllPopups();

                // 1) 若当前在沉浸模式而目标非沉浸，先退出沉浸恢复边框，避免边框切换影响后续几何定位
                if (immersive && !p.immersive)
                {
                    ToggleImmersive();
                }

                // 2) 恢复窗口位置与尺寸（兼容跨屏与混合 DPI），再恢复最大化状态
                if (p.geometry != null && p.geometry.Length == 4)
                {
                    if (this.WindowState != FormWindowState.Normal)
                    {
                        this.WindowState = FormWindowState.Normal;
                        maximized = false;
                    }
                    SetWindowBoundsExact(p.geometry[0], p.geometry[1], p.geometry[2], p.geometry[3]);
                    config.geometry = new int[] { p.geometry[0], p.geometry[1], p.geometry[2], p.geometry[3] };
                }

                if (p.maximized)
                {
                    if (this.WindowState != FormWindowState.Maximized)
                    {
                        this.WindowState = FormWindowState.Maximized;
                    }
                    maximized = true;
                }
                else
                {
                    if (this.WindowState == FormWindowState.Maximized)
                    {
                        this.WindowState = FormWindowState.Normal;
                    }
                    maximized = false;
                }

                // 3) 若目标需要沉浸模式，在窗口定位/最大化完成后再进入沉浸
                if (!immersive && p.immersive)
                {
                    ToggleImmersive();
                }

                // 4) 透明度 & 挖空半径
                config.opacity = AppConfig.ClampOnly(p.opacity, AppConfig.MinOpacity, AppConfig.MaxOpacity);
                ApplyOpacity();
                if (immersive) SetClickThrough(true);
                ImmersiveManager.SyncOpacityUi(this, config.opacity);

                config.mouse_hole_radius = AppConfig.ClampOnly(p.mouse_hole_radius, AppConfig.MinHole, AppConfig.MaxHole);
                if (config.mouse_hole_radius > 0) lastHoleRadius = config.mouse_hole_radius;
                if (immersive)
                {
                    if (config.mouse_hole_radius > 0) StartHoleTimer();
                    else { StopHoleTimer(); ClearHole(); }
                }

                // 5) 弹幕开关（按当前直播/点播模式同步，并同步目标显示器）
                if (_isLive)
                {
                    config.live_danmaku.enabled = p.danmaku_enabled;
                    projectionManager?.SetLiveEnabled(p.danmaku_enabled);
                }
                else
                {
                    config.danmaku.enabled = p.danmaku_enabled;
                    projectionManager?.SetVodEnabled(p.danmaku_enabled);
                }
                try { projectionManager?.SyncHostScreen(); } catch { }

                // 6) 纯净视频模式
                SetVideoOnly(p.video_only, silentToast: true);

                ScheduleConfigSave();
                RunJs("(function(){var hs=document.getElementById('sv_hole_slider');if(hs){hs.value='" + config.mouse_hole_radius + "';if(window.svPaintRange)window.svPaintRange(hs);}var hv=document.getElementById('sv_hole_val');if(hv)hv.textContent='" + config.mouse_hole_radius + "px';var dm=document.getElementById('sv_dm_enabled');if(dm)dm.checked=" + (config.danmaku.enabled ? "true" : "false") + ";var ldm=document.getElementById('sv_live_dm_enabled');if(ldm)ldm.checked=" + (config.live_danmaku.enabled ? "true" : "false") + ";var dms=document.getElementById('sv_dm_menu_state');if(dms)dms.textContent='（" + (config.danmaku.enabled ? "开" : "关") + "）';var ldms=document.getElementById('sv_live_dm_menu_state');if(ldms)ldms.textContent='（" + (config.live_danmaku.enabled ? "开" : "关") + "）';})()");
                ShowToast("已切换预设：" + p.name);
                string gLog = p.geometry != null && p.geometry.Length == 4 ? string.Join(",", p.geometry) : "keep";
                Log("preset apply #" + index + " (" + p.name + ") geo=[" + gLog + "] max=" + p.maximized + " imm=" + p.immersive + " vo=" + p.video_only);
            }
            catch (Exception ex) { Log("ApplyScenePreset ERR: " + ex.Message); }
        }

        internal void SaveCurrentToPreset(int index)
        {
            try
            {
                if (config?.presets == null || index < 0 || index >= config.presets.Count) return;
                var p = config.presets[index];
                if (p == null) return;

                bool isMax = this.WindowState == FormWindowState.Maximized;
                p.maximized = isMax;

                // 无论当前是否沉浸或最大化，都记录真实物理像素坐标，避免切换预设后跳回旧屏幕/旧位置
                if (!isMax && IsHandleCreated && NativeMethods.GetWindowRect(this.Handle, out NativeMethods.RECT rc))
                {
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w >= AppConfig.MinWinW && h >= AppConfig.MinWinH)
                        p.geometry = new int[] { rc.Left, rc.Top, w, h };
                }
                else if (isMax)
                {
                    // 最大化时记录当前所在显示器的基准位置与还原尺寸，确保恢复时先落在正确的显示器再最大化
                    var scr = Screen.FromHandle(this.Handle).WorkingArea;
                    var rb = this.RestoreBounds;
                    int rw = rb.Width >= AppConfig.MinWinW ? rb.Width : AppConfig.DefWinW;
                    int rh = rb.Height >= AppConfig.MinWinH ? rb.Height : AppConfig.DefWinH;
                    // 若 RestoreBounds 已经落在当前屏幕内则沿用；否则放到当前屏幕工作区居中
                    int rx = (rb.Left >= scr.Left - 50 && rb.Left < scr.Right - 50) ? rb.Left : (scr.Left + Math.Max(0, (scr.Width - rw) / 2));
                    int ry = (rb.Top >= scr.Top - 50 && rb.Top < scr.Bottom - 50) ? rb.Top : (scr.Top + Math.Max(0, (scr.Height - rh) / 2));
                    p.geometry = new int[] { rx, ry, rw, rh };
                }
                else
                {
                    p.geometry = new int[] { this.Left, this.Top, this.Width, this.Height };
                }

                p.opacity = config.opacity;
                p.immersive = immersive;
                p.mouse_hole_radius = config.mouse_hole_radius;
                p.danmaku_enabled = _isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
                p.video_only = config.video_only;
                ScheduleConfigSave();
                ShowToast("已保存当前状态到「" + p.name + "」");
                string gLog = p.geometry != null ? string.Join(",", p.geometry) : "null";
                Log("preset save #" + index + " (" + p.name + ") geo=[" + gLog + "] max=" + p.maximized + " imm=" + p.immersive + " vo=" + p.video_only);
            }
            catch (Exception ex) { Log("SaveCurrentToPreset ERR: " + ex.Message); }
        }

        internal void ToggleSnapToEdge()
        {
            config.snap_to_edge = !config.snap_to_edge;
            ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_snap_edge');if(el)el.checked=" + (config.snap_to_edge ? "true" : "false") + ";})()");
            ShowToast("贴边磁吸 " + (config.snap_to_edge ? "已开启" : "已关闭"));
            Log("snap_to_edge -> " + config.snap_to_edge);
        }

        internal void ToggleLockAspectRatio()
        {
            config.lock_aspect_ratio = !config.lock_aspect_ratio;
            ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_lock_ratio');if(el)el.checked=" + (config.lock_aspect_ratio ? "true" : "false") + ";})()");
            ShowToast("锁定 16:9 比例 " + (config.lock_aspect_ratio ? "已开启" : "已关闭"));
            Log("lock_aspect_ratio -> " + config.lock_aspect_ratio);
        }

        internal void ToggleEdgeAnchor()
        {
            config.edge_anchor_enabled = !config.edge_anchor_enabled;
            ScheduleConfigSave();
            if (!config.edge_anchor_enabled) HideEdgeAnchor();
            else if (hidden) ShowEdgeAnchorIfEnabled();
            RunJs("(function(){var el=document.getElementById('sv_edge_anchor');if(el)el.checked=" + (config.edge_anchor_enabled ? "true" : "false") + ";})()");
            ShowToast("边缘隐藏锚点 " + (config.edge_anchor_enabled ? "已开启" : "已关闭"));
            Log("edge_anchor_enabled -> " + config.edge_anchor_enabled);
        }

        internal void ToggleVideoOnly() => SetVideoOnly(!config.video_only, silentToast: false);

        internal void ToggleCpuRenderMode()
        {
            config.cpu_render_mode = !config.cpu_render_mode;
            ScheduleConfigSave();
            try { danmakuOverlay?.SetPreferWarp(config.cpu_render_mode); } catch { }
            RunJs("(function(){var el=document.getElementById('sv_cpu_render');if(el)el.checked=" + (config.cpu_render_mode ? "true" : "false") + ";})()");
            ShowToast("游戏高负载模式 " + (config.cpu_render_mode ? "已开启（弹幕已即时切换，网页重启生效）" : "已关闭（重启生效）"));
            Log("cpu_render_mode -> " + config.cpu_render_mode);
        }

        internal void SetVideoOnly(bool enabled, bool silentToast = false)
        {
            config.video_only = enabled;
            ScheduleConfigSave();
            if (enabled) EnsureVideoOnly("toggle");
            else RemoveVideoOnly();
            RunJs("(function(){var el=document.getElementById('sv_video_only');if(el)el.checked=" + (enabled ? "true" : "false") + ";})()");
            if (!silentToast) ShowToast("纯净视频模式 " + (enabled ? "已开启" : "已关闭"));
            Log("video_only -> " + enabled);
        }

        internal void EnsureVideoOnly(string reason)
        {
            if (config == null || !config.video_only) return;
            string js = @"(function(){try{
  var cssId='sv_video_only_css';
  if(!document.getElementById(cssId)){
    var st=document.createElement('style'); st.id=cssId;
    st.textContent='html,body{scrollbar-width:none!important;-ms-overflow-style:none!important}::-webkit-scrollbar{display:none!important;width:0!important;height:0!important}'
      + '[data-sv-vo-anc=""1""]{transform:none!important;filter:none!important;perspective:none!important;contain:none!important;overflow:visible!important;z-index:auto!important;}'
      + '[data-sv-vo-target=""1""]{position:fixed!important;inset:0!important;left:0!important;top:0!important;right:0!important;bottom:0!important;width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;margin:0!important;padding:0!important;z-index:2147483630!important;background:#000!important;transform:none!important;}'
      + '[data-sv-vo-target=""1""] .bpx-player-primary-area,[data-sv-vo-target=""1""] .bpx-player-video-area,[data-sv-vo-target=""1""] .bpx-player-video-perch,[data-sv-vo-target=""1""] .bpx-player-video-wrap{width:100%!important;height:100%!important;max-width:none!important;max-height:none!important;}'
      + '[data-sv-vo-target=""1""] video{width:100%!important;height:100%!important;max-width:none!important;max-height:none!important;object-fit:contain!important;}';
    document.head.appendChild(st);
  }
  function clearMarks(){
    var els=document.querySelectorAll('[data-sv-vo-target=""1""]');
    for(var i=0;i<els.length;i++) els[i].removeAttribute('data-sv-vo-target');
    var ancs=document.querySelectorAll('[data-sv-vo-anc=""1""]');
    for(var j=0;j<ancs.length;j++) ancs[j].removeAttribute('data-sv-vo-anc');
  }
  function pickTarget(){
    var sels=['.bpx-player-container','#bilibili-player','.live-player-mounter','.html5-video-player'];
    for(var i=0;i<sels.length;i++){ var el=document.querySelector(sels[i]); if(el && el.querySelector('video')) return el; }
    var v=" + VideoPickJs + @";
    if(!v) return null;
    return v;
  }
  function apply(){
    if(!window.__svVideoOnly) return;
    // 原生全屏期间主动让位，不与播放器全屏样式冲突
    if(document.fullscreenElement || document.webkitFullscreenElement){ clearMarks(); return; }
    var t=pickTarget();
    if(!t) return;
    var old=document.querySelector('[data-sv-vo-target=""1""]');
    if(old && old!==t) clearMarks();
    t.setAttribute('data-sv-vo-target','1');
    var p=t.parentElement;
    while(p && p!==document.body && p!==document.documentElement){
      p.setAttribute('data-sv-vo-anc','1');
      p=p.parentElement;
    }
  }
  window.__svVideoOnly=true;
  apply();
  if(!window.__svVoFsBound){
    window.__svVoFsBound=true;
    document.addEventListener('fullscreenchange', function(){ try{ if(window.__svVideoOnly) apply(); }catch(e){} });
    document.addEventListener('webkitfullscreenchange', function(){ try{ if(window.__svVideoOnly) apply(); }catch(e){} });
  }
  if(!window.__svVoTimer){
    window.__svVoTimer=setInterval(function(){ try{ if(window.__svVideoOnly) apply(); }catch(e){} }, 1200);
  }
}catch(e){}})()";
            RunJs(js);
        }

        internal void RemoveVideoOnly()
        {
            string js = @"(function(){try{
  window.__svVideoOnly=false;
  if(window.__svVoTimer){ clearInterval(window.__svVoTimer); window.__svVoTimer=null; }
  var st=document.getElementById('sv_video_only_css'); if(st) st.remove();
  var els=document.querySelectorAll('[data-sv-vo-target=""1""]');
  for(var i=0;i<els.length;i++) els[i].removeAttribute('data-sv-vo-target');
  var ancs=document.querySelectorAll('[data-sv-vo-anc=""1""]');
  for(var j=0;j<ancs.length;j++) ancs[j].removeAttribute('data-sv-vo-anc');
}catch(e){}})()";
            RunJs(js);
        }

        // FIX-20260915n(P1-2): WS_EX_LAYERED 从「靠调用顺序」变成显式不变量。
        //
        // 【PIT-117 血泪】100% 透明度时必须保持「非分层」，只有真正需要 <100% 透明度时才分层：
        // WinForms 在 Opacity==1 且无 TransparencyKey 时会顺手摘掉 WS_EX_LAYERED，看着像 bug
        // （SetLayeredWindowAttributes 随即失效），但它是必需的 —— WebView2 的内容是 DComp/D3D
        // 子表面，父窗口一旦带 WS_EX_LAYERED，子表面无法被正确合成，现象是页面先白
        // （DefaultBackgroundColor）2 秒后变纯黑、鼠标键盘全部点不动（等于页面废掉）。
        //
        // 原来这条不变量只存在于调用顺序里：ImmersiveManager.SetClickThrough 先无条件加 LAYERED，
        // 靠随后 ApplyOpacity 里 `this.Opacity = op` 被 WinForms 反向摘掉才正确。
        // 谁重构掉那一行就会复现 PIT-117。现在收敛成 SyncLayeredState() 单一出口。
        private bool _clickThrough = false;

        internal bool ClickThrough => _clickThrough;

        /// <summary>
        /// 唯一负责维护「本窗口是否应带 WS_EX_LAYERED」的地方。
        /// 规则：只有真正需要半透明（opacity &lt; 100）或鼠标穿透时才分层；100% 且不穿透必须非分层（PIT-117）。
        /// </summary>
        internal void SyncLayeredState()
        {
            if (!this.IsHandleCreated) return;
            double op = Math.Max(0.2, Math.Min(1.0, config.opacity / 100.0));
            if (config.opacity < 20) { config.opacity = 20; op = 0.2; }
            // PIT-154：Form.Opacity 的 setter 会按 CreateParams 重写扩展样式，WS_EX_TOPMOST 会被一起抹掉。
            // 改透明度/穿透之前先把置顶状态同步进 CreateParams，改完再按实际样式补一次。
            if (config.on_top) this.TopMost = true;
            // 先让 WinForms 按 Opacity 自行维护 LAYERED（Opacity==1 时它会摘掉、<1 时加回）
            this.Opacity = op;
            // 再按显式规则校正：该分层而没分层 / 不该分层而分了层
            bool need = config.opacity < 100 || _clickThrough;
            int ex = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
            bool has = (ex & NativeMethods.WS_EX_LAYERED) != 0;
            if (need && !has)
                NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_LAYERED);
            else if (!need && has)
                NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, ex & ~NativeMethods.WS_EX_LAYERED);
            // 上面的 Opacity 赋值可能刚把 TOPMOST 抹掉；这里用 SetWindowPos 补回（不再触发 UpdateStyles，
            // 避免把刚校正好的 LAYERED 又改掉）。
            ReassertTopMost();
        }

        /// <summary>鼠标穿透开关（WS_EX_TRANSPARENT）。穿透必须分层才生效，故一并同步 LAYERED 状态。</summary>
        internal void SetClickThrough(bool on)
        {
            if (!this.IsHandleCreated) return;
            _clickThrough = on;
            int ex = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
            if (on) NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_TRANSPARENT);
            else NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, ex & ~NativeMethods.WS_EX_TRANSPARENT);
            SyncLayeredState();
            if (on) ApplyOpacity();
        }

        /// <summary>兼容保留：真正的规则集中在 SyncLayeredState()，新代码请直接用它。</summary>
        internal void EnsureLayered()
        {
            if (!this.IsHandleCreated) return;
            int ex = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
            if ((ex & NativeMethods.WS_EX_LAYERED) == 0)
                NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_LAYERED);
        }

        internal void ApplyOpacity()
        {
            if (!this.IsHandleCreated) return;
            SyncLayeredState();
            double op = Math.Max(0.2, Math.Min(1.0, config.opacity / 100.0));
            byte alpha = (byte)Math.Round(op * 255);
            try { NativeMethods.SetLayeredWindowAttributes(this.Handle, 0, alpha, NativeMethods.LWA_ALPHA); } catch { }
        }

        private TrayMenuForm trayMenu;
        public void InvokeToggleHide() => ToggleHide();
        public void InvokeToggleImmersive() => ToggleImmersive();
        public void InvokeExit() => this.Close();

        private void InitTrayIcon()
        {
            try
            {
                trayIcon = new NotifyIcon();
                trayIcon.Icon = SystemIcons.Application;
                try { trayIcon.Icon = this.Icon ?? SystemIcons.Application; } catch { }
                trayIcon.Text = "SinPlayer  v" + AppVersion.Number;
                trayIcon.Visible = true;
                trayMenu = new TrayMenuForm(this);
                trayIcon.MouseClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Right || e.Button == MouseButtons.Left)
                    {
                        try { trayMenu.ShowAtCursor(); } catch {}
                    }
                };
                trayIcon.DoubleClick += (s, e) => RestoreWindow();
            }
            catch (Exception ex) { Log("tray init ERR: " + ex); }
        }

        internal static void Log(string msg)
        {
            // P2-16: 统一走带锁 InitLog，防多线程并发写交错
            InitLog.Write(msg);
        }

        internal void ScheduleConfigSave()
        {
            if (configSaveTimer == null) return;
            configSaveTimer.Stop();
            configSaveTimer.Start();
        }

        private void FlushConfig()
        {
            if (configSaveTimer != null) configSaveTimer.Stop();
            // 退出路径必须同步落盘（Save() 已改为后台写，异步可能来不及）
            config.SaveSync();
        }

        internal void ShowToast(string msg, string icon = null, string iconBg = null)
        {
            try
            {
                int dur = config.toast_duration;
                if (dur <= 0) return;
                if (dur < 100) dur = 100;
                if (dur > 5000) dur = 5000;
                string iconJs = icon != null ? "," + JsonSerializer.Serialize(icon) : "";
                string bgJs = iconBg != null ? "," + JsonSerializer.Serialize(iconBg) : (icon != null ? ",null" : "");
                string js = "window.svToast&&window.svToast(" + JsonSerializer.Serialize(msg) + "," + dur + iconJs + bgJs + ")";
                RunJs(js);
            }
            catch { }
        }

        private int GetToastDur() { int d = config.toast_duration; if (d <= 0) return 500; if (d < 100) return 100; if (d > 3000) return 3000; return d; }

        private void OnConfigFileChanged(object sender, FileSystemEventArgs e)
        {
            try
            {
                // 自写抑制 1000ms，避免与原子写入的 tmp→Move 竞态（此前 500ms 偏短易误触）
                if ((DateTime.Now - config.LastSelfSaveAt).TotalMilliseconds < 1000) return;
                if (!this.IsHandleCreated || this.IsDisposed) return;
                this.BeginInvoke((Action)(() =>
                {
                    configReloadTimer.Stop();
                    configReloadTimer.Start();
                }));
            }
            catch { }
        }

        private void ReloadExternalConfig()
        {
            // P2-14: 读文件（含重试 Sleep）放后台线程，避免热重载时 UI 线程阻塞最多 300ms+；应用结果回 UI 线程
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(AppConfig.ConfigPath)) return;
                    AppConfig disk = null;
                    // 重试 3 次，规避原子写入过程中文件被短暂占用或读到空
                    for (int retry = 0; retry < 3; retry++)
                    {
                        try
                        {
                            string txt;
                            // FileShare.Read 允许与 Save 的写并发，配合 .tmp 原子 Move 已基本无半截文件
                            using (var fs = new FileStream(AppConfig.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var sr = new StreamReader(fs)) txt = sr.ReadToEnd();
                            if (string.IsNullOrWhiteSpace(txt)) { System.Threading.Thread.Sleep(80); continue; }
                            disk = JsonSerializer.Deserialize<AppConfig>(txt);
                            break;
                        }
                        catch (IOException) { System.Threading.Thread.Sleep(120); continue; }
                        catch (Exception ex) { Log("ReloadExternalConfig read ERR retry " + retry + ": " + ex.Message); System.Threading.Thread.Sleep(80); continue; }
                    }
                    if (disk == null) return;
                    AppConfig.Normalize(disk);   // 手改的 config 也要过一遍钳制，否则热重载会绕过校验（如 radius=99999）
                    try { this.BeginInvoke((Action)(() => ApplyReloadedConfig(disk))); } catch { }
                }
                catch (Exception ex) { Log("ReloadExternalConfig ERR: " + ex.Message); }
            });
        }

        private void ApplyReloadedConfig(AppConfig disk)
        {
            try
            {
                int old = config.mouse_hole_radius;
                config.mouse_hole_radius = disk.mouse_hole_radius;
                if (config.mouse_hole_radius > 0) lastHoleRadius = config.mouse_hole_radius;
                Log("config hot-reload: mouse_hole_radius " + old + " -> " + config.mouse_hole_radius);
                if (immersive)
                {
                    if (config.mouse_hole_radius > 0) StartHoleTimer();
                    else { StopHoleTimer(); ClearHole(); }
                }
                string hs = config.mouse_hole_radius > 0 ? "开" : "关";
                RunJs("(function(){var el=document.getElementById('sv_hole_switch');if(el)el.textContent='鼠标挖空（" + hs + "）';})()");

                // 调试三项也热生效：排查「慢/卡」时最怕重启把现象洗掉（手册第 3.1 节承诺的就是这个）。
                // 诊断面板已按用户要求移除，调试信息统一落 init.log，供 AI/人工直接分析。
                string dbg = "";
                if (config.debug_level != disk.debug_level || config.debug_cats != disk.debug_cats || config.debug_to_file != disk.debug_to_file)
                {
                    config.debug_level = disk.debug_level;
                    config.debug_cats = disk.debug_cats;
                    config.debug_to_file = disk.debug_to_file;
                    Dbg.Configure(config.debug_level, config.debug_cats);
                    Dbg.SetToFile(config.debug_to_file);
                    dbg = " 调试开关 level=" + config.debug_level + " cats=" + config.debug_cats + " to_file=" + config.debug_to_file;
                }
                if (dbg.Length > 0) Dbg.Info(DbgCat.Config, "config hot-reload" + dbg);
            }
            catch (Exception ex) { Log("ApplyReloadedConfig ERR: " + ex.Message); }
        }

        private void ClearLiveLogs()
        {
            try
            {
                string dir = AppConfig.AppDir;
                string[] files = new string[] { "live_chat.log", "live_chat.log.1", "live_gift.log", "live_gift.log.1", "live_sys.log", "live_sys.log.1", "live_comment.log", "live_comment.log.1" };
                foreach (var f in files)
                {
                    try { string p = Path.Combine(dir, f); if (File.Exists(p)) File.Delete(p); } catch {}
                }
                Log("live logs cleared on startup");
            } catch {}
        }

        /// <summary>P1-9: 直播投屏去重。已见过返回 true（本次不投）；超过上限按插入顺序淘汰最旧的。</summary>
        internal bool TryMarkLiveSeen(string display)
        {
            if (_liveSeen.Contains(display)) return true;
            _liveSeen.Add(display);
            _liveSeenQueue.Enqueue(display);
            while (_liveSeenQueue.Count > LiveSeenCap)
            {
                string old = _liveSeenQueue.Dequeue();
                _liveSeen.Remove(old);
            }
            return false;
        }

        /// <summary>P1-9: 清空直播去重窗口（进入 / 切换 / 退出直播间时调用）。</summary>
        internal void ResetLiveSeen()
        {
            _liveSeen.Clear();
            _liveSeenQueue.Clear();
        }

        internal void EnsureTopMost()
        {
            if (!IsHandleCreated) return;
            this.TopMost = config.on_top; // 同步内部状态，供后续 CreateParams 使用
            ReassertTopMost();
            try
            {
                bool dmEn = _isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
                if (dmEn && danmakuOverlay != null && danmakuOverlay.Visible && danmakuOverlay.IsHandleCreated)
                    NativeMethods.SetWindowPos(danmakuOverlay.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
            catch { }
        }

        /// <summary>按 config.on_top 校正实际置顶位；只看 ExStyle，不依赖 TopMost 属性（PIT-154）。</summary>
        internal void ReassertTopMost()
        {
            if (!IsHandleCreated) return;
            int ex = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
            bool has = (ex & NativeMethods.WS_EX_TOPMOST) != 0;
            if (has == config.on_top) return;
            NativeMethods.SetWindowPos(this.Handle,
                config.on_top ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            EnsureTopMost();
            StartWebViewInit();
            try
            {
                if (danmakuOverlay != null)
                {
                    bool shouldShow = false;
                    // Startup is VOD mode (_isLive false), so check VOD flag; live will be handled by RefreshDanmaku->SetLiveMode
                    if (config.danmaku.enabled) shouldShow = true;
                    if (shouldShow && !danmakuOverlay.Visible)
                    {
                        // Use SetEnabled path to ensure _tickTimer is started (ShowWindow alone does not trigger OnShown timer start)
                        try { danmakuOverlay.SetEnabled(true); } catch { try { NativeMethods.ShowWindow(danmakuOverlay.Handle, NativeMethods.SW_SHOWNOACTIVATE); } catch { try { danmakuOverlay.Show(this); } catch { try { danmakuOverlay.Show(); } catch {} } } }
                    }
                    else if (shouldShow && danmakuOverlay.Visible)
                    {
                        // Visible but timer may not have started if shown via native ShowWindow previously; ensure running
                        try { danmakuOverlay.SetEnabled(true); } catch {}
                    }
                }
            }
            catch (Exception ex) { Log("danmaku OnShown ERR: " + ex); }
        }

        internal void RestoreWindow(string reason = "tray")
        {
            // 最小化时 WS_VISIBLE 依旧是 true，原来那句 if(!Visible) 根本不会执行 ——
            // 于是 hidden 标记与 WindowState 都不复位，表现成「按 9 唤不回、置顶像失效」
            //（窗口其实被 Show 出来了，但还是最小化状态，看不见也没法压在别人上面）。
            // 这里改成无条件复位三件事：可见、hidden 标记、最小化态。
            HideEdgeAnchor();
            if (webView != null && !webView.Visible) webView.Visible = true;
            this.Show();
            hidden = false;
            if (this.WindowState == FormWindowState.Minimized) this.WindowState = FormWindowState.Normal;
            // 统一同步沉浸/边框/鼠标穿透与页内样式（按 9、托盘双击、二次启动三条唤回路径保持一致）
            try
            {
                this.FormBorderStyle = immersive ? FormBorderStyle.None : FormBorderStyle.Sizable;
                SetClickThrough(immersive);
                if (immersive && config.mouse_hole_radius > 0) StartHoleTimer();
                else { StopHoleTimer(); ClearHole(); }
                if (immersive) ImmersiveManager.EnsureImmersive(this, "restore:" + reason);
                else ImmersiveManager.RemoveImmersive(this, "restore:" + reason);
            }
            catch { }
            Log("restore(" + reason + ") state=" + this.WindowState + " visible=" + this.Visible + " topmost=" + config.on_top + " imm=" + immersive);
            EnsureTopMost();
            this.Activate();
            try
            {
                NativeMethods.SetForegroundWindow(this.Handle);
                NativeMethods.SetWindowPos(this.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
                if (!this.TopMost) NativeMethods.SetWindowPos(this.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            }
            catch { }
        }

        // v2026.9.20.2: 删除 GrabMouseBack()（「接管鼠标」release_mouse 热键整体下线）。
        // 原用途：全屏游戏用 ClipCursor + ShowCursor(FALSE) 锁住光标时，把光标抢回播播熊窗口。
        // 现在这条自救路径不再存在；诊断面板已按用户要求移除，不再读取/显示裁剪矩形。

        // FIX-20260915e: JS 执行闸门（本版最关键的一处修复）。
        //
        // 背景（真机日志实证）：渲染进程往返实测可达 1~10 秒，而 danmakuSyncTimer 每 500ms
        // 无条件再发一次 ExecuteScriptAsync，RunJs 又是 async void（无法等待、无并发上限）。
        // 于是请求无限堆积成雪崩 —— 后发的按键脚本排在上百个轮询后面，
        // 表现就是"按了很久才生效 / 页面点不动"。日志里 sync poll js 10250ms→7234→3734→718ms
        // 的递减序列正是队列被逐个排空的特征。
        //
        // 规则：
        //  1) 同时在飞的 ExecuteScriptAsync 不超过 JsMaxInFlight；
        //  2) droppable=true 的脚本（UI 同步/回写/提示类，丢了不影响功能）在闸门忙时直接丢弃；
        //  3) 关键脚本（按键动作）排队，但队列满即拒绝 —— 宁可丢一次，也不能让队列无限增长；
        //  4) 单个执行超过 JsExecTimeoutMs 视为渲染进程卡死，强制释放闸门（宁可泄漏一个槽位，
        //     也不能让闸门被永久占死导致所有脚本再也发不出去）。
        // FIX-20260915f: 上限 2 -> 3。快速连按播放/暂停时，2 个槽位会被前两次占满，
        // 第 3 次直接被拒绝（用户感觉"按了没反应"）。3 个足够覆盖正常连按，
        // 又不至于放开到会重新堆积。
        private const int JsMaxInFlight = 3;
        private const int JsExecTimeoutMs = 5000;
        // FIX-20260915o: 把上面第 3 条「关键脚本排队」真正落地 —— 原实现只有「满即拒绝」、没有队列，
        // 于是只要渲染进程同时占满 3 个槽位，关键注入就被**静默丢弃**。现场证据：日志里
        // `hotkey action toggle_immersive` 紧跟 `diag [WARN] gate full inflight=3 rejected`，
        // 而进入沉浸态要连发 5 条脚本，后 2 条（隐藏滚动条 sv_noscroll、隐藏 B 站原生 sv_hidebili）
        // 被丢 → 用户看到的正是「沉浸模式下滚动条与 B 站导航栏都还在」。
        // 现在：非可丢弃脚本在有界 FIFO（上限 JsQueueCap）里排队，槽位一释放就按序补发；
        // 队列满才真丢弃并计数，保证不会回到「请求无限堆积」的老问题。
        private const int JsQueueCap = 32;
        private static readonly System.Collections.Generic.Queue<string> _jsPending = new System.Collections.Generic.Queue<string>();
        private static readonly object _jsGateLock = new object();
        private static int _jsInFlight = 0;
        private static long _lastDropLogAt = 0;

        /// <summary>原子占位：读计数与自增必须在同一把锁里，否则多个等待者会同时越过上限。</summary>
        private static bool TryAcquireJsSlot()
        {
            lock (_jsGateLock)
            {
                if (_jsInFlight >= JsMaxInFlight) return false;
                _jsInFlight++;
                if (_jsInFlight > Metrics.JsPeakInFlight) Metrics.JsPeakInFlight = _jsInFlight;
                Metrics.JsInFlight = _jsInFlight;
                return true;
            }
        }

        private static int JsInFlightCount()
        {
            lock (_jsGateLock) return _jsInFlight;
        }

        private static void ReleaseJsSlot()
        {
            lock (_jsGateLock)
            {
                if (_jsInFlight > 0) _jsInFlight--;
                Metrics.JsInFlight = _jsInFlight;
            }
        }

        internal async void RunJs(string script, long t0 = 0, bool droppable = false)
        {
            if (t0 == 0) t0 = System.Environment.TickCount64;
            long tDispatch = 0, tDone = 0;
            bool gotSlot = false;
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                if (InvokeRequired)
                {
                    try { BeginInvoke((Action)(() => RunJs(script, t0, droppable))); } catch { }
                    return;
                }
                tDispatch = System.Environment.TickCount64;

                // 闸门判定（必须在真正发起调用之前，否则请求会堆在 UI 消息队列里）
                int cur = JsInFlightCount();
                if (droppable && cur > 0)
                {
                    System.Threading.Interlocked.Increment(ref Metrics.JsDropped);
                    if (Dbg.On(DbgLevel.Trace, DbgCat.Js)) Dbg.Trace(DbgCat.Js, "drop droppable (inflight=" + cur + ")");
                    return;
                }
                if (!TryAcquireJsSlot())
                {
                    if (droppable)
                    {
                        System.Threading.Interlocked.Increment(ref Metrics.JsDropped);
                        return;
                    }
                    // FIX-20260915o: 原来这里直接 return（静默丢弃关键脚本）。改为有界排队，槽位释放后补发。
                    if (_jsPending.Count >= JsQueueCap)
                    {
                        System.Threading.Interlocked.Increment(ref Metrics.JsRejected);
                        long nowL = System.Environment.TickCount64;
                        if (nowL - _lastDropLogAt > 2000)
                        {
                            _lastDropLogAt = nowL;
                            Dbg.Warn(DbgCat.Js, "js queue full inflight=" + cur + " rejected(累计" + Metrics.JsRejected + ")");
                        }
                        return;
                    }
                    _jsPending.Enqueue(script);
                    Metrics.JsQueued++;
                    Metrics.JsQueueLen = _jsPending.Count;
                    if (_jsPending.Count > Metrics.JsQueuePeak) Metrics.JsQueuePeak = _jsPending.Count;
                    if (Dbg.On(DbgLevel.Trace, DbgCat.Js))
                        Dbg.Trace(DbgCat.Js, "js queued inflight=" + cur + " len=" + _jsPending.Count);
                    return;
                }
                gotSlot = true;
                System.Threading.Interlocked.Increment(ref Metrics.JsEnqueued);

                if (webView?.CoreWebView2 != null)
                {
                    var task = webView.CoreWebView2.ExecuteScriptAsync(script);
                    try
                    {
                        await task.WaitAsync(TimeSpan.FromMilliseconds(JsExecTimeoutMs));
                        System.Threading.Interlocked.Increment(ref Metrics.JsExecuted);
                    }
                    catch (TimeoutException)
                    {
                        _ = task.ContinueWith(t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                        System.Threading.Interlocked.Increment(ref Metrics.JsTimeout);
                        Dbg.Error(DbgCat.Perf, "ExecuteScriptAsync 超时 " + JsExecTimeoutMs + "ms，强制释放闸门");
                    }
                }
                tDone = System.Environment.TickCount64;
            }
            catch (Exception ex) { Log("RunJs ERR: " + ex); }
            finally
            {
                if (gotSlot)
                {
                    ReleaseJsSlot();
                    DrainJsQueue();   // FIX-20260915o：槽位一释放就补发排队中的关键脚本
                }
            }
            if (tDone == 0) tDone = System.Environment.TickCount64;
            long dt = tDone - t0;
            Metrics.AddLatency(dt);
            if (dt > 300)
            {
                long q = tDispatch > 0 ? tDispatch - t0 : -1;
                long ex2 = tDispatch > 0 ? tDone - tDispatch : -1;
                string head = script.Length > 50 ? script.Substring(0, 50) : script;
                head = head.Replace("\r", " ").Replace("\n", " ");
                try { InitLog.Write("js latency total=" + dt + "ms queue=" + q + "ms exec=" + ex2 + "ms: " + head); } catch { }
            }
        }

        /// <summary>
        /// FIX-20260915o: 把排队中的关键脚本在槽位释放后按 FIFO 补发。
        /// 只在 UI 线程操作 _jsPending；RunJs 会同步占位（进入即 Increment），所以这里的
        /// while 条件天然收敛，不会一次性把队列全推出去。
        /// </summary>
        private void DrainJsQueue()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (InvokeRequired) { try { BeginInvoke((Action)DrainJsQueue); } catch { } return; }
                while (_jsPending.Count > 0 && Volatile.Read(ref _jsInFlight) < JsMaxInFlight)
                {
                    string next = _jsPending.Dequeue();
                    Metrics.JsDequeued++;
                    Metrics.JsQueueLen = _jsPending.Count;
                    RunJs(next);
                }
            }
            catch (Exception ex) { Log("DrainJsQueue ERR: " + ex.Message); }
        }

        /// <summary>
        /// FIX-20260915n(P1-1): 需要返回值的脚本执行，但仍然走同一道闸门（计数 / 上限 / 超时）。
        /// 原来有三处直连 webView.CoreWebView2.ExecuteScriptAsync，完全绕过闸门、不计数、无超时：
        ///   ImmersiveManager.InjectProgress（注入进度条）
        ///   MainForm.Danmaku.RestorePlaybackPosition（最多 16 次 × 500ms 轮询）
        ///   DanmakuService.FetchDanmakuViaJsCoreAsync（最多 150 次 × 200ms 轮询）
        /// 后两处正是当初雪崩的形态 —— 切视频时新旧拉取并存会立刻重新堆积。
        /// </summary>
        internal async System.Threading.Tasks.Task<string> RunJsWithResultAsync(string script, bool droppable = false)
        {
            if (!IsHandleCreated || IsDisposed) return null;
            // 非 UI 线程：派发到 UI 线程执行并等回结果（WebView2 只允许 UI 线程访问，PIT-104）
            if (InvokeRequired)
            {
                try
                {
                    var ar = BeginInvoke((Func<System.Threading.Tasks.Task<string>>)(() => RunJsWithResultAsync(script, droppable)));
                    return await (System.Threading.Tasks.Task<string>)EndInvoke(ar);
                }
                catch { return null; }
            }

            int cur = JsInFlightCount();
            if (droppable && cur > 0)
            {
                System.Threading.Interlocked.Increment(ref Metrics.JsDropped);
                return null;
            }
            bool gotSlot = TryAcquireJsSlot();
            if (!gotSlot)
            {
                // PIT-155：启动/切换瞬间的并发峰值不应该直接丢掉带返回值的注入（日志里固定一条
                // gate full(return-path) 就是它）。最多等 2 秒让在飞脚本释放槽位；仍满才按原逻辑拒绝。
                for (int waited = 0; waited < 2000 && !gotSlot; waited += 25)
                {
                    await System.Threading.Tasks.Task.Delay(25);
                    if (!IsHandleCreated || IsDisposed) return null;
                    gotSlot = TryAcquireJsSlot();
                }
            }
            if (!gotSlot)
            {
                System.Threading.Interlocked.Increment(ref Metrics.JsRejected);
                long nowL = System.Environment.TickCount64;
                if (nowL - _lastDropLogAt > 2000)
                {
                    _lastDropLogAt = nowL;
                    Dbg.Warn(DbgCat.Js, "gate full(return-path) inflight=" + JsInFlightCount() + " rejected(累计" + Metrics.JsRejected + ")");
                }
                return null;
            }
            try
            {
                if (webView?.CoreWebView2 == null) return null;
                System.Threading.Interlocked.Increment(ref Metrics.JsEnqueued);
                var task = webView.CoreWebView2.ExecuteScriptAsync(script);
                try
                {
                    string res = await task.WaitAsync(TimeSpan.FromMilliseconds(JsExecTimeoutMs));
                    System.Threading.Interlocked.Increment(ref Metrics.JsExecuted);
                    return res;
                }
                catch (TimeoutException)
                {
                    _ = task.ContinueWith(t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                    System.Threading.Interlocked.Increment(ref Metrics.JsTimeout);
                    Dbg.Error(DbgCat.Perf, "ExecuteScriptAsync 超时 " + JsExecTimeoutMs + "ms（取返回值路径），强制释放闸门");
                    return null;
                }
            }
            catch (Exception ex) { Log("RunJsWithResult ERR: " + ex); return null; }
            finally
            {
                ReleaseJsSlot();
                DrainJsQueue();
            }
        }

        private void SaveGeometry()
        {
            if (this.WindowState != FormWindowState.Normal) return;
            if (immersive) return; // 沉浸模式无边框，坐标会漂移，不保存
            if ((DateTime.Now - lastImmersiveToggle).TotalMilliseconds < 800) return;
            try
            {
                if (NativeMethods.GetWindowRect(this.Handle, out NativeMethods.RECT rc))
                {
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w > 100 && h > 100)
                    {
                        config.geometry = new int[] { rc.Left, rc.Top, w, h };
                        ScheduleConfigSave();
                    }
                }
                else
                {
                    config.geometry = new int[] { this.Location.X, this.Location.Y, this.Width, this.Height };
                    ScheduleConfigSave();
                }
            }
            catch { }
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            try { ImmersiveManager.ClearProgress(this); } catch {}
            holeTimer?.Stop();
            holeTimer?.Dispose();
            showEventTimer?.Stop();
            showEventTimer?.Dispose();
            danmakuSyncTimer?.Stop();
            danmakuSyncTimer?.Dispose();
            livePollTimer?.Stop();
            livePollTimer?.Dispose();
            overlayWatchdogTimer?.Stop();
            overlayWatchdogTimer?.Dispose();
            uiStallTimer?.Stop();
            uiStallTimer?.Dispose();
            hotkeyWatchdogTimer?.Stop();
            hotkeyWatchdogTimer?.Dispose();
            topMostWatchdogTimer?.Stop();
            topMostWatchdogTimer?.Dispose();
            configSaveTimer?.Stop();
            configSaveTimer?.Dispose();
            configReloadTimer?.Stop();
            configReloadTimer?.Dispose();
            try { configWatcher?.Dispose(); } catch { }
            try { edgeAnchor?.Close(); edgeAnchor?.Dispose(); } catch { }
            try { trayMenu?.Close(); trayMenu?.Dispose(); } catch { }
            try { if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); } } catch { }
            ClearHole();
            SaveGeometry();
            try { FlushLiveLogs(); } catch { }
            ResumeStore.FlushIfDue(true);
            FlushConfig();
            hotkeys?.Dispose();
            // FIX-20260915n(P1-10): 取消仍在飞的弹幕拉取，避免退出时还挂着 seg.so 轮询
            try { _dmFetchCts?.Cancel(); } catch { }
            try { _dmFetchCts?.Dispose(); } catch { }
            _dmFetchCts = null;
            try { projectionManager?.Dispose(); } catch { }
            try { danmakuOverlay?.Close(); danmakuOverlay?.Dispose(); } catch { }
            // FIX-20260915b: 日志改为后台线程写，退出前尽量落盘（最多等 800ms）
            try { InitLog.Flush(800); } catch { }
        }
    }
}
