using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    public partial class MainForm
    {

        private void InitWebView()
        {
            try
            {
                InitLog.BeginSession("1 start ver=" + AppVersion.Number);   // 截断权在 InitLog（见 BeginSession 注释）
                var props = new CoreWebView2CreationProperties();
                props.UserDataFolder = AppConfig.DataDir;
                // 移除 --disable-gpu，提升视频/弹幕渲染性能
                // FIX-20260915c【本轮最关键修复】关闭 Chromium 的「遮挡即后台」节流。
                // 播播熊的核心用法是「置顶悬浮在别的窗口/全屏游戏之上」，此时 Chromium 的原生
                // 窗口遮挡判定（CalculateNativeWinOcclusion）会把网页判成 occluded/hidden，
                // 于是启用后台节流：定时器降到 ~1 次/秒、渲染主线程上的脚本任务被推迟到约 1 秒边界。
                // 表现正是用户报的三件事：①按了快捷键要过 ~1 秒才生效（实测 js latency 常数 ~1000ms）；
                // ②网页内部点不动（输入事件也被延迟处理）；③鼠标移到窗口上光标不刷新/不可见
                // （B 站播放器会把光标设为 none，而恢复光标依赖主线程处理 mousemove）。
                // 关掉遮挡判定与后台节流后，这三件事一起消失。
                props.AdditionalBrowserArguments =
                    "--disable-features=CalculateNativeWinOcclusion" +
                    " --disable-background-timer-throttling" +
                    " --disable-backgrounding-occluded-windows" +
                    " --disable-renderer-backgrounding";
                webView.CreationProperties = props;
                webView.CoreWebView2InitializationCompleted += (s, e) =>
                {
                    try
                    {
                        if (!e.IsSuccess)
                        {
                            string msg = e.InitializationException != null ? e.InitializationException.ToString() : "未知错误";
                            InitLog.Write("INIT FAIL: " + msg);
                            MessageBox.Show(
                                "WebView2 初始化失败，可能是未安装 Edge WebView2 Runtime。\n\n错误：" + msg + "\n\n请到微软官网免费安装「Microsoft Edge WebView2 Runtime」后重启本软件。",
                                "SinPlayer - WebView2 缺失",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        InitLog.Write("2 init completed");
                        webView.DefaultBackgroundColor = Color.White;
                        ApplyUiScale();
                        webView.CoreWebView2.WebMessageReceived += OnWebMessage;
                        webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                        // B站是 SPA：切集/切P 常为 pushState 不触发 NavigationCompleted，初始化时一次性订阅 SourceChanged（覆盖首屏加载期内的 SPA 跳转）
                        webView.CoreWebView2.SourceChanged += OnSourceChanged;
                        // 输出设备：只为「读设备名」这一轮借麦克风，其余权限一律不接管（见 OnAudioPermission）
                        webView.CoreWebView2.PermissionRequested += OnAudioPermission;
                        // 工具栏尽早注入：DOM 解析完成(body 就绪)即注入，不必等 NavigationCompleted（B站首页资源多，导航完成可能很晚，工具栏会晚出）
                        // FIX-20260915o: 页面整页重载后注入的沉浸态样式(sv_noscroll/sv_hidebili)与标志位全部随旧文档消失，
                        // 必须在这里补建，否则「沉浸模式下切了个视频」就退回带滚动条 + B 站原生导航栏的样子。
                        // 先补沉浸态再注工具栏：工具栏脚本读 window.__sv_immersive 决定是否隐藏自己。
                        webView.CoreWebView2.DOMContentLoaded += (s2, e2) => { try { ImmersiveManager.EnsureImmersive(this, "domready"); EnsureVideoOnly("domready"); InjectToolbarForce(); } catch { } try { PushPlaybackSpeed(); } catch { } try { AudioRestoreMicIfNeeded("domready"); PushAudioSink("domready"); CheckAudioBridge("domready"); } catch (Exception exA) { Log("audio domready ERR: " + exA.Message); } };
                        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                        webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                        webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                        webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                        webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                        webView.CoreWebView2.Settings.IsSwipeNavigationEnabled = false;
                        webView.CoreWebView2.Settings.IsWebMessageEnabled = true;
                        webView.CoreWebView2.NewWindowRequested += (s2, e2) =>
                        {
                            e2.Handled = true;
                            string uri = e2.Uri;
                            if (!string.IsNullOrEmpty(uri) &&
                                (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                            {
                                selectedLabel = -1;
                                _navPos++; if (_navPos > _navMax) _navMax = _navPos;
                                // H3：新窗口导航与 Navigate() 同路径，必须落 config.url，否则重启回到旧页面、续播 key 错位
                                try { string norm = NormalizeUrl(uri); if (norm != null) { config.url = norm; ScheduleConfigSave(); } } catch { }
                                webView.CoreWebView2.Navigate(uri);
                            }
                        };
                        webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BridgeJs());
                        // 诊断：记录播放器自己发出的弹幕请求 URL（对比参数差异）
                        try
                        {
                            webView.CoreWebView2.AddWebResourceRequestedFilter("*seg.so*", CoreWebView2WebResourceContext.All);
                            webView.CoreWebView2.AddWebResourceRequestedFilter("*list.so*", CoreWebView2WebResourceContext.All);
                            webView.CoreWebView2.WebResourceRequested += (s2, e2) =>
                            {
                                try
                                {
                                    string uri = e2.Request?.Uri ?? "";
                                    if (uri.Contains("seg.so") || uri.Contains("list.so"))
                                        InitLog.Write("dmreq uri=" + uri);
                                }
                                catch { }
                            };
                        }
                        catch (Exception wx) { InitLog.Write("dmreq filter ERR: " + wx.Message); }
                        // 捕获播放器自己的弹幕响应作为投影真源
                        try { webView.CoreWebView2.WebResourceResponseReceived += OnPlayerDmResponse; }
                        catch (Exception wx2) { InitLog.Write("dmcap sub ERR: " + wx2.Message); }
                        string startUrl = NormalizeUrl(config.url) ?? "https://www.bilibili.com/";
                        InitLog.Write("3 navigating " + startUrl);
                        webView.CoreWebView2.Navigate(startUrl);
                    }
                    catch (Exception ex)
                    {
                        InitLog.Write("ERR2: " + ex.ToString());
                    }
                };
                // 跨屏移动/缩放变化时重新抵消 DPI，保持 UI 视觉大小恒定
                this.DpiChanged += (s, e) => ApplyUiScale();
                // EnsureCoreWebView2Async 延后到 OnShown（EnsureTopMost/SyncLayeredState 稳定 HWND 之后）启动，
                // 避免构造函数期捕获旧句柄后被 HandleCreated 里的 TopMost/Opacity 触发 RecreateHandle 导致 0x80070578
            }
            catch (Exception ex)
            {
                InitLog.Write("ERR1: " + ex.ToString());
                MessageBox.Show("WebView2 创建失败: " + ex.Message, "SinPlayer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private bool _webViewInitStarted = false;

        private void StartWebViewInit()
        {
            if (_webViewInitStarted || webView == null || IsDisposed) return;
            _webViewInitStarted = true;
            try
            {
                webView.EnsureCoreWebView2Async().ContinueWith(t =>
                {
                    if (t.IsFaulted && t.Exception != null)
                    {
                        string err = t.Exception.ToString();
                        InitLog.Write("EnsureCore ERR: " + err);
                        try
                        {
                            this.BeginInvoke((Action)(() =>
                            {
                                MessageBox.Show(
                                    "WebView2 启动失败，请安装 WebView2 Runtime 后重试。\n\n" + err,
                                    "SinPlayer - WebView2 错误",
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }));
                        }
                        catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                InitLog.Write("StartWebViewInit ERR: " + ex);
            }
        }

        // 页面缩放：默认固定 100%（不随系统 DPI 放大）；全屏时乘 0.75（_fsShrink）；
        // 下方工具栏用反向 CSS zoom（=1/页面zoom），保证全屏缩小后工具栏视觉大小不变。
        // 全屏缩小必须走原生 ZoomFactor（等同浏览器 Ctrl+缩放，页内所有点击坐标自洽），
        // 不能用 CSS zoom（Chromium 下 clientX 与 getBoundingClientRect 口径不一，进度条点击会跳一半）
        private void ApplyUiScale()
        {
            try
            {
                double raster = _fsShrink ? 0.75 : 1.0;
                double zoom = Math.Round(raster, 3);
                if (zoom < 0.25) zoom = 0.25; if (zoom > 5) zoom = 5;
                webView.ZoomFactor = zoom;
                _tbZoomComp = Math.Round(1.0 / zoom, 4);
                if (_tbZoomComp < 0.2) _tbZoomComp = 0.2; if (_tbZoomComp > 5) _tbZoomComp = 5;
                string k = _tbZoomComp.ToString(System.Globalization.CultureInfo.InvariantCulture);
                RunJs("(function(){window.__svTbZoom=" + k + ";var tb=document.getElementById('sv_toolbar');if(tb)tb.style.zoom=" + k + ";})()");
                Log("ui scale: fs=" + (_fsShrink ? 1 : 0) + " zoom=" + zoom.ToString("0.###") + " tbzoom=" + k);
            }
            catch (Exception ex) { Log("ApplyUiScale ERR: " + ex); }
        }

        private string BridgeJs()
        {
            return @"
window.svApi = {
  jslog: function(m){ try{ window.chrome.webview.postMessage(JSON.stringify({fn:'jslog', args:[String(m)]})); }catch(e){} },
  navigate: function(u){ window.chrome.webview.postMessage(JSON.stringify({fn:'navigate', args:[u]})); },
  go_back: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'go_back'})); },
  go_forward: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'go_forward'})); },
  select_label: function(i){ window.chrome.webview.postMessage(JSON.stringify({fn:'select_label', args:[i]})); },
  add_label: function(t,u){ window.chrome.webview.postMessage(JSON.stringify({fn:'add_label', args:[t,u]})); },
  delete_label: function(i){ window.chrome.webview.postMessage(JSON.stringify({fn:'delete_label', args:[i]})); },
  save_hotkeys: function(d){ window.chrome.webview.postMessage(JSON.stringify({fn:'save_hotkeys', args:[d]})); },
  toggle_clear_cache: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'toggle_clear_cache'})); },
  toggle_hole: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'toggle_hole'})); },
  set_opacity: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'set_opacity', args:[v]})); },
  set_hole: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'set_hole', args:[v]})); },
  set_toast: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'set_toast', args:[v]})); },
  suspend_hotkeys: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'suspend_hotkeys'})); },
  resume_hotkeys: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'resume_hotkeys'})); },
  toolbar_hover: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'toolbar_hover', args:[v]})); },
  float_state: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'float_state', args:[v]})); },
  quit: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'quit'})); },
  danmaku_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_toggle'})); },
  danmaku_position: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_position', args:[v]})); },
  danmaku_block: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_block', args:[v]})); },
  danmaku_duration: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_duration', args:[v]})); },
  live_danmaku_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_toggle'})); },
  live_danmaku_position: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_position', args:[v]})); },
  live_danmaku_block: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_block', args:[v]})); },
  live_danmaku_duration: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_duration', args:[v]})); },
  live_danmaku_max: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_max', args:[v]})); },
  danmaku_max: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_max', args:[v]})); },
  danmaku_opacity: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_opacity', args:[v]})); },
  danmaku_font_scale: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_font_scale', args:[v]})); },
  danmaku_lanes: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_lanes', args:[v]})); },
  danmaku_screen: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_screen', args:[v]})); },
  danmaku_merge_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'danmaku_merge_toggle'})); },
  live_danmaku_gift_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_gift_toggle'})); },
  live_danmaku_sys_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_sys_toggle'})); },
  live_danmaku_comment_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_comment_toggle'})); },
  live_danmaku_sc_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_danmaku_sc_toggle'})); },
  preset_apply: function(i){ window.chrome.webview.postMessage(JSON.stringify({fn:'preset_apply', args:[i]})); },
  preset_save: function(i){ window.chrome.webview.postMessage(JSON.stringify({fn:'preset_save', args:[i]})); },
  snap_edge_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'snap_edge_toggle'})); },
  lock_ratio_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'lock_ratio_toggle'})); },
  edge_anchor_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'edge_anchor_toggle'})); },
  video_only_toggle: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'video_only_toggle'})); },
  live_chat_log: function(m){ window.chrome.webview.postMessage(JSON.stringify({fn:'live_chat_log', args:[m]})); },
  toolbar_delay: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'toolbar_delay', args:[v]})); },
  fs_zoom: function(v){ window.chrome.webview.postMessage(JSON.stringify({fn:'fs_zoom', args:[v]})); },
  modal_open: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'modal_open'})); },
  modal_close: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'modal_close'})); },
  toolbar_lost: function(){ window.chrome.webview.postMessage(JSON.stringify({fn:'toolbar_lost'})); },
  audio_open: function(){ try{ window.chrome.webview.postMessage(JSON.stringify({fn:'audio_open'})); }catch(e){} },
  audio_pick: function(i){ try{ window.chrome.webview.postMessage(JSON.stringify({fn:'audio_pick',args:[String(i)]})); }catch(e){} }
};

