using System.Collections.Generic;
using System.Drawing;
using SimpleVideo;
using Xunit;

namespace SimpleVideo.Tests
{
    public class NewFeaturesTests
    {
        [Fact]
        public void Vod弹幕窗口内重复合并为乘N且跨窗口分开()
        {
            var src = new List<DanmakuItem>
            {
                new DanmakuItem { Time = 10.0, Text = "666", Color = 0xFFFFFF },
                new DanmakuItem { Time = 11.2, Text = "  666 ", Color = 0xFF0000 },
                new DanmakuItem { Time = 13.9, Text = "666", Color = 0x00FF00 },
                new DanmakuItem { Time = 14.5, Text = "666", Color = 0xFFFFFF }, // 距首条 4.5s > 4.0s，另起一条
                new DanmakuItem { Time = 12.0, Text = "哈哈", Color = 0xFFFFFF },
            };
            src.Sort((a, b) => a.Time.CompareTo(b.Time));

            var merged = DanmakuMerger.MergeVodItems(src, 4.0);
            Assert.Equal(3, merged.Count);
            Assert.Equal("666 ×3", merged[0].Text);
            Assert.Equal(10.0, merged[0].Time);
            Assert.Equal("哈哈", merged[1].Text);
            Assert.Equal("666", merged[2].Text);
            Assert.Equal(14.5, merged[2].Time);
        }

        [Fact]
        public void 直播弹幕正文提取忽略用户名前缀()
        {
            string key1 = DanmakuMerger.ExtractLiveCommentBody("小明：前方高能", out string raw1);
            string key2 = DanmakuMerger.ExtractLiveCommentBody("小红: 前方高能 ", out string raw2);
            Assert.Equal(key1, key2);
            Assert.Equal("前方高能", raw1);
            Assert.Equal("前方高能", raw2);
        }

        [Fact]
        public void 直播礼物解析能拆出基文本与数量()
        {
            var p1 = DanmakuMerger.ParseLiveGift("张三 投喂 小花花 ×3");
            var p2 = DanmakuMerger.ParseLiveGift("张三 投喂 小花花 x2");
            Assert.Equal(p1.Key, p2.Key);
            Assert.Equal("张三 投喂 小花花", p1.BaseText);
            Assert.Equal(3, p1.Count);
            Assert.Equal(2, p2.Count);
        }

        [Fact]
        public void 直播SC醒目留言可正确分类与提取()
        {
            string cat = LiveDanmakuMonitor.ClassifyLiveEntry("大佬：加油冲！", "super-chat-card", "<div class=\"super-chat\"></div>", "{}");
            Assert.Equal("sc", cat);

            var raw = new LiveChatRaw { data = "{\"uname\":\"大佬\",\"danmaku\":\"加油冲！\"}" };
            string txt = LiveDanmakuMonitor.ExtractLiveScContent(raw, "");
            Assert.Equal("大佬：加油冲！", txt);
        }

        [Fact]
        public void 窗口贴边磁吸在阈值内吸附且超阈值不动()
        {
            var work = new Rectangle(0, 0, 1920, 1040);
            var nearLeftTop = new Rectangle(10, 12, 800, 450);
            var snapped1 = WindowGeometryHelper.SnapToWorkArea(nearLeftTop, work, 14);
            Assert.Equal(0, snapped1.Left);
            Assert.Equal(0, snapped1.Top);
            Assert.Equal(800, snapped1.Width);
            Assert.Equal(450, snapped1.Height);

            var nearRightBottom = new Rectangle(1920 - 800 - 11, 1040 - 450 - 9, 800, 450);
            var snapped2 = WindowGeometryHelper.SnapToWorkArea(nearRightBottom, work, 14);
            Assert.Equal(1920, snapped2.Right);
            Assert.Equal(1040, snapped2.Bottom);

            var middle = new Rectangle(300, 200, 800, 450);
            var snapped3 = WindowGeometryHelper.SnapToWorkArea(middle, work, 14);
            Assert.Equal(middle, snapped3);
        }

        [Fact]
        public void 窗口缩放锁定16比9并保护最小尺寸()
        {
            int ncW = 16, ncH = 39;
            // 右侧拖拽到客户区宽 800 -> 客户区高应为 450
            var r = new Rectangle(100, 100, 800 + ncW, 600 + ncH);
            var fitted = WindowGeometryHelper.EnforceAspectRatio(r, WindowGeometryHelper.WMSZ_RIGHT, ncW, ncH);
            Assert.Equal(800, fitted.Width - ncW);
            Assert.Equal(450, fitted.Height - ncH);

            // 极小拖拽不低于 MinWinW / MinWinH
            var tiny = new Rectangle(100, 100, 100, 100);
            var fittedTiny = WindowGeometryHelper.EnforceAspectRatio(tiny, WindowGeometryHelper.WMSZ_BOTTOMRIGHT, ncW, ncH);
            Assert.True(fittedTiny.Width >= AppConfig.MinWinW);
            Assert.True(fittedTiny.Height >= AppConfig.MinWinH);
        }

        [Fact]
        public void 新配置字段与场景预设自动归一钳制()
        {
            var cfg = new AppConfig
            {
                danmaku = new DanmakuConfig
                {
                    opacity = 5,
                    font_scale = 300,
                    lanes = 99,
                    screen_index = -5,
                },
                presets = new List<ScenePreset>(),
            };
            AppConfig.Normalize(cfg);

            Assert.Equal(AppConfig.MinDmOpacity, cfg.danmaku.opacity);
            Assert.Equal(AppConfig.MaxDmFontScale, cfg.danmaku.font_scale);
            Assert.Equal(AppConfig.MaxDmLanes, cfg.danmaku.lanes);
            Assert.Equal(AppConfig.DefDmScreen, cfg.danmaku.screen_index);
            Assert.Equal(3, cfg.presets.Count);
            Assert.Equal("游戏攻略", cfg.presets[0].name);
            Assert.Equal("写码小窗", cfg.presets[1].name);
            Assert.Equal("默认全显", cfg.presets[2].name);
        }
    }
}
