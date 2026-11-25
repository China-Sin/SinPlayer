using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleVideo
{
    internal static class CacheCleaner
    {
        private static readonly string[] _targets = new string[]
        {
            "Default/Cache",
            "Default/Code Cache",
            "Default/GPUCache",
            "Default/DawnWebGPUCache",
            "Default/DawnGraphiteCache",
            "Default/Shared Dictionary",
            "GrShaderCache",
            "ShaderCache",
            "GPUPersistentCache",
            "component_crx_cache",
        };

        private static string[] TargetPaths()
        {
            string baseDir = Path.Combine(AppConfig.DataDir, "EBWebView");
            var arr = new string[_targets.Length];
            for (int i = 0; i < _targets.Length; i++)
                arr[i] = Path.Combine(baseDir, _targets[i].Replace('/', Path.DirectorySeparatorChar));
            return arr;
        }

        /// <summary>
        /// 统计 WebView2 各缓存目录总字节数（目录不存在按 0）。
        /// FIX-20260915n(P1-6): 增加 stopAtBytes —— 累计超过该值立即返回。
        /// 原来每次启动都做一次全目录递归枚举（EnumerateFiles(AllDirectories)，缓存 1GB 时是上万文件），
        /// 而调用方只关心「是否超过阈值」，超了就没必要继续数下去。
        /// </summary>
        public static long GetCacheSizeBytes(long stopAtBytes = long.MaxValue)
        {
            long total = 0;
            foreach (var t in TargetPaths())
            {
                try
                {
                    if (!Directory.Exists(t)) continue;
                    // 显式栈遍历，避免 EnumerateFiles(AllDirectories) 一次性展开全部路径字符串
                    var stack = new Stack<DirectoryInfo>();
                    stack.Push(new DirectoryInfo(t));
                    while (stack.Count > 0)
                    {
                        var dir = stack.Pop();
                        try
                        {
                            foreach (var f in dir.EnumerateFiles())
                            {
                                try { total += f.Length; } catch { }
                                if (total >= stopAtBytes) return total;
                            }
                        }
                        catch { }
                        try { foreach (var sub in dir.EnumerateDirectories()) stack.Push(sub); } catch { }
                    }
                }
                catch { }
            }
            return total;
        }

        /// <summary>
        /// 阈值化清理：仅在缓存总大小超过 thresholdMB 时才执行删除，否则保留缓存以加速启动。
        /// 返回是否真正执行了清理。
        /// sizeMB：未超阈值时是全量统计的精确值；超阈值时是「达到阈值即停」的下界（即 ≥ thresholdMB）。
        /// </summary>
        public static bool CleanIfOverThreshold(long thresholdMB, out long sizeMB)
        {
            long thresholdBytes = thresholdMB * 1024L * 1024L;
            long bytes = GetCacheSizeBytes(thresholdBytes); // P1-6: 超阈值即停
            sizeMB = bytes / (1024L * 1024L);
            if (bytes <= thresholdBytes) return false;
            Clean();
            return true;
        }

        public static void Clean()
        {
            foreach (var t in TargetPaths())
            {
                try
                {
                    if (Directory.Exists(t)) Directory.Delete(t, true);
                }
                catch (Exception ex) { InitLog.Write("CacheCleaner ERR: " + ex); }
            }
        }
    }
}
