using System;
using System.Threading;
using System.Windows.Forms;

namespace SimpleVideo
{
    internal static class Program
    {
        private const string ShowEventName = "SinPlayer_ShowWindow_9F3A2B";

        [STAThread]
        static void Main()
        {
            // 单实例：如果已在运行，发信号让已有实例把窗口显示出来（可能只是被快捷键 9 隐藏了）
            using (var mutex = new Mutex(false, "SinPlayer_SingleInstance_9F3A2B"))
            {
                if (!mutex.WaitOne(0, false))
                {
                    bool notified = false;
                    try
                    {
                        using (var evt = EventWaitHandle.OpenExisting(ShowEventName))
                        {
                            evt.Set();
                            notified = true;
                        }
                    }
                    catch { }
                    if (!notified)
                        MessageBox.Show("SinPlayer 已经在运行中。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                EventWaitHandle showEvent = null;
                try { showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); }
                catch { }

                // 全局异常捕获：任何未处理异常都落盘 init.log，便于事后排查
                void LogCrash(string m)
                {
                    try
                    {
                        // P2-16: 统一走带锁 InitLog
                        InitLog.Write(DateTime.Now.ToString("HH:mm:ss.fff ") + "[CRASH] " + m);
                    }
                    catch { }
                }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => LogCrash("UI thread: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                    LogCrash("AppDomain: " + ((e.ExceptionObject as Exception)?.ToString() ?? (e.ExceptionObject?.ToString() ?? "unknown")));
                System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
                {
                    LogCrash("UnobservedTask: " + e.Exception);
                    e.SetObserved();
                };

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.Run(new MainForm(showEvent));
            }
        }
    }
}