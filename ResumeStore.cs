using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SimpleVideo
{
    // 断点续播：按 "BV号_p分P" 记忆播放位置（秒），程序重开后自动恢复
    internal static class ResumeStore
    {
        // P1-14: 提为 internal，供测试断言 LRU 淘汰边界（避免测试里硬编码 300 造成漂移）
        internal const int MaxEntries = 300;
        private const int FlushIntervalMs = 5000;
        private static readonly object _lock = new object();
        private static readonly Dictionary<string, double> _map = new Dictionary<string, double>();
        private static readonly List<string> _order = new List<string>();
        private static DateTime _lastFlush = DateTime.MinValue;
        private static bool _dirty = false;

        private static string StorePath => Path.Combine(AppConfig.DataDir, "resume.json");
        private static string TmpPath => Path.Combine(AppConfig.DataDir, "resume.json.tmp");

        public static void Load()
        {
            try
            {
                if (!File.Exists(StorePath)) return;
                var data = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(StorePath));
                if (data == null) return;
                lock (_lock)
                {
                    _map.Clear(); _order.Clear();
                    foreach (var kv in data)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value < 0) continue;
                        _map[kv.Key] = kv.Value;
                        _order.Add(kv.Key);
                    }
                }
            }
            catch { /* 损坏则从空开始，不影响使用 */ }
        }

        public static double Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return 0;
            lock (_lock) { return _map.TryGetValue(key, out var v) ? v : 0; }
        }

        // 清除断点（视频播到片尾时调用：看完的视频重选应从 0 开始，而不是续播到结尾又自动连播）
        public static void Clear(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_lock)
            {
                if (!_map.ContainsKey(key)) return;
                _map.Remove(key);
                _order.Remove(key);
                _dirty = true;
            }
        }

        public static void Set(string key, double seconds)
        {
            if (string.IsNullOrEmpty(key) || seconds < 3 || seconds > 36000) return;
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var old) && Math.Abs(old - seconds) < 1.0)
                    return; // 变化不足1秒不更新，减少写盘
                if (!_map.ContainsKey(key)) _order.Add(key);
                _map[key] = seconds;
                _order.Remove(key); _order.Add(key); // LRU：移到末尾
                while (_order.Count > MaxEntries)
                {
                    var oldest = _order[0]; _order.RemoveAt(0); _map.Remove(oldest);
                }
                _dirty = true;
            }
        }

        // 到期才真正写盘；force=true 立即写（退出/片尾清理时）；已原子化 tmp→Move
        // H5：写盘整体移入锁内（量小无性能顾虑），杜绝两线程并发写同一个 tmp；失败回滚 _dirty 等待重试
        public static void FlushIfDue(bool force = false)
        {
            lock (_lock)
            {
                if (!_dirty && !force) return;
                if (!force && (DateTime.Now - _lastFlush).TotalMilliseconds < FlushIntervalMs) return;
                try
                {
                    if (_map.Count == 0)
                    {
                        _dirty = false; _lastFlush = DateTime.Now;
                        if (force) { try { if (File.Exists(StorePath)) File.Delete(StorePath); } catch { } try { if (File.Exists(TmpPath)) File.Delete(TmpPath); } catch { } }
                        return;
                    }
                    string json = JsonSerializer.Serialize(_map);
                    File.WriteAllText(TmpPath, json);
                    File.Move(TmpPath, StorePath, true); // overwrite 原子替换，全程不删原文件
                    _dirty = false; _lastFlush = DateTime.Now;
                }
                catch
                {
                    _dirty = true; // 写失败回滚，等待下次 flush 重试，避免进度静默丢失（H5）
                    try { InitLog.Write("resume flush ERR"); } catch { }
                }
            }
        }
    }
}
