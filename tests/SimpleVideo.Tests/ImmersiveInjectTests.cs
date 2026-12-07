using Xunit;

namespace SimpleVideo.Tests
{
    /// <summary>
    /// FIX-20260915o 回归测试：沉浸态「隐藏滚动条」的样式与注入脚本。
    ///
    /// 缺陷背景（2026-09-15 23:4x 用户报「沉浸模式下窗口有下拉和左右滑动的边框」）：
    ///   ImmersiveManager.ToggleImmersive 原先连发 4~5 条独立 RunJs，而 JS 闸门在忙时静默拒绝，
    ///   导致 sv_noscroll（隐藏滚动条）与 sv_hidebili（隐藏 B 站原生导航）根本没注入。
    ///
    /// 本文件固化四条不能再退化的约束：
    ///   ① 样式必须同时覆盖「经典滚动条」（webkit 伪元素）与「覆盖层滚动条」（标准属性 scrollbar-width）；
    ///   ② 样式**不得**使用 overflow:hidden —— 取消失败时页面必须仍然可滚动，失败模式必须是良性的；
    ///   ③ 进入/退出各只有一条脚本，且带可被 C# 校验的成功标记（否则无法重试）；
    ///   ④ 手拼的 JS 必须括号配平（拼串漏括号是这类注入最常见的低级错误）。
    /// </summary>
    public class ImmersiveInjectTests
    {
        // ---------- ① 两套滚动条机制都要有 ----------

        [Fact]
        public void 隐藏滚动条样式_同时覆盖经典与覆盖层两套机制()
        {
            string css = ImmersiveManager.NoScrollCss();

            // 经典滚动条（Windows 皮肤，带上下箭头与轨道，占布局空间）
            Assert.Contains("::-webkit-scrollbar", css);
            Assert.Contains("display:none", css);

            // 覆盖层滚动条（overlay）：webkit 规则被内核忽略，必须靠标准属性
            Assert.Contains("scrollbar-width:none", css);
            Assert.Contains("-ms-overflow-style:none", css);
        }

        [Fact]
        public void 隐藏滚动条样式_作用域限定在视口根元素()
        {
            string css = ImmersiveManager.NoScrollCss();

            // 只针对 html/body（视口滚动条）；不得全局扩散，否则连页面内部面板的滚动条也会被抹掉
            Assert.Contains("html,body{", css);
            Assert.DoesNotContain("*{", css);
        }

        // ---------- ② 失败模式必须良性：不得禁用滚动 ----------

        [Fact]
        public void 隐藏滚动条样式_不得使用overflow_hidden()
        {
            string css = ImmersiveManager.NoScrollCss();

            // 若用 overflow:hidden，一旦退出沉浸时脚本被闸门拒绝，页面将永久无法滚动 —— 比原缺陷更糟
            Assert.DoesNotContain("overflow:hidden", css);
            Assert.DoesNotContain("overflow: hidden", css);
        }

        // ---------- ③ 单脚本 + 成功标记 ----------

        [Fact]
        public void 进入沉浸脚本_是单条自包含脚本且两种样式都注入()
        {
            string js = ImmersiveManager.BuildEnsureJs();

            // 一条脚本（只占 1 个闸门槽位）——不得出现多条顶层语句被拼接的形态
            Assert.StartsWith("(function(){", js);
            Assert.EndsWith("})();", js);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(js, @"\}\)\(\);$"));

            Assert.Contains("sv_noscroll", js);      // 隐藏滚动条
            Assert.Contains("sv_hidebili", js);      // 隐藏 B 站原生元素
            Assert.Contains("__sv_immersive=true", js);
            Assert.Contains("pointerEvents='none'", js);
            Assert.Contains("sv_ok_im", js);         // 成功标记：C# 侧据此判定是否需要重试
        }

