using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// seg.so（protobuf）弹幕解析回归测试。
    /// 重点覆盖 FIX-20260915m：protobuf 第 5 字段（color）「缺失」与「显式 0（黑）」必须区分开 ——
    /// 两者都等于 0，若不区分，黑色弹幕会被当成「未指定颜色」渲染成白色。
    /// </summary>
    public class DanmakuParseTests
    {
        // ---------------- protobuf 最小写入器 ----------------

        private static byte[] Varint(long value)
        {
            var buf = new List<byte>();
            ulong u = (ulong)value;
            while (u >= 0x80) { buf.Add((byte)(u | 0x80)); u >>= 7; }
            buf.Add((byte)u);
            return buf.ToArray();
        }

        private static byte[] VarintField(int field, long value)
        {
            var buf = new List<byte> { (byte)((field << 3) | 0) };
            buf.AddRange(Varint(value));
            return buf.ToArray();
        }

        private static byte[] BytesField(int field, byte[] payload)
        {
            var buf = new List<byte> { (byte)((field << 3) | 2) };
            buf.AddRange(Varint(payload.Length));
            buf.AddRange(payload);
            return buf.ToArray();
        }

        /// <summary>构造一个 seg.so 元素（外层 field 1 包裹），内部字段按需追加。</summary>
        private static byte[] SegElement(string text, long progressMs,
            int? mode = null, long? color = null, long? weight = null)
        {
            var inner = new List<byte>();
            inner.AddRange(VarintField(2, progressMs));                       // progress
            if (text != null) inner.AddRange(BytesField(7, Encoding.UTF8.GetBytes(text))); // content
            if (mode.HasValue) inner.AddRange(VarintField(3, mode.Value));    // mode
            if (color.HasValue) inner.AddRange(VarintField(5, color.Value));  // color
            if (weight.HasValue) inner.AddRange(VarintField(9, weight.Value));// weight
            return BytesField(1, inner.ToArray());
        }

        private static byte[] Seg(params byte[][] elements)
        {
            var all = new List<byte>();
            foreach (var e in elements) all.AddRange(e);
            return all.ToArray();
        }

        private static byte[] Deflate(byte[] raw)
        {
            using (var ms = new MemoryStream())
            {
                using (var df = new DeflateStream(ms, CompressionMode.Compress, true))
                    df.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
        }

        // ---------------- 正常解析 ----------------

        [Fact]
        public void ParseSegBytes_解析单条_字段齐全()
        {
            var bytes = Seg(SegElement("hello world", 1500, mode: 1, color: 16777215, weight: 5));

            var list = DanmakuService.ParseSegBytes(bytes);

            Assert.NotNull(list);
            Assert.Single(list);
            Assert.Equal("hello world", list[0].Text);
            Assert.Equal(1.5, list[0].Time, 3);          // 1500ms -> 1.5s
            Assert.Equal(1, list[0].Mode);
            Assert.Equal(5, list[0].Weight);
            Assert.NotNull(list[0].Color);
            Assert.Equal((uint)16777215, list[0].Color.Value);
        }

        [Fact]
        public void ParseSegBytes_解析多条_保持顺序()
        {
            var bytes = Seg(
                SegElement("first", 1000, mode: 1, color: 16777215),
                SegElement("second", 2000, mode: 1, color: 16777215),
                SegElement("third", 3000, mode: 1, color: 16777215));

            var list = DanmakuService.ParseSegBytes(bytes);

            Assert.Equal(3, list.Count);
            Assert.Equal(new[] { "first", "second", "third" }, new[] { list[0].Text, list[1].Text, list[2].Text });
            Assert.Equal(1.0, list[0].Time, 3);
            Assert.Equal(3.0, list[2].Time, 3);
        }

        [Fact]
        public void ParseSegBytes_Deflate压缩输入_可正常解压解析()
        {
            // 真实网络返回的 seg.so 是 Deflate 压缩的 protobuf
            var raw = Seg(SegElement("deflated payload", 3000, mode: 1, color: 16711680));

            var list = DanmakuService.ParseSegBytes(Deflate(raw));

            Assert.Single(list);
            Assert.Equal("deflated payload", list[0].Text);
            Assert.Equal(3.0, list[0].Time, 3);
            Assert.Equal((uint)16711680, list[0].Color.Value);
        }

        [Fact]
        public void ParseSegBytes_文本两端空白被裁剪()
        {
            var list = DanmakuService.ParseSegBytes(Seg(SegElement("  trimmed  ", 1000, mode: 1)));

            Assert.Single(list);
            Assert.Equal("trimmed", list[0].Text);
        }

        // ---------------- FIX-20260915m 颜色回归 ----------------

        [Fact]
        public void ParseSegBytes_颜色字段缺失_Color为null()
        {
            // 没有 field 5：源数据未指定颜色 -> 交给渲染层决定默认色
            var list = DanmakuService.ParseSegBytes(Seg(SegElement("no color field", 2000, mode: 1)));

            Assert.Single(list);
            Assert.Null(list[0].Color);
        }

        [Fact]
        public void ParseSegBytes_颜色字段显式的0_Color为0而不是null()
        {
            // 黑色弹幕的 color 数值就是 0。若与「字段缺失」混为一谈，黑色弹幕会被渲染成白色。
            var list = DanmakuService.ParseSegBytes(Seg(SegElement("black danmaku", 2500, mode: 1, color: 0)));

            Assert.Single(list);
            Assert.NotNull(list[0].Color);
            Assert.Equal((uint)0, list[0].Color.Value);
        }

        // ---------------- 异常 / 边界输入 ----------------

        [Fact]
        public void ParseSegBytes_null_返回null()
        {
            Assert.Null(DanmakuService.ParseSegBytes(null));
        }

        [Fact]
        public void ParseSegBytes_长度不足4字节_返回null()
        {
            Assert.Null(DanmakuService.ParseSegBytes(new byte[0]));
            Assert.Null(DanmakuService.ParseSegBytes(new byte[] { 0x0A, 0x01, 0x02 }));
        }

        [Fact]
        public void ParseSegBytes_乱码输入_返回空列表且不抛异常()
        {
            var list = DanmakuService.ParseSegBytes(new byte[] { 0xFF, 0xFE, 0xFD, 0xFC, 0xFB });

            Assert.NotNull(list);
            Assert.Empty(list);
        }

        [Fact]
        public void ParseSegBytes_元素缺少content字段_被跳过()
        {
            // 只有 progress、没有 content -> 不构成有效弹幕
            var list = DanmakuService.ParseSegBytes(Seg(SegElement(null, 1000, mode: 1)));

            Assert.NotNull(list);
            Assert.Empty(list);
        }

        [Fact]
        public void CachePut与CacheGet_命中缓存时同步恢复LastCid()
        {
            string key = "BV1testCacheCid_p1";
            long expectedCid = 9876543210L;
            DanmakuService.CachePut(key, new List<DanmakuItem>
            {
                new DanmakuItem { Time = 1.0, Text = "cached dm" }
            }, expectedCid);

            // 模拟中途回首页或切过其它视频导致 LastCid 改变
            DanmakuService.LastCid = 0;

            var hit = DanmakuService.CacheGet(key);

            Assert.NotNull(hit);
            Assert.Single(hit);
            Assert.Equal(expectedCid, DanmakuService.LastCid);
        }
    }
}
