using System;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// 断点续播存储回归测试（纯内存路径，不调用 FlushIfDue，因此不落盘）。
    /// 重点覆盖 LRU 淘汰窗口：容量满后必须淘汰「最久未更新」的条目，而不是随机条目。
    /// </summary>
    public class ResumeStoreTests
    {
        /// <summary>每个测试用独立前缀，避免共享静态状态互相干扰。</summary>
        private static string K(string suffix) =>
            "test-" + Guid.NewGuid().ToString("N") + "-" + suffix;

        [Fact]
        public void Set后Get能取回()
        {
            string key = K("basic");

            ResumeStore.Set(key, 42);

            Assert.Equal(42, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void 未记录的键返回0()
        {
            Assert.Equal(0, ResumeStore.Get(K("missing")), 3);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Get空键返回0(string key)
        {
            Assert.Equal(0, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void 时长不足3秒不记录()
        {
            // 刚点开就关掉的视频不该产生断点
            string key = K("tooshort");

            ResumeStore.Set(key, 2.9);

            Assert.Equal(0, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void 时长超过36000秒不记录()
        {
            string key = K("toolong");

            ResumeStore.Set(key, 40000);

            Assert.Equal(0, ResumeStore.Get(key), 3);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Set空键被忽略(string key)
        {
            ResumeStore.Set(key, 120);   // 不应抛异常
        }

        [Fact]
        public void 变化不足1秒不更新()
        {
            string key = K("smalldelta");
            ResumeStore.Set(key, 100);

            ResumeStore.Set(key, 100.5);   // 差值 0.5s < 1s -> 保持旧值，减少写盘

            Assert.Equal(100, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void 变化超过1秒会更新()
        {
            string key = K("bigdelta");
            ResumeStore.Set(key, 100);

            ResumeStore.Set(key, 105);

            Assert.Equal(105, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void Clear后返回0()
        {
            string key = K("clear");
            ResumeStore.Set(key, 120);

            ResumeStore.Clear(key);

            Assert.Equal(0, ResumeStore.Get(key), 3);
        }

        [Fact]
        public void Clear未知键不抛异常()
        {
            ResumeStore.Clear(K("clear-missing"));
        }

        [Fact]
        public void 超出容量时淘汰最旧的条目()
        {
            string prefix = K("lru");

            // 塞满至容量上限
            for (int i = 0; i < ResumeStore.MaxEntries; i++)
                ResumeStore.Set(prefix + i, 100 + i);

            // 再塞一条：总量超 1，必须淘汰「最久未更新」的一条。
            // 无论测试前静态表里已有多少条（它们都更旧，会先被淘汰），
            // prefix+0 是本批最早写入的，必定是本次被挤掉的那一条。
            ResumeStore.Set(prefix + "overflow", 999);

            Assert.Equal(0, ResumeStore.Get(prefix + "0"), 3);
            // 次旧的仍在
            Assert.Equal(101, ResumeStore.Get(prefix + "1"), 3);
            Assert.Equal(999, ResumeStore.Get(prefix + "overflow"), 3);
        }

        [Fact]
        public void 重新Set会刷新LRU位置_不再被优先淘汰()
        {
            string prefix = K("lru-touch");
            for (int i = 0; i < ResumeStore.MaxEntries; i++)
                ResumeStore.Set(prefix + i, 100 + i);

            // 把最早的 kv 重新写一次（值变化 >1s），它应被移到队尾、不再是最旧的
            ResumeStore.Set(prefix + "0", 500);

            // 再塞一条触发淘汰：被淘汰的应是 prefix+1（此时最旧）
            ResumeStore.Set(prefix + "overflow2", 999);

            Assert.Equal(500, ResumeStore.Get(prefix + "0"), 3);
            Assert.Equal(0, ResumeStore.Get(prefix + "1"), 3);
        }
    }
}
