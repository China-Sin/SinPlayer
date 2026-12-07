using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// 直播弹幕噪音过滤 / 分类 / 发送者清洗回归测试。
    /// 直播 DOM 抓取会把大量非弹幕文本（进入提示、点赞、分享、HTML 片段）当弹幕取回，
    /// 这里若不拦住，投屏层会刷满垃圾。
    /// </summary>
    public class LiveDanmakuMonitorTests
    {
        // ---------------- IsLiveNoise ----------------

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void 空文本算噪音(string txt)
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise(txt, "", ""));
        }

        [Fact]
        public void 正常弹幕不算噪音()
        {
            Assert.False(LiveDanmakuMonitor.IsLiveNoise("这个操作太秀了", "", ""));
            Assert.False(LiveDanmakuMonitor.IsLiveNoise("主播加油", "", ""));
        }

        [Theory]
        [InlineData("分享")]
        [InlineData("点赞")]
        [InlineData("的个人空间")]
        [InlineData("正在玩命加载…")]
        [InlineData("粉丝团人数 1234")]
        [InlineData("人在投喂 飞机")]
        [InlineData("关注主播即可加入粉丝团...")]
        public void 已知噪音文本被过滤(string txt)
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise(txt, "", ""));
        }

        [Fact]
        public void 含HTML标签的文本被过滤()
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise("a<b>c", "", ""));
            Assert.True(LiveDanmakuMonitor.IsLiveNoise("<div class=\"x\">", "", ""));
            Assert.True(LiveDanmakuMonitor.IsLiveNoise("id=123", "", ""));
            Assert.True(LiveDanmakuMonitor.IsLiveNoise("class=brush-prompt", "", ""));
        }

        [Theory]
        [InlineData("bg-no-repeat")]
        [InlineData("data-v-1a2b3c")]
        [InlineData("all-guide-cards")]
        [InlineData("welcome-item-video")]
        [InlineData("fansmedal-popover")]
        public void 已知噪音关键字被过滤(string txt)
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise(txt, "", ""));
        }

        [Fact]
        public void 单个冒号算噪音()
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise("：", "", ""));
        }

        [Fact]
        public void 空输入不抛异常()
        {
            Assert.True(LiveDanmakuMonitor.IsLiveNoise(null, null, null));
        }

        // ---------------- ClassifyLiveEntry ----------------

        [Theory]
        [InlineData("小明 送出 1 个礼物")]
        [InlineData("小明 赠送 火箭")]
        [InlineData("小明 投喂 电池")]
        [InlineData("小明 送出了 礼物")]
        public void 送礼类归为gift(string txt)
        {
            Assert.Equal("gift", LiveDanmakuMonitor.ClassifyLiveEntry(txt, "", "", null));
        }

        [Theory]
        [InlineData("小明 进入直播间")]
        [InlineData("小明 光临直播间")]
        [InlineData("小明 关注了主播")]
        [InlineData("小明 分享了直播间")]
        [InlineData("小明 为主播点赞了")]
        public void 系统提示类归为sys(string txt)
        {
            Assert.Equal("sys", LiveDanmakuMonitor.ClassifyLiveEntry(txt, "", "", null));
        }

        [Theory]
        [InlineData("这个操作太秀了")]
        [InlineData("主播加油啊")]
        [InlineData("666")]
        public void 普通聊天归为comment(string txt)
        {
            Assert.Equal("comment", LiveDanmakuMonitor.ClassifyLiveEntry(txt, "", "", null));
        }

        [Fact]
        public void brush_prompt容器内的进入提示归为sys()
        {
            Assert.Equal("sys", LiveDanmakuMonitor.ClassifyLiveEntry("小明 进入", "brush-prompt", "", null));
        }

        [Fact]
        public void brush_prompt容器内的普通聊天仍是comment()
        {
            Assert.Equal("comment", LiveDanmakuMonitor.ClassifyLiveEntry("好看", "brush-prompt", "", null));
        }

        // ---------------- CleanUserId ----------------

        [Fact]
        public void CleanUserId_去掉首尾冒号与空白()
        {
            Assert.Equal("张三", LiveDanmakuMonitor.CleanUserId("  ：张三：  "));
            Assert.Equal("张三", LiveDanmakuMonitor.CleanUserId(":张三:"));
        }

        [Fact]
        public void CleanUserId_姓名后跟数字ID_取姓名()
        {
            // "张三 12345678" -> 从后往前找第一个非纯数字片段
            Assert.Equal("张三", LiveDanmakuMonitor.CleanUserId("张三 12345678"));
        }

        [Fact]
        public void CleanUserId_全是数字_保留最后一个()
        {
            Assert.Equal("12345678", LiveDanmakuMonitor.CleanUserId("12345678"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void CleanUserId_空输入返回空串(string u)
        {
            Assert.Equal("", LiveDanmakuMonitor.CleanUserId(u));
        }

        // ---------------- ExtractLiveUserContent ----------------

        [Fact]
        public void ExtractLiveUserContent_优先取data里的uname与danmaku()
        {
            var raw = new LiveChatRaw
            {
                type = "DANMU_MSG",
                data = "{\"uname\":\"小明\",\"danmaku\":\"你好世界\"}"
            };

            Assert.Equal("小明：你好世界", LiveDanmakuMonitor.ExtractLiveUserContent(raw, "fallback"));
        }

        [Fact]
        public void ExtractLiveUserContent_无data时回落html的data属性()
        {
            var raw = new LiveChatRaw
            {
                type = "DANMU_MSG",
                html = "<div data-uname=\"小红\" data-danmaku=\"早上好\"></div>"
            };

            Assert.Equal("小红：早上好", LiveDanmakuMonitor.ExtractLiveUserContent(raw, "fallback"));
        }

        [Fact]
        public void ExtractLiveUserContent_回落纯文本冒号格式()
        {
            var raw = new LiveChatRaw { type = "DANMU_MSG" };

            Assert.Equal("小刚：晚上好", LiveDanmakuMonitor.ExtractLiveUserContent(raw, "小刚：晚上好"));
        }
    }
}
