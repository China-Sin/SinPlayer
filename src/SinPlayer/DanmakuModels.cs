using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;

namespace SimpleVideo
{
    // 从 DanmakuService.cs 拆出：拉取结果状态 + 屏蔽词规则集（行为零改动）
    // 屏蔽词规则集（PIT-105 收敛）：词表 -> 规则编译（正则优先，非法正则回退纯文本包含匹配）；

    /// <summary>拉取结果状态：Failed/Partial 绝不能当成“成功拉到 0 条”，否则主流程会记住 _dmLoadedKey 不再重试。</summary>
    public sealed class DanmakuFetchInfo
    {
        public bool Canceled;
        public bool Failed;
        public bool Partial;
        public bool Complete => !Canceled && !Failed && !Partial;
    }

    // 按 src 缓存的策略由调用方管理（词表变化时重建）

    public class BlockRuleSet

    {

        private sealed class Rule
        {
            public System.Text.RegularExpressions.Regex Re;
            public string Plain;
        }

        private readonly List<Rule> _rules;

        private BlockRuleSet(List<Rule> rules) { _rules = rules; }



        // P1-5: 只有真正含正则元字符的词才编译成 Regex，纯文本词直接走 IndexOf（绝大多数屏蔽词是纯文本）；
        // 同时去掉 RegexOptions.Compiled —— 规则量小、调用频繁时 Compiled 反而更慢（每次匹配都过 JIT 产物）。

        private static readonly char[] RegexMetaChars = new char[]
        { '\\', '^', '$', '.', '|', '?', '*', '+', '(', ')', '[', ']', '{', '}' };

        private static bool LooksLikeRegex(string pat)

        {

            for (int i = 0; i < RegexMetaChars.Length; i++)

                if (pat.IndexOf(RegexMetaChars[i]) >= 0) return true;

            return false;

        }

        public static BlockRuleSet Build(IList<string> words)

        {

            var rules = new List<Rule>();

            if (words != null)

            {

                foreach (var w in words)

                {

                    string pat = (w ?? "").Trim();

                    if (pat.Length == 0) continue;

                    System.Text.RegularExpressions.Regex re = null;

                    if (LooksLikeRegex(pat))

                    {

                        try
                        {
                            re = new System.Text.RegularExpressions.Regex(
                                pat,
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                                TimeSpan.FromMilliseconds(100)); // 防灾难性回溯把 UI 线程拖死
                        }

                        catch { re = null; } // 非法正则回退纯文本包含匹配

                    }

                    rules.Add(new Rule { Re = re, Plain = pat });

                }

            }

            return new BlockRuleSet(rules);

        }



        public bool IsBlocked(string text)

        {

            if (string.IsNullOrEmpty(text)) return false;

            for (int i = 0; i < _rules.Count; i++)
            {
                var rule = _rules[i];
                if (rule.Re != null)
                {
                    try
                    {
                        if (rule.Re.IsMatch(text)) return true;
                    }
                    catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                    {
                        // 一条灾难性正则只处罚一次：禁用该规则并降级为字面量匹配，
                        // 否则每条弹幕都会再等 100ms，整批处理仍会卡死。
                        rule.Re = null;
                        InitLog.Write("block regex timeout, rule disabled: " + rule.Plain);
                    }
                }
                if (text.IndexOf(rule.Plain, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }

            return false;

        }

    }

}
