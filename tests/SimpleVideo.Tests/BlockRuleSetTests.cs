using System.Collections.Generic;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// 屏蔽词规则集（P1-5 改写：纯文本词走 IndexOf、含正则元字符的词才编译 Regex）回归测试。
    /// 关键不变量：词表里写的「明文」必须能匹配明文；非法正则必须降级为明文包含，不能整条失效。
    /// </summary>
    public class BlockRuleSetTests
    {
        [Fact]
        public void 纯文本词_命中包含匹配()
        {
            var rs = BlockRuleSet.Build(new List<string> { "广告", "加群" });

            Assert.True(rs.IsBlocked("这是广告弹幕"));
            Assert.True(rs.IsBlocked("快加群一起来玩"));
            Assert.False(rs.IsBlocked("普通的一条弹幕"));
        }

        [Fact]
        public void 纯文本词_大小写不敏感()
        {
            var rs = BlockRuleSet.Build(new List<string> { "spam" });

            Assert.True(rs.IsBlocked("this is SPAM"));
            Assert.True(rs.IsBlocked("SpAm"));
        }

        [Fact]
        public void 含正则元字符的词_按正则匹配()
        {
            // "\\d+" 含 '\\' 与 '+' -> 走正则
            var rs = BlockRuleSet.Build(new List<string> { @"^\d+$" });

            Assert.True(rs.IsBlocked("12345"));
            Assert.False(rs.IsBlocked("12a45"));
        }

        [Fact]
        public void 非法正则_降级为明文包含匹配而不是整条失效()
        {
            // "[" 含元字符会尝试编译，但 "[ " 单独一个左括号是非法正则 -> 必须回退 IndexOf
            var rs = BlockRuleSet.Build(new List<string> { "[" });

            Assert.True(rs.IsBlocked("前面[后面"));
        }

        [Fact]
        public void 词表为空或null_不屏蔽任何内容()
        {
            Assert.False(BlockRuleSet.Build(null).IsBlocked("随便什么内容"));
            Assert.False(BlockRuleSet.Build(new List<string>()).IsBlocked("随便什么内容"));
            Assert.False(BlockRuleSet.Build(new List<string> { "", "   ", null }).IsBlocked("随便什么内容"));
        }

        [Fact]
        public void 词表条目两端空白被裁剪()
        {
            var rs = BlockRuleSet.Build(new List<string> { "  广告  " });

            Assert.True(rs.IsBlocked("有广告"));
        }

        [Fact]
        public void 待检文本为null或空_返回false()
        {
            var rs = BlockRuleSet.Build(new List<string> { "广告" });

            Assert.False(rs.IsBlocked(null));
            Assert.False(rs.IsBlocked(""));
        }

        [Fact]
        public void 多个词命中任意一个即屏蔽()
        {
            var rs = BlockRuleSet.Build(new List<string> { "广告", "加群", "代练" });

            Assert.True(rs.IsBlocked("代练上分"));
            Assert.True(rs.IsBlocked("广告位招租"));
            Assert.False(rs.IsBlocked("这片子真好看"));
        }

        [Fact]
        public void 灾难性正则_超时后降级而不是拖死调用方()
        {
            var rs = BlockRuleSet.Build(new List<string> { @"^(a+)+$" });
            var sw = System.Diagnostics.Stopwatch.StartNew();

            Assert.False(rs.IsBlocked(new string('a', 50000) + "!")); // 不应卡住，也不应抛异常
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000, "灾难性正则耗时 " + sw.ElapsedMilliseconds + "ms");
        }

        [Fact]
        public void 正则词大小写不敏感()
        {
            var rs = BlockRuleSet.Build(new List<string> { @"^spa[mM]$" });

            Assert.True(rs.IsBlocked("SPAM"));
            Assert.True(rs.IsBlocked("spam"));
        }
    }
}
