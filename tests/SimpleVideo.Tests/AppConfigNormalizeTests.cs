using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// AppConfig.Normalize 钳制 / 兜底回归测试。
    /// 覆盖：FIX-20260915m（hotkeys 为 null 时不能抛 NRE，否则整份配置被重置成默认值）
    /// 与 P1-5（屏蔽词条数/长度钳制）。
    /// </summary>
    public class AppConfigNormalizeTests
    {
        // ---------------- 快捷键表（FIX-20260915m） ----------------

        [Fact]
        public void hotkeys为null_不抛异常且补成空表()
        {
            var cfg = new AppConfig { hotkeys = null };

            AppConfig.Normalize(cfg);   // 修复前此处抛 NullReferenceException

            Assert.NotNull(cfg.hotkeys);
            Assert.Empty(cfg.hotkeys);
        }

        [Fact]
        public void hotkeys为空表_保持为空_不补默认值()
        {
            // 产品要求：用户可整表清空以禁用全部快捷键，不能被"兼容旧配置"逻辑又填回来
            var cfg = new AppConfig { hotkeys = new Dictionary<string, string>() };

            AppConfig.Normalize(cfg);

            Assert.Empty(cfg.hotkeys);
        }

        [Fact]
        public void hotkeys非空但缺键_补齐默认值()
        {
            var cfg = new AppConfig
            {
                hotkeys = new Dictionary<string, string> { { "volume_up", "up" } }
            };

            AppConfig.Normalize(cfg);

            Assert.Equal("up", cfg.hotkeys["volume_up"]);
            Assert.True(cfg.hotkeys.ContainsKey("volume_down"));
            Assert.True(cfg.hotkeys.ContainsKey("prev_episode"));
            Assert.True(cfg.hotkeys.ContainsKey("next_episode"));
            Assert.True(cfg.hotkeys.ContainsKey("toggle_maximize"));
            // v2026.9.20.2: release_mouse（接管鼠标）功能整体删除，补齐表里不该再有它
            Assert.False(cfg.hotkeys.ContainsKey("release_mouse"));
            Assert.Equal(5, cfg.hotkeys.Count);   // 只补这 5 个键，不多不少（曾经多一个 release_mouse）
        }

        [Fact]
        public void 历史残留的diagnostics与self_check与release_mouse键被清除()
        {
            var cfg = new AppConfig
            {
                hotkeys = new Dictionary<string, string>
                {
                    { "volume_up", "up" },
                    { "diagnostics", "F8" },
                    { "self_check", "F9" },
                    { "release_mouse", "\\" }      // 老 config.json 里确实有这个键
                }
            };

            AppConfig.Normalize(cfg);

            Assert.False(cfg.hotkeys.ContainsKey("diagnostics"));
            Assert.False(cfg.hotkeys.ContainsKey("self_check"));
            Assert.False(cfg.hotkeys.ContainsKey("release_mouse"));
        }

        [Fact]
        public void 默认配置_倍速加减快捷键默认为空且加减键解析不拆坏()
        {
            var cfg = new AppConfig();
            Assert.True(cfg.hotkeys.ContainsKey("speed_down"));
            Assert.True(cfg.hotkeys.ContainsKey("speed_up"));
            Assert.Equal("", cfg.hotkeys["speed_down"]);
            Assert.Equal("", cfg.hotkeys["speed_up"]);

            // 单键 "+"、"num+"、"num-" 不得被误判为带修饰键的组合键拆成空串
            Assert.False(HotkeyManager.SplitComboKey("+", out _, out _, out _, out _, out string b1));
            Assert.Equal("+", b1);
            Assert.False(HotkeyManager.SplitComboKey("num+", out _, out _, out _, out _, out string b2));
            Assert.Equal("num+", b2);
            Assert.False(HotkeyManager.SplitComboKey("num-", out _, out _, out _, out _, out string b3));
            Assert.Equal("num-", b3);

            // 组合键 "ctrl++"、"ctrl+num+" 应剥离 ctrl 并保留尾部基准键
            Assert.True(HotkeyManager.SplitComboKey("ctrl++", out bool c1, out _, out _, out _, out string b4));
            Assert.True(c1);
            Assert.Equal("+", b4);
            Assert.True(HotkeyManager.SplitComboKey("ctrl+num+", out bool c2, out _, out _, out _, out string b5));
            Assert.True(c2);
            Assert.Equal("num+", b5);
        }

        // ---------------- 几何 / 透明度 / 挖空 ----------------

        [Fact]
        public void geometry为null或长度不为4_回退默认值()
        {
            var a = new AppConfig { geometry = null };
            AppConfig.Normalize(a);
            Assert.Equal(new[] { 40, 40, 1280, 720 }, a.geometry);

            var b = new AppConfig { geometry = new[] { 1, 2, 3 } };
            AppConfig.Normalize(b);
            Assert.Equal(new[] { 40, 40, 1280, 720 }, b.geometry);
        }

        [Fact]
        public void geometry宽高过小_回退默认宽高()
        {
            var cfg = new AppConfig { geometry = new[] { 100, 200, 200, 100 } };

            AppConfig.Normalize(cfg);

            Assert.Equal(100, cfg.geometry[0]);   // 位置保留
            Assert.Equal(200, cfg.geometry[1]);
            Assert.Equal(1280, cfg.geometry[2]);  // 宽 < 300 -> 1280
            Assert.Equal(720, cfg.geometry[3]);   // 高 < 200 -> 720
        }

        [Theory]
        [InlineData(0, 20)]
        [InlineData(19, 20)]
        [InlineData(20, 20)]
        [InlineData(80, 80)]
        [InlineData(100, 100)]
        [InlineData(101, 100)]
        [InlineData(999, 100)]
        public void opacity被钳制到20到100(int input, int expected)
        {
            var cfg = new AppConfig { opacity = input };

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.opacity);
        }

        [Theory]
        [InlineData(-10, 0)]
        [InlineData(0, 0)]
        [InlineData(120, 120)]
        [InlineData(500, 500)]
        [InlineData(501, 500)]
        public void mouse_hole_radius被钳制到0到500(int input, int expected)
        {
            var cfg = new AppConfig { mouse_hole_radius = input };

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.mouse_hole_radius);
        }

        [Theory]
        [InlineData(0, 500)]
        [InlineData(-5, 500)]
        [InlineData(50, 100)]
        [InlineData(500, 500)]
        [InlineData(3000, 3000)]
        [InlineData(9999, 3000)]
        public void toast_duration被钳制(int input, int expected)
        {
            var cfg = new AppConfig { toast_duration = input };

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.toast_duration);
        }

        [Theory]
        [InlineData(-5, 0)]
        [InlineData(1000, 1000)]
        [InlineData(600000, 600000)]
        [InlineData(999999, 600000)]
        public void toolbar_hide_ms被钳制(int input, int expected)
        {
            var cfg = new AppConfig { toolbar_hide_ms = input };

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.toolbar_hide_ms);
        }

        // ---------------- 调试开关 ----------------

        [Theory]
        [InlineData(-1, 0)]
        [InlineData(0, 0)]
        [InlineData(4, 4)]
        [InlineData(99, 4)]
        public void debug_level被钳制到0到4(int input, int expected)
        {
            var cfg = new AppConfig { debug_level = input };

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.debug_level);
        }

        [Fact]
        public void debug_cats为负_归零()
        {
            var cfg = new AppConfig { debug_cats = -1 };

            AppConfig.Normalize(cfg);

            Assert.Equal(0, cfg.debug_cats);
        }

        // ---------------- 弹幕配置 ----------------

        [Fact]
        public void danmaku为null_补默认实例()
        {
            var cfg = new AppConfig { danmaku = null, live_danmaku = null };

            AppConfig.Normalize(cfg);

            Assert.NotNull(cfg.danmaku);
            Assert.NotNull(cfg.live_danmaku);
        }

        [Theory]
        [InlineData("top", "top")]
        [InlineData("middle", "middle")]
        [InlineData("bottom", "bottom")]
        [InlineData("left", "top")]
        [InlineData("", "top")]
        [InlineData(null, "top")]
        public void danmaku位置非法_回退top(string input, string expected)
        {
            var cfg = new AppConfig();
            cfg.danmaku.position = input;

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.danmaku.position);
        }

        [Theory]
        [InlineData(0, 8)]
        [InlineData(-3, 8)]
        [InlineData(1, 5)]
        [InlineData(5, 5)]
        [InlineData(8, 8)]
        [InlineData(15, 15)]
        [InlineData(99, 15)]
        public void danmaku时长被钳制到5到15(int input, int expected)
        {
            var cfg = new AppConfig();
            cfg.danmaku.duration = input;

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.danmaku.duration);
        }

        [Theory]
        [InlineData(0, 30)]
        [InlineData(1, 20)]
        [InlineData(20, 20)]
        [InlineData(30, 30)]
        [InlineData(99, 99)]
        [InlineData(150, 100)]
        public void danmaku最大条数被钳制到20到100(int input, int expected)
        {
            var cfg = new AppConfig();
            cfg.danmaku.max_count = input;

            AppConfig.Normalize(cfg);

            Assert.Equal(expected, cfg.danmaku.max_count);
        }

        [Fact]
        public void 直播弹幕独立钳制_与主弹幕互不影响()
        {
            var cfg = new AppConfig();
            cfg.danmaku.duration = 8;
            cfg.live_danmaku.duration = 99;

            AppConfig.Normalize(cfg);

            Assert.Equal(8, cfg.danmaku.duration);
            Assert.Equal(15, cfg.live_danmaku.duration);
        }

        // ---------------- 屏蔽词钳制（P1-5） ----------------

        [Fact]
        public void ClampBlockWords_去空去重裁空白()
        {
            var res = AppConfig.ClampBlockWords(
                new List<string> { " a ", "a", "", "   ", null, "b" });

            Assert.Equal(new[] { "a", "b" }, res);
        }

        [Fact]
        public void ClampBlockWords_超长条目被丢弃()
        {
            var tooLong = new string('x', 201);
            var exact = new string('y', 200);

            var res = AppConfig.ClampBlockWords(new List<string> { tooLong, exact });

            Assert.Single(res);
            Assert.Equal(exact, res[0]);
        }

        [Fact]
        public void ClampBlockWords_条数上限200()
        {
            var words = Enumerable.Range(0, 250).Select(i => "w" + i).ToList();

            var res = AppConfig.ClampBlockWords(words);

            Assert.Equal(200, res.Count);
            Assert.Equal("w0", res[0]);
            Assert.Equal("w199", res[199]);
        }

        [Fact]
        public void ClampBlockWords_null_返回空表()
        {
            Assert.NotNull(AppConfig.ClampBlockWords(null));
            Assert.Empty(AppConfig.ClampBlockWords(null));
        }

        [Fact]
        public void Normalize会同时钳制主弹幕与直播弹幕的屏蔽词()
        {
            var cfg = new AppConfig();
            cfg.danmaku.block_words = Enumerable.Range(0, 250).Select(i => "a" + i).ToList();
            cfg.live_danmaku.block_words = new List<string> { " ", null, "keep" };

            AppConfig.Normalize(cfg);

            Assert.Equal(200, cfg.danmaku.block_words.Count);
            Assert.Equal(new[] { "keep" }, cfg.live_danmaku.block_words);
        }

        // ---------------- 音频分域映射 & 热键长按去重 ----------------

        [Fact]
        public void Normalize_audio_sink_ids为null时初始化为空表()
        {
            var cfg = new AppConfig { audio_sink_ids = null };
            AppConfig.Normalize(cfg);
            Assert.NotNull(cfg.audio_sink_ids);
        }

        [Fact]
        public void ResolveAudioSinkId_不同origin隔离互不覆盖()
        {
            var cfg = new AppConfig
            {
                audio_sink_id = "id-www",
                audio_sink_name = "VoiceMeeter",
                audio_sink_ids = new Dictionary<string, string>
                {
                    ["https://www.bilibili.com"] = "id-www",
                    ["https://search.bilibili.com"] = "id-search"
                }
            };

            Assert.Equal("id-www", MainForm.ResolveAudioSinkId(cfg, "https://www.bilibili.com"));
            Assert.Equal("id-search", MainForm.ResolveAudioSinkId(cfg, "https://search.bilibili.com"));
            // 尚未映射过的子域返回空串等待枚举按名对齐，绝不拿其它域盐值乱塞
            Assert.Equal("", MainForm.ResolveAudioSinkId(cfg, "https://live.bilibili.com"));
        }

        [Fact]
        public void ResolveAudioSinkId_老配置无分域表时兼容回退顶层id()
        {
            var cfg = new AppConfig
            {
                audio_sink_id = "legacy-id",
                audio_sink_name = "VoiceMeeter",
                audio_sink_ids = new Dictionary<string, string>()
            };

            Assert.Equal("legacy-id", MainForm.ResolveAudioSinkId(cfg, "https://www.bilibili.com"));
        }

        [Fact]
        public void IsKbAutoRepeatAt_吞键不刷新时间戳_丢KEYUP后满2秒自动解锁()
        {
            using var hm = new HotkeyManager(new Dictionary<string, string>());
            const uint vk = 0x41;

            Assert.False(hm.IsKbAutoRepeatAt(vk, 1000)); // 首次按下
            Assert.True(hm.IsKbAutoRepeatAt(vk, 1500));  // 500ms 重复：吞掉且不刷新戳
            Assert.True(hm.IsKbAutoRepeatAt(vk, 2500));  // 1500ms 重复：吞掉且不刷新戳
            Assert.False(hm.IsKbAutoRepeatAt(vk, 3001)); // 距首按已 >2000ms：自动解锁

            hm.NoteKbUp(vk);
            Assert.False(hm.IsKbAutoRepeatAt(vk, 3050)); // KEYUP 后立即放行
        }
    }
}