        [Fact]
        public void 退出沉浸脚本_是单条自包含脚本且带成功标记()
        {
            string js = ImmersiveManager.BuildRemoveJs();

            Assert.StartsWith("(function(){", js);
            Assert.EndsWith("})();", js);
            Assert.Contains("sv_noscroll", js);
            Assert.Contains("sv_hidebili", js);
            Assert.Contains("__sv_immersive=false", js);
            Assert.Contains("clearInterval(window.__sv_progressTimer)", js);  // P2-20 常驻定时器必须停掉
            Assert.Contains("sv_ok_rm", js);
        }

        [Fact]
        public void 退出沉浸脚本_必须恢复工具栏显示()
        {
            // 进入时把 sv_toolbar 设为 display:none，退出必须还原，否则工具栏永久消失
            string js = ImmersiveManager.BuildRemoveJs();

            Assert.Contains("sv_toolbar", js);
            Assert.Contains("display='flex'", js);
            Assert.Contains("pointerEvents=''", js);
        }

        // ---------- ④ 手拼 JS 的语法健全性 ----------

        [Fact]
        public void 进入与退出脚本_括号配平()
        {
            AssertBalanced(ImmersiveManager.BuildEnsureJs(), "BuildEnsureJs");
            AssertBalanced(ImmersiveManager.BuildRemoveJs(), "BuildRemoveJs");
        }

        [Fact]
        public void 进度条脚本_是可被push消费的表达式()
        {
            string js = ImmersiveManager.ProgressJs();

            Assert.StartsWith("(function()", js);
            Assert.EndsWith("})()", js);                 // 不能带分号：要被 r.push( ... ) 包起来
            // 只约束“整体结尾”不能带分号；函数体内部嵌入 VideoPickJs 后出现 `})();` 是合法的
            Assert.False(js.EndsWith("})();", System.StringComparison.Ordinal));
            Assert.Contains("sv_progress", js);
            Assert.Contains("__sv_immersive", js);       // 非沉浸态时由页面脚本自行隐藏
            AssertBalanced(js, "ProgressJs");
        }

        [Fact]
        public void 进入脚本_内嵌进度条脚本且嵌入点正确()
        {
            string js = ImmersiveManager.BuildEnsureJs();

            // 嵌入必须是 r.push((function(){...})()); —— 若漏掉一层括号会变成 r.push(expr;)，直接语法错误
            Assert.Contains("r.push(" + ImmersiveManager.ProgressJs() + ");", js);
        }

        // ---------- ⑤ FIX-20260916a：底部「播放条」在沉浸态必须确定性地存在/隐藏 ----------
        // 缺陷背景（2026-09-15 00:2x 用户报「沉浸模式下最下方的播放条没动静了」，
        //   追加澄清「视频全屏时候没有，不是全屏的时候下方的播放条还在」）：
        //   · 进度条脚本原先用 `if(window.__sv_progress) return 'exists';` 做幂等 —— 元素一旦被
        //     B 站重建播放器 DOM 吃掉，就再也没有任何东西会把它建回来；400ms 定时器也只调 svUpdate，
        //     而 svUpdate 只在"元素还在"时才自愈。全屏切换正好会重建 DOM，于是"全屏就没有了"。
        //   · App 自己的底部工具栏只靠 display:none 隐藏，任何一次重注入都会让它以 display:flex
        //     复活；而沉浸模式下窗口是鼠标穿透，这条工具栏用户点不动 —— "没动静"。

        [Fact]
        public void 进入沉浸脚本_必须把工具栏标记为应隐藏()
        {
            string js = ImmersiveManager.BuildEnsureJs();

            // ToolbarRenderer 的重注入路径只认 window.__sv_tb_hidden：不置位就会重新 display:flex
            Assert.Contains("__sv_tb_hidden=true", js);
        }

        [Fact]
        public void 退出沉浸脚本_必须复位工具栏隐藏标记()
        {
            string js = ImmersiveManager.BuildRemoveJs();

            // 不复位的话，退出沉浸后工具栏会以为"我该隐藏"，永远不再显示
            Assert.Contains("__sv_tb_hidden=false", js);
        }

