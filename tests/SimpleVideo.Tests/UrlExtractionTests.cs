using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// URL 提取（BV 号 / av 号 / 分P / 直播间号 / 番剧 ss&amp;ep）回归测试。
    /// 这些函数决定「当前在放哪个视频、第几 P」——算错会拉错弹幕、断点续播串集。
    /// </summary>
    public class UrlExtractionTests
    {
        // ---------------- BV 号 ----------------

        [Theory]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", "BV1xx411c7mD")]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD?p=2", "BV1xx411c7mD")]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD/?spm_id_from=333.999", "BV1xx411c7mD")]
        [InlineData("BV1xx411c7mD", "BV1xx411c7mD")]
        public void ExtractBvid_常见形态(string url, string expected)
        {
            Assert.Equal(expected, DanmakuService.ExtractBvid(url));
        }

        [Theory]
        [InlineData("https://www.bilibili.com/")]
        [InlineData("https://www.bilibili.com/video/av12345")]
        [InlineData("https://live.bilibili.com/21452505")]
        [InlineData("")]
        [InlineData(null)]
        public void ExtractBvid_非BV链接返回null(string url)
        {
            Assert.Null(DanmakuService.ExtractBvid(url));
        }

        // ---------------- av 号 ----------------

        [Theory]
        [InlineData("https://www.bilibili.com/video/av12345", "12345")]
        [InlineData("https://www.bilibili.com/video/AV98765?p=3", "98765")]
        public void ExtractAid_常见形态(string url, string expected)
        {
            Assert.Equal(expected, DanmakuService.ExtractAid(url));
        }

        [Fact]
        public void ExtractAid_非av链接返回null()
        {
            Assert.Null(DanmakuService.ExtractAid("https://www.bilibili.com/video/BV1xx411c7mD"));
        }

        // ---------------- 分P ----------------

        [Theory]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD?p=3", "3")]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD&p=12", "12")]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD/?p=100", "100")]
        public void ExtractPage_带p参数(string url, string expected)
        {
            Assert.Equal(expected, DanmakuService.ExtractPage(url));
        }

        [Theory]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD")]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD?spm_id_from=1")]
        [InlineData(null)]
        public void ExtractPage_无p参数返回null(string url)
        {
            Assert.Null(DanmakuService.ExtractPage(url));
        }

        [Fact]
        public void ExtractPage_p参数误匹配_spm里的p不算()
        {
            // "spm_id_from" 里含字母 p，但不是分P参数；正则要求 [?&]p= 前缀
            Assert.Null(DanmakuService.ExtractPage("https://www.bilibili.com/video/BV1xx411c7mD?spm_id_from=333.9"));
        }

        // ---------------- 直播间号 ----------------

        [Theory]
        [InlineData("https://live.bilibili.com/21452505", "21452505")]
        [InlineData("https://live.bilibili.com/21452505?visit_id=abc", "21452505")]
        [InlineData("https://live.bilibili.com/h5/21452505", "21452505")]
        [InlineData("https://live.bilibili.com/blanc/21452505", "21452505")]
        public void ExtractLiveRoomId_常见形态(string url, string expected)
        {
            Assert.Equal(expected, DanmakuService.ExtractLiveRoomId(url));
        }

        [Fact]
        public void ExtractLiveRoomId_room_id参数形式()
        {
            Assert.Equal("123456", DanmakuService.ExtractLiveRoomId("https://www.bilibili.com/?room_id=123456"));
        }

        [Theory]
        [InlineData("https://www.bilibili.com/video/BV1xx411c7mD")]
        [InlineData("https://www.bilibili.com/bangumi/play/ss28747")]
        [InlineData("")]
        [InlineData(null)]
        public void ExtractLiveRoomId_非直播返回null(string url)
        {
            Assert.Null(DanmakuService.ExtractLiveRoomId(url));
        }

        [Fact]
        public void IsLiveUrl_与ExtractLiveRoomId一致()
        {
            Assert.True(DanmakuService.IsLiveUrl("https://live.bilibili.com/21452505"));
            Assert.False(DanmakuService.IsLiveUrl("https://www.bilibili.com/video/BV1xx411c7mD"));
            Assert.False(DanmakuService.IsLiveUrl(null));
        }

        // ---------------- 番剧 ----------------

        [Fact]
        public void ExtractBangumiSeasonId_ss形式()
        {
            Assert.Equal("28747", DanmakuService.ExtractBangumiSeasonId("https://www.bilibili.com/bangumi/play/ss28747"));
        }

        [Fact]
        public void ExtractBangumiSeasonId_season_id参数()
        {
            Assert.Equal("28747", DanmakuService.ExtractBangumiSeasonId("https://www.bilibili.com/bangumi/play?season_id=28747"));
        }

        [Fact]
        public void ExtractBangumiEpId_ep形式()
        {
            Assert.Equal("123456", DanmakuService.ExtractBangumiEpId("https://www.bilibili.com/bangumi/play/ep123456"));
        }

        [Fact]
        public void ExtractBangumiEpId_ep_id参数()
        {
            Assert.Equal("123456", DanmakuService.ExtractBangumiEpId("https://www.bilibili.com/bangumi/play?ep_id=123456"));
        }

        [Fact]
        public void 番剧链接同时含ss与ep时_互不串号()
        {
            // ss 正则只认 ss\d+，ep 正则只认 ep\d+、不会被 ss 误匹配
            const string url = "https://www.bilibili.com/bangumi/play/ss28747";
            Assert.Null(DanmakuService.ExtractBangumiEpId(url));

            const string url2 = "https://www.bilibili.com/bangumi/play/ep123456";
            Assert.Null(DanmakuService.ExtractBangumiSeasonId(url2));
        }

        // ---------------- 收藏夹链接净化与结构化匹配 ----------------

        [Fact]
        public void CleanBookmarkUrl_剥离B站追踪参数并保留分P与时间()
        {
            string dirty = "https://www.bilibili.com/video/BV1rY411j7Lu/?spm_id_from=333.337.search-card.all.click&vd_source=abc123&p=3&t=42";
            string clean = MainForm.CleanBookmarkUrl(dirty);
            Assert.Equal("https://www.bilibili.com/video/BV1rY411j7Lu/?p=3&t=42", clean);

            string dirtyNoKeep = "https://www.bilibili.com/video/BV1rY411j7Lu/?spm_id_from=333.337&vd_source=xyz";
            Assert.Equal("https://www.bilibili.com/video/BV1rY411j7Lu/", MainForm.CleanBookmarkUrl(dirtyNoKeep));

            Assert.Null(MainForm.CleanBookmarkUrl("javascript:alert(1)"));
        }

        [Fact]
        public void BuildBookmarkMatchKey_支持视频分P_番剧与直播间带参数匹配()
        {
            Assert.Equal(
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/video/BV1rY411j7Lu/?p=2&spm_id_from=a"),
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/video/BV1rY411j7Lu/?p=2&vd_source=b"));
            Assert.NotEqual(
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/video/BV1rY411j7Lu/?p=1"),
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/video/BV1rY411j7Lu/?p=2"));
            Assert.Equal(
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/bangumi/play/ep123456?from_spmid=x"),
                MainForm.BuildBookmarkMatchKey("https://www.bilibili.com/bangumi/play/ep123456"));
            Assert.Equal(
                MainForm.BuildBookmarkMatchKey("https://live.bilibili.com/21452505?visit_id=123"),
                MainForm.BuildBookmarkMatchKey("https://live.bilibili.com/21452505"));
        }
    }
}
