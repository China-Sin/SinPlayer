using System;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    /// <summary>
    /// Step3: 挖空 + 沉浸 + 透明度，依赖 Form 接口，中等复杂度。
    /// 仅依赖 host (MainForm) 接口与 config，MainForm.Immersive.cs 仅保留一行委托。
    /// </summary>
    public static class ImmersiveManager
    {
        public static void ToggleMouseHole(MainForm host)
        {
            var config = host.Config;
            if (config.mouse_hole_radius > 0)
            {
                host.LastHoleRadius = config.mouse_hole_radius;
                config.mouse_hole_radius = 0;
                StopHoleTimer(host);
                ClearHole(host);
                host.ShowToast("鼠标挖空 已关闭");
            }
            else
            {
                int r = host.LastHoleRadius > 0 ? host.LastHoleRadius : 120;
                config.mouse_hole_radius = r;
                if (host.Immersive && !host.Hidden) StartHoleTimer(host);
                host.ShowToast("鼠标挖空 已开启");
            }
            host.ScheduleConfigSave();
            string state = config.mouse_hole_radius > 0 ? "开" : "关";
            host.RunJs("(function(){var el=document.getElementById('sv_hole_switch');if(el)el.textContent='鼠标挖空（" + state + "）';})()");
        }

        public static void SetOpacityAbsolute(MainForm host, int v)
        {
            v = Math.Max(20, Math.Min(100, v));
            host.Config.opacity = v;
            host.ScheduleConfigSave();
            host.ApplyOpacity();
            if (host.Immersive) SetClickThrough(host, true);
            SyncOpacityUi(host, v);
            host.ShowToast("透明度 " + v + "%");
        }

        public static void SyncOpacityUi(MainForm host, int v)
        {
            host.RunJs("(function(){var s=document.getElementById('sv_op_slider');if(s){s.value='" + v + "';if(window.svPaintRange)window.svPaintRange(s);}var t=document.getElementById('sv_op_val');if(t)t.textContent='" + v + "%';})()");
        }

        public static void SetHoleRadius(MainForm host, int v)
        {
            v = Math.Max(0, Math.Min(500, v));
            if (v > 0) host.LastHoleRadius = v;
            host.Config.mouse_hole_radius = v;
            host.ScheduleConfigSave();
            if (host.Immersive)
            {
                if (v > 0) StartHoleTimer(host);
                else { StopHoleTimer(host); ClearHole(host); }
            }
            host.ShowToast(v > 0 ? "挖空半径 " + v + "px" : "鼠标挖空 已关闭");
            string hs = v > 0 ? "开" : "关";
            host.RunJs("(function(){var a=document.getElementById('sv_hole_switch');if(a)a.textContent='鼠标挖空（" + hs + "）';var b=document.getElementById('sv_hole_val');if(b)b.textContent='" + v + @"px';})()");
        }

        public static void SetToastDuration(MainForm host, int v)
        {
            v = Math.Max(100, Math.Min(3000, v));
            host.Config.toast_duration = v;
            host.ScheduleConfigSave();
            host.ShowToast("提示时长 " + v + "ms");
        }

        public static void SetOpacity(MainForm host, int delta)
        {
            double op = host.Opacity + delta / 100.0;
            op = Math.Max(0.2, Math.Min(1.0, op));
            host.Config.opacity = (int)Math.Round(op * 100);
            host.ScheduleConfigSave();
            host.ApplyOpacity();
            if (host.Immersive) SetClickThrough(host, true);
            SyncOpacityUi(host, host.Config.opacity);
            host.ShowToast("透明度 " + host.Config.opacity + "%");
        }

        public static void ToggleHide(MainForm host)
        {
            // 最小化也算「看不见」：原先只认 host.Hidden，于是窗口被最小化之后按 9 会走进
            // 「隐藏」分支（Hide + 置 Hidden），再按一次才 Show —— 而裸 Show() 不清最小化态，
            // 表现就是「按 9 展不开、置顶失效」。两条都当需要唤回处理，并复用 RestoreWindow
            //（它会复位 WindowState / hidden / TopMost / 前台）。
            if (host.Hidden || host.WindowState == FormWindowState.Minimized)
            {
                host.RestoreWindow("hotkey9");
                try
                {
                    host.FormBorderStyle = host.Immersive ? FormBorderStyle.None : FormBorderStyle.Sizable;
                    SetClickThrough(host, host.Immersive);
                    if (host.Immersive && host.Config.mouse_hole_radius > 0) StartHoleTimer(host);
                    else { StopHoleTimer(host); ClearHole(host); }
                    // FIX-20260915o：原来这里只置 window.__sv_immersive，不注入 sv_noscroll/sv_hidebili
                    // ——「隐藏态下开沉浸，再按 9 唤回」这条路必然拿不到隐藏滚动条与隐藏 B 站原生导航的样式。
                    // 现在统一走 EnsureImmersive/RemoveImmersive（单脚本 + 校验重试）。
                    if (host.Immersive) EnsureImmersive(host, "unhide");
                    else RemoveImmersive(host, "unhide");
                } catch {}
                try { host.EnsureTopMost(); } catch {}
            }
            else
            {
                StopHoleTimer(host);
                ClearHole(host);
                host.Hide();
                host.Hidden = true;
                if (host.TrayIcon != null && !host.TrayBalloonShown)
                {
                    try
                    {
                        host.TrayIcon.ShowBalloonTip(2000, "播播熊 已隐藏", "按 9 或双击托盘图标可恢复，再次双击 exe 也可唤回", ToolTipIcon.Info);
                        host.TrayBalloonShown = true;
                    }
                    catch { }
                }
            }
        }

        public static void ToggleMaximize(MainForm host)
        {
            // 以实际 WindowState 为准：用户可能用标题栏按钮最大化/还原，只信 Maximized 字段会错一拍
            bool isMax = host.WindowState == FormWindowState.Maximized;
            if (isMax) { host.WindowState = FormWindowState.Normal; host.Maximized = false; }
            else { host.WindowState = FormWindowState.Maximized; host.Maximized = true; }
        }

        public static void ToggleImmersive(MainForm host)
        {
            host.LastImmersiveToggle = DateTime.Now;
            host.Immersive = !host.Immersive;
            if (host.Immersive)
            {
                host.FormBorderStyle = FormBorderStyle.None;
                try { SetClickThrough(host, true); } catch {}
                if (!host.Hidden) { try { StartHoleTimer(host); } catch {} }
                // FIX-20260915o：原来是 4~5 条独立 RunJs 连发（隐藏工具栏 / 置标志 / 进度条 /
                // 隐藏滚动条 / 隐藏 B 站原生元素），闸门忙时后面几条会被**静默拒绝**，导致「沉浸模式
                // 开着但滚动条与 B 站导航栏还在」。详见 EnsureImmersive 注释。
                EnsureImmersive(host, "toggle-on");
                host.ShowToast("沉浸模式 已开启");
            }
            else
            {
                StopHoleTimer(host);
                ClearHole(host);
                host.FormBorderStyle = FormBorderStyle.Sizable;
                try { SetClickThrough(host, false); } catch {}
                // P2-20: 退出沉浸即停掉进度条 400ms 常驻定时器并清理元素（已并入 RemoveImmersive）
                RemoveImmersive(host, "toggle-off");
                host.ShowToast("沉浸模式 已关闭");
            }
        }

        public static void StartHoleTimer(MainForm host)
        {
            if (host.Config.mouse_hole_radius <= 0) return;
            if (!host.Immersive || host.Hidden) return;
            host.HoleTimer.Start();
        }

        public static void StopHoleTimer(MainForm host)
        {
            host.HoleTimer.Stop();
        }

        public static void SetClickThrough(MainForm host, bool on)
        {
            if (!host.IsHandleCreated) return;
            // FIX-20260915n(P1-2): 改由 host.SetClickThrough 统一处理 —— 它会把 WS_EX_TRANSPARENT
            // 位与 WS_EX_LAYERED 不变量（PIT-117）一并收敛到 SyncLayeredState()。
            // 原实现无条件 EnsureLayered() 加 LAYERED，靠随后 ApplyOpacity 里 this.Opacity=op
            // 被 WinForms 反向摘掉才正确，是一条只存在于调用顺序里的隐式契约。
            host.SetClickThrough(on);
        }

        public static void ApplyMouseHole(MainForm host)
        {
            try
            {
                int r = host.Config.mouse_hole_radius;
                bool enabled = host.Immersive && !host.Hidden && host.Visible && !host.IsDisposed && host.IsHandleCreated && r > 0;
                if (!enabled)
                {
                    if (host.HoleActive) ClearHole(host);
                    return;
                }
                try
                {
                    NativeMethods.CURSORINFO ci = new NativeMethods.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(NativeMethods.CURSORINFO)) };
                    if (NativeMethods.GetCursorInfo(out ci))
                    {
                        if ((ci.flags & NativeMethods.CURSOR_SHOWING) == 0)
                        {
                            if (host.HoleActive) ClearHole(host);
                            return;
                        }
                    }
                }
                catch { }

                if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
                {
                    if (host.HoleActive) ClearHole(host);
                    return;
                }
                if (!NativeMethods.GetWindowRect(host.Handle, out NativeMethods.RECT rc)) return;

                bool inside = pt.X >= rc.Left && pt.X < rc.Right && pt.Y >= rc.Top && pt.Y < rc.Bottom;
                if (!inside)
                {
                    int nx = Math.Max(rc.Left, Math.Min(pt.X, rc.Right));
                    int ny = Math.Max(rc.Top, Math.Min(pt.Y, rc.Bottom));
                    long dx = (long)(pt.X - nx), dy = (long)(pt.Y - ny);
                    if ((long)r * r <= dx * dx + dy * dy)
                    {
                        if (host.HoleActive) ClearHole(host);
                        return;
                    }
                }

                int cx = pt.X - rc.Left;
                int cy = pt.Y - rc.Top;
                if (host.HoleActive && cx == host.LastHoleX && cy == host.LastHoleY) return;
                host.LastHoleX = cx;
                host.LastHoleY = cy;

                IntPtr winRgn = NativeMethods.CreateRectRgn(0, 0, rc.Right - rc.Left, rc.Bottom - rc.Top);
                IntPtr holeRgn = NativeMethods.CreateEllipticRgn(cx - r, cy - r, cx + r, cy + r);
                if (winRgn == IntPtr.Zero || holeRgn == IntPtr.Zero)
                {
                    if (winRgn != IntPtr.Zero) NativeMethods.DeleteObject(winRgn);
                    if (holeRgn != IntPtr.Zero) NativeMethods.DeleteObject(holeRgn);
                    return;
                }
                bool combined = NativeMethods.CombineRgn(winRgn, winRgn, holeRgn, NativeMethods.RGN_DIFF);
                NativeMethods.DeleteObject(holeRgn);
                if (!combined) { NativeMethods.DeleteObject(winRgn); return; }
                // SetWindowRgn 成功时系统接管 region；失败时所有权仍在我们手里，必须删掉，否则漏 GDI 句柄
                if (NativeMethods.SetWindowRgn(host.Handle, winRgn, true) == 0)
                {
                    NativeMethods.DeleteObject(winRgn);
                    if (host.HoleActive) ClearHole(host);
                    return;
                }
                host.HoleActive = true;
            }
            catch (Exception ex) { MainForm.Log("ApplyMouseHole ERR: " + ex.Message); }
        }

        public static void ClearHole(MainForm host)
        {
            try
            {
                if (host.IsHandleCreated) NativeMethods.SetWindowRgn(host.Handle, IntPtr.Zero, true);
            }
            catch (Exception ex) { MainForm.Log("ClearHole ERR: " + ex.Message); }
            host.HoleActive = false;
            host.LastHoleX = int.MinValue;
            host.LastHoleY = int.MinValue;
        }

        // ================= FIX-20260915o：沉浸态注入「单脚本 + 校验重试」 =================
        // 缺陷现场（2026-09-15 23:4x，用户报「沉浸模式下窗口有下拉和左右滑动的边框」）：
        //   日志中 `hotkey action toggle_immersive` 紧随 `diag [WARN] gate full inflight=3 rejected`。
        //   原 ToggleImmersive 在进入沉浸时连发 4~5 条独立 RunJs（隐藏工具栏 → 置 __sv_immersive →
        //   InjectProgress → 注入 sv_noscroll → 注入 sv_hidebili），而 JS 闸门在忙时是**静默拒绝**
        //   （RunJs：cur>=JsMaxInFlight 直接 return）。于是前 2~3 条落地、后 2 条丢掉：
        //     · sv_noscroll 丢失 → Chromium 经典滚动条（带箭头、占布局）继续渲染 → 用户看到的「边框」
        //     · sv_hidebili 丢失 → B 站原生顶部导航栏/右侧推荐栏继续显示（截图可佐证）
        //   同一批里 InjectProgress 落地了，所以截图里进度条在、样式不在——与现象完全一致。
        // 修法：① 收敛成 1 条脚本，只占 1 个闸门槽位，几乎不可能被拒；
        //       ② 脚本返回标记，C# 侧校验返回值，没落地就重试（最多 InjectAttempts 次）；
        //       ③ 页面重载 / 隐藏唤回也走同一入口，沉浸态不再依赖「切换那一刻恰好闸门空闲」。
        private const string ImmersiveStyleId = "sv_noscroll";
        private const string HideStyleId = "sv_hidebili";
        private const int InjectAttempts = 6;
        private const int InjectRetryMs = 200;

        /// <summary>
        /// 隐藏滚动条的样式。只隐藏、不禁止滚动：即使退出时摘除失败，页面仍可正常滚动使用。
        /// 两套机制都写——① 经典滚动条（Windows 皮肤，带上下箭头与轨道，占布局空间）由 webkit
        /// 伪元素规则隐藏；② 新版内核可能启用覆盖层滚动条，此时 webkit 规则被忽略，需标准属性
        /// scrollbar-width（Chromium 121+）。
        /// </summary>
        internal static string NoScrollCss()   // internal：供单测固化「两套机制都要有、且不得用 overflow:hidden」这条设计约束
        {            return "html,body{scrollbar-width:none!important;-ms-overflow-style:none!important}"
                 + "::-webkit-scrollbar{display:none!important;width:0!important;height:0!important}"
                 + "::-webkit-scrollbar-track,::-webkit-scrollbar-thumb,::-webkit-scrollbar-corner{display:none!important}";
        }

        /// <summary>进入沉浸态（或页面重载 / 唤回后）重建沉浸样式与进度条。幂等、可重复调用。</summary>
        public static void EnsureImmersive(MainForm host, string reason)
        {
            if (host == null || !host.Immersive || host.Hidden) return;
            if (!host.IsHandleCreated || host.IsDisposed) return;
            ApplyWithRetry(host, BuildEnsureJs(), "immerse:" + reason, true);
        }

        /// <summary>退出沉浸态的脚本（同样单条，含成功标记）。</summary>
        internal static string BuildRemoveJs()
        {
            return string.Concat(
                "(function(){try{",
                "var s=document.getElementById('", ImmersiveStyleId, "');if(s)s.remove();",
                "var h=document.getElementById('", HideStyleId, "');if(h)h.remove();",
                "window.__sv_immersive=false;",
                "if(document.body)document.body.style.pointerEvents='';",
                "try{clearInterval(window.__sv_progressTimer);window.__sv_progressTimer=null;window.__sv_progress=false;}catch(e){}",
                "var p=document.getElementById('sv_progress');if(p)p.remove();",
                // FIX-20260916a：工具栏的「该不该显示」镜位必须和「工具栏已恢复显示」的事实一起复位。
                // ToolbarRenderer 的重注入路径只认 window.__sv_tb_hidden，不复位的话退出沉浸后
                // 任何一次重注入都会以为工具栏仍应隐藏，工具栏就永远回不来了。
                "window.__sv_tb_hidden=false;",
                "var b=document.getElementById('sv_toolbar');if(b)b.style.display='flex';",
                "var t=document.getElementById('sv_restore');if(t)t.style.display='none';",
                "return 'sv_ok_rm';",
                "}catch(e){return 'sv_rm_err:'+e;} })();");
        }

        /// <summary>退出沉浸态：一条脚本同时摘样式、摘隐藏、停进度条定时器并移除元素。</summary>
        public static void RemoveImmersive(MainForm host, string reason)
        {
            if (host == null) return;
            if (!host.IsHandleCreated || host.IsDisposed) return;
            ApplyWithRetry(host, BuildRemoveJs(), "unimmerse:" + reason, false);
        }

        internal static string BuildEnsureJs()
        {
            string hideCss = string.Join("", Array.ConvertAll(MainForm.HideSelectors, x => x + "{display:none!important}"));
            return string.Concat(
                "(function(){var r=[];try{",
                "var css=", JsonSerializer.Serialize(NoScrollCss()), ";",
                "var s=document.getElementById('", ImmersiveStyleId, "');",
                "if(!s){s=document.createElement('style');s.id='", ImmersiveStyleId, "';document.head.appendChild(s);}",
                "if(s.textContent!==css)s.textContent=css;r.push('css');",
                "var hc=", JsonSerializer.Serialize(hideCss), ";",
                "var h=document.getElementById('", HideStyleId, "');",
                "if(!h){h=document.createElement('style');h.id='", HideStyleId, "';document.head.appendChild(h);}",
                "if(h.textContent!==hc)h.textContent=hc;r.push('hide');",
                "window.__sv_immersive=true;",
                "if(document.body)document.body.style.pointerEvents='none';",
                // FIX-20260916a：只把 sv_toolbar 设成 display:none 是不够的 —— ToolbarRenderer 的
                // 重注入路径只认 window.__sv_tb_hidden（BuildToolbarJs 里 `if(_fsNow||window.__sv_tb_hidden)`），
                // 于是「切视频 / 整页导航 / InjectToolbarForce」会新建一条工具栏并 display:flex。
                // 沉浸模式下窗口是鼠标穿透（WS_EX_TRANSPARENT），这条新工具栏用户既点不动、
                // 又和"沉浸态只有贴底进度条"的设计冲突 —— 现象就是「最下方的播放条没动静」。
                "window.__sv_tb_hidden=true;",
                "var b=document.getElementById('sv_toolbar');if(b)b.style.display='none';",
                "var t=document.getElementById('sv_restore');if(t)t.style.display='none';",
                "r.push(", ProgressJs(), ");",
                "return 'sv_ok_im:'+r.join(',');",
                "}catch(e){return 'sv_im_err:'+e;} })();");
        }

        /// <summary>
        /// 沉浸态「期望状态」的代数。每次进/退沉浸请求都自增；异步重试循环捕获自己的代数，
        /// 期间又来了新请求（或目标状态已经变了）就立刻放弃本次写。
        /// FIX-20260916a：上一轮为了不被闸门丢弃给注入了加了"最多重试 6 次 × 200ms"，但没有这个代数保护 ——
        /// 用户快速连按 0 时，第 N 次重试会把已经作废的状态写回页面：App 已退出沉浸，页面却还是沉浸态
        /// （滚动条没了、底部进度条却没了）；或反过来，作废的 remove 把进度条摘掉后不再回来。
        /// </summary>
        private static int _immEpoch = 0;

        /// <summary>执行 + 校验返回标记 + 失败重试。成功标记统一为 sv_ok。</summary>
        private static async void ApplyWithRetry(MainForm host, string js, string tag, bool wantImmersive)
        {
            int myEpoch = ++_immEpoch;
            try
            {
                for (int i = 1; i <= InjectAttempts; i++)
                {
                    if (myEpoch != _immEpoch) { MainForm.Log("沉浸态注入 放弃(已被更新的请求取代) tag=" + tag); return; }
                    bool wanted = wantImmersive ? (host.Immersive && !host.Hidden) : (!host.Immersive || host.Hidden);
                    if (!wanted) { MainForm.Log("沉浸态注入 放弃(目标状态已变) tag=" + tag); return; }
                    string r = await host.RunJsWithResultAsync(js);
                    if (r != null && r.IndexOf("sv_ok", StringComparison.Ordinal) >= 0)
                    {
                        if (i > 1) MainForm.Log("沉浸态注入 重试成功 tag=" + tag + " 第" + i + "次");
                        return;
                    }
                    if (i < InjectAttempts) await System.Threading.Tasks.Task.Delay(InjectRetryMs);
                }
                MainForm.Log("沉浸态注入 失败(已重试" + InjectAttempts + "次) tag=" + tag);
                InitLog.Write("IMMERSIVE INJECT FAIL " + tag);
            }
            catch (Exception ex) { InitLog.Write("immersive EX: " + ex.Message); }
        }

        private static string _progressJsCache;

        /// <summary>
        /// 进度条注入脚本（函数表达式，可直接被 r.push(...) 消费）。
        /// FIX-20260916a：改成「幂等自愈」入口 —— 之前是 `if(window.__sv_progress) return 'exists';`，
        /// 只要页面里那个 div 被吃掉（B 站切全屏/网页全屏会重建播放器 DOM）或 400ms 定时器被停过，
        /// 就再也没有任何东西会把它建回来；而它自己又只在"元素还在"时才自愈。
        /// 现场：用户报「沉浸模式下视频全屏时最下方的播放条没有，非全屏时还在」——
        /// 非全屏宿主是 .bpx-player-container（可见），切全屏后命中 fs 分支、宿主换到不被绘制的子树，
        /// 于是条子消失且永不恢复。
        /// 现在：window.__svProgressEnsure() = 元素没了就重建、定时器停了就重挂、宿主变了就搬过去、
        /// 顺手刷一次显示；定时器也改调它，因此任何一次 DOM 重建都会在 400ms 内自愈。
        /// </summary>
        internal static string ProgressJs()
        {
            if (_progressJsCache != null) return _progressJsCache;
            string html = @"<div id=""sv_track"" style=""width:100%;height:2px;background:#4a4a4a;position:relative;"">"
                + @"<div id=""sv_fill"" style=""position:absolute;left:0;top:0;bottom:0;width:0%;background:#00a1d6;""></div>"
                + @"<div id=""sv_thumb"" style=""position:absolute;top:50%;left:0%;width:8px;height:8px;background:#fff;border-radius:50%;transform:translate(-50%,-50%);""></div>"
                + "</div>";
            _progressJsCache = ($@"
(function(){{
  if(window.__svProgressEnsure){{ window.__svProgressEnsure(); return 'ready'; }}
  window.__sv_progress=true;
  window.__svProgressBar=null;
  function svFindVideo(){{
    // 与热键/续播共用同一套播放器选取口径（VideoPickJs），别再各写一份选择器
    var v={MainForm.VideoPickJs};
    if(v && (v.duration>0 || v.videoWidth>0)) return v;
    var vs=document.querySelectorAll('video');
    for(var j=0;j<vs.length;j++){{ var q=vs[j]; if(!q.paused&&!q.ended&&q.duration>0) return q; }}
    if(vs.length>0) return vs[0];
    return null;
  }}
  function svHost(v){{
    var fs=document.fullscreenElement||document.webkitFullscreenElement;
    if(fs){{ return (fs.tagName&&fs.tagName.toUpperCase()==='VIDEO')?document.body:fs; }}
    var h=v&&(v.closest('.bpx-player-container')||v.closest('.bpx-player'));
    return h||document.body||document.documentElement;
  }}
  function svUpdate(){{
    var bar=window.__svProgressBar;
    if(!bar) return;
    if(!window.__sv_immersive){{ bar.style.display='none'; return; }}
    var v=svFindVideo();
    if(!v){{ bar.style.display='none'; return; }}
    var t=svHost(v);
    if(t&&bar.parentElement!==t){{ try{{ t.appendChild(bar); }}catch(e){{}} }}
    var d=v.duration||0, c=v.currentTime||0;
    bar.style.display='flex'; bar.style.bottom='0px';
    var pct=d>0?(c/d*100):0; if(pct<0)pct=0; if(pct>100)pct=100;
    var f=document.getElementById('sv_fill'); var th=document.getElementById('sv_thumb');
    if(f) f.style.width=pct+'%'; if(th) th.style.left=pct+'%';
  }}
  window.__svProgressEnsure=function(){{
    try{{
      var bar=document.getElementById('sv_progress');
      if(!bar){{
        bar=document.createElement('div'); bar.id='sv_progress';
        bar.style.cssText='position:fixed;left:0;right:0;bottom:0;height:8px;background:transparent;z-index:2147483647;display:none;align-items:center;pointer-events:none;';
        bar.innerHTML={JsonSerializer.Serialize(html)};
        (document.body||document.documentElement).appendChild(bar);
      }}
      window.__svProgressBar=bar;
      if(!window.__sv_progressTimer) window.__sv_progressTimer=setInterval(function(){{ window.__svProgressEnsure(); }},400);
      svUpdate();
      return 'ok';
    }}catch(e){{ return 'err:'+e; }}
  }};
  function svOnFs(){{
    try{{
      if(window.svApi&&window.svApi.jslog){{
        var b=window.__svProgressBar;
        window.svApi.jslog('fs el='+((document.fullscreenElement&&document.fullscreenElement.tagName)||'-')+' bar='+(b?(document.documentElement.contains(b)?'inDoc':'detached'):'none')+' disp='+(b?b.style.display:'-'));
      }}
    }}catch(e){{}}
    window.__svProgressEnsure();
  }}
  document.addEventListener('fullscreenchange',svOnFs);
  document.addEventListener('webkitfullscreenchange',svOnFs);
  window.__svProgressEnsure();
  return 'ok';
}})()").Trim();
            return _progressJsCache;
        }

        /// <summary>单独注入进度条（FIX-20260915n P1-1：走 host.RunJs，计入闸门）。</summary>
        public static void InjectProgress(MainForm host)
        {
            try
            {
                host.RunJs(ProgressJs() + ";");
            }
            catch (Exception ex)
            {
                InitLog.Write("progress EX: " + ex);
            }
        }
        public static void ClearProgress(MainForm host)
        {
            // P2-20: 清 interval + 重置注入标记 + 移除进度条元素，保证下次进入沉浸能完整重建
            try { host.RunJs("try{clearInterval(window.__sv_progressTimer);window.__sv_progressTimer=null;window.__sv_progress=false;var p=document.getElementById('sv_progress');if(p)p.remove();}catch(e){}"); } catch {}
        }
    }
}
