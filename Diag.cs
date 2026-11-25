using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace SimpleVideo
{
    /// <summary>
    /// 调试日志分类（可按位组合开启）。
    /// 用法：调用点先判 Dbg.On(DbgLevel.X, DbgCat.Y) 再拼字符串，
    /// 关闭时连字符串拼接都不会发生 —— 这是"零开销"的关键。
    /// </summary>
    [Flags]
    public enum DbgCat
    {
        None = 0,
        System = 1 << 0,    // 启动/退出/未处理异常
        Hotkey = 1 << 1,    // 低级键盘鼠标钩子
        Js = 1 << 2,        // 脚本注入与执行
        Perf = 1 << 3,      // 慢调用/延迟/卡顿
        Window = 1 << 4,    // 窗口样式/区域/透明度/置顶
        Danmaku = 1 << 5,   // 弹幕投影层
        WebView = 1 << 6,   // 导航/加载/资源
        Config = 1 << 7,    // 配置热重载/保存
        Mouse = 1 << 8,     // 光标/鼠标捕获
        All = ~0
    }

    public enum DbgLevel { Error = 0, Warn = 1, Info = 2, Debug = 3, Trace = 4 }

    /// <summary>
    /// 分级分类日志。落盘复用 InitLog 的无锁异步队列（调用方永不等待文件 IO）。
    /// 级别/分类可在运行时切换：改 config.json 的 debug 段保存即热生效，或用托盘菜单。
    /// </summary>
    public static class Dbg
    {
        private static int _level = (int)DbgLevel.Info;
        private static int _cats = (int)(DbgCat.System | DbgCat.Hotkey | DbgCat.Perf |
                                         DbgCat.Window | DbgCat.WebView | DbgCat.Mouse | DbgCat.Js);
        private const string Tag = "diag";

        /// <summary>热更新：由 AppConfig 载入时调用</summary>
        public static void Configure(int level, int cats)
        {
            Volatile.Write(ref _level, level);
            Volatile.Write(ref _cats, cats);
        }

        // config.debug_to_file 的落地开关。这个字段以前只是被自检「显示」出来，
        // 从来没有参与任何判断 —— 写着能关、实际关不掉。现在真的接上：关掉后分级日志
        // 不再进 init.log（内存指标不受影响），用于排查时不让 diag 刷屏。
        private static int _toFile = 1;
        public static void SetToFile(bool on) { Volatile.Write(ref _toFile, on ? 1 : 0); }
        public static bool ToFile => Volatile.Read(ref _toFile) != 0;

        public static int Level => Volatile.Read(ref _level);
        public static int Cats => Volatile.Read(ref _cats);

        /// <summary>零开销判断：级别不够或分类未开时返回 false</summary>
        public static bool On(DbgLevel level, DbgCat cat)
        {
            if ((int)level > Volatile.Read(ref _level)) return false;
            if (((int)cat & Volatile.Read(ref _cats)) == 0) return false;
            return true;
        }

        public static void Write(DbgLevel level, DbgCat cat, string msg)
        {
            if (!On(level, cat)) return;
            if (!ToFile) return;
            try
            {
                InitLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "{0} [{1}] {2}", Tag, level.ToString().ToUpperInvariant(), msg));
            }
            catch { }
        }

        public static void Error(DbgCat cat, string msg) => Write(DbgLevel.Error, cat, msg);
        public static void Warn(DbgCat cat, string msg) => Write(DbgLevel.Warn, cat, msg);
        public static void Info(DbgCat cat, string msg) => Write(DbgLevel.Info, cat, msg);
        public static void Debug(DbgCat cat, string msg) => Write(DbgLevel.Debug, cat, msg);
        public static void Trace(DbgCat cat, string msg) => Write(DbgLevel.Trace, cat, msg);

        public static string CatName(DbgCat c)
        {
            switch (c)
            {
                case DbgCat.System: return "系统";
                case DbgCat.Hotkey: return "快捷键";
                case DbgCat.Js: return "脚本";
                case DbgCat.Perf: return "性能";
                case DbgCat.Window: return "窗口";
                case DbgCat.Danmaku: return "弹幕";
                case DbgCat.WebView: return "网页";
                case DbgCat.Config: return "配置";
                case DbgCat.Mouse: return "鼠标";
                default: return c.ToString();
            }
        }
    }

    /// <summary>
    /// 运行时指标采集。全部用 Interlocked / 环形缓冲，调用点开销为纳秒级，
    /// 即使全量开启也不会影响被测对象（避免"观测本身改变结果"）。
    /// </summary>
    public static class Metrics
    {
        // ---- JS 执行闸门指标 ----
        public static long JsEnqueued;      // 进入闸门次数
        public static long JsExecuted;      // 真正执行次数
        public static long JsDropped;       // 因闸门忙被丢弃（可丢弃脚本）
        public static long JsRejected;      // 因队列满被拒绝（关键脚本）
        public static long JsTimeout;       // 执行超时（>5s）被强制释放闸门
        public static int JsInFlight;       // 当前在飞数量
        public static int JsPeakInFlight;   // 在飞峰值
        // FIX-20260915o：闸门由「满即静默拒绝」改为有界 FIFO 排队后的可观测指标
        public static long JsQueued;        // 因闸门忙入队等待的关键脚本数
        public static long JsDequeued;      // 出队补发次数
        public static int JsQueueLen;       // 当前排队长度
        public static int JsQueuePeak;      // 排队长度峰值

        // ---- 延迟环形缓冲（JS 往返，毫秒）----
        private const int Cap = 512;
        private static readonly long[] _lat = new long[Cap];
        private static int _latN, _latIdx;

        public static void AddLatency(long ms)
        {
            if (ms < 0) ms = 0;
            _lat[_latIdx] = ms;
            _latIdx = (_latIdx + 1) % Cap;
            if (_latN < Cap) _latN++;
        }

        /// <summary>取延迟分位数 p ∈ [0,1]，样本不足返回 -1</summary>
        public static long Percentile(double p)
        {
            int n = _latN;
            if (n == 0) return -1;
            var arr = new long[n];
            for (int i = 0; i < n; i++) arr[i] = _lat[(_latIdx - n + i + Cap) % Cap];
            Array.Sort(arr);
            int k = (int)Math.Round(p * (n - 1));
            if (k < 0) k = 0; if (k >= n) k = n - 1;
            return arr[k];
        }

        public static long LastLatency => _latN == 0 ? -1 : _lat[(_latIdx - 1 + Cap) % Cap];

        // ---- 稳定性指标 ----
        public static long UiStalls;        // UI 线程 >600ms 卡顿次数
        public static long MaxUiStallMs;
        public static long HotkeyRehooks;   // 钩子重装次数（被系统摘除的信号）
        public static long HotkeyActions;   // 快捷键触发次数
        public static long ToolbarReinjects;
        public static long ConfigSaves;

        public static void Reset()
        {
            JsEnqueued = JsExecuted = JsDropped = JsRejected = JsTimeout = 0;
            JsInFlight = JsPeakInFlight = 0;
            _latN = 0; _latIdx = 0;
            UiStalls = MaxUiStallMs = HotkeyRehooks = HotkeyActions = ToolbarReinjects = ConfigSaves = 0;
        }

        public static string LatencySummary()
        {
            long p50 = Percentile(0.5), p95 = Percentile(0.95), p99 = Percentile(0.99);
            return string.Format(CultureInfo.InvariantCulture,
                "p50={0}ms p95={1}ms p99={2}ms last={3}ms n={4}", p50, p95, p99, LastLatency, _latN);
        }
    }

    /// <summary>
    /// 进程 CPU 采样器：用 GetProcessTimes 差值算自身 CPU，供内存指标使用。
    /// 不引入 PerformanceCounter（在某些环境会抛异常且慢）。
    /// </summary>
    public static class ProcCpu
    {
        private static long _lastTicks;
        private static long _lastAt;
        private static float _cpu = -1f;

        public static float Sample()
        {
            try
            {
                var p = System.Diagnostics.Process.GetCurrentProcess();
                long ticks = p.TotalProcessorTime.Ticks;
                long now = Environment.TickCount64;
                long dt = now - _lastAt;
                if (_lastAt != 0 && dt > 200)
                {
                    long used = ticks - _lastTicks;
                    _cpu = (float)(used * 100.0 / (dt * 10000.0 * Environment.ProcessorCount));
                }
                _lastTicks = ticks;
                _lastAt = now;
            }
            catch { }
            return _cpu;
        }
    }
}