// 历史噪音去重（PIT-114）：B 站搜索页 vt=、视频 vd_source= 等追踪参数会 pushState 生成大量
// 无内容变化的历史项，导致后退卡在同一个页面反复横跳回不到上个页面/视频。
// 仅在「页面标识不变」时把 pushState 降级为 replaceState；分P切换(?p=)、不同视频(BV)、
// 不同搜索关键词等真实跳转的页面标识不同，仍保留为历史项（保证后退能回到上1P/上个视频）。
(function(){
  if(window.__svPageHist) return;
  window.__svPageHist = true;
  function _svKey(h){
    try{
      var u = new URL(h, location.href);
      var m = (u.pathname||'').match(/\/video\/(BV[0-9A-Za-z]+)/i);
      if(m){
        var pp = u.searchParams.get('p') || '1';
        return 'bv:'+m[1].toUpperCase()+':p'+pp;
      }
      var noise = ['vt','spm_id_from','vd_source','from_source','search_source','track_id','trackid','caid','resource_id','source_id','request_id','from_spmid','creative_id','linked_creative_id','seid','ts','web_location'];
      for(var i=0;i<noise.length;i++){ u.searchParams.delete(noise[i]); }
      return u.protocol+'//'+u.host+u.pathname+u.search;
    }catch(e){ return h; }
  }
  var _push = history.pushState.bind(history);
  history.pushState = function(st,t,url){
    try{
      if(url){
        var nu = new URL(url, location.href).href;
        if(_svKey(nu) === _svKey(location.href)){
          history.replaceState(st,t,url);
          return;
        }
      }
    }catch(e){}
    return _push(st,t,url);
  };
})();

  // ---- 输出设备路由（页内 setSinkId）----
  // 为什么不能靠 Windows「应用音量与设备偏好」：真正出声的是 msedgewebview2.exe（Chromium 音频服务进程），
  // 不是播播熊.exe，系统那条按进程绑定的偏好落不到会话上，重启软件就被顶回「默认」。
  // 这里对页面里的 video/audio 元素逐个 setSinkId(deviceId)，只影响本页面，跟系统默认设备无关。
  // 只做顶层框架：deviceId 是按 origin 加盐的串，跨站嵌入播放器是另一套 id，硬塞只会持续失败刷日志。
  (function(){
    if(window.top !== window.self) return;
    if(window.__svAudioInit) return;
    window.__svAudioInit = true;
    window.__svAudioWant = '';
    window.__svAudioFails = 0;
    window.__svAudioAbort = 0;
    window.__svAudioStop = false;
  // 设备表缓存在页面里：页面本来就是这份数据的唯一来源，列表由页面自己渲染。
  // 以前是 C# 把行 HTML 推回页面填 #sv_audio_list —— 那条注入撞上 JS 闸门就被丢，
  // 表现成「弹窗有时有列表、有时只剩跟随系统默认」。
  window.__svAudioDevs = [];
  window.__svAudioWantId = '';
  window.__svAudioWantName = '';
  function esc(s){ return String(s).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;'); }
  window.svAudioRender = function(){
    var want = window.__svAudioWantId || '';
    var devs = window.__svAudioDevs || [];
    var cur = want ? (window.__svAudioWantName || '未知设备') : '系统默认';
    var h = '<div class=sv-audio-item data-on=' + (want ? 0 : 1) + ' onclick=window.svApi.audio_pick(0)><span class=sv-audio-dot></span><span class=sv-audio-name>跟随系统默认</span></div>';
    for(var i=0;i<devs.length;i++){
      var d = devs[i]; if(!d || !d.id) continue;
      var nm = d.label || ('输出设备 ' + (i + 1));
      var on = (d.id === want) ? 1 : 0;
      if(on) cur = nm;
      h += '<div class=sv-audio-item data-on=' + on + ' onclick=window.svApi.audio_pick(' + (i + 1) + ')><span class=sv-audio-dot></span><span class=sv-audio-name>' + esc(nm) + '</span></div>';
    }
    var box = document.getElementById('sv_audio_list');
    if(box){
      if(!devs.length) h += '<div class=sv-audio-note>没读到输出设备：Chromium 在没授权时不给设备表。关掉本窗口再开一次即可（会弹一次麦克风授权，允许就行）。</div>';
      box.innerHTML = h;
    }
    var c = document.getElementById('sv_audio_cur');
    if(c) c.textContent = cur;
  };
  function rep(m){ try{ window.chrome.webview.postMessage(JSON.stringify({fn:'audio_diag',args:[String(m)]})); }catch(e){} }
  window.svAudioEnsure = function(reason){
    if(window.__svAudioStop) return;
    var want = window.__svAudioWant || '';
    var els = document.querySelectorAll('video,audio');
    var dispatched = 0;
    for(var i=0;i<els.length;i++){
      var el = els[i];
      if(!el || typeof el.setSinkId !== 'function') continue;
      var cur = el.sinkId || '';
      if(cur === want){ window.__svAudioFails = 0; window.__svAudioAbort = 0; continue; }
      dispatched++;
      (function(e2, idx){
        try{
          var p = e2.setSinkId(want);
          if(p && typeof p.then === 'function'){
            p.then(function(){ rep('sink-ok idx=' + idx + ' want=' + (want || 'DEFAULT') + ' r=' + (reason || '')); window.__svAudioFails = 0; window.__svAudioAbort = 0; },
                   function(err){
                     var name = (err && err.name) || String(err);
                     if(name === 'AbortError'){
                       window.__svAudioAbort = (window.__svAudioAbort || 0) + 1;
                       rep('SINKABORT idx=' + idx + ' want=' + (want || 'DEFAULT') + ' r=' + (reason || '') + ' abort=' + window.__svAudioAbort);
                       return;
                     }
                     window.__svAudioFails = (window.__svAudioFails || 0) + 1;
                     rep('SINKFAIL idx=' + idx + ' want=' + (want || 'DEFAULT') + ' err=' + name + ' fails=' + window.__svAudioFails + ' r=' + (reason || '') + (name === 'SecurityError' ? ' 提示:SecurityError=该源没有麦克风授权,而它是 setSinkId 的隐式同意' : ''));
                     if(window.__svAudioFails >= 6){ window.__svAudioStop = true; rep('SINKGIVEUP 连续 6 次失败，停止改道（设备可能已拔出或被独占），直到下次重新选择'); }
                   });
          }
        }catch(err){ rep('SINKTHROW idx=' + idx + ' err=' + ((err && err.name) || err)); }
      })(el, i);
    }
    if(dispatched > 0) rep('ensure r=' + (reason || '') + ' want=' + (want || 'DEFAULT') + ' els=' + els.length + ' dispatched=' + dispatched);
  };
  window.svAudioSetWant = function(id, name, reason){
    var v = (typeof id === 'string') ? id : '';
    if(v !== (window.__svAudioWant || '')){ window.__svAudioFails = 0; window.__svAudioAbort = 0; window.__svAudioStop = false; }
    window.__svAudioWant = v;
    window.__svAudioWantId = v;
    window.__svAudioWantName = (typeof name === 'string') ? name : '';
    try{ window.svAudioRender(); }catch(e){}
    try{ window.svAudioEnsure(reason); }catch(e){}
  };
  // 播放器元素会被页面随时重建（切 P、换清晰度、进直播、听视频模式），新元素默认回到系统设备，
  // 所以必须常驻兜底，不能只在导航时设一次。目标已达成的元素直接跳过，不产生重复 setSinkId。
  setInterval(function(){ try{ window.svAudioEnsure('tick'); }catch(e){} }, 2000);
  // 设备名受麦克风权限保护：授权只在这一轮里借一次（C# 侧用完收回），拿不到名字就退回「输出设备 N」
  window.svAudioEnum = function(needMic){
    var md = navigator.mediaDevices;
    if(!md || typeof md.enumerateDevices !== 'function'){ rep('ENUMNOAPI'); return; }
    function send(list){
      var out = [];
      var ao = 0, emptyId = 0, emptyLabel = 0;
      try{
        for(var i=0;i<list.length;i++){
          var d = list[i];
          if(d.kind === 'audiooutput'){
            ao++;
            if(!d.deviceId) emptyId++;
            if(!d.label) emptyLabel++;
            if(d.deviceId) out.push({ id: d.deviceId, label: d.label || '' });
          }
        }
      }catch(e){ rep('ENUMBUILDFAIL'); }
      // diag 是「枚举到底坏没坏」的唯一现场依据：按 MDN，未授权只会隐藏 label，deviceId 仍应有值；
      // 如果 ao 很小且 emptyId 占满，说明拿到的是假设备表（受限启动环境/音频服务没起来），
      // 不是「本机真的只有一路输出」。
      var diag = 'raw=' + list.length + ' ao=' + ao + ' emptyId=' + emptyId + ' emptyLabel=' + emptyLabel
               + ' secure=' + (window.isSecureContext ? 1 : 0) + ' md=' + (navigator.mediaDevices ? 1 : 0) + ' top=' + (window.top === window.self ? 1 : 0);
      window.__svAudioDevs = out;
      try{ window.svAudioRender(); }catch(e){}
      try{ window.chrome.webview.postMessage(JSON.stringify({fn:'audio_devs',args:[JSON.stringify(out), needMic ? '1' : '0', diag]})); }catch(e){ rep('ENUMPOSTFAIL n=' + out.length); }
    }
    function hasLabel(list){ for(var i=0;i<list.length;i++){ if(list[i].kind === 'audiooutput' && list[i].label) return true; } return false; }
    md.enumerateDevices().then(function(l){
      if(hasLabel(l) || !needMic || typeof md.getUserMedia !== 'function'){ send(l); return; }
      md.getUserMedia({audio:true}).then(function(st){
        try{ st.getTracks().forEach(function(t){ try{ t.stop(); }catch(e){} }); }catch(e){}
        return md.enumerateDevices();
      }).then(function(l2){ rep('ENUM_LABELS_OK'); send(l2); },
        function(err){ rep('ENUM_MIC_FAIL err=' + ((err && err.name) || err) + '（改用无名列表，按序号选）'); send(l); });
    }, function(err){ rep('ENUM_FAIL err=' + ((err && err.name) || err)); });
  };
  // 开机自报一次设备表（不申请麦克风，只有 id 没有名字）。刻意写在页面里而不是由 C# 下发：
  // 实测 navdone 时渲染进程正堵，那条 RunJs 撞上 gate full 被丢弃 —— 靠注入队列就会时灵时不灵。
  setTimeout(function(){ try{ window.svAudioEnum(false); }catch(e){ rep('ENUM_BOOT_FAIL err=' + ((e && e.name) || e)); } }, 3000);
  // 「更多 → 输出设备」的弹窗由 ToolbarRenderer 的 svShowAudio 负责开关，
  // 打开时它会调 svApi.audio_open() 让 C# 转一圈枚举（枚举只在页面里做得到）。
})();

  // ---- 视频倍速保持（快捷键每次 ±0.5x，暂停恢复/切P/换清晰度仍保持设定速度）----
  (function(){
    if(window.top !== window.self) return;
    if(window.__svSpdInit) return;
    window.__svSpdInit = true;
    window.__svSpeed = 1.0;
    window.__svSpeedLocked = false;
    function pickVid(){
      var s=['.bpx-player-container video','.bpx-player video','#bilibili-player video'];
      for(var i=0;i<s.length;i++){ var e=document.querySelector(s[i]); if(e) return e; }
      var a=document.querySelectorAll('video');
      for(var j=0;j<a.length;j++){ if(!a[j].paused && a[j].videoWidth>0) return a[j]; }
      for(var k=0;k<a.length;k++){ if(a[k].videoWidth>0) return a[k]; }
      return a.length ? a[0] : null;
    }
    function bindVid(v){
      if(!v || v.__svSpdBound) return;
      v.__svSpdBound = true;
      var keep = function(){
        if(!window.__svSpeedLocked) return;
        var w = window.__svSpeed || 1.0;
        try{ if(Math.abs((v.playbackRate||1) - w) > 0.01) v.playbackRate = w; }catch(e){}
        setTimeout(function(){
          if(!window.__svSpeedLocked) return;
          var w2 = window.__svSpeed || 1.0;
          try{ if(Math.abs((v.playbackRate||1) - w2) > 0.01) v.playbackRate = w2; }catch(e){}
        }, 60);
      };
      v.addEventListener('play', keep);
      v.addEventListener('playing', keep);
      v.addEventListener('loadedmetadata', keep);
      v.addEventListener('ratechange', function(){
        if(!window.__svSpeedLocked) return;
        var w = window.__svSpeed || 1.0;
        if(Math.abs((v.playbackRate||1) - w) > 0.01){
          try{ v.playbackRate = w; }catch(e){}
        }
      });
    }
    window.svEnsureSpeed = function(){
      if(!window.__svSpeedLocked) return;
      var v = pickVid();
      if(!v) return;
      bindVid(v);
      var w = window.__svSpeed || 1.0;
      try{ if(Math.abs((v.playbackRate||1) - w) > 0.01) v.playbackRate = w; }catch(e){}
    };
    window.svSetSpeed = function(r){
      var n = parseFloat(r);
      if(!(n >= 0.5 && n <= 16.0)) return;
      window.__svSpeed = n;
      window.__svSpeedLocked = true;
      window.svEnsureSpeed();
    };
    window.svUnlockSpeed = function(){
      window.__svSpeed = 1.0;
      window.__svSpeedLocked = false;
      var v = pickVid();
      if(v){ try{ v.playbackRate = 1.0; }catch(e){} }
    };
    setInterval(function(){ try{ window.svEnsureSpeed(); }catch(e){} }, 1500);
  })();



";
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string raw = e.TryGetWebMessageAsString();
                if (string.IsNullOrEmpty(raw)) return;
                var msg = JsonSerializer.Deserialize<JsMsg>(raw);
                if (msg == null || string.IsNullOrEmpty(msg.fn)) return;
                try
                {
                    switch (msg.fn)
                    {
                        case "jslog": try { Log("JS: " + GetArg(msg, 0)); } catch { } break;
                        case "audio_open": try { AudioOpenPicker(); } catch (Exception exa) { Log("audio_open ERR: " + exa.Message); } break;
                        case "audio_pick": try { AudioPick(GetArg(msg, 0)); } catch (Exception exa) { Log("audio_pick ERR: " + exa.Message); } break;
                        case "audio_devs": try { AudioDevicesFromJs(GetArg(msg, 0), GetArg(msg, 1), GetArg(msg, 2)); } catch (Exception exa) { Log("audio_devs ERR: " + exa.Message); } break;
                        case "audio_diag": try { AudioDiag(GetArg(msg, 0)); } catch (Exception exa) { Log("audio_diag ERR: " + exa.Message); } break;
                    // 更多与收藏均已升级为模态弹窗（由 Deactivate -> CloseAllPopups 统一收起），保留兼容壳
                    case "float_state": break;
                    // FIX-20260915b: 页内轮询发现工具栏 DOM 被页面重建干掉时，走这里强制重注入
                    case "toolbar_lost": Log("toolbar lost -> reinject"); try { toolbarRenderer?.InvalidateInjectSignature(); } catch { } InjectToolbarForce(); break;
                    case "navigate": Navigate(GetArg(msg, 0)); break;
                    // P1-11: 原本这 5 个 case 各是 300+ 字符的单行，已提成方法（见文件末尾 HandleXxx）
                    case "go_back": HandleGoBack(); break;
                    case "go_forward": HandleGoForward(); break;
                    case "toolbar_hover": HandleToolbarHover(GetArg(msg, 0)); break;
                    case "modal_open": HandleModalOpen(); break;
                    case "modal_close": HandleModalClose(); break;
                    case "select_label": { int idx; if (int.TryParse(GetArg(msg, 0), out idx)) SelectLabel(idx); } break;
                    case "add_label": AddLabel(GetArg(msg, 0), GetArg(msg, 1)); break;
                    case "delete_label": { int idx; if (int.TryParse(GetArg(msg, 0), out idx)) DeleteLabel(idx); } break;
                    case "save_hotkeys": SaveHotkeys(GetArg(msg, 0)); break;
                    case "toggle_clear_cache": ToggleClearCache(); break;
                    case "danmaku_toggle": ToggleDanmaku(); break;
                    case "danmaku_position":
                        {
                            string p = GetArg(msg, 0);
                            Log("danmaku position -> " + p);
                            danmakuOverlay?.SetPosition(p);
                            ScheduleConfigSave();
                            RunJs("(function(){if(window.svDmSyncPos)window.svDmSyncPos(" + JsonSerializer.Serialize(p ?? "") + ");})()");
                        }
                        break;
                    case "danmaku_block": SaveDanmakuBlock(GetArg(msg, 0)); break;
                    case "danmaku_duration": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuDurationChanged(v); } break;
                    case "live_danmaku_toggle": ToggleLiveDanmaku(); break;
                    case "live_danmaku_position":
                        {
                            string p = GetArg(msg, 0);
                            Log("live danmaku position -> " + p);
                            danmakuOverlay?.SetLivePosition(p);
                            ScheduleConfigSave();
                            RunJs("(function(){if(window.svLiveDmSyncPos)window.svLiveDmSyncPos(" + JsonSerializer.Serialize(p ?? "") + ");})()");
                        }
                        break;
                    case "live_danmaku_block": SaveLiveDanmakuBlock(GetArg(msg, 0)); break;
                    case "live_danmaku_duration": { int v; if (int.TryParse(GetArg(msg, 0), out v)) LiveDanmakuDurationChanged(v); } break;
                    case "live_danmaku_max": { int v; if (int.TryParse(GetArg(msg, 0), out v)) LiveDanmakuMaxChanged(v); } break;
                    case "danmaku_max": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuMaxChanged(v); } break;
                    case "danmaku_opacity": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuOpacityChanged(v); } break;
                    case "danmaku_font_scale": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuFontScaleChanged(v); } break;
                    case "danmaku_lanes": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuLanesChanged(v); } break;
                    case "danmaku_screen": { int v; if (int.TryParse(GetArg(msg, 0), out v)) DanmakuScreenChanged(v); } break;
                    case "danmaku_merge_toggle": ToggleDanmakuMerge(); break;
                    case "live_danmaku_gift_toggle": ToggleLiveGift(); break;
                    case "live_danmaku_sys_toggle": ToggleLiveSys(); break;
                    case "live_danmaku_comment_toggle": ToggleLiveComment(); break;
                    case "live_danmaku_sc_toggle": ToggleLiveSc(); break;
                    case "preset_apply": { int idx; if (int.TryParse(GetArg(msg, 0), out idx)) ApplyScenePreset(idx); } break;
                    case "preset_save": { int idx; if (int.TryParse(GetArg(msg, 0), out idx)) SaveCurrentToPreset(idx); } break;
                    case "snap_edge_toggle": ToggleSnapToEdge(); break;
                    case "lock_ratio_toggle": ToggleLockAspectRatio(); break;
                    case "edge_anchor_toggle": ToggleEdgeAnchor(); break;
                    case "video_only_toggle": ToggleVideoOnly(); break;
                    case "live_chat_log": LogLiveChat(GetArg(msg, 0)); break;
                    case "danmaku_fetch": _ = RefreshDanmakuForCurrentUrl(); break;
                    case "seek_diag": Log("seekdiag " + GetArg(msg, 0)); break;
                    case "live_dm": OnLiveDmFromJs(GetArg(msg, 0), GetArg(msg, 1)); break;
                    case "toolbar_delay": { int v; if (int.TryParse(GetArg(msg, 0), out v)) SetToolbarHideMs(v); } break;
                    case "fs_zoom":
                        {
                            string v = GetArg(msg, 0);
                            bool sh = (v == "1" || v == "true");
                            if (sh != _fsShrink)
                            {
                                _fsShrink = sh;
                                Log("fullscreen shrink -> " + (sh ? "on" : "off"));
                                ApplyUiScale();
                                SyncEscapeSuppress(); // FIX-20260916d: 全屏状态变化要重算「ESC 是否屏蔽」
                            }
                        }
                        break;
                    case "toggle_hole": ToggleMouseHole(); break;
                    case "set_opacity": { int v; if(int.TryParse(GetArg(msg,0), out v)) SetOpacityAbsolute(v); } break;
                    case "set_hole": { int v; if(int.TryParse(GetArg(msg,0), out v)) SetHoleRadius(v); } break;
                    case "set_toast": { int v; if(int.TryParse(GetArg(msg,0), out v)) SetToastDuration(v); } break;
                    case "suspend_hotkeys": Log("hotkeys suspend"); hotkeys?.Suspend(); break;
                    case "resume_hotkeys": Log("hotkeys resume"); hotkeys?.Resume(); break;
                    case "quit": this.Close(); break;
                }
                }
                catch (Exception exSwitch)
                {
                    try { Log("OnWebMessage SW ERR fn=" + (msg != null ? msg.fn : "?") + ": " + exSwitch.Message); } catch { }
                }
            }
            catch (Exception ex) { Log("OnWebMessage ERR: " + ex); }
        }

        // ===== P1-11: OnWebMessage 拆分 =====
        // 原来 go_back / go_forward / toolbar_hover / modal_open / modal_close 各是 300+ 字符的单行
        // （内含状态机、导航锁、延迟任务、多路日志），无法断点调试、无法单测，改一处极易伤到相邻分支。
        // 现各自提成方法；弹幕层「临时隐藏 / 按需恢复」抽成两个共用方法（四个调用点共用一份语义）。

        /// <summary>弹幕投影层按需恢复（悬停离开 / 弹窗关闭等路径共用）。</summary>
        private void RestoreOverlayIfNeeded(string reason)
        {
            try
            {
                bool hasMedia = _isLive || !string.IsNullOrEmpty(currentDanmakuKey);
                if (!hasMedia) return;
                bool en = _isLive ? config.live_danmaku.enabled : config.danmaku.enabled;
                if (en && danmakuOverlay != null && !danmakuOverlay.Visible)
                {
                    Log("overlay restore by " + reason);
                    danmakuOverlay.ShowNoActivate();
                }
            }
            catch { }
        }

        /// <summary>弹幕投影层临时隐藏（鼠标移到工具栏上 / 打开设置弹窗时共用）。</summary>
        private void HideOverlayTemporarily(string reason)
        {
            try
            {
                if (danmakuOverlay != null && danmakuOverlay.Visible)
                {
                    _toolbarHoverHidden = true;
                    _lastToolbarHoverAt = DateTime.Now;
                    danmakuOverlay.Hide();
                    Log("overlay hidden by " + reason);
                }
            }
            catch { }
        }

        private void HandleGoBack()
        {
            if (_navBusy) { Log("go_back ignored (nav busy)"); return; }
            _navBusy = true;
            try
            {
                bool did = false;
                var wv = webView?.CoreWebView2;
                if (wv != null && wv.CanGoBack) { wv.GoBack(); did = true; Log("go_back GoBack called canBack=" + wv.CanGoBack); }
                if (!did) { Log("go_back history.back fallback"); RunJs("try{history.back()}catch(e){}"); }
                if (did && _navPos > 0) _navPos--;
                Log("go_back navPos=" + _navPos + "/" + _navMax);
            }
            catch (Exception ex) { Log("go_back ERR: " + ex.Message); try { RunJs("try{history.back()}catch(e){}"); } catch { } }
            _ = System.Threading.Tasks.Task.Delay(1200).ContinueWith(t => { try { this.BeginInvoke((Action)(() => _navBusy = false)); } catch { _navBusy = false; } });
            _ = System.Threading.Tasks.Task.Delay(120).ContinueWith(t => { try { this.BeginInvoke((Action)UpdateNavButtons); } catch { } });
        }

        private void HandleGoForward()
        {
            if (_navBusy) { Log("go_forward ignored (nav busy)"); return; }
            _navBusy = true;
            try
            {
                bool did = false;
                var wv = webView?.CoreWebView2;
                if (wv != null && wv.CanGoForward) { wv.GoForward(); did = true; Log("go_forward GoForward called canFwd=" + wv.CanGoForward); }
                if (!did) { Log("go_forward history.forward fallback"); RunJs("try{history.forward()}catch(e){}"); }
                if (did && _navPos < _navMax) _navPos++;
                Log("go_forward navPos=" + _navPos + "/" + _navMax);
            }
            catch (Exception ex) { Log("go_forward ERR: " + ex.Message); try { RunJs("try{history.forward()}catch(e){}"); } catch { } }
            _ = System.Threading.Tasks.Task.Delay(1200).ContinueWith(t => { try { this.BeginInvoke((Action)(() => _navBusy = false)); } catch { _navBusy = false; } });
            _ = System.Threading.Tasks.Task.Delay(120).ContinueWith(t => { try { this.BeginInvoke((Action)UpdateNavButtons); } catch { } });
        }

        private void HandleToolbarHover(string v)
        {
            _lastToolbarHoverAt = DateTime.Now;
            Log("toolbar_hover " + v + " hidden=" + _toolbarHoverHidden + " vis=" + (danmakuOverlay?.Visible == true) + " live=" + _isLive + " modal=" + _modalOpen);
            if (v == "enter")
            {
                HideOverlayTemporarily("hover");
                return;
            }
            if (!_toolbarHoverHidden) return;
            _toolbarHoverHidden = false;
            if (_modalOpen) { Log("overlay restore suppressed (modal open)"); return; }
            RestoreOverlayIfNeeded("hover leave");
        }

        private void HandleModalOpen()
        {
            _modalOpen = true;
            Log("modal_open");
            HideOverlayTemporarily("modal_open");
            hotkeys?.Suspend();
        }

        private void HandleModalClose()
        {
            _modalOpen = false;
            Log("modal_close");
            hotkeys?.Resume();
            if (_toolbarHoverHidden) _toolbarHoverHidden = false;
            RestoreOverlayIfNeeded("modal_close");
        }

        private static string GetArg(JsMsg msg, int i)
        {
            if (msg.args != null && i < msg.args.Count)
            {
                var el = msg.args[i];
                if (el.ValueKind == JsonValueKind.String) return el.GetString();
                if (el.ValueKind == JsonValueKind.Number) return el.GetRawText();
                return el.ToString();
            }
            return "";
        }

        private class JsMsg
        {
            public string fn { get; set; }
            public List<JsonElement> args { get; set; }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            _navBusy = false; // P3-5: 导航完成即可继续后退/前进
            try { InitLog.Write("NAVCOMPLETED @" + DateTime.Now.ToString("HH:mm:ss.fff") + " ok=" + e.IsSuccess + " url=" + webView.CoreWebView2.Source); } catch (Exception ex) { Log("NAVCOMPLETED LOG ERR: " + ex); }
            // 页面重建后旧弹窗/地址栏焦点已销毁，强制恢复热键（防挂起残留导致 9/0 等失效）
            _modalOpen = false;
            try { hotkeys?.Resume(); } catch {}
            // PROBE-20261005: 整页导航后**强制**重装两个低级钩子。原来这里是 EnsureHooks(false)，
            // 它只能补「句柄为空」的情形；而钩子被系统摘除时我们手里的句柄仍是非零假值，false 分支
            // 永远看不见，只能等 90 秒看门狗 —— 与用户报的「跳转后侧键失灵、等好一会才恢复」同一时间尺度。
            // 顺带清掉 _kbHeldAt，避免导航瞬间丢 KEYUP 把某个键锁成「长按中」。
            try { hotkeys?.EnsureHooks(true, "nav"); } catch {}
            if (e.IsSuccess)
            {
                string last = NormalizeUrl(webView.CoreWebView2.Source);
                if (last != null)
                {
                    config.url = last;
                    ScheduleConfigSave();
                }
            }
            // 同步收藏选中态与导航按钮（BV+p）
            try
            {
                string cur = webView.CoreWebView2.Source ?? config.url ?? "";
                int idx = FindLabelIndexForUrl(cur);
                string bvid2 = DanmakuService.ExtractBvid(cur) ?? "null";
                string page2 = DanmakuService.ExtractPage(cur) ?? "1";
                if (idx != selectedLabel) Log("fav nav match bvid=" + bvid2 + " p=" + page2 + " -> idx=" + idx + " prev=" + selectedLabel);
                if (idx != selectedLabel) selectedLabel = idx;
            } catch (Exception ex) { Log("fav nav ERR: " + ex.Message); }
            // FIX-20260915b: 整页导航后页面是全新的，弹幕/沉浸残留的 pointer-events:none 必须清掉，
            // 否则鼠标点击全部穿透到下层（表现就是「网页内部点不动」）。
            RunJs("try{document.body.style.pointerEvents='';}catch(e){}");
            // FIX-20260915o: 沉浸态在整页导航后必须重建（样式 + 标志位 + 进度条），否则滚动条与 B 站原生元素都会回来。
            // 放在清 pointer-events 之后派发，渲染进程按 FIFO 执行，最终 body.pointerEvents 仍是 'none'（沉浸态本意）。
            ImmersiveManager.EnsureImmersive(this, "navdone");
            InjectToolbarForce();
            // 整页导航换了文档，页内 __svAudioWant 与 __svSpeed 会退回初始值，必须重新推一次（并按新 origin 补授权）
            PushPlaybackSpeed();
            AudioRestoreMicIfNeeded("navdone");
            PushAudioSink("navdone");
            CheckAudioBridge("navdone");
            _ = System.Threading.Tasks.Task.Delay(150).ContinueWith(_ => { try { this.BeginInvoke((Action)UpdateNavButtons); } catch {} });
            // 兜底：若在全屏缩小态发生整页跳转（fullscreenchange 可能不触发），恢复基准缩放
            if (_fsShrink) { _fsShrink = false; ApplyUiScale(); SyncEscapeSuppress(); } // FIX-20260916d: 同上
            _ = RefreshDanmakuForCurrentUrl();
        }

        private static readonly HashSet<string> BiliTrackQueryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "spm_id_from", "vd_source", "from_source", "search_source", "vt",
            "track_id", "trackid", "caid", "resource_id", "source_id",
            "request_id", "from_spmid", "creative_id", "linked_creative_id", "seid", "ts", "web_location"
        };

        /// <summary>
        /// 净化书签 URL：规范协议并去掉 B 站追踪参数（spm_id_from / vd_source 等），
        /// 保留分 P (?p=)、时间 (?t=) 与搜索关键词 (?keyword=) 等实质参数。
        /// </summary>
        internal static string CleanBookmarkUrl(string url)
        {
            string norm = NormalizeUrl(url);
            if (norm == null) return null;
            try
            {
                var u = new Uri(norm);
                if (string.IsNullOrEmpty(u.Query) || !u.Host.EndsWith("bilibili.com", StringComparison.OrdinalIgnoreCase))
                    return norm;
                string rawQ = u.Query.TrimStart('?');
                var kept = new List<string>();
                foreach (var seg in rawQ.Split('&'))
                {
                    if (string.IsNullOrEmpty(seg)) continue;
                    int eq = seg.IndexOf('=');
                    string k = eq >= 0 ? seg.Substring(0, eq) : seg;
                    if (BiliTrackQueryKeys.Contains(k)) continue;
                    kept.Add(seg);
                }
                var ub = new UriBuilder(u) { Query = kept.Count > 0 ? string.Join("&", kept) : "" };
                // UriBuilder 默认会给 http/https 拼上 :80/:443，清理默认端口
                if ((ub.Scheme == "https" && ub.Port == 443) || (ub.Scheme == "http" && ub.Port == 80)) ub.Port = -1;
                return ub.Uri.ToString();
            }
            catch { return norm; }
        }

        internal static string BuildBookmarkMatchKey(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            string live = DanmakuService.ExtractLiveRoomId(url);
            if (!string.IsNullOrEmpty(live)) return "live:" + live;
            string ep = DanmakuService.ExtractBangumiEpId(url);
            if (!string.IsNullOrEmpty(ep)) return "ep:" + ep;
            string ss = DanmakuService.ExtractBangumiSeasonId(url);
            if (!string.IsNullOrEmpty(ss)) return "ss:" + ss;
            string bvid = DanmakuService.ExtractBvid(url);
            if (!string.IsNullOrEmpty(bvid))
            {
                int p = 1; int.TryParse(DanmakuService.ExtractPage(url) ?? "1", out p);
                if (p < 1) p = 1;
                return "bv:" + bvid + ":p" + p;
            }
            string aid = DanmakuService.ExtractAid(url);
            if (!string.IsNullOrEmpty(aid))
            {
                int p = 1; int.TryParse(DanmakuService.ExtractPage(url) ?? "1", out p);
                if (p < 1) p = 1;
                return "av:" + aid + ":p" + p;
            }
            string clean = CleanBookmarkUrl(url);
            return clean != null ? ("url:" + clean.TrimEnd('/')) : null;
        }

        internal int FindLabelIndexForUrl(string url)
        {
            try
            {
                string key = BuildBookmarkMatchKey(url);
                if (string.IsNullOrEmpty(key)) return -1;
                for (int i = 0; i < labels.Count; i++)
                {
                    string lk = BuildBookmarkMatchKey(labels[i].url);
                    if (lk != null && string.Equals(lk, key, StringComparison.OrdinalIgnoreCase)) return i;
                }
            } catch {}
            return -1;
        }

        private void UpdateNavButtons()
        {
            try
            {
                bool canBack = false, canFwd = false, okBack = true, okFwd = true;
                try { canBack = webView?.CoreWebView2?.CanGoBack == true; } catch { okBack = false; }
                try { canFwd = webView?.CoreWebView2?.CanGoForward == true; } catch { okFwd = false; }
                // 按钮亮灭只以 WebView2 真实历史为准（CanGoBack/CanGoForward 已覆盖同文档SPA历史），页内跳转会令 _navPos 漂移、旧计数兜底会「亮着点不动」，仅在读取异常时才回退计数（PIT-113）
                if (!okBack && _navPos > 0) canBack = true;
                if (!okFwd && _navPos < _navMax) canFwd = true;
                RunJs($"window.__svBack={(canBack?"true":"false")};window.__svFwd={(canFwd?"true":"false")};window.svUpdateNav&&window.svUpdateNav();");
            } catch {}
        }

        private void OnSourceChanged(object sender, CoreWebView2SourceChangedEventArgs e)
        {
            try
            {
                _navBusy = false; // 同文档(SPA pushState)后退/前进只触发 SourceChanged、不触发 NavigationCompleted，必须在此释放导航锁（PIT-113）
                // FIX-20260915: SPA 站内跳转只触发 SourceChanged、不走 NavigationCompleted。
                // 若此前有弹窗挂起热键(modal_open→Suspend)而弹窗随页面一起销毁，会收不到 modal_close，
                // 导致全部快捷键永久失灵只能重启。在此强制恢复 + 钩子自检。
                if (_modalOpen) { try { InitLog.Write("hotkeys resume by sourcechanged"); } catch { } }
                _modalOpen = false;
                try { hotkeys?.Resume(); } catch { }
                try { hotkeys?.EnsureHooks(false); } catch { }
                string url = webView.CoreWebView2.Source ?? "";
                // 同步收藏夹选中态：每次 SourceChanged 都全量重建工具栏（BV+p 单源）。
                // 之前仅 idx 变化时才 Inject，配合 navigate/go_back 的 optimistic -1 会导致
                // 回退到非收藏 P 时 idx(-1)==selectedLabel(-1) 跳过重建，★ 黄色残留。
                try
                {
                    string normSrc = NormalizeUrl(url);
                    if (normSrc != null && normSrc != config.url) { config.url = normSrc; ScheduleConfigSave(); }
                    int idx = FindLabelIndexForUrl(url);
                    string bvid = DanmakuService.ExtractBvid(url) ?? "null";
                    string page = DanmakuService.ExtractPage(url) ?? "1";
                    Log("fav match url=" + url + " bvid=" + bvid + " p=" + page + " -> idx=" + idx + " prev=" + selectedLabel);
                    selectedLabel = idx;
                    InjectToolbar();
                    _ = System.Threading.Tasks.Task.Delay(150).ContinueWith(_ => { try { this.BeginInvoke((Action)UpdateNavButtons); } catch {} });
                } catch (Exception ex) { Log("fav match ERR: " + ex.Message); }
                // 全量触发以保证直播切房间/点播切P都能重连日志；非 B 站也触发以便及时退出直播态
                Log("SOURCECHANGED " + url);
                _ = RefreshDanmakuForCurrentUrl();
            }
            catch { }
        }

        private string CurrentUrl()
        {
            try
            {
                // WebView2 仅允许 UI 线程访问 CoreWebView2；EnsureCoreWebView2Async 的 ContinueWith 回调在线程池
                // 线程执行，此时访问会抛 InvalidOperationException。非 UI 线程直接回退 config.url（PIT-104）
                if (InvokeRequired) return config.url;
                return webView.CoreWebView2.Source ?? config.url;
            }
            catch (Exception ex) { Log("CurrentUrl ERR: " + ex); return config.url; }
        }

        private static string NormalizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            url = url.Trim();
            Uri u = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u))
                Uri.TryCreate("https://" + url, UriKind.Absolute, out u);
            if (u != null && (u.Scheme == "http" || u.Scheme == "https") && !string.IsNullOrEmpty(u.Host))
                return u.ToString();
            return null;
        }

        private void Navigate(string url)
        {
            string norm = NormalizeUrl(url);
            if (norm == null)
            {
                Log("Navigate rejected: " + url);
                RunJs("alert('仅支持 http/https 链接');");
                return;
            }
            // 地址栏回车/前往时焦点仍在输入框，blur 不触发会导致 hotkeys 永久挂起；导航即强制恢复
            _modalOpen = false;
            try { hotkeys?.Resume(); } catch {}
            try { hotkeys?.EnsureHooks(false); } catch {}
            Log("navigate resume hotkeys url=" + norm);
            config.url = norm;
            ScheduleConfigSave();
            _navPos++; if (_navPos > _navMax) _navMax = _navPos;
            try { webView.CoreWebView2.Navigate(norm); } catch (Exception ex) { Log("Navigate ERR: " + ex); }
        }

        private void SelectLabel(int idx)
        {
            if (idx >= 0 && idx < labels.Count)
            {
                selectedLabel = idx;
                Navigate(labels[idx].url);
            }
        }

        private void AddLabel(string title, string url)
        {
            string clean = CleanBookmarkUrl(url);
            if (string.IsNullOrEmpty(clean))
            {
                ShowToast("仅支持 http/https 链接");
                return;
            }
            string finalTitle = string.IsNullOrWhiteSpace(title) ? clean : title.Trim();
            int existing = FindLabelIndexForUrl(clean);
            if (existing >= 0 && existing < labels.Count)
            {
                labels[existing].title = finalTitle;
                labels[existing].url = clean;
                AppConfig.SaveLabels(labels);
                InjectToolbar();
                ShowToast("已在收藏夹中，已更新标题");
                return;
            }
            labels.Add(new LabelItem { title = finalTitle, url = clean });
            AppConfig.SaveLabels(labels);
            InjectToolbar();
            ShowToast("已加入收藏夹");
        }

        private void DeleteLabel(int idx)
        {
            if (idx >= 0 && idx < labels.Count)
            {
                if (selectedLabel == idx) selectedLabel = -1;
                else if (selectedLabel > idx) selectedLabel--;
                labels.RemoveAt(idx);
                AppConfig.SaveLabels(labels);
                InjectToolbar();
            }
        }

        private void ToggleClearCache()
        {
            config.auto_clear_cache = !config.auto_clear_cache;
            ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_cache_sw');if(el)el.checked=" + (config.auto_clear_cache ? "true" : "false") + ";})()");
        }

    }
}
// test
