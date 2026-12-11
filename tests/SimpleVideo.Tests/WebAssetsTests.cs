using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SimpleVideo;
using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// 页面侧静态模板（web\*.css / *.html，嵌入资源）的看门狗测试。
    ///
    /// 三件事：
    ///  1) 资源真的被编进去了（csproj 的 EmbeddedResource glob 一改就会在这里爆）；
    ///  2) 渲染结果与金样逐字符一致（金样 = 2026-09-20 把 CSS/HTML 搬出 C# 字符串那一刻的输出，
    ///     搬运本身的等价性由离线机械比对证明，金样负责守住「以后改坏」）；
    ///  3) 模板声明的占位符和代码提供的占位符一一对上（WebAssets.Render 本身也是缺一个就抛，
    ///     这里在编译期之后、运行期之前先把这个问题拦掉）。
    /// </summary>
    public class WebAssetsTests
    {
        private static readonly string[] AllAssets =
        {
            "theme.css",
            "dlg-add-label.html",
            "dlg-delete.html",
            "more-menu.html",
            "dlg-danmaku.html",
            "dlg-live-danmaku.html",
            "dlg-hotkey.html",
            "toolbar-fav.html",
            "fav-item.html",
            "fav-icon-img.html",
            "fav-icon-letter.html",
            "toolbar-empty.html",
            "toolbar.html",
            "hotkey-row.html",
            "dlg-audio.html",
            "dlg-fav.html",
        };

        // 每个资产搬出时的字符数（金样一致性之外的第二道「内容没被截断」哨兵）
        // 2026-10-10 加「输出设备」：more-menu.html 多一行入口、theme.css 多一组 .sv-audio-* 样式、
        // 新增 audio-device-row.html 与 dlg-audio.html（弹窗版）。这两个数与金样一起随模板改动更新过。
        private static readonly Dictionary<string, int> ExpectedChars = new Dictionary<string, int>
        {
            ["theme.css"] = 22851,
            ["dlg-add-label.html"] = 812,
            ["dlg-delete.html"] = 479,
            ["more-menu.html"] = 9415,
            ["dlg-danmaku.html"] = 1352,
            ["dlg-live-danmaku.html"] = 2232,
            ["dlg-hotkey.html"] = 278,
            ["toolbar-fav.html"] = 472,
            ["fav-item.html"] = 612,
            ["fav-icon-img.html"] = 266,
            ["fav-icon-letter.html"] = 142,
            ["toolbar-empty.html"] = 53,
            ["toolbar.html"] = 1613,
            ["hotkey-row.html"] = 223,
            ["dlg-audio.html"] = 194,
            ["dlg-fav.html"] = 1267,
        };

        private static readonly Dictionary<string, string> Fixtures = new Dictionary<string, string>
        {
            ["ACTION"] = "<ACTION>", ["ACTIVE"] = "<ACTIVE>", ["ADDR"] = "<ADDR>",
            ["BG"] = "<BG>", ["BOTON"] = "<BOTON>", ["CHK"] = "<CHK>",
            ["CHK_ANCHOR"] = "<CHK_ANCHOR>", ["CHK_COMMENT"] = "<CHK_COMMENT>",
            ["CHK_CPU"] = "<CHK_CPU>", ["CHK_DMMERGE"] = "<CHK_DMMERGE>", ["CHK_GIFT"] = "<CHK_GIFT>",
            ["CHK_RATIO"] = "<CHK_RATIO>", ["CHK_SC"] = "<CHK_SC>",
            ["CHK_SNAP"] = "<CHK_SNAP>", ["CHK_SYS"] = "<CHK_SYS>", ["CHK_VO"] = "<CHK_VO>",
            ["COUNT"] = "<COUNT>", ["CUR_TITLE"] = "<CUR_TITLE>", ["DIAGSTATE"] = "<DIAGSTATE>",
            ["DMFONT"] = "<DMFONT>", ["DMLANES"] = "<DMLANES>", ["DMMAX"] = "<DMMAX>",
            ["DMOP"] = "<DMOP>", ["DMSCREENLABEL"] = "<DMSCREENLABEL>",
            ["DMSCREENOPTS"] = "<DMSCREENOPTS>", ["DMSTATE"] = "<DMSTATE>", ["DOMAIN"] = "<DOMAIN>",
            ["DUR"] = "<DUR>", ["HOLE"] = "<HOLE>", ["ICON"] = "<ICON>",
            ["ICON_URL"] = "<ICON_URL>", ["IDX"] = "<IDX>", ["ITEMS"] = "<ITEMS>", ["LABEL"] = "<LABEL>",
            ["LETTER"] = "<LETTER>", ["LIVEDMSTATE"] = "<LIVEDMSTATE>", ["MIDON"] = "<MIDON>",
            ["OP"] = "<OP>", ["P0NAME"] = "<P0NAME>", ["P1NAME"] = "<P1NAME>", ["P2NAME"] = "<P2NAME>",
            ["ROWS"] = "<ROWS>", ["STAR_COLOR"] = "<STAR_COLOR>",
            ["STAR_SHADOW"] = "<STAR_SHADOW>", ["STAR_TITLE"] = "<STAR_TITLE>", ["TBLABEL"] = "<TBLABEL>",
            ["TBOPT0"] = "<TBOPT0>", ["TBOPT10"] = "<TBOPT10>", ["TBOPT30"] = "<TBOPT30>",
            ["TBOPT5"] = "<TBOPT5>", ["TBOPT60"] = "<TBOPT60>", ["TD"] = "<TD>",
            ["TITLE"] = "<TITLE>", ["TOPON"] = "<TOPON>", ["VAL"] = "<VAL>",
        };

        private static string GoldenPath(string asset)
            => Path.Combine(AppContext.BaseDirectory, "web-goldens", asset + ".golden.txt");

        private static string ReadGolden(string asset)
        {
            string p = GoldenPath(asset);
            Assert.True(File.Exists(p), "缺少金样文件：" + p + "（测试工程 csproj 的 web-goldens 拷贝配置被动过？）");
            return File.ReadAllText(p).Replace("\r\n", "\n");
        }

        private static Dictionary<string, string> FixturesFor(string asset)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var t in WebAssets.DeclaredTokens(asset))
            {
                Assert.True(Fixtures.ContainsKey(t), asset + " 用了金样测试没给值的占位符 @" + t + "@");
                d[t] = Fixtures[t];
            }
            return d;
        }

        public static IEnumerable<object[]> Assets() => AllAssets.Select(a => new object[] { a });

        [Theory]
        [MemberData(nameof(Assets))]
        public void 资源能取到且长度未被截断(string asset)
        {
            string body = WebAssets.Get(asset);
            Assert.False(string.IsNullOrWhiteSpace(body), "嵌入资源为空：" + asset);
            Assert.Equal(ExpectedChars[asset], body.Length);
            Assert.DoesNotContain("\r\n", body);          // WebAssets 会把行尾归一成 \n
        }

        [Theory]
        [MemberData(nameof(Assets))]
        public void 渲染结果与金样逐字符一致(string asset)
        {
            string actual = WebAssets.Render(asset, FixturesFor(asset));
            string expected = ReadGolden(asset);
            Assert.Equal(expected, actual);
            Assert.DoesNotContain("@@", actual);          // 有漏替换就说明占位符名拼错了
        }

        [Fact]
        public void 渲染对缺占位符和多占位符都直接抛()
        {
            var one = new Dictionary<string, string>(StringComparer.Ordinal) { ["OP"] = "1" };
            Assert.Throws<InvalidOperationException>(() => WebAssets.Render("more-menu.html", one));
            // 用有占位符的资产测「多传」：无占位符的模板会被 Render 直接原样返回，走不到校验
            var many = FixturesFor("dlg-danmaku.html");
            many["NOPE"] = "x";
            Assert.Throws<InvalidOperationException>(() => WebAssets.Render("dlg-danmaku.html", many));
        }

        [Theory]
        [InlineData("more-menu.html", "MoreMenuTokens")]
        [InlineData("dlg-danmaku.html", "DanmakuTokens")]
        [InlineData("dlg-live-danmaku.html", "LiveDanmakuTokens")]
        [InlineData("dlg-hotkey.html", "HotkeyTokens")]
        [InlineData("dlg-audio.html", "AudioTokens")]
        public void 模板占位符与代码提供的占位符一一对应(string asset, string builder)
        {
            var cfg = new AppConfig();
            var m = typeof(ToolbarRenderer).GetMethod(builder,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.True(m != null, "ToolbarRenderer." + builder + " 不在了（改名要同步这条测试）");
            var provided = (Dictionary<string, string>)m.Invoke(null, new object[] { cfg });
            var declared = WebAssets.DeclaredTokens(asset);
            Assert.Equal(declared.OrderBy(x => x), provided.Keys.OrderBy(x => x));
        }

        [Fact]
        public void 输出设备名进入HTML前必须被编码()
        {
            var cfg = new AppConfig { audio_sink_name = "<img src=x onerror=alert(1)>" };
            var tokens = ToolbarRenderer.AudioTokens(cfg);

            Assert.DoesNotContain("<img", tokens["LABEL"]);
            Assert.Contains("&lt;img", tokens["LABEL"]);
        }

        [Fact]
        public void 工具栏骨架拼起来标签配平()
        {
            string page = WebAssets.Get("toolbar-fav.html") + WebAssets.Get("toolbar.html");
            Assert.Equal(Count(page, "<div"), Count(page, "</div>"));
            Assert.Equal(Count(page, "<span"), Count(page, "</span>"));
            string favDlg = WebAssets.Render("dlg-fav.html", ToolbarRenderer.FavDlgTokens(1, WebAssets.Get("toolbar-empty.html")));
            Assert.Equal(Count(favDlg, "<div"), Count(favDlg, "</div>"));
            Assert.Equal(Count(favDlg, "<button"), Count(favDlg, "</button>"));
            string item = WebAssets.Render("fav-item.html", FixturesFor("fav-item.html"));
            Assert.Equal(Count(item, "<div"), Count(item, "</div>"));
            Assert.Equal(Count(item, "<button"), Count(item, "</button>"));
        }

        [Fact]
        public void 主题样式关键选择器仍在()
        {
            string css = WebAssets.Get("theme.css");
            foreach (var probe in new[] { "--sv-accent:#00AEEC", "#sv_toolbar{", ".sv-modal{", ".hk-row{", "@media (max-width:500px)", "#slide_ad, .slide_ad{ display:none", "#sv_toolbar, .sv-modal, .sv-menu-panel, #sv_toast{ color-scheme:dark; }" })
                Assert.Contains(probe, css);
            Assert.DoesNotContain(":root{ color-scheme:dark", css);
        }

        [Fact]
        public void 快捷键弹窗行集与行序稳定()
        {
            // v2026.9.20.2 起这 12 项就是全集：release_mouse（接管鼠标）功能已整体删除，
            // 弹窗不再比 config 少一项。这条测试现在守的是「别悄悄少一行、也别悄悄多一行」。
            var cfg = new AppConfig();
            string html = WebAssets.Render("dlg-hotkey.html", ToolbarRenderer.HotkeyTokens(cfg));
            var keys = new[]
            {
                "toggle_play", "seek_back", "seek_forward", "opacity_down", "opacity_up",
                "toggle_hide", "toggle_immersive", "toggle_maximize",
                "volume_up", "volume_down", "prev_episode", "next_episode",
                "speed_down", "speed_up",
                "toggle_video_only", "preset_1", "preset_2", "preset_3",
            };
            int n = Count(html, "data-action=\"");
            foreach (var k in keys) Assert.Contains("data-action=\"" + k + "\"", html);
            Assert.Equal(keys.Length, n);
            Assert.Contains("<div class=\"sv-hint\"", html);
        }

        [Theory]
        [InlineData("more-menu.html")]
        [InlineData("dlg-fav.html")]
        [InlineData("dlg-add-label.html")]
        [InlineData("dlg-delete.html")]
        public void 所有模态弹窗均具备背板按下防误关守卫(string asset)
        {
            string html = WebAssets.Get(asset);
            Assert.Contains("this.__svDown===true", html);
        }

        [Fact]
        public void 四分页设置面板与内嵌插槽结构完整()
        {
            string html = WebAssets.Get("more-menu.html");
            foreach (var tab in new[] { "display", "danmaku", "audio", "hotkey" })
            {
                Assert.Contains("data-svtab=\"" + tab + "\"", html);
                Assert.Contains("id=\"sv_pane_" + tab + "\"", html);
            }
            foreach (var slot in new[] { "sv_dm_vod_slot", "sv_dm_live_slot", "sv_audio_slot", "sv_hotkey_slot" })
                Assert.Contains("id=\"" + slot + "\"", html);
        }

        private static int Count(string s, string needle)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
            return n;
        }
    }
}
