using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SimpleVideo
{
    public class LabelItem
    {
        public string title { get; set; } = "";
        public string url { get; set; } = "";
    }

    public class AppConfig
    {
        // ---- 取值范围的唯一定义 ----
        // 这些数原来在「属性默认值」「Normalize 的 <=0 兜底」「Normalize 的上下限」「ToolbarRenderer 的弹窗钳制」
        // 里各写一遍（toast 三次、duration/max_count 各四次），改一处必然漏别处。
        public const int MinOpacity = 20, MaxOpacity = 100;
        public const int MinHole = 0, MaxHole = 500, DefHole = 100;
        public const int DefToast = 500, MinToast = 100, MaxToast = 3000;
        public const int MinTbHide = 0, MaxTbHide = 600000;
        public const int MinDebugLevel = 0, MaxDebugLevel = 4;
        public const int DefDur = 8, MinDur = 5, MaxDur = 15;
        public const int DefMaxCount = 30, MinMaxCount = 20, MaxMaxCount = 100;
        public const int DefDmOpacity = 100, MinDmOpacity = 30, MaxDmOpacity = 100;
        public const int DefDmFontScale = 100, MinDmFontScale = 60, MaxDmFontScale = 150;
        public const int DefDmLanes = 4, MinDmLanes = 2, MaxDmLanes = 8;
        public const int DefDmScreen = -1; // -1 = 跟随主窗口所在显示器；>=0 指定 Screen.AllScreens 索引
        public const int MinWinW = 300, MinWinH = 200, DefWinW = 1280, DefWinH = 720;

        /// <summary>当前配置结构版本。老配置读进来是 0；将来加字段/改语义时按版本逐级升级。</summary>
        public const int CurrentConfigVersion = 1;

        /// <summary>配置结构版本，会写进 config.json；老文件没有这一项时读到的是 0。</summary>
        public int config_version { get; set; } = 0;

        /// <summary>0/负数一律当「未设置」处理（用 dflt），其余夹进 [lo,hi]。只用于「0 不是合法值」的字段。</summary>
        internal static int Clamp(int v, int lo, int hi, int dflt)
        {
            if (v <= 0) return dflt;
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        /// <summary>纯区间钳制，不加「0 视为未设置」的语义。用于 0 本身就是合法值的字段：
        /// mouse_hole_radius（0=关闭挖空）、toolbar_hide_ms（0=不自动隐藏）、debug_level（0=只留 Error）。</summary>
        internal static int ClampOnly(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        public int[] geometry { get; set; } = { 40, 40, DefWinW, DefWinH };
        public int opacity { get; set; } = 100;
        public bool on_top { get; set; } = true;
        public string url { get; set; } = "https://www.bilibili.com/";
        public Dictionary<string, string> hotkeys { get; set; } = new Dictionary<string, string>
        {
            ["toggle_play"] = "`",
            ["seek_back"] = "5",
            ["seek_forward"] = "6",
            ["opacity_down"] = "7",
            ["opacity_up"] = "8",
            ["toggle_hide"] = "9",
            ["toggle_immersive"] = "0",
            ["toggle_maximize"] = "-",
            ["volume_up"] = "up",
            ["volume_down"] = "down",
            ["prev_episode"] = "[",
            ["next_episode"] = "]",
            ["speed_down"] = "",
            ["speed_up"] = "",
            ["toggle_video_only"] = "",
            ["preset_1"] = "",
            ["preset_2"] = "",
            ["preset_3"] = "",
        };
        public bool auto_clear_cache { get; set; } = true;
        // 沉浸模式鼠标挖空半径（像素），<=0 关闭该效果
        public int mouse_hole_radius { get; set; } = DefHole;
        // 窗口交互增强：拖动贴边磁吸 / 缩放锁定 16:9 比例 / 隐藏时显示屏幕边缘小锚点 / 小窗纯净视频模式
        public bool snap_to_edge { get; set; } = true;
        public bool lock_aspect_ratio { get; set; } = false;
        public bool edge_anchor_enabled { get; set; } = true;
        public bool video_only { get; set; } = false;
        // 游戏高负载模式：启用 WebView2 CPU 软渲染（--disable-gpu --disable-gpu-compositing），避开被 3D 游戏占满的 GPU 3D 队列（重启生效）
        public bool cpu_render_mode { get; set; } = false;
        // 场景预设（默认 3 套：游戏攻略 / 写码小窗 / 默认全显），可一键切换并覆写保存当前状态
        public List<ScenePreset> presets { get; set; } = CreateDefaultPresets();
        // 弹幕投影配置（点播）
        public DanmakuConfig danmaku { get; set; } = new DanmakuConfig();
        // 直播弹幕投影配置（独立开关/位置/持续/屏蔽词）
        public DanmakuConfig live_danmaku { get; set; } = new DanmakuConfig();
        // 快捷键触发后的居中提示持续时间（毫秒），范围 100-3000
        public int toast_duration { get; set; } = DefToast;
        // 工具栏自动隐藏延时（毫秒），0=不自动隐藏
        public int toolbar_hide_ms { get; set; } = 0;

        // ---- 调试开关（改 config.json 保存即热生效，无需重启）----
        // 日志级别：0=Error 1=Warn 2=Info 3=Debug 4=Trace。级别越高越啰嗦。
        public int debug_level { get; set; } = 2;
        // 日志分类位掩码，见 DbgCat：1系统 2快捷键 4脚本 8性能 16窗口 32弹幕 64网页 128配置 256鼠标
        // 例：全开填 511；只看性能+脚本填 12；全部关闭填 0。
        public int debug_cats { get; set; } = 495;
        // 是否把 diag 日志也写到 init.log（诊断面板已移除；关掉后只保留内存指标）
        public bool debug_to_file { get; set; } = true;
        // ---- 音频输出设备 ----
        // Windows 的「应用音量与设备偏好」按进程绑定，而本软件的声音是 Chromium 音频服务进程
        // msedgewebview2.exe 发出的，所以在系统里给播播熊指定设备必然落空（见 MainForm.Audio.cs）。
        // 这里存的是页内 enumerateDevices 给出的 deviceId，由 setSinkId 逐媒体元素改道。
        // deviceId 与本 profile（data\）绑定，空 = 跟随系统默认设备。
        public string audio_sink_id { get; set; } = "";
        // 按 origin（如 https://www.bilibili.com / https://live.bilibili.com）分别记住加盐后的 deviceId，
        // 避免在主站/搜索/直播子域之间跳转时互相覆盖导致开播前 3 秒报 NotFoundError
        public Dictionary<string, string> audio_sink_ids { get; set; } = new Dictionary<string, string>();
        // 只用于显示（菜单里那行字），设备被拔掉或 profile 重建时按名字在当前 origin 自愈
        public string audio_sink_name { get; set; } = "";

        // 最近一次程序自己写盘的时间，用于忽略自己触发的 config.json 变化事件
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime LastSelfSaveAt { get; private set; } = DateTime.MinValue;

        public static string AppDir
        {
            get
            {
                try
                {
                    string p = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(p)) { var d = Path.GetDirectoryName(p); if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d; }
                } catch { }
                try
                {
                    string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                    var d2 = Path.GetDirectoryName(exe);
                    if (!string.IsNullOrEmpty(d2)) return d2;
                } catch { }
                return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private static string _resolvedDataDir;

        /// <summary>
        /// 统一数据目录：优先程序同级 Data\（绿色便携）；目录不可写时回退至 %APPDATA%\SinPlayer\。
        /// 首次迁移时自动将根目录旧的 config.json / labels.json / resume.json 搬入 Data\。
        /// </summary>
        public static string DataDir => _resolvedDataDir ??= ResolveDataDir();

        private static string ResolveDataDir()
        {
            string portableDir = Path.Combine(AppDir, "Data");
            try
            {
                Directory.CreateDirectory(portableDir);
                string probe = Path.Combine(portableDir, ".write-probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                MigrateLegacyRootFiles(AppDir, portableDir);
                return portableDir;
            }
            catch
            {
                string roamingDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SinPlayer");
                try { Directory.CreateDirectory(roamingDir); } catch { }
                return roamingDir;
            }
        }

        private static void MigrateLegacyRootFiles(string rootDir, string dataDir)
        {
            string[] names = { "config.json", "config.json.bak", "labels.json", "labels.json.bak", "resume.json" };
            foreach (string name in names)
            {
                try
                {
                    string dst = Path.Combine(dataDir, name);
                    if (File.Exists(dst)) continue;
                    string src = Path.Combine(rootDir, name);
                    if (File.Exists(src))
                    {
                        File.Copy(src, dst, overwrite: false);
                        continue;
                    }
                    string mainSrc = Path.Combine(rootDir, "main", name);
                    if (File.Exists(mainSrc))
                    {
                        File.Copy(mainSrc, dst, overwrite: false);
                    }
                }
                catch { }
            }
        }

        public static string ConfigPath => Path.Combine(DataDir, "config.json");
        public static string LabelsPath => Path.Combine(DataDir, "labels.json");
        public static string ConfigBakPath => Path.Combine(DataDir, "config.json.bak");
        public static string LabelsBakPath => Path.Combine(DataDir, "labels.json.bak");

        private static void Log(string msg)
        {
            // P2-16: 统一走带锁 InitLog
            InitLog.Write(msg);
        }

        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath));
                    if (cfg != null) { Normalize(cfg); return cfg; }
                }
            }
            catch (Exception ex)
            {
                Log("AppConfig.Load ERR: " + ex);
                // 主配置损坏：尝试从备份恢复
                try
                {
                    if (File.Exists(ConfigBakPath))
                    {
                        var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigBakPath));
                        if (cfg != null)
                        {
                            Log("AppConfig.Load: restored from config.json.bak");
                            Normalize(cfg);
                            return cfg;
                        }
                    }
                }
                catch (Exception ex2) { Log("AppConfig.Load bak ERR: " + ex2); }
            }
            return new AppConfig();
        }

        // P1-14: 由 private 提为 internal，供 SimpleVideo.Tests 直接调用（Loader 之外无其他调用方）
        internal static void Normalize(AppConfig cfg)
        {
            // FIX-20260915m: 快捷键允许为空（产品要求：可整表清空以禁用全部快捷键）。
            // 原实现直接 cfg.hotkeys.ContainsKey(...)，而 null 检查却写在下面几行之后 ——
            // config.json 里写成 "hotkeys": null 时会抛 NullReferenceException，
            // 被 Load 的 catch 接住后走「主配置损坏 → 尝试备份恢复 → 再失败 → 返回默认配置」，
            // 用户看到的现象是「快捷键设置全没了」（其实整份配置都被重置了）。
            if (cfg.hotkeys == null) cfg.hotkeys = new Dictionary<string, string>();
            // 兼容旧配置：仅当表非空但缺键时补默认值（旧版 config.json 只存了部分键）。
            // 空表（用户主动清空）不再补，否则用户永远清不掉快捷键。
            if (cfg.hotkeys.Count > 0)
            {
                if (!cfg.hotkeys.ContainsKey("volume_up")) cfg.hotkeys["volume_up"] = "up";
                if (!cfg.hotkeys.ContainsKey("volume_down")) cfg.hotkeys["volume_down"] = "down";
                if (!cfg.hotkeys.ContainsKey("prev_episode")) cfg.hotkeys["prev_episode"] = "[";
                if (!cfg.hotkeys.ContainsKey("next_episode")) cfg.hotkeys["next_episode"] = "]";
                if (!cfg.hotkeys.ContainsKey("toggle_maximize")) cfg.hotkeys["toggle_maximize"] = "-";
            }
            // 诊断面板/自检导出已按用户要求移除；这里继续主动清掉历史残留键，
            // 避免老 config.json 仍把 F8/F9 绑成这两个已不存在的动作。
            // v2026.9.20.2: release_mouse（接管鼠标）整个功能已删除，同样主动清掉老配置里的残留键，
            // 否则它会作为一个没人处理、也看不见的键一直躺在 config.json 里。
            cfg.hotkeys.Remove("diagnostics"); cfg.hotkeys.Remove("self_check"); cfg.hotkeys.Remove("release_mouse");
            if (cfg.geometry == null || cfg.geometry.Length != 4) cfg.geometry = new int[] { 40, 40, DefWinW, DefWinH };
            else
            {
                if (cfg.geometry[2] < MinWinW) cfg.geometry[2] = DefWinW;
                if (cfg.geometry[3] < MinWinH) cfg.geometry[3] = DefWinH;
            }
            cfg.opacity = ClampOnly(cfg.opacity, MinOpacity, MaxOpacity);
            cfg.mouse_hole_radius = ClampOnly(cfg.mouse_hole_radius, MinHole, MaxHole);          // 0 = 关闭挖空，合法值
            cfg.toast_duration = Clamp(cfg.toast_duration, MinToast, MaxToast, DefToast);
            cfg.toolbar_hide_ms = ClampOnly(cfg.toolbar_hide_ms, MinTbHide, MaxTbHide);        // 0 = 不自动隐藏，合法值
            // FIX-20260915e: 调试开关。校验后立刻生效 —— 改 config.json 保存即热切换，
            // 排查问题不必重启（重启反而会让"慢"的现象消失，最难复现的那类问题就抓不到）。
            cfg.debug_level = ClampOnly(cfg.debug_level, MinDebugLevel, MaxDebugLevel);
            if (cfg.debug_cats < 0) cfg.debug_cats = 0;
            Dbg.Configure(cfg.debug_level, cfg.debug_cats);
            Dbg.SetToFile(cfg.debug_to_file);       // 以前这个字段只被显示，从不参与判断
            if (cfg.danmaku == null) cfg.danmaku = new DanmakuConfig();
            NormalizeDanmaku(cfg.danmaku);
            if (cfg.live_danmaku == null) cfg.live_danmaku = new DanmakuConfig();
            NormalizeDanmaku(cfg.live_danmaku);
            NormalizePresets(cfg);
            // 手工写 "audio_sink_id": null 也会进来，下游全部按字符串比较，先归一成空串
            if (cfg.audio_sink_id == null) cfg.audio_sink_id = "";
            if (cfg.audio_sink_name == null) cfg.audio_sink_name = "";
            if (cfg.audio_sink_ids == null) cfg.audio_sink_ids = new Dictionary<string, string>();
            cfg.config_version = CurrentConfigVersion;
        }

        /// <summary>
        /// 弹幕配置归一（点播与直播共用一份）。原来两边各抄 8 行 position/duration/max_count/屏蔽词，
        /// 改范围要记得两处；而且同样的钳制在 ToolbarRenderer 的弹窗里还被另抄了两遍 ——
        /// 现在四处共用上面那组常量。
        /// </summary>
        internal static void NormalizeDanmaku(DanmakuConfig d)
        {
            if (d.position != "top" && d.position != "middle" && d.position != "bottom") d.position = "top";
            d.duration = Clamp(d.duration, MinDur, MaxDur, DefDur);
            d.max_count = Clamp(d.max_count, MinMaxCount, MaxMaxCount, DefMaxCount);
            d.opacity = Clamp(d.opacity, MinDmOpacity, MaxDmOpacity, DefDmOpacity);
            d.font_scale = Clamp(d.font_scale, MinDmFontScale, MaxDmFontScale, DefDmFontScale);
            d.lanes = Clamp(d.lanes, MinDmLanes, MaxDmLanes, DefDmLanes);
            if (d.screen_index < DefDmScreen) d.screen_index = DefDmScreen;
            // P1-5: 屏蔽词数量/长度钳制。UI 保存路径已限 200 条，但手工编辑 config.json 可以塞几千条，
            // 而每条都要参与匹配、且 FlushDmCapture 是在 UI 线程链路里调 ApplyDanmakuBlock 的。
            d.block_words = ClampBlockWords(d.block_words);
        }

        internal static List<ScenePreset> CreateDefaultPresets()
        {
            return new List<ScenePreset>
            {
                new ScenePreset
                {
                    name = "游戏攻略",
                    geometry = null,
                    opacity = 65,
                    immersive = true,
                    mouse_hole_radius = 120,
                    danmaku_enabled = true,
                    video_only = false,
                },
                new ScenePreset
                {
                    name = "写码小窗",
                    geometry = new int[] { 60, 60, 640, 360 },
                    opacity = 92,
                    immersive = false,
                    mouse_hole_radius = 0,
                    danmaku_enabled = false,
                    video_only = true,
                },
                new ScenePreset
                {
                    name = "默认全显",
                    geometry = new int[] { 40, 40, DefWinW, DefWinH },
                    opacity = 100,
                    immersive = false,
                    mouse_hole_radius = DefHole,
                    danmaku_enabled = false,
                    video_only = false,
                },
            };
        }

        internal static void NormalizePresets(AppConfig cfg)
        {
            if (cfg.presets == null || cfg.presets.Count == 0)
            {
                cfg.presets = CreateDefaultPresets();
                return;
            }
            var defaults = CreateDefaultPresets();
            var clean = new List<ScenePreset>();
            for (int i = 0; i < cfg.presets.Count && clean.Count < 6; i++)
            {
                var p = cfg.presets[i];
                if (p == null) continue;
                p.name = string.IsNullOrWhiteSpace(p.name) ? ("预设 " + (clean.Count + 1)) : p.name.Trim();
                if (p.name.Length > 24) p.name = p.name.Substring(0, 24);
                p.opacity = ClampOnly(p.opacity <= 0 ? 100 : p.opacity, MinOpacity, MaxOpacity);
                p.mouse_hole_radius = ClampOnly(p.mouse_hole_radius, MinHole, MaxHole);
                if (p.geometry != null)
                {
                    if (p.geometry.Length != 4 || p.geometry[2] < MinWinW || p.geometry[3] < MinWinH)
                        p.geometry = null;
                }
                clean.Add(p);
            }
            while (clean.Count < 3)
            {
                clean.Add(defaults[clean.Count]);
            }
            cfg.presets = clean;
        }

        /// <summary>P1-5: 屏蔽词钳制（去空、去重、单条 ≤200 字符、总数 ≤200 条）。</summary>
        internal static List<string> ClampBlockWords(List<string> words)
        {
            var res = new List<string>();
            if (words == null) return res;
            foreach (var w in words)
            {
                var t = (w ?? "").Trim();
                if (t.Length == 0 || t.Length > 200) continue;
                if (res.Contains(t)) continue;
                res.Add(t);
                if (res.Count >= 200) break;
            }
            return res;
        }

        private static readonly object _saveLock = new object();
        // FIX-20260915m: 写盘串行锁。原来 Save()（线程池后台写）与 SaveSync()（退出路径 UI 线程同步写）
        // 都会进 WriteFile 写同一个 config.json.tmp 再 Move，全程无锁，并发时会交错成
        // 「A 写好 tmp → B 覆盖 tmp → A 把 B 的内容 Move 成正式配置」这类结果，落盘内容既不是 A 的也不是 B 的。
        // ResumeStore 早已修过同类问题（H5），AppConfig 漏了。
        private static readonly object _writeLock = new object();
        private static volatile string _pendingJson = null;
        // 注：不能加 volatile（CS0677，volatile 不支持 long）。目标平台是 win-x64，
        // 对齐的 64 位读写本身就是原子的，这里也只用来判定新旧，不承担同步职责。
        private static long _pendingGen = 0;
        private static long _saveGen = 0;     // 每次「请求写盘」自增，用于判定内容新旧
        private static long _writtenGen = 0;  // 已真正落盘的代次，用于丢弃过期写入
        private static volatile bool _saveWorkerRunning = false;

        // FIX-20260915b: 保存改为后台串行写盘。
        // 原本在 UI 线程同步做 2 次 File.Copy + WriteAllText + Move（4 次文件操作），
        // 而导航、切 P、改窗口大小、拖动进度条都会触发 ScheduleConfigSave，
        // 一旦磁盘/杀软扫描慢就会卡住 UI（连带快捷键与网页交互卡顿）。
        public void Save()
        {
            string json;
            try
            {
                var opt = new JsonSerializerOptions { WriteIndented = true };
                json = JsonSerializer.Serialize(this, opt);
            }
            catch (Exception ex) { Log("AppConfig.Save serialize ERR: " + ex); return; }
            long gen = System.Threading.Interlocked.Increment(ref _saveGen);
            _pendingJson = json;
            _pendingGen = gen;
            lock (_saveLock)
            {
                if (_saveWorkerRunning) return;
                _saveWorkerRunning = true;
            }
            try
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ => SaveLoop());
            }
            catch { _saveWorkerRunning = false; WriteFile(json, gen); }
        }

        // 退出时用：确保内容已落盘
        public void SaveSync() { SaveSync(null); }

        private void SaveSync(string jsonOrNull)
        {
            try
            {
                if (jsonOrNull == null)
                {
                    var opt = new JsonSerializerOptions { WriteIndented = true };
                    jsonOrNull = JsonSerializer.Serialize(this, opt);
                }
            }
            catch (Exception ex) { Log("AppConfig.SaveSync serialize ERR: " + ex); return; }
            // FIX-20260915m: 退出路径必须「最后写的赢」。原实现只把 _pendingJson 置空、既不持锁也不带代次，
            // 后台 SaveLoop 可能已经取走一份更旧的 json，并在 SaveSync 落盘之后才写下去，
            // 把退出时的最新配置又覆盖回旧值。现在按代次判定，旧内容直接丢弃。
            long gen = System.Threading.Interlocked.Increment(ref _saveGen);
            lock (_saveLock) { _pendingJson = null; }
            WriteFile(jsonOrNull, gen);
        }

        private void SaveLoop()
        {
            while (true)
            {
                string json;
                long gen;
                lock (_saveLock)
                {
                    json = _pendingJson;
                    gen = _pendingGen;
                    _pendingJson = null;
                    if (json == null) { _saveWorkerRunning = false; return; }
                }
                WriteFile(json, gen);
            }
        }

        private void WriteFile(string json, long gen)
        {
            lock (_writeLock)
            {
                if (gen < _writtenGen) return; // 更新的内容已经落盘，丢弃这份过期写入
                _writtenGen = gen;
                try
                {
                    // 自写抑制时间戳先打（覆盖写入过程中产生的 FileSystemWatcher 事件），写完再打一次
                    LastSelfSaveAt = DateTime.Now;
                    // 写盘前先备份上一份，写坏可回滚
                    // 写前备份已省略：写成功后同步 .bak（原子 Move 失败时原文件本就未动）
                    string tmp = ConfigPath + ".tmp";
                    // 原子写入：先写 tmp 再 Move(overwrite)，全程不删原文件（H1：Delete+Move 间隙失败会丢配置）
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, ConfigPath, true);
                    // 同步备份最新成功版本
                    try { File.Copy(ConfigPath, ConfigBakPath, true); } catch { }
                    LastSelfSaveAt = DateTime.Now;
                }
                catch (Exception ex) { Log("AppConfig.Save ERR: " + ex); }
            }
        }

        public static List<LabelItem> LoadLabels()
        {
            try
            {
                if (File.Exists(LabelsPath))
                {
                    var list = JsonSerializer.Deserialize<List<LabelItem>>(File.ReadAllText(LabelsPath));
                    if (list != null) return list;
                }
            }
            catch (Exception ex) { Log("AppConfig.LoadLabels ERR: " + ex); }
            // 与 config.json 一致：主文件损坏时先尝试备份，别让一条解析错误把整份收藏洗成默认一条
            try
            {
                if (File.Exists(LabelsBakPath))
                {
                    var list = JsonSerializer.Deserialize<List<LabelItem>>(File.ReadAllText(LabelsBakPath));
                    if (list != null)
                    {
                        Log("AppConfig.LoadLabels: restored from labels.json.bak");
                        return list;
                    }
                }
            }
            catch (Exception ex2) { Log("AppConfig.LoadLabels bak ERR: " + ex2); }
            return new List<LabelItem> { new LabelItem { title = "哔哩哔哩", url = "https://www.bilibili.com/" } };
        }

        private static readonly object _labelsWriteLock = new object();

        public static void SaveLabels(List<LabelItem> labels)
        {
            if (labels == null) return;
            lock (_labelsWriteLock)
            {
                try
                {
                    var opt = new JsonSerializerOptions { WriteIndented = true };
                    string json = JsonSerializer.Serialize(labels, opt);
                    string tmp = LabelsPath + ".tmp";
                    // 原子替换后再同步最新版本到 .bak（Move 失败时原文件本就未动，省去写前冗余拷贝）
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, LabelsPath, true);
                    try { File.Copy(LabelsPath, LabelsBakPath, true); } catch { }
                }
                catch (Exception ex) { Log("AppConfig.SaveLabels ERR: " + ex); }
            }
        }
    }
    public class DanmakuConfig
    {
        public bool enabled { get; set; } = false;
        public string position { get; set; } = "top";
        // 弹幕横穿屏幕用时（秒）：唯一速度基准，所有弹幕同速，范围 5-15
        public int duration { get; set; } = AppConfig.DefDur;
        // 弹幕屏蔽词列表：每条按正则匹配（无效正则回退为纯文本包含），命中即丢弃
        public List<string> block_words { get; set; } = new List<string>();
        // 最大同屏弹幕数（Direct2D 硬件合成，范围 20-100）
        public int max_count { get; set; } = AppConfig.DefMaxCount;
        // 直播细分开关（仅 live_danmaku 生效）：礼物/系统/普通弹幕/醒目留言(SC)
        public bool gift_enabled { get; set; } = true;
        public bool sys_enabled { get; set; } = true;
        public bool comment_enabled { get; set; } = true;
        public bool sc_enabled { get; set; } = true;
        // 弹幕投影样式与多屏配置（视频与直播保持字段对称，UI 统一调节并同步）
        public int screen_index { get; set; } = AppConfig.DefDmScreen;
        public int opacity { get; set; } = AppConfig.DefDmOpacity;
        public int font_scale { get; set; } = AppConfig.DefDmFontScale;
        public int lanes { get; set; } = AppConfig.DefDmLanes;
        // 同屏重复弹幕合并（如 666 ×12）及直播礼物连击合并
        public bool merge_duplicates { get; set; } = true;
    }

    public class ScenePreset
    {
        public string name { get; set; } = "";
        public int[] geometry { get; set; }
        public bool maximized { get; set; } = false;
        public int opacity { get; set; } = 100;
        public bool immersive { get; set; } = false;
        public int mouse_hole_radius { get; set; } = AppConfig.DefHole;
        public bool danmaku_enabled { get; set; } = false;
        public bool video_only { get; set; } = false;
    }
}




