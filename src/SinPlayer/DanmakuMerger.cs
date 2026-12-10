using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SimpleVideo
{
    /// <summary>
    /// 弹幕去重与合并工具：
    ///  1) VOD 批量窗口合并：在固定时间窗（默认 4 秒）内把重复弹幕合并为「原文 ×N」，减少刷屏占满轨道；
    ///  2) 直播普通弹幕合并 key 提取（忽略发送者昵称前缀，只比对弹幕正文）；
    ///  3) 直播礼物连击解析与合并（同一用户同种礼物短时间连发合并为累计数量/次数）。
    /// </summary>
    internal static class DanmakuMerger
    {
        private static readonly Regex ReSpaces = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex ReGiftCount = new Regex(@"(?:×|x|X|\*)\s*(\d+)\s*$", RegexOptions.Compiled);
        private static readonly Regex ReGiftNumTail = new Regex(@"(\d+)\s*(?:个|枚|份|朵|根|张|颗|次|电池)\s*$", RegexOptions.Compiled);

        /// <summary>用于合并比对的归一化文本（去首尾空白、折叠空白、小写）。</summary>
        public static string NormalizeKey(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            return ReSpaces.Replace(text.Trim(), " ").ToLowerInvariant();
        }

        /// <summary>
        /// 对按时间升序排列的点播弹幕在 windowSec 秒窗口内合并相同文本：
        /// 保留窗口内首条的时间戳与颜色，重复次数 ≥ 2 时在末尾追加「 ×N」。
        /// 不修改输入对象本身，返回新列表。
        /// </summary>
        public static List<DanmakuItem> MergeVodItems(List<DanmakuItem> sorted, double windowSec = 4.0)
        {
            var result = new List<DanmakuItem>();
            if (sorted == null || sorted.Count == 0) return result;
            if (windowSec <= 0.1) windowSec = 4.0;

            var active = new Dictionary<string, (int ResultIndex, double FirstTime, int Count, string OrigText)>(StringComparer.Ordinal);
            foreach (var it in sorted)
            {
                if (it == null || string.IsNullOrWhiteSpace(it.Text)) continue;
                string key = NormalizeKey(it.Text);
                if (key.Length == 0) continue;

                if (active.TryGetValue(key, out var rec) && (it.Time - rec.FirstTime) <= windowSec)
                {
                    int nextCount = rec.Count + 1;
                    active[key] = (rec.ResultIndex, rec.FirstTime, nextCount, rec.OrigText);
                    var target = result[rec.ResultIndex];
                    target.Text = rec.OrigText + " ×" + nextCount;
                }
                else
                {
                    var copy = new DanmakuItem
                    {
                        Time = it.Time,
                        Text = it.Text.Trim(),
                        Weight = it.Weight,
                        Mode = it.Mode,
                        Color = it.Color,
                    };
                    int idx = result.Count;
                    result.Add(copy);
                    active[key] = (idx, copy.Time, 1, copy.Text);
                }
            }
            return result;
        }

        /// <summary>
        /// 从直播普通弹幕（通常形如「用户名：弹幕内容」）提取正文作为合并 key；
        /// 无冒号则按整句归一化。
        /// </summary>
        public static string ExtractLiveCommentBody(string display, out string bodyRaw)
        {
            bodyRaw = (display ?? "").Trim();
            int colon = bodyRaw.IndexOf('：');
            if (colon < 0) colon = bodyRaw.IndexOf(':');
            if (colon > 0 && colon < 40 && colon + 1 < bodyRaw.Length)
            {
                string right = bodyRaw.Substring(colon + 1).Trim();
                if (right.Length > 0) bodyRaw = right;
            }
            return NormalizeKey(bodyRaw);
        }

        /// <summary>
        /// 解析直播礼物文本，拆出可聚合的基础签名（同一用户 + 同一礼物）与本次数量。
        /// 例：「张三 投喂 小花花 ×3」 -> baseText="张三 投喂 小花花", count=3
        /// </summary>
        public static (string Key, string BaseText, int Count) ParseLiveGift(string display)
        {
            string s = (display ?? "").Trim();
            if (s.Length == 0) return ("", "", 0);

            int count = 1;
            string baseText = s;
            var m = ReGiftCount.Match(s);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
            {
                count = parsed;
                baseText = s.Substring(0, m.Index).Trim();
            }
            else
            {
                var m2 = ReGiftNumTail.Match(s);
                if (m2.Success && int.TryParse(m2.Groups[1].Value, out int parsed2) && parsed2 > 0)
                {
                    // 保留单位后缀外的部分作为归并基文本（例：张三 投喂 10 电池 -> 张三 投喂 电池）
                    count = parsed2;
                    string before = s.Substring(0, m2.Index).Trim();
                    string unit = s.Substring(m2.Groups[1].Index + m2.Groups[1].Length).Trim();
                    baseText = string.IsNullOrEmpty(unit) ? before : (before + " " + unit);
                }
            }
            if (string.IsNullOrWhiteSpace(baseText)) baseText = s;
            return (NormalizeKey(baseText), baseText, count);
        }
    }
}
