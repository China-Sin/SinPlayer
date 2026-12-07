using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace SimpleVideo
{
    // P2-16: init.log 统一单例写入，避免多线程（UI/网络回调/钩子线程/全局异常）并发写交错。
    //
    // FIX-20260915b（本版关键修复）：
    // 上一版写的是 `Monitor.TryEnter(_lock, ref taken)` —— 这个重载是「进入临界区」语义，
    // 拿不到锁会一直阻塞等待，并不是非阻塞；文档里 _lockTaken 只表示是否成功进入（几乎恒为 true）。
    // 后果：钩子回调（跑在 UI 线程）每次按键都调 Write，一旦弹幕/网络线程正持锁做磁盘 IO，
    // 钩子回调就被卡住；低级钩子超过 LowLevelHooksTimeout（默认 300ms）会被系统摘除/丢弃，
    // 表现就是「按快捷键很久才生效、连按只有 1 次生效、要等看门狗重装钩子才恢复」。
    //
    // 现改为：Write 只做入队（ConcurrentQueue 无锁），后台单线程批量落盘。
    // 调用方永不等待文件 IO、永不被其它线程的日志写阻塞。队列超上限丢最旧行保护内存。
    public static class InitLog
    {
        private const int MaxPending = 8192;      // 队列上限（行），超出直接丢弃（洪峰保护）
        private const int BatchFlushMs = 120;     // 后台批量落盘间隔
        private const int MaxFileBytes = 32 * 1024 * 1024; // 超 32MB 转储为 init.log.1

        private static readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private static int _pending;
        private static Thread _writer;
        private static volatile bool _writerStarted;
        private static readonly object _startLock = new object();
        // 落盘互斥：BeginSession 的「截断 + 补写早于截断的行」必须和后台线程的追加互斥，
        // 否则刚截断就被上一会话残留的行插进来，时序又乱回去。
        private static readonly object _fileLock = new object();

        /// <summary>
        /// 会话开始：先写首行（截断旧文件），再把「已经入队但还没落盘」的行按原顺序补在后面。
        /// 原来截断是 InitWebView 里直接 File.WriteAllText，绕过本类 —— 比首行更早发生的日志
        /// 会被后台线程追加到首行之后，看日志时把先后顺序读反（ERR-005 那轮排查时踩过一次误判）。
        /// </summary>
        public static void BeginSession(string firstLine)
        {
            try
            {
                EnsureWriter();
                lock (_fileLock)
                {
                    var head = new StringBuilder();
                    head.Append(firstLine ?? "").Append('\n');
                    var rest = new StringBuilder();
                    string line; int n = 0;
                    while (n < MaxPending && _queue.TryDequeue(out line)) { Interlocked.Decrement(ref _pending); rest.Append(line); n++; }
                    File.WriteAllText(Path.Combine(AppConfig.DataDir, "init.log"), head.ToString() + rest.ToString(), Encoding.UTF8);
                }
            }
            catch { }
        }

        public static void Write(string msg)
        {
            if (msg == null) return;
            try
            {
                EnsureWriter();
                if (Volatile.Read(ref _pending) >= MaxPending) return; // 洪峰：丢行，绝不反压调用方
                _queue.Enqueue(msg + "\n");
                Interlocked.Increment(ref _pending);
            }
            catch { }
        }

        // 退出前尽量把队列落盘（最多等待 timeoutMs）
        public static void Flush(int timeoutMs = 800)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref _pending) > 0 && sw.ElapsedMilliseconds < timeoutMs)
                    Thread.Sleep(20);
                DrainOnce();
            }
            catch { }
        }

        private static void EnsureWriter()
        {
            if (_writerStarted) return;
            lock (_startLock)
            {
                if (_writerStarted) return;
                _writer = new Thread(WriterLoop) { IsBackground = true, Name = "InitLogWriter" };
                _writer.Start();
                _writerStarted = true;
            }
        }

        private static void WriterLoop()
        {
            while (true)
            {
                try
                {
                    if (_pending == 0) { Thread.Sleep(BatchFlushMs); continue; }
                    DrainOnce();
                    Thread.Sleep(BatchFlushMs);
                }
                catch { try { Thread.Sleep(200); } catch { } }
            }
        }

        private static void DrainOnce()
        {
            try
            {
                if (_queue.IsEmpty) return;
                var sb = new StringBuilder(8192);
                string line;
                int n = 0;
                while (n < 2000 && _queue.TryDequeue(out line))
                {
                    Interlocked.Decrement(ref _pending);
                    sb.Append(line);
                    n++;
                }
                if (sb.Length == 0) return;
                string path = Path.Combine(AppConfig.DataDir, "init.log");
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxFileBytes)
                    {
                        string bak = path + ".1";
                        try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                        try { File.Move(path, bak); } catch { }
                    }
                }
                catch { }
                lock (_fileLock) { try { File.AppendAllText(path, sb.ToString(), Encoding.UTF8); } catch { } }
            }
            catch { }
        }
    }
}