        [Fact]
        public void 进度条脚本_暴露幂等自愈入口且定时器走自愈()
        {
            string js = ImmersiveManager.ProgressJs();

            // 自愈入口必须存在，且入口本身可被重复调用（元素没了重建 / 定时器停了重挂 / 宿主变了搬家）
            Assert.Contains("window.__svProgressEnsure", js);
            Assert.Contains("getElementById('sv_progress')", js);
            Assert.Contains("if(!bar){", js);                              // 元素不存在 → 重建
            Assert.Contains("if(!window.__sv_progressTimer)", js);         // 定时器没了 → 重挂

            // 定时器必须走自愈入口，而不是只刷数值：否则元素被重建后就永久消失
            Assert.Contains("setInterval(function(){ window.__svProgressEnsure(); },400)", js);

            // 不能再有"已注入过就直接返回"的早退分支（它是本次缺陷的直接原因）
            Assert.DoesNotContain("return 'exists'", js);
        }

        [Fact]
        public void 进度条脚本_全屏宿主不得落到不被绘制的子树()
        {
            string js = ImmersiveManager.ProgressJs();

            // 全屏时全屏元素本身就是渲染根；若全屏元素是 <video>，DOM 子树根本不会被绘制，
            // 退到它的 parentElement（原实现）等于把进度条放进"画不出来"的地方。
            Assert.Contains("document.fullscreenElement", js);
            Assert.Contains("==='VIDEO'", js);
            Assert.Contains("?document.body:fs", js);
            Assert.DoesNotContain("fs.parentElement", js);
        }

        [Fact]
        public void 进度条脚本_全屏切换要留诊断线索()
        {
            // 无法远程取页面状态时，靠这条 jslog 判断"全屏元素是 video 还是容器"，
            // 它决定了要不要做"把全屏请求重定向到播放器容器"的进一步修复。
            string js = ImmersiveManager.ProgressJs();

            Assert.Contains("fs el=", js);
            Assert.Contains("bar=", js);
            Assert.Contains("jslog", js);
        }

        [Fact]
        public void 进入脚本_每次注入都会重新自愈进度条()
        {
            string js = ImmersiveManager.BuildEnsureJs();

            // 嵌入点仍是 r.push(<IIFE>)；IIFE 首行会优先调自愈入口，因此"再注一次"能救回被吃掉的条子
            Assert.Contains("__svProgressEnsure", js);
            Assert.Contains("r.push(" + ImmersiveManager.ProgressJs() + ");", js);
        }

        [Fact]
        public void 脚本快照_设置_SV_DUMP_JS_后导出三条脚本供_node_语法机检()
        {
            // 括号配平只能证明"配对"，证明不了"能跑"。做 JS 语法机检时：
            //   set SV_DUMP_JS=<目录>  && dotnet test  &&  node --check <目录>/ensure.js
            // 默认（未设置环境变量）不落盘，因此正常跑测试没有任何副作用。
            string dir = System.Environment.GetEnvironmentVariable("SV_DUMP_JS");
            if (string.IsNullOrWhiteSpace(dir)) return;
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "ensure.js"), ImmersiveManager.BuildEnsureJs());
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "remove.js"), ImmersiveManager.BuildRemoveJs());
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "progress.js"), ImmersiveManager.ProgressJs() + ";");
        }

        // ---------- 工具 ----------

        /// <summary>括号配平检查（跳过双引号字符串内容，因为 CSS/JSON 字面量里会带括号）。</summary>
        private static void AssertBalanced(string s, string name)
        {
            int par = 0, cur = 0, brk = 0;
            bool inStr = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                switch (c)
                {
                    case '(': par++; break;
                    case ')': par--; break;
                    case '{': cur++; break;
                    case '}': cur--; break;
                    case '[': brk++; break;
                    case ']': brk--; break;
                }
                Assert.True(par >= 0 && cur >= 0 && brk >= 0,
                    name + " 出现提前闭合的括号，位置 " + i);
            }
            Assert.False(inStr, name + " 存在未闭合的字符串字面量");
            Assert.Equal(0, par);
            Assert.Equal(0, cur);
            Assert.Equal(0, brk);
        }
    }
}
