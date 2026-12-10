using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    public partial class MainForm
    {
        // FIX-20260915c: 弹幕同步轮询的慢往返日志节流时间戳
        private long _lastSyncLagLogAt = 0;
        private long _lastSyncErrLogAt = 0;
        // 同一 key 的失败/残缺重试次数（最多 2 次）；新 key 会归零
        private int _dmFetchAttempts = 0;
        private string _dmFetchAttemptKey = null;

        private void ScheduleDanmakuRetry(string key)
        {
            if (key != currentDanmakuKey) return;
            if (_dmFetchAttemptKey != key) { _dmFetchAttemptKey = key; _dmFetchAttempts = 0; }
            if (_dmFetchAttempts >= 2) { Log("danmaku retry give up " + key); return; }
            _dmFetchAttempts++;
            int delay = _dmFetchAttempts == 1 ? 2000 : 5000;
            Log("danmaku retry " + _dmFetchAttempts + "/2 in " + delay + "ms for " + key);
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(delay);
                    if (!IsHandleCreated || IsDisposed) return;
                    BeginInvoke((Action)(() =>
                    {
                        if (key == currentDanmakuKey && _dmLoadedKey != key && _dmInflightKey != key)
                            _ = RefreshDanmakuForCurrentUrl();
                    }));
                }
                catch { }
            });
        }

        private async System.Threading.Tasks.Task SyncDanmakuVideoState()
        {
            if (danmakuOverlay == null || webView?.CoreWebView2 == null) return;
            // FIX-20260915e: 串行保护。原实现每 500ms 无条件再发一次 ExecuteScriptAsync，
            // 渲染进程变慢时（实测往返 1~10 秒）请求无限堆积成雪崩，把按键脚本堵在队尾。
            // 这里：上一次往返还没回来就直接跳过本次轮询 —— 轮询少一次无所谓，按键不能堵。
            if (System.Threading.Interlocked.CompareExchange(ref _syncBusy, 1, 0) != 0)
            {
                System.Threading.Interlocked.Increment(ref Metrics.JsDropped);
                return;
            }
            try
            {
                // 选取口径与热键/续播完全共用 VideoPickJs（见 MainForm.Hotkeys.cs），不再各写一套
                string js = "(function(){var v=" + VideoPickJs + ";if(!v) return 'novideo'; if(window.__svSpeedLocked){var sw=window.__svSpeed||1;if(Math.abs((v.playbackRate||1)-sw)>0.01){try{v.playbackRate=sw;}catch(e){}}} return JSON.stringify({t:v.currentTime||0, p:!!v.paused, d:v.duration||0, r:v.playbackRate||1});})()";
                // FIX-20260915c: 这行 500ms 一次的轮询往返是「渲染进程响应速度」的基线：
                // 用户没按任何键时它也慢，说明慢在 WebView2/渲染进程侧；它正常而按键慢，
                // 说明慢在按键路径上。最多 3 秒记一条，避免刷屏。
                long _t0 = System.Environment.TickCount64;
                // 这条轮询直接走 CoreWebView2（不在返回路径闸门里），但必须有超时：
                // 渲染进程挂住时 ExecuteScriptAsync 可能长期不返回，_syncBusy 会永久为 1，
                // 之后所有轮询（暂停/续播/断点保存）都不再执行。
                var scriptTask = webView.CoreWebView2.ExecuteScriptAsync(js);
                string res;
                try
                {
                    res = await scriptTask.WaitAsync(TimeSpan.FromMilliseconds(5000));
                }
                catch (TimeoutException)
                {
                    _ = scriptTask.ContinueWith(t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                    long nowT = System.Environment.TickCount64;
                    if (nowT - _lastSyncErrLogAt > 3000)
                    {
                        _lastSyncErrLogAt = nowT;
                        InitLog.Write("sync poll timeout 5000ms (强制复位轮询)");
                    }
                    return;
                }
                long _dt = System.Environment.TickCount64 - _t0;
                if (_dt > 300 && (_t0 - _lastSyncLagLogAt) > 3000)
                {
                    _lastSyncLagLogAt = _t0;
                    InitLog.Write("sync poll js " + _dt + "ms (基线：渲染进程往返)");
                }
                string json = JsonSerializer.Deserialize<string>(res);
                if (json == null || json == "novideo")
                {
                    // 无视频（首页/无播放器）：降频轮询省 IPC，检测到视频后恢复 500ms（PIT-105）
                    SetSyncInterval(3000);
                    return;
                }
                // 有视频：弹幕开启保持 500ms 同步；弹幕全关降为 2s（断点续播精度足够）
                bool dmActive = config.danmaku.enabled || config.live_danmaku.enabled;
                SetSyncInterval(dmActive ? 500 : 2000);
                var doc = JsonSerializer.Deserialize<DanmakuVideoState>(json);
                if (doc != null)
                {
                    // 未锁定倍速时同步页面真实播放倍速（如用户在 B 站播放器手动点选 2x 后再按快捷键加减，能从 2x 顺接）
                    if (!_playbackRateLocked && doc.r >= 0.25 && doc.r <= 16.0) _playbackRate = doc.r;
                    danmakuOverlay.UpdateVideoState(doc.t, doc.p, doc.r);
                    // 暂停/恢复刷新：VOD 立即落盘，直播恢复后跳至最新
                    bool nowPaused = doc.p;
                    if (nowPaused != _lastVideoPaused)
                    {
                        if (_isLive && _lastVideoPaused && !nowPaused)
                        {
                            Log("live resume -> jump to live");
                            _ = JumpLiveToCurrent();
                            ShowToast("已跳至直播最新进度");
                        }
                        else if (!_isLive && !string.IsNullOrEmpty(currentDanmakuKey))
                        {
                            if (doc.t > 3) ResumeStore.Set(currentDanmakuKey, doc.t);
                            if (doc.d > 0 && doc.t >= doc.d - 30) ResumeStore.Clear(currentDanmakuKey);
                            ResumeStore.FlushIfDue(true);
                            Log("pause flush " + currentDanmakuKey + " p=" + nowPaused + " t=" + (int)doc.t);
                        }
                        _lastVideoPaused = nowPaused;
                    }
                    else _lastVideoPaused = nowPaused;
                    _lastVideoT = doc.t;
                    // FIX-20260915f: 播放/暂停状态机自校正。按键后 1.2s 内不校正，
                    // 否则轮询回来的旧值会把刚设下的目标状态改回去（快速连按又会被抵消）。
                    if (System.Environment.TickCount64 - _svPausedSetAt > 1200) _svPaused = nowPaused;
                    // 常规断点续播：记录当前视频播放位置（到期批量落盘）；播到片尾 30s 内视为看完，清除断点
                    if (!string.IsNullOrEmpty(currentDanmakuKey) && !_isLive)
                    {
                        if (doc.d > 0 && doc.t >= doc.d - 30) ResumeStore.Clear(currentDanmakuKey);
                        else if (doc.t > 3) ResumeStore.Set(currentDanmakuKey, doc.t);
                    }
                    ResumeStore.FlushIfDue();
                }
            }
            catch (Exception ex)
            {
                long nowE = System.Environment.TickCount64;
                if (nowE - _lastSyncErrLogAt > 3000)
                {
                    _lastSyncErrLogAt = nowE;
                    InitLog.Write("sync poll ERR: " + ex.Message);
                }
            }
            finally { System.Threading.Interlocked.Exchange(ref _syncBusy, 0); }
        }
        // FIX-20260915e: SyncDanmakuVideoState 串行标志（1=有请求在飞）
        private int _syncBusy = 0;
        // 弹幕同步轮询自适应频率：无视频 3s / 弹幕全关 2s / 弹幕开启 500ms（PIT-105）
        private void SetSyncInterval(int ms)
        {
            try
            {
                if (danmakuSyncTimer != null && danmakuSyncTimer.Interval != ms)
                    danmakuSyncTimer.Interval = ms;
            }
            catch { }
        }
        private class DanmakuVideoState { public double t { get; set; } public bool p { get; set; } public double d { get; set; } public double r { get; set; } = 1.0; }

        // 直播日志缓冲刷写（PIT-105）：高频弹幕合批落盘，避免每弹幕一次打开/写/关文件 IO；
        // 按 800ms 超时或 64KB 阈值批量 flush，轮转检查顺带在 flush 时执行
        private readonly object _liveLogsLock = new object();
        private readonly Dictionary<string, BufferedLog> _liveLogs = new Dictionary<string, BufferedLog>();
        private BufferedLog GetLiveLog(string path)
        {
            lock (_liveLogsLock)
            {
                if (!_liveLogs.TryGetValue(path, out var log))
                {
                    log = new BufferedLog(path);
                    _liveLogs[path] = log;
                }
                return log;
            }
        }
        private void FlushLiveLogs()
        {
            lock (_liveLogsLock)
            {
                foreach (var kv in _liveLogs) { try { kv.Value.Flush(); } catch { } }
            }
        }
        private class BufferedLog
        {
            private readonly string _path;
            private readonly StringBuilder _buf = new StringBuilder();
            private readonly object _lock = new object();
            private DateTime _lastFlush = DateTime.Now;
            private const long MaxBytes = 20L * 1024 * 1024;
            private const int FlushMs = 800;
            private const int MaxBufLen = 65536;

            public BufferedLog(string path) { _path = path; }

            public void Append(string line)
            {
                lock (_lock)
                {
                    _buf.Append(line);
                    if ((DateTime.Now - _lastFlush).TotalMilliseconds >= FlushMs || _buf.Length >= MaxBufLen)
                        FlushLocked();
                }
            }

            public void Flush() { lock (_lock) FlushLocked(); }

            private void FlushLocked()
            {
                if (_buf.Length == 0) return;
                try
                {
                    var fi = new System.IO.FileInfo(_path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string bak = _path + ".1";
                        try { if (System.IO.File.Exists(bak)) System.IO.File.Delete(bak); } catch { }
                        try { System.IO.File.Move(_path, bak); } catch { }
                    }
                    System.IO.File.AppendAllText(_path, _buf.ToString(), System.Text.Encoding.UTF8);
                }
                catch { }
                _buf.Clear();
                _lastFlush = DateTime.Now;
            }
        }

        private void ResetForNewMedia(string reason)
        {
            try { DanmakuService.LastCid = 0; } catch { }
            try { _dmInflightKey = null; } catch { }
            try { _dmLoadedKey = null; } catch { }
            try { fetchCoordinator?.ClearCap(); } catch { }
            try { if (danmakuOverlay != null) danmakuOverlay.ClearFrame(); } catch { }
            if (!string.IsNullOrEmpty(reason)) { try { Log("dm reset: " + reason); } catch { } }
        }

        private System.Threading.Tasks.Task JumpLiveToCurrent()
        {
            string js = @"(function(){try{var v=" + VideoPickJs + @";if(!v)return 'novideo';var jumped=false;try{if(v.seekable&&v.seekable.length){var e=v.seekable.end(v.seekable.length-1); if(isFinite(e)){v.currentTime=e; jumped=true;}}else if(isFinite(v.duration)&&v.duration>0&&v.duration!=Infinity){v.currentTime=v.duration-1; jumped=true;}}catch(e){}try{v.play();}catch(e){}var btn=document.querySelector('.bilibili-live-player-ctrl-live,.blive-player-ctrl-live,[class*=""live""][class*=""btn""],button[title*=""直播""]');if(btn)try{btn.click();}catch(e){}return jumped?'jumped':'play';}catch(e){return 'err:'+e}} )()";
            try { RunJs(js); } catch { }
            return System.Threading.Tasks.Task.CompletedTask;
        }

        // FIX-20261003: 只在「目标确实变化」或「确认要重开一轮」时换令牌。P1-10 的原始意图
        // （连按下一集不要同时跑多套 seg.so 轮询）保留，但不再在入口无条件取消 ——
        // 连按下一集每次都是新 key，照样会走到这里取消上一轮。
        private System.Threading.CancellationToken RestartDmFetchToken()
        {
            var prevCts = _dmFetchCts;
            var cts = new System.Threading.CancellationTokenSource();
            _dmFetchCts = cts;
            try { prevCts?.Cancel(); } catch { }
            try { prevCts?.Dispose(); } catch { }
            return cts.Token;
        }

        private async System.Threading.Tasks.Task RefreshDanmakuForCurrentUrl()
        {
            try
            {
                string url = null;
                try { url = webView.CoreWebView2.Source; } catch { url = config.url; }
                if (string.IsNullOrEmpty(url)) return;
                // FIX-20261003（修 FIX-20260915n/P1-10 的回归）：取消令牌从「方法入口」下移到「确认目标
                // 真的变了 / 确实要重开一轮」的各分支。旧实现在入口无条件 Cancel，而下面又按 key 去重早退，
                // 于是同一次点进视频的 SourceChanged + NavigationCompleted 两次触发里，第二次把刚起还在飞的
                // 拉取取消掉、又不启动新的 —— 表现为「从搜索/首页点进视频就永久无弹幕」。
                // 连带后果：DanmakuService.LastCid 从未被赋值，dmcap 真源通道（oid != LastCid 直接 return）
                // 也一起哑掉，播放器自己下到的几千条只堆在缓冲区；断点续播 RestorePlaybackPosition 挂在
                // 成功分支之后，同样一起不执行。
                // 直播间优先：live.bilibili.com/xxxx
                string liveRoom = DanmakuService.ExtractLiveRoomId(url);
                if (!string.IsNullOrEmpty(liveRoom))
                {
                    string liveKey = "live_" + liveRoom;
                    bool sameRoom = (liveKey == currentDanmakuKey && _isLive);
                    // 同房间：不重建全量状态，但必须保活观察器（SPA 重渲染会 detached）
                    if (sameRoom)
                    {
                        try
                        {
                            // C# 侧健康检查：若目标丢失或 observer detached，主 400ms 后重注（JS 的 3s 自检为兜底）
                            RunJs(@"(function(){try{var cur=(function(){var s='#aside-area-vm > div.chat-history-panel.new.with-relocated-cards-layout';var t=document.querySelector(s);if(t&&document.body.contains(t))return t;var fbs=['#aside-area-vm > div.chat-history-panel','#aside-area-vm div.chat-history-panel','#chat-history-list'];for(var i=0;i<fbs.length;i++){var f=document.querySelector(fbs[i]);if(f){if(fbs[i]==='#chat-history-list'&&f.parentElement) return f.parentElement; if(document.body.contains(f)) return f;}}return null;})();var obs=window.__svChatLoggerObs, tgt=window.__svChatLoggerTarget;if(!cur || !obs || !tgt || cur!==tgt || !document.body.contains(tgt)){ try{if(obs) obs.disconnect();}catch(e){} try{clearInterval(window.__svChatLoggerTimer);}catch(e){} try{clearInterval(window.__svChatAliveTimer);}catch(e){} window.__svChatLoggerObs=null; window.__svChatLoggerTarget=null; window.__svChatLoggerInjecting=false; // P3-2: window 无 initLogger 全局，快速重连回调无效已移除，由 JS 2.5s 自检 + C# 2s poll 兜底重注} }catch(e){} })()");
                        }
                        catch {}
                        return;
                    }
                    // 切换直播间或从视频进入直播：清理旧状态但日志连续（仅写分隔行，不清文件）
                    if (_isLive)
                    {
                        Log("live switch: "+currentLiveRoom+" -> "+liveRoom);
                        try { 
                            // 仅断开旧 observer，日志文件保留连续
                            RunJs(@"(function(){try{if(window.__svLiveObs)try{window.__svLiveObs.disconnect();}catch(e){}window.__svLiveObs=null;}catch(e){} try{if(window.__svChatLoggerObs)try{window.__svChatLoggerObs.disconnect();}catch(e){}window.__svChatLoggerObs=null; if(window.__svChatLoggerTimer)try{clearInterval(window.__svChatLoggerTimer);}catch(e){} if(window.__svChatAliveTimer)try{clearInterval(window.__svChatAliveTimer);}catch(e){}}catch(e){}} )()");
                        } catch {}
                        _isLive = false;
                        currentLiveRoom = null;
                        if (danmakuOverlay != null) danmakuOverlay.ClearFrame();
                        // 不清 _liveSeen 文件，仅内存去重清一次（新房间用户可能同名）
                        ResetLiveSeen();
                        FlushLiveLogs();
                    }
                    // 目标确实变了（进直播或换房间）才取消上一轮点播拉取
                    RestartDmFetchToken();
                    ResetForNewMedia("enter-live");
                    string oldLive = currentDanmakuKey;
                    currentDanmakuKey = liveKey;
                    currentLiveRoom = liveRoom;
                    _isLive = true;
                    currentBvid = null;
                    try { DanmakuService.LastCid = 0; } catch { }
                    try { fetchCoordinator?.ClearCap(); } catch {}
                    ResetLiveSeen();
                    _lastVideoPaused = false;
                    _liveEnterAt = DateTime.Now;
                    Log("live enter " + liveRoom + (oldLive != null ? " (from " + oldLive + ")" : ""));
                    LogLiveChat(JsonSerializer.Serialize(new { type="room_enter", cls="", txt="=== ENTER ROOM "+liveRoom+" ===", html="", data="{}", ts=DateTimeOffset.Now.ToUnixTimeMilliseconds()}));
                    if (danmakuOverlay != null) { danmakuOverlay.ClearFrame(); danmakuOverlay.SetLiveMode(true); }
                    try { livePollTimer?.Start(); } catch { }
                    // 仅注入严格选择器的全量日志观察器（唯一数据来源）
                    try { string chatLoggerJs = GetLiveChatLoggerJs(); RunJs(chatLoggerJs); Log("live chat logger injected for "+liveRoom+" sel=#aside-area-vm > div.chat-history-panel.new.with-relocated-cards-layout len="+chatLoggerJs.Length); } catch (Exception ex) { Log("live logger inject ERR: " + ex.Message); }
                    // 旧 observer 已废弃，仅发清理指令
                    try { string obsJs = GetLiveObserverJs(); RunJs(obsJs); } catch {}
                    return;
                }
                // 退出直播 -> 停止观察但保留日志连续性
                if (_isLive)
                {
                    string prevRoom = currentLiveRoom;
                    _isLive = false;
                    try { livePollTimer?.Stop(); } catch { }
                    ResetLiveSeen();
                    currentLiveRoom = null;
                    try { DanmakuService.LastCid = 0; } catch { }
                    ResetForNewMedia("live->vod");
                    FlushLiveLogs();
                    LogLiveChat(JsonSerializer.Serialize(new { type="room_exit", cls="", txt="=== EXIT ROOM "+prevRoom+" -> VOD ===", html="", data="{}", ts=DateTimeOffset.Now.ToUnixTimeMilliseconds()}));
                    if (danmakuOverlay != null) { danmakuOverlay.ClearFrame(); danmakuOverlay.SetLiveMode(false); }
                    RunJs(@"(function(){try{if(window.__svLiveObs)try{window.__svLiveObs.disconnect();}catch(e){}window.__svLiveObs=null;}catch(e){} try{if(window.__svChatLoggerObs)try{window.__svChatLoggerObs.disconnect();}catch(e){}window.__svChatLoggerObs=null; if(window.__svChatLoggerTimer)try{clearInterval(window.__svChatLoggerTimer);}catch(e){} if(window.__svChatAliveTimer)try{clearInterval(window.__svChatAliveTimer);}catch(e){}}catch(e){}})()");
                    // 允许后续按 bvid 重新匹配；若当前 url 仍无 bvid 则结束
                }
                string bvid = DanmakuService.ExtractBvid(url);
                string aid = DanmakuService.ExtractAid(url);
                string ssId = DanmakuService.ExtractBangumiSeasonId(url);
                string epId = DanmakuService.ExtractBangumiEpId(url);
                if (string.IsNullOrEmpty(bvid) && string.IsNullOrEmpty(aid) && string.IsNullOrEmpty(ssId) && string.IsNullOrEmpty(epId))
                {
                    // 非视频页（首页、搜索、个人页等）：立即清屏，避免旧BV弹幕残留
                    if (!string.IsNullOrEmpty(currentDanmakuKey))
                    {
                        Log("danmaku clear non-bvid " + url);
                        currentDanmakuKey = null; currentBvid = null;
                        ResetForNewMedia("non-bvid");
                        try { if (danmakuOverlay != null) danmakuOverlay.ClearFrame(); } catch { }
                        try { fetchCoordinator?.ClearCap(); } catch { }
                        try { projectionManager?.Hide(); } catch { }
                        return;
                    }
                    return;
                }
                bool isBangumi = !string.IsNullOrEmpty(epId) || !string.IsNullOrEmpty(ssId);
                bool isAv = !isBangumi && string.IsNullOrEmpty(bvid) && !string.IsNullOrEmpty(aid);
                // 按 BV/AV/番剧+分P 判断，忽略 spm/trackid/t 等无关参数；换视频立即清空旧弹幕并重拉
                string page = DanmakuService.ExtractPage(url) ?? "1";
                string key;
                if (isBangumi) key = !string.IsNullOrEmpty(epId) ? ("ep" + epId) : ("ss" + ssId);
                else if (isAv) key = "av" + aid + "_p" + page;
                else key = bvid + "_p" + page;
                // FIX-20261003: 同一目标分三种情况处理 —— 正在拉（不打断，交给在飞的那一轮）、
                // 已拉到（与旧的 key 去重早退等价）、上一轮被取消或失败（重开一轮，这是
                // 「点进视频没有弹幕」唯一的自愈入口；旧的「先取消再按 key 早退」正是病根）。
                bool sameKey = (key == currentDanmakuKey);
                if (sameKey && (_dmInflightKey == key || _dmLoadedKey == key)) return;
                var ct = RestartDmFetchToken();
                if (!sameKey) { _dmFetchAttempts = 0; _dmFetchAttemptKey = key; }
                currentBvid = isBangumi ? key : (isAv ? ("av" + aid) : bvid);
                if (sameKey)
                {
                    // 同目标重拉不清捕获缓冲：播放器已经下到的 seg 数据要留着，清了就白等一轮
                    Log("danmaku fetch retry " + key);
                }
                else
                {
                    string oldKey = currentDanmakuKey;
                    currentDanmakuKey = key;
                    _dmLoadedKey = null;
                    try { DanmakuService.LastCid = 0; } catch { }
                    try { fetchCoordinator?.ClearCap(); } catch {}
                    Log("danmaku fetch start " + key + (oldKey != null ? " (from " + oldKey + ")" : ""));
                    // 先清屏，避免旧视频弹幕残留
                    if (danmakuOverlay != null) danmakuOverlay.ClearFrame();
                }
                // 优先页内抓取（与播放器同 Cookie/请求头，数据最全）；失败回退 C# 匿名请求
                _dmInflightKey = key;
                List<DanmakuItem> items = null;
                // 拉取状态：Failed/Partial 不能被当成“拉到 0 条成功”，否则 _dmLoadedKey 会把自愈重拉一起锁死
                var fetchInfo = new DanmakuFetchInfo();
                try
                {
                    try
                    {
                        int pageInt = 1;
                        int.TryParse(page, out pageInt);
                        if (webView?.CoreWebView2 != null)
                        {
                            if (isBangumi) items = null; // 番剧暂走 C# PGC，不走页内
                            // P1-1: 页内拉取的 execJs 原来直连 ExecuteScriptAsync（最多 150 次 × 200ms 轮询），
                            // 绕过闸门；现改走带返回值的闸门方法。P1-10: 并支持取消（切视频即停）。
                            else if (isAv) items = await DanmakuService.FetchDanmakuViaJsByAidAsync(aid, pageInt, js => RunJsWithResultAsync(js), ct, fetchInfo);
                            else items = await DanmakuService.FetchDanmakuViaJsAsync(bvid, pageInt, js => RunJsWithResultAsync(js), ct, fetchInfo);
                        }
                    }
                    catch (Exception inPageEx) { Log("danmaku inpage EX: " + inPageEx.Message); }
                    if (items == null)
                    {
                        // 页内失败是上一轮尝试；HTTP 兜底重新计状态，别把上一轮的 Failed/Partial 带进来
                        fetchInfo.Canceled = false; fetchInfo.Failed = false; fetchInfo.Partial = false;
                        Log("danmaku inpage failed -> http fallback");
                        if (isBangumi) items = await DanmakuService.FetchBangumiDanmakuAsync(ssId, epId, url, ct, fetchInfo);
                        else if (isAv) items = await DanmakuService.FetchDanmakuByAidAsync(aid, url, ct, fetchInfo);
                        else items = await DanmakuService.FetchDanmakuAsync(bvid, url, ct, fetchInfo);
                    }
                }
                finally { if (_dmInflightKey == key) _dmInflightKey = null; }
                // P1-10: 取消（已切视频）或结果为空时直接结束，避免用空表覆盖刚加载的新弹幕
                if (items == null || ct.IsCancellationRequested || fetchInfo.Canceled) { Log("danmaku fetch cancelled/stale for " + key); return; }
                // 拉取期间用户可能又切了视频，丢弃过期结果
                if (key != currentDanmakuKey) { Log("danmaku fetch stale, dropped"); return; }
                if (fetchInfo.Failed)
                {
                    Log("danmaku fetch failed for " + key);
                    if (_dmFetchAttempts == 0) ShowToast("弹幕拉取失败，稍后自动重试");
                    ScheduleDanmakuRetry(key);
                    return;
                }
                if (fetchInfo.Partial) Log("danmaku fetch partial for " + key);
                else _dmFetchAttempts = 0;
                _dmLoadedKey = fetchInfo.Complete ? key : null;
                Log("danmaku fetched (C#) " + items.Count + " for " + key + (fetchInfo.Partial ? " (partial)" : ""));
                items = ApplyDanmakuBlock(items);
                Log("danmaku after block: " + items.Count);
                if (danmakuOverlay != null)
                {
                    if (this.InvokeRequired) this.BeginInvoke((Action)(() => danmakuOverlay.LoadDanmaku(items)));
                    else danmakuOverlay.LoadDanmaku(items);
                    if (items.Count > 0) ShowToast("弹幕已加载 " + items.Count + " 条");
                }
                FlushDmCapture(); // 播放器捕获若先于 cid 到达，此处刷入更全的数据
                _ = RestorePlaybackPosition();
                if (fetchInfo.Partial) ScheduleDanmakuRetry(key);
            }
            catch (Exception ex) { Log("RefreshDanmaku ERR: " + ex); }
        }

        // ============ 断点续播：换到已看过的视频时自动跳回上次位置 ============

        // ============ 弹幕关键词屏蔽：每条按正则匹配（无效正则回退纯文本包含），命中即丢弃（PIT-105 收敛到 BlockRuleSet） ============
        private BlockRuleSet _liveBlockRules;
        private string _liveBlockSrc = null;

        // VOD 屏蔽统一委托 DanmakuFetchCoordinator（M2 收敛双实现，src 变化由 coordinator 自动重建规则）
        private List<DanmakuItem> ApplyDanmakuBlock(List<DanmakuItem> items)
        {
            return fetchCoordinator.ApplyDanmakuBlock(items);
        }

        private void SaveDanmakuBlock(string text)
        {
            try
            {
                var words = new List<string>();
                if (!string.IsNullOrEmpty(text))
                {
                    foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
                    {
                        var w = raw.Trim();
                        if (w.Length > 0 && w.Length <= 200 && !words.Contains(w)) words.Add(w);
                        if (words.Count >= 200) break;
                    }
                }
                config.danmaku.block_words = words;
                ScheduleConfigSave();
                ShowToast("弹幕屏蔽词 " + words.Count + " 条，已生效");
                Log("danmaku block saved: " + words.Count);
                _ = ReapplyDanmakuBlock();
            }
            catch (Exception ex) { Log("SaveDanmakuBlock ERR: " + ex); }
        }

        // 按新屏蔽规则立即重投当前视频弹幕（走10分钟缓存，几乎零开销；不影响播放进度）

        private void ToggleDanmaku()
        {
            _suppressCloseUntil = DateTime.Now.AddMilliseconds(800);
            bool on = !config.danmaku.enabled;
            // Step2: 经由 DanmakuProjectionManager 隔离，VOD 开关仅影响 VOD 模式
            if (projectionManager != null) projectionManager.SetVodEnabled(on);
            else if (danmakuOverlay != null) danmakuOverlay.SetEnabled(on);
            else { config.danmaku.enabled = on; config.Save(); }
            if (_modalOpen && on) HideOverlayTemporarily("modal_keep");
            ScheduleConfigSave();
            Log("toggle danmaku -> " + (on ? "on" : "off") + " isLive=" + _isLive + " isLiveMode=" + (danmakuOverlay != null ? danmakuOverlay.IsLiveMode.ToString() : "null"));
            ShowToast(on ? "弹幕投影 已开启" : "弹幕投影 已关闭");
            if (!_isLive)
            {
                if (on) _ = RefreshDanmakuForCurrentUrl();
                // VOD 模式下已由 SetEnabled 控制显隐，无需重复调用
            }
            else
            {
                Log("toggle danmaku ignored overlay in live mode");
            }
            // 定向刷新开关状态（不重建工具栏，避免弹窗被关闭）
            RunJs("(function(){var s=document.getElementById('sv_dm_menu_state');if(s)s.textContent='（" + (on ? "开" : "关") + "）';var c=document.getElementById('sv_dm_enabled');if(c)c.checked=" + (on ? "true" : "false") + ";})()");
        }

        private void ToggleLiveDanmaku()
        {
            _suppressCloseUntil = DateTime.Now.AddMilliseconds(800);
            bool on = !config.live_danmaku.enabled;
            config.live_danmaku.enabled = on;
            ScheduleConfigSave();
            // Step2: 经由 ProjectionManager 隔离
            if (_isLive)
            {
                if (projectionManager != null) projectionManager.SetLiveEnabled(on);
                else if (danmakuOverlay != null) danmakuOverlay.SetLiveEnabled(on, true);
                if (_modalOpen && on) HideOverlayTemporarily("modal_keep");
                if (on) { _ = RefreshDanmakuForCurrentUrl(); try { livePollTimer?.Start(); } catch { } }
                else { try { livePollTimer?.Stop(); } catch { } }
            }
            ShowToast(on ? "直播弹幕投影 已开启" : "直播弹幕投影 已关闭");
            RunJs("(function(){var s=document.getElementById('sv_live_dm_menu_state');if(s)s.textContent='（" + (on ? "开" : "关") + "）';var c=document.getElementById('sv_live_dm_enabled');if(c)c.checked=" + (on ? "true" : "false") + ";})()");
        }

        private void ToggleLiveGift()
        {
            bool on = !config.live_danmaku.gift_enabled;
            config.live_danmaku.gift_enabled = on; ScheduleConfigSave();
            ShowToast(on ? "礼物弹幕 已开启" : "礼物弹幕 已关闭");
            RunJs("(function(){var c=document.getElementById('sv_live_gift_enabled');if(c)c.checked=" + (on ? "true" : "false") + ";})()");
            Log("live gift -> " + (on ? "on" : "off"));
        }
        private void ToggleLiveSys()
        {
            bool on = !config.live_danmaku.sys_enabled;
            config.live_danmaku.sys_enabled = on; ScheduleConfigSave();
            ShowToast(on ? "系统消息 已开启" : "系统消息 已关闭");
            RunJs("(function(){var c=document.getElementById('sv_live_sys_enabled');if(c)c.checked=" + (on ? "true" : "false") + ";})()");
            Log("live sys -> " + (on ? "on" : "off"));
        }
        private void ToggleLiveComment()
        {
            bool on = !config.live_danmaku.comment_enabled;
            config.live_danmaku.comment_enabled = on; ScheduleConfigSave();
            ShowToast(on ? "普通弹幕 已开启" : "普通弹幕 已关闭");
            RunJs("(function(){var c=document.getElementById('sv_live_comment_enabled');if(c)c.checked=" + (on ? "true" : "false") + ";})()");
            Log("live comment -> " + (on ? "on" : "off"));
        }

        private void LiveDanmakuDurationChanged(int v)
        {
            v = Math.Max(5, Math.Min(15, v));
            if (projectionManager != null) projectionManager.SetLiveDuration(v);
            else if (danmakuOverlay != null) danmakuOverlay.SetLiveDuration(v);
            else config.live_danmaku.duration = v;
            ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_live_dm_dur');if(el){el.value=" + v + ";svPaintRange(el);}var t=document.getElementById('sv_live_dm_dur_val');if(t)t.textContent='" + v + @"秒';})()");
            ShowToast("直播弹幕持续 " + v + " 秒");
            Log("live danmaku duration -> " + v + "s");
        }

        private void LiveDanmakuMaxChanged(int v)
        {
            v = AppConfig.ClampOnly(v, AppConfig.MinMaxCount, AppConfig.MaxMaxCount);
            config.live_danmaku.max_count = v; ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_live_dm_max');if(el){el.value=" + v + ";svPaintRange(el);}var t=document.getElementById('sv_live_dm_max_val');if(t)t.textContent='" + v + "';})()");
            ShowToast("直播同屏 " + v + " 条");
            Log("live max -> " + v);
        }

        private void DanmakuMaxChanged(int v)
        {
            v = AppConfig.ClampOnly(v, AppConfig.MinMaxCount, AppConfig.MaxMaxCount);
            config.danmaku.max_count = v; config.live_danmaku.max_count = v; ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_dm_max');if(el){el.value=" + v + ";svPaintRange(el);}var t=document.getElementById('sv_dm_max_val');if(t)t.textContent='" + v + "';var el2=document.getElementById('sv_live_dm_max');if(el2){el2.value=" + v + ";svPaintRange(el2);}var t2=document.getElementById('sv_live_dm_max_val');if(t2)t2.textContent='" + v + "';})()");
            ShowToast("同屏上限 " + v + " 条");
            Log("danmaku max -> " + v + " (sync live)");
        }

        private void ApplyDanmakuStyleToOverlay()
        {
            var d = config.danmaku;
            if (projectionManager != null)
                projectionManager.SetStyle(d.opacity, d.font_scale, d.lanes, d.screen_index);
            else
                danmakuOverlay?.SetStyle(d.opacity, d.font_scale, d.lanes, d.screen_index);
        }

        private void DanmakuOpacityChanged(int v)
        {
            v = AppConfig.Clamp(v, AppConfig.MinDmOpacity, AppConfig.MaxDmOpacity, AppConfig.DefDmOpacity);
            config.danmaku.opacity = v; config.live_danmaku.opacity = v;
            ScheduleConfigSave();
            ApplyDanmakuStyleToOverlay();
            ShowToast("弹幕透明度 " + v + "%");
            Log("danmaku opacity -> " + v + "%");
        }

        private void DanmakuFontScaleChanged(int v)
        {
            v = AppConfig.Clamp(v, AppConfig.MinDmFontScale, AppConfig.MaxDmFontScale, AppConfig.DefDmFontScale);
            config.danmaku.font_scale = v; config.live_danmaku.font_scale = v;
            ScheduleConfigSave();
            ApplyDanmakuStyleToOverlay();
            ShowToast("弹幕字号 " + v + "%");
            Log("danmaku font_scale -> " + v + "%");
        }

        private void DanmakuLanesChanged(int v)
        {
            v = AppConfig.Clamp(v, AppConfig.MinDmLanes, AppConfig.MaxDmLanes, AppConfig.DefDmLanes);
            config.danmaku.lanes = v; config.live_danmaku.lanes = v;
            ScheduleConfigSave();
            ApplyDanmakuStyleToOverlay();
            ShowToast("弹幕轨道 " + v + " 行");
            Log("danmaku lanes -> " + v);
        }

        private void DanmakuScreenChanged(int idx)
        {
            if (idx < AppConfig.DefDmScreen) idx = AppConfig.DefDmScreen;
            config.danmaku.screen_index = idx; config.live_danmaku.screen_index = idx;
            ScheduleConfigSave();
            ApplyDanmakuStyleToOverlay();
            string label = idx < 0 ? "跟随主窗口" : ("显示器 " + (idx + 1));
            ShowToast("弹幕屏幕：" + label);
            Log("danmaku screen -> " + idx);
        }

        private void ToggleDanmakuMerge()
        {
            bool next = !config.danmaku.merge_duplicates;
            config.danmaku.merge_duplicates = next;
            config.live_danmaku.merge_duplicates = next;
            ScheduleConfigSave();
            if (projectionManager != null) projectionManager.SetMergeDuplicates(next);
            else danmakuOverlay?.SetMergeDuplicates(next);
            RunJs("(function(){var cb=document.getElementById('sv_dm_merge');if(cb)cb.checked=" + (next ? "true" : "false") + ";})()");
            ShowToast("重复弹幕合并 " + (next ? "已开启" : "已关闭"));
            Log("danmaku merge -> " + next);
        }

        private void ToggleLiveSc()
        {
            config.live_danmaku.sc_enabled = !config.live_danmaku.sc_enabled;
            ScheduleConfigSave();
            RunJs("(function(){var cb=document.getElementById('sv_live_sc_enabled');if(cb)cb.checked=" + (config.live_danmaku.sc_enabled ? "true" : "false") + ";})()");
            ShowToast("醒目留言(SC) " + (config.live_danmaku.sc_enabled ? "已开启" : "已关闭"));
            Log("live sc -> " + config.live_danmaku.sc_enabled);
        }

        private void SaveLiveDanmakuBlock(string text)
        {
            try
            {
                var words = new List<string>();
                if (!string.IsNullOrEmpty(text))
                {
                    foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
                    {
                        var w = raw.Trim();
                        if (w.Length > 0 && w.Length <= 200 && !words.Contains(w)) words.Add(w);
                        if (words.Count >= 200) break;
                    }
                }
                config.live_danmaku.block_words = words;
                _liveBlockSrc = null;
                ScheduleConfigSave();
                ShowToast("直播屏蔽词 " + words.Count + " 条，已生效");
                Log("live danmaku block saved: " + words.Count);
            }
            catch (Exception ex) { Log("SaveLiveDanmakuBlock ERR: " + ex); }
        }

        private void LogLiveChat(string msg)
        {
            try
            {
                // 1. raw 全量落盘 live_chat.log（严格来自目标DIV，不做任何过滤；缓冲批量刷写，高频合批减少文件IO，PIT-105）
                string rawPath = System.IO.Path.Combine(AppConfig.DataDir, "live_chat.log");
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + (msg ?? "") + "\n";
                GetLiveLog(rawPath).Append(line);
                // 2. 尝试解析为结构化条目，分类后写入 3 个分流日志 + 按开关投屏
                try
                {
                    var info = JsonSerializer.Deserialize<LiveChatRaw>(msg ?? "");
                    if (info == null) return;
                    // 仅处理 added 类型（ready/hb/waiting 不分类）
                    if (info.type != "added" && info.type != "init" && info.type != "room_enter" && info.type != "room_exit") return;
                    // init 快照仅入 raw，不入分流/不投屏（避免历史与新增重复）
                    if (info.type == "init") return;
                    if (info.type == "room_enter" || info.type == "room_exit") return;
                    string txt = (info.txt ?? "").Trim();
                    string htmlRaw = (info.html ?? "").Trim();
                    // 空文本且 html 也空 -> 装饰节点直接丢弃（不入分流也不投屏）
                    if (txt.Length == 0 && htmlRaw.Length == 0) return;
                    // 若 txt 为空但 html 有内容，尝试从 html 提文本
                    if (txt.Length == 0) txt = htmlRaw;
                    // 噪音过滤：非弹幕的静态卡片/装饰（在 raw 已记录，此处不入分流）
                    if (IsLiveNoise(txt, info.cls, htmlRaw)) return;
                    string cls = info.cls ?? "";
                    string html = htmlRaw;
                    string data = info.data ?? "";
                    // 分类
                    string cat = ClassifyLiveEntry(txt, cls, html, data);
                    string catPath = null;
                    if (cat == "gift") catPath = System.IO.Path.Combine(AppConfig.DataDir, "live_gift.log");
                    else if (cat == "sys") catPath = System.IO.Path.Combine(AppConfig.DataDir, "live_sys.log");
                    else if (cat == "sc") catPath = System.IO.Path.Combine(AppConfig.DataDir, "live_sc.log");
                    else catPath = System.IO.Path.Combine(AppConfig.DataDir, "live_comment.log");
                    // 清洗：comment 只保留 用户ID：内容，无称号等级
                    string display = txt;
                    if (cat == "comment")
                    {
                        display = ExtractLiveUserContent(info, txt);
                        if (string.IsNullOrWhiteSpace(display)) return;
                    }
                    else if (cat == "sc")
                    {
                        display = LiveDanmakuMonitor.ExtractLiveScContent(info, txt);
                        if (string.IsNullOrWhiteSpace(display)) return;
                    }
                    else if (cat == "sys")
                    {
                        // sys 也清洗为简洁：仅保留 用户 + 进入/关注
                        display = ExtractLiveSysContent(txt, cls);
                        if (string.IsNullOrWhiteSpace(display)) display = txt;
                    }
                    else // gift
                    {
                        display = CleanGiftDisplay(txt, info);
                        if (string.IsNullOrWhiteSpace(display)) return;
                        if (display.Length > 200) display = display.Substring(0, 200);
                    }
                    // 分流落盘（各自 20MB 轮转，缓冲批量刷写）
                    GetLiveLog(catPath).Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + cat + "] " + display + "\n");
                    // 3. 投屏过滤（严格按四开关 + 屏蔽词）
                    if (!_isLive || danmakuOverlay == null) return;
                    if (!config.live_danmaku.enabled) return;
                    bool allow = true;
                    if (cat == "gift" && !config.live_danmaku.gift_enabled) allow = false;
                    if (cat == "sys" && !config.live_danmaku.sys_enabled) allow = false;
                    if (cat == "comment" && !config.live_danmaku.comment_enabled) allow = false;
                    if (cat == "sc" && !config.live_danmaku.sc_enabled) allow = false;
                    if (!allow) return;
                    if (IsLiveBlocked(display)) { Log("live block hit ["+cat+"]: "+display); return; }
                    // 去重（按清洗后 display；礼物连击交由 DanmakuOverlayForm 的 3.5s 聚合队列合并，不做短时去重丢弃）
                    if (cat != "gift" && TryMarkLiveSeen(display)) return;
                    Log("live proj["+cat+"]: "+display);
                    if (this.InvokeRequired) this.BeginInvoke((Action)(() => danmakuOverlay.PushLiveDanmaku(display, cat)));
                    else danmakuOverlay.PushLiveDanmaku(display, cat);
                } catch (Exception ex2) { Log("LogLiveChat classify ERR: "+ex2.Message); }
            } catch {}
        }
        private bool IsLiveNoise(string txt, string cls, string html) => LiveDanmakuMonitor.IsLiveNoise(txt, cls, html);
        private string ClassifyLiveEntry(string txt, string cls, string html, string dataJson) => LiveDanmakuMonitor.ClassifyLiveEntry(txt, cls, html, dataJson);
        private string ExtractLiveUserContent(LiveChatRaw info, string fallbackTxt) => LiveDanmakuMonitor.ExtractLiveUserContent(info, fallbackTxt);
        private string CleanUserId(string u) => LiveDanmakuMonitor.CleanUserId(u);
        private string ExtractLiveSysContent(string txt, string cls) => LiveDanmakuMonitor.ExtractLiveSysContent(txt, cls);
        private string CleanGiftDisplay(string txt, LiveChatRaw info) => LiveDanmakuMonitor.CleanGiftDisplay(txt, info);

        private bool IsLiveBlocked(string txt)
        {
            var words = config.live_danmaku?.block_words;
            if (words == null || words.Count == 0) return false;
            string src = string.Join("\n", words);
            if (_liveBlockSrc != src) { _liveBlockRules = BlockRuleSet.Build(words); _liveBlockSrc = src; }
            return _liveBlockRules != null && _liveBlockRules.IsBlocked(txt);
        }

        // ============ 断点续播：换到已看过的视频时自动跳回上次位置 ============
        private async System.Threading.Tasks.Task RestorePlaybackPosition()
        {
            try
            {
                string key = currentDanmakuKey;
                if (string.IsNullOrEmpty(key)) return;
                double t = ResumeStore.Get(key);
                if (t < 5) return;
                string tStr = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
                long started = System.Environment.TickCount64;
                for (int i = 0; i < 16; i++)
                {
                    await System.Threading.Tasks.Task.Delay(500); // 等播放器就绪（最多约8秒）
                    if (key != currentDanmakuKey) return;         // 期间又切了视频
                    if (_lastUserActionAt > started)              // 用户已经主动播放/快进/切集，别再抢他的位置
                    {
                        Log("resume skipped: user action during restore");
                        return;
                    }
                    // P1-1: 原来这里直连 core.ExecuteScriptAsync，且是循环轮询（最多 16 次 × 500ms），
                    // 完全不经过 JS 闸门 —— 正是当初雪崩的形态。改走带返回值的闸门方法。
                    if (webView?.CoreWebView2 == null) return;
                    // 选取口径与热键共用 VideoPickJs；写失败不再静默（回读 + seek_diag 落日志）
                    string js = "(function(){var v=" + VideoPickJs + ";if(!v)return 'novideo';if(v.readyState<1)return 'notready';"
                        + "var t0=v.currentTime;var err='';try{v.currentTime=" + tStr + ";}catch(e){err=String((e&&e.name)||e);}"
                        + "var t1=v.currentTime;var ok=Math.abs(t1-" + tStr + ")<1.5;"
                        + "try{window.chrome.webview.postMessage(JSON.stringify({fn:'seek_diag',args:['resume want=" + tStr + " t0='+t0.toFixed(2)+' t1='+t1.toFixed(2)+' ok='+ok+' rs='+v.readyState+' paused='+v.paused+' err='+err]}));}catch(e){}"
                        + "return ok?'ok':'clamp';})()";
                    string res = await RunJsWithResultAsync(js);
                    if (string.IsNullOrEmpty(res)) continue; // 闸门忙或超时：本轮跳过，下一轮再试
                    string r = JsonSerializer.Deserialize<string>(res);
                    if (r == "ok")
                    {
                        ShowToast("已恢复上次进度 " + (int)t + "秒");
                        Log("resume seek " + key + "@" + (int)t);
                        return;
                    }
                }
            }
            catch (Exception ex) { Log("RestorePos ERR: " + ex); }
        }

        // 按新屏蔽规则立即重投当前视频弹幕（优先复用已捕获的播放器 WBI 真源，无缓冲再走 10 分钟缓存/HTTP 基线）
        private async System.Threading.Tasks.Task ReapplyDanmakuBlock()
        {
            try
            {
                string key = currentDanmakuKey;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(currentBvid)) return;
                if (fetchCoordinator != null && fetchCoordinator.HasCapForLastCid())
                {
                    if (danmakuOverlay != null) danmakuOverlay.ClearFrame();
                    FlushDmCapture();
                    return;
                }
                string pStr = "1";
                int pi = key.IndexOf("_p");
                if (pi >= 0) pStr = key.Substring(pi + 2);
                List<DanmakuItem> items;
                // P1-10: 复用当前拉取令牌，切视频时这次重投也会被一并取消
                var ct = _dmFetchCts?.Token ?? System.Threading.CancellationToken.None;
                if (key.StartsWith("ep") || key.StartsWith("ss"))
                {
                    string ep = key.StartsWith("ep") ? key.Substring(2) : null;
                    string ss = key.StartsWith("ss") ? key.Substring(2) : null;
                    items = await DanmakuService.FetchBangumiDanmakuAsync(ss, ep, "https://www.bilibili.com/bangumi/play/" + key, ct);
                }
                else if (currentBvid.StartsWith("av")) items = await DanmakuService.FetchDanmakuByAidAsync(currentBvid.Substring(2), "https://www.bilibili.com/video/av" + currentBvid.Substring(2) + "?p=" + pStr, ct);
                else items = await DanmakuService.FetchDanmakuAsync(currentBvid, "https://www.bilibili.com/video/" + currentBvid + "?p=" + pStr, ct);
                if (key != currentDanmakuKey) return; // 期间又切了视频，丢弃
                items = ApplyDanmakuBlock(items);
                if (danmakuOverlay != null)
                {
                    danmakuOverlay.ClearFrame();
                    if (this.InvokeRequired) this.BeginInvoke((Action)(() => danmakuOverlay.LoadDanmaku(items)));
                    else danmakuOverlay.LoadDanmaku(items);
                }
                FlushDmCapture();
            }
            catch (Exception ex) { Log("ReapplyDanmakuBlock ERR: " + ex); }
        }

        // 弹幕横穿时间变更（5-15 秒）：Step2 经 ProjectionManager 隔离
        private void DanmakuDurationChanged(int v)
        {
            v = Math.Max(5, Math.Min(15, v));
            if (projectionManager != null) projectionManager.SetVodDuration(v);
            else if (danmakuOverlay != null) danmakuOverlay.SetDuration(v);
            else config.danmaku.duration = v;
            ScheduleConfigSave();
            RunJs("(function(){var el=document.getElementById('sv_dm_dur');if(el){el.value=" + v + ";svPaintRange(el);}var t=document.getElementById('sv_dm_dur_val');if(t)t.textContent='" + v + @"秒';})()");
            ShowToast("弹幕持续 " + v + " 秒");
            Log("danmaku duration -> " + v + "s");
        }

        // ============ 捕获播放器自己的 seg.so 响应（WBI 签名接口，数据与画面完全一致）作为投影真源 ============
        // 已收敛至 DanmakuFetchCoordinator（PIT-105），此处仅转发
        private void OnPlayerDmResponse(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try { fetchCoordinator.OnPlayerDmResponse(sender, e); }
            catch (Exception ex) { Log("dmcap fwd ERR: " + ex.Message); }
        }

        // cid 就绪后把先到的捕获数据刷入投影（比匿名拉取更全、与画面渲染一致）
        // 已收敛至 DanmakuFetchCoordinator（PIT-105），此处仅转发
        private void FlushDmCapture()
        {
            try { fetchCoordinator.FlushDmCapture(); }
            catch (Exception ex) { Log("dmcap flush fwd ERR: " + ex.Message); }
        }

        // ============ 直播：纯 DOM 驱动，Poll 为 C# 侧健康检查（主动重注） ============
        private System.Threading.Tasks.Task PollLiveDanmaku()
        {
            try
            {
                if (!_isLive || string.IsNullOrEmpty(currentLiveRoom)) return System.Threading.Tasks.Task.CompletedTask;
                if (webView?.CoreWebView2 == null) return System.Threading.Tasks.Task.CompletedTask;
                // 若目标 detached 或被替换，主动重注（JS 的 3s 自检为兜底，C# 2s 更及时）
                try
                {
                    string fixJs = GetLiveChatLoggerJs();
                    string checkJs = @"(function(){try{
var findT=function(){var s='#aside-area-vm > div.chat-history-panel.new.with-relocated-cards-layout';var t=document.querySelector(s);if(t&&document.body.contains(t))return t;var fbs=['#aside-area-vm > div.chat-history-panel','#aside-area-vm div.chat-history-panel','#chat-history-list'];for(var i=0;i<fbs.length;i++){var f=document.querySelector(fbs[i]);if(f){if(fbs[i]==='#chat-history-list'&&f.parentElement) return f.parentElement; if(document.body.contains(f)) return f;}}return null;};
var cur=findT(); var obs=window.__svChatLoggerObs, tgt=window.__svChatLoggerTarget;
var need=!cur || !obs || !tgt || cur!==tgt || !document.body.contains(tgt);
if(need){
 try{if(obs) obs.disconnect();}catch(e){}
 try{clearInterval(window.__svChatLoggerTimer);}catch(e){}
 try{clearInterval(window.__svChatAliveTimer);}catch(e){}
 window.__svChatLoggerObs=null; window.__svChatLoggerTarget=null; window.__svChatLoggerInjecting=false;
 // 直接重注，避免等 JS 自检
 try{ var js=" + JsonSerializer.Serialize(fixJs) + @"; eval(js); }catch(e){}
 try{ window.chrome.webview.postMessage(JSON.stringify({fn:'live_chat_log',args:[JSON.stringify({type:'reconnect',cls:'poll_fix',txt:'C# poll reconnect',html:'',data:'{}',ts:Date.now()})]})); }catch(e){}
}
}catch(e){}})()";
                    RunJs(checkJs);
                } catch (Exception ex) { Log("poll fix ERR: " + ex.Message); }
            } catch {}
            return System.Threading.Tasks.Task.CompletedTask;
        }

        private void OnLiveDmFromJs(string type, string text)
        {
            // 旧通道已废弃（统一走 LogLiveChat 分类），保留仅为兼容旧 JS 的 live_dm 消息，转发至 LogLiveChat
            try
            {
                if (string.IsNullOrEmpty(text)) return;
                string cat = type ?? "comment";
                string txt = text.Trim();
                if (txt.Length==0||txt.Length>500) return;
                // 构造伪 raw 直接复用分类投屏逻辑
                string fake = JsonSerializer.Serialize(new { type="added", cls=cat, txt=txt, html=txt, data="{}", ts=DateTimeOffset.Now.ToUnixTimeMilliseconds()});
                LogLiveChat(fake);
            }
            catch (Exception ex) { Log("OnLiveDm compat ERR: " + ex.Message); }
        }

        private static string GetLiveObserverJs()
        {
            // 已废弃：旧双通道 document.body 监听已移除，统一由 GetLiveChatLoggerJs 负责
            return @"(function(){try{if(window.__svLiveObs)try{window.__svLiveObs.disconnect();}catch(e){}window.__svLiveObs=null;}catch(e){}})()";
        }

        private static string GetLiveChatLoggerJs()
        {
            // 允许外部覆盖：若 live_logger.js 存在则优先使用（便于用户热调试）
            try
            {
                string p = System.IO.Path.Combine(AppConfig.AppDir, "live_logger.js");
                if (System.IO.File.Exists(p)) return System.IO.File.ReadAllText(p, System.Text.Encoding.UTF8);
            } catch {}
            return @"(function(){
  if(window.__svChatLoggerInjecting) return;
  window.__svChatLoggerInjecting=true;
  // 幂等：若已在观察则不再注入第二份（防 2x 重复）
  try{
    if(window.__svChatLoggerObs && window.__svChatLoggerTarget && document.body.contains(window.__svChatLoggerTarget)){
      var _cur=document.querySelector('#aside-area-vm > div.chat-history-panel.new.with-relocated-cards-layout')||document.querySelector('#aside-area-vm > div.chat-history-panel');
      if(_cur && _cur===window.__svChatLoggerTarget) { window.__svChatLoggerInjecting=false; return; }
    }
  }catch(e){}
  var SEL='#aside-area-vm > div.chat-history-panel.new.with-relocated-cards-layout';
  var SEL_FALLBACKS=['#aside-area-vm > div.chat-history-panel','#aside-area-vm div.chat-history-panel','#chat-history-list'];
  var RETRY_MS=800; var HB_MS=30000;
  function findTarget(){
    var t=document.querySelector(SEL);
    if(t&&document.body.contains(t)) return t;
    for(var i=0;i<SEL_FALLBACKS.length;i++){
      var f=document.querySelector(SEL_FALLBACKS[i]);
      if(f){
        // 若命中 #chat-history-list，取其最近的 chat-history-panel 父容器
        if(SEL_FALLBACKS[i]==='#chat-history-list' && f.parentElement) return f.parentElement;
        if(document.body.contains(f)) return f;
      }
    }
    return null;
  }
  function isTargetAlive(){ var t=findTarget(); return t&&document.body.contains(t); }
  window.__svSentCache=window.__svSentCache||new Set();
  window.__svSentKeys=window.__svSentKeys||[];
  function sendRaw(info){
    try{
      if(!window.chrome||!window.chrome.webview) return;
      // JS 侧去重：同 cls+txt+data 2秒内不重发（防双 observer 致 2x）
      try{
        var k=(info.cls||'')+'|'+(info.txt||'').slice(0,120)+'|'+(info.data||'').slice(0,80);
        if(window.__svSentCache.has(k)) return;
        window.__svSentCache.add(k);
        window.__svSentKeys.push(k);
        if(window.__svSentKeys.length>300){ var o=window.__svSentKeys.shift(); window.__svSentCache.delete(o); }
        setTimeout((function(kk){ return function(){ try{ window.__svSentCache.delete(kk); }catch(e){} }; })(k), 2000);
      }catch(e){}
      window.chrome.webview.postMessage(JSON.stringify({fn:'live_chat_log',args:[JSON.stringify(info)]}));
    }catch(e){}
  }
  function serializeNode(n){
    try{
      var txt=''; try{ txt=(n.innerText||n.textContent||'').slice(0,800);}catch(e){}
      var html=''; try{ html=(n.outerHTML||'').slice(0,3000);}catch(e){}
      var data='{}'; try{ data=JSON.stringify(n.dataset||{});}catch(e){}
      var cls=''; try{ cls=n.className||''; if(typeof cls!=='string') cls=cls.baseVal||'';}catch(e){}
      return {type:'added', cls:cls, txt:txt, html:html, data:data, ts:Date.now()};
    }catch(e){ return {type:'added', cls:'', txt:'', html:'', data:'{}', ts:Date.now()};}
  }
  function initLogger(){
    if(!window.chrome||!window.chrome.webview){ setTimeout(initLogger,RETRY_MS); return; }
    // 幂等：若已在同一目标上观察则不再重建（防双 observer 致 2x 重复）
    try{
      if(window.__svChatLoggerObs && window.__svChatLoggerTarget && document.body.contains(window.__svChatLoggerTarget)){
        var cur=findTarget();
        if(cur && cur===window.__svChatLoggerTarget) return;
      }
    }catch(e){}
    var target=findTarget();
    if(!target){
      var now=Date.now();
      if(!window.__svLastWaiting || now - window.__svLastWaiting > 5000){
        window.__svLastWaiting=now;
        sendRaw({type:'waiting', cls:'', txt:'waiting for '+SEL, html:'', data:'{}', ts:now});
      }
      setTimeout(initLogger,RETRY_MS);
      return;
    }
    try{ sendRaw({type:'ready', cls:target.className||'', txt:'ready childs='+target.children.length, html:'', data:'{}', ts:Date.now()}); }catch(e){}
    // 初始化快照：已在面板中的历史也记录（标记 init），保证从检测开始连续
    try{
      for(var i=0;i<target.children.length;i++){
        var c=target.children[i];
        if(!c||c.nodeType!==1) continue;
        var info=serializeNode(c); info.type='init';
        sendRaw(info);
      }
    }catch(e){}
    try{
      if(window.__svChatLoggerObs) try{window.__svChatLoggerObs.disconnect();}catch(e){}
      window.__svChatLoggerObs=null;
      if(window.__svChatLoggerTimer) try{clearInterval(window.__svChatLoggerTimer);}catch(e){}
      if(window.__svChatAliveTimer) try{clearInterval(window.__svChatAliveTimer);}catch(e){}
    }catch(e){}
    var obs=new MutationObserver(function(muts){
      for(var k=0;k<muts.length;k++){
        var mut=muts[k];
        // 严格：仅目标DIV子树，MutationObserver已限定，无需再过滤 body
        for(var j=0;j<mut.addedNodes.length;j++){
          var n=mut.addedNodes[j];
          if(!n||n.nodeType!==1) continue;
          // 不做任何 class 过滤：记录该DIV下所有新增元素（含系统/礼物/弹幕），由C#分类
          try{ sendRaw(serializeNode(n)); }catch(e){}
        }
      }
    });
    try{ obs.observe(target,{childList:true, subtree:true}); }catch(e){ window.__svChatLoggerInjecting=false; setTimeout(initLogger,RETRY_MS); return; }
    window.__svChatLoggerObs=obs;
    window.__svChatLoggerTarget=target;
    window.__svChatLoggerInjecting=false;
    // 心跳：每30s报活，便于判断日志是否中断
    window.__svChatLoggerTimer=setInterval(function(){
      try{
        var t=findTarget();
        sendRaw({type:'hb', cls:t? (t.className||'') : 'no_target', txt:'hb childs='+(t?t.children.length:0), html:'', data:'{}', ts:Date.now()});
      }catch(e){}
    },30000);
    // 存活自检：每2.5s检查目标是否被替换/ detached（React 重建），不能仅判 !cur
    window.__svChatAliveTimer=setInterval(function(){
      try{
        var cur=findTarget();
        var tgt=window.__svChatLoggerTarget;
        var needReconnect = !cur || !tgt || cur!==tgt || !document.body.contains(tgt) || !obs || obs!==window.__svChatLoggerObs;
        if(needReconnect){
          try{ obs.disconnect(); }catch(e){}
          try{ clearInterval(window.__svChatLoggerTimer); }catch(e){}
          try{ clearInterval(window.__svChatAliveTimer); }catch(e){}
          window.__svChatLoggerObs=null; window.__svChatLoggerTarget=null; window.__svChatLoggerInjecting=false;
          var reason = !cur? 'target lost' : (cur!==tgt? 'target swapped' : 'detached');
          sendRaw({type:'reconnect', cls:reason, txt:reason+', reconnecting', html:'', data:'{}', ts:Date.now()});
          setTimeout(initLogger,400);
        }
      }catch(e){}
    },2500);
  }
  initLogger();
  setTimeout(function(){ if(!window.__svChatLoggerObs) initLogger(); },2500);
})()";
        }
    }
}
