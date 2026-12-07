using System;
using System.Reflection;

namespace SimpleVideo
{
    /// <summary>
    /// 版本号。唯一真源是 SimpleVideo.csproj 里的 &lt;Version&gt;，这里只负责读出来。
    ///
    /// 露出位置：窗口标题栏、托盘提示、init.log 首行。
    /// 要解决的问题：用户回报「快捷键还是不行」时，先判定他跑的到底是哪一版
    /// （全局日志 REP-011 / REP-018：拿日志排查前必须先验版本是否对应现行代码）。
    /// </summary>
    internal static class AppVersion
    {
        public static readonly string Number = Read();

        private static string Read()
        {
            try
            {
                var asm = typeof(AppVersion).Assembly;
                string info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrEmpty(info)) return info.Split('+')[0];   // SourceLink 会在版本号后追加 +commitsha
                Version v = asm.GetName().Version;
                return v == null ? "unknown" : v.ToString();
            }
            catch { return "unknown"; }
        }
    }
}
