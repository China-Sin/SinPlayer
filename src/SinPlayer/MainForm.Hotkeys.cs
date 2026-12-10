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

        // 可绑定动作白名单（与 OnHotkey 的 switch 一一对应）。
        // 两个作用：1) 快捷键整表被清空后仍能重新写回；2) 页面侧传来任意键名时不会污染 config.hotkeys。
        private static readonly string[] KnownHotkeyActions = new string[]
        {
            "toggle_play", "seek_back", "seek_forward", "opacity_down", "opacity_up",
            "toggle_hide", "toggle_immersive", "toggle_maximize", "volume_up", "volume_down",
            "prev_episode", "next_episode", "speed_down", "speed_up",
            "toggle_video_only", "preset_1", "preset_2", "preset_3",
        };

        private void SaveHotkeys(string json)
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (dict == null) return;
                // FIX-20260915m: 快捷键允许为空，任何入口都不能假设表已存在
                if (config.hotkeys == null) config.hotkeys = new Dictionary<string, string>();
                if (hotkeys == null) return;
                // 重复键校验（忽略空值，大小写不敏感），空值允许（禁用该功能）
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string dup = null;
                foreach (var kv in dict)
                {
                    string v = HotkeyManager.NormalizeKeyName(kv.Value);
                    if (v.Length == 0) continue;
                    // 用统一归一后的形式判重：pageup/pgup、xbutton1/mouse4 这类别名不能再各绑一个动作
                    if (!seen.Add(v)) { dup = v; break; }
                }
                if (dup != null)
                {
                    _suppressCloseUntil = DateTime.Now.AddMilliseconds(1500);
                    Log("SaveHotkeys duplicate: " + dup);
                    RunJs("alert('快捷键不能重复：' + " + JsonSerializer.Serialize(dup) + ");");
                    return;
                }
                foreach (var kv in dict)
                {
                    // FIX-20260915m: 原来是「ContainsKey 才写 + 缺键补默认值」，有两只毛病：
                    //  1) 快捷键被清空（整表为空）后，这里所有键都不存在 -> 一条都写不进去，
                    //     用户清空后再想绑回去会发现「保存没反应」；
                    //  2) 随后补回的 up/down 默认值，又让用户刚清掉的音量键自己活了过来。
                    // 现在按白名单直接写（空串=禁用），整表为空是合法状态。
                    if (Array.IndexOf(KnownHotkeyActions, kv.Key) < 0) continue;
                    string v = HotkeyManager.NormalizeKeyName(kv.Value);
                    config.hotkeys[kv.Key] = v; // 允许空字符串禁用
                }
                ScheduleConfigSave();
                hotkeys.SetHotkeys(config.hotkeys);
                ShowToast("快捷键已保存");
                Log("hotkeys saved");
            }
            catch (Exception ex) { Log("SaveHotkeys ERR: " + ex); }
        }

        private void OnHotkey(string action)
        {
            // FIX-20260915: 记录每次快捷键触发(快进快退走合并日志,避免长按刷屏)。
            // 若"按一次有效、之后全死",日志可区分是钩子没触发还是页面没执行。
            System.Threading.Interlocked.Increment(ref Metrics.HotkeyActions);
            if (action != "seek_back" && action != "seek_forward")
            {
                try { InitLog.Write("hotkey action " + action); } catch { }
            }
            switch (action)
            {
                case "toggle_play": DoTogglePlay(); break;
                case "seek_back": Seek(-5); break;
                case "seek_forward": Seek(5); break;
                case "opacity_down": SetOpacity(-10); break;
                case "opacity_up": SetOpacity(10); break;
                case "toggle_hide": ToggleHide(); break;
                case "toggle_immersive": ToggleImmersive(); break;
                // FIX-20260915k(P1-6): 只传图标键名，SVG 由页面 svIcons 查表
                case "toggle_maximize": ToggleMaximize(); ShowToast(maximized ? "已最大化" : "已还原", "maximize"); break;
                case "volume_up": AdjustVolume(0.05); break;
                case "volume_down": AdjustVolume(-0.05); break;
                case "prev_episode": PrevNextEpisode(-1); break;
                case "next_episode": PrevNextEpisode(1); break;
                case "speed_down": AdjustSpeed(-0.5); break;
                case "speed_up": AdjustSpeed(0.5); break;
                case "toggle_video_only": ToggleVideoOnly(); break;
                case "preset_1": ApplyScenePreset(0); break;
                case "preset_2": ApplyScenePreset(1); break;
                case "preset_3": ApplyScenePreset(2); break;
                // v2026.9.20.2: 删除 case "release_mouse"（接管鼠标功能整体移除）
                // 诊断面板/自检导出已移除，不占任何快捷键
            }
        }

        // FIX-20260915f: 播放/暂停改为「本地状态机 + 幂等脚本」。
        //
        // 原来发的是一条 toggle 脚本（读到 v.paused 就取反）。渲染进程慢时，连续两次调用
        // 会读到同一个 paused 值、执行两次相同动作，净效果为零 —— 这正是
        // "短时间内快速按只生效一次"的原因（不是没触发，是两次触发互相抵消了）。
        //
        // 现在由 C# 记住目标状态，直接发 play()/pause()：幂等，重复执行也不会出错；
        // 提示单独一条且标记为可丢弃，即使提示丢了也不影响按键本身的效果。
        // 轮询会把真实 paused 回写来自校正（按键后 1.2s 内不校正，避免用旧值改回去）。
        private bool _svPaused = false;
        private long _svPausedSetAt = 0;
        // 用户最近一次主动改变播放位置/播放状态的时间；续播轮询用它避免覆盖用户刚做的操作
        private long _lastUserActionAt = 0;
        // 视频播放倍速（默认 1.0x，一旦通过快捷键调整则锁定保持，暂停后再恢复播放也不被 B 站重置回 1.0x）
        private double _playbackRate = 1.0;
        private bool _playbackRateLocked = false;

        private void DoTogglePlay()
        {
            bool target = !_svPaused;
            _svPaused = target;
            _svPausedSetAt = System.Environment.TickCount64;
            _lastUserActionAt = _svPausedSetAt;
            string call = target ? "v.pause()" : "v.play()";
            string icon = target ? "pause" : "play"; // P1-6: 键名，SVG 由页面查表
            try { InitLog.Write("toggle_play -> " + (target ? "pause" : "play")); } catch { }
            string spdKeep = _playbackRateLocked
                ? ("try{v.playbackRate=" + _playbackRate.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + ";}catch(e){}")
                : "";
            // FIX-20260915i: 动作与提示必须合并成「一条」脚本。
            RunJs("(function(){var v=" + VideoPickJs + ";if(v){" + call + ";" + spdKeep + "} "
                + "if(window.svToast)window.svToast(" + JsonSerializer.Serialize(target ? "暂停" : "播放")
                + "," + GetToastDur() + "," + JsonSerializer.Serialize(icon) + ");})()");
        }

        private void AdjustSpeed(double delta)
        {
            double next = System.Math.Round((_playbackRate + delta) * 2.0) / 2.0;
            if (next < 0.5) next = 0.5;
            if (next > 16.0) next = 16.0;
            _playbackRate = next;
            bool isNormal = System.Math.Abs(_playbackRate - 1.0) < 0.01;
            _playbackRateLocked = !isNormal;
            string rateStr = _playbackRate.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            try { InitLog.Write("speed -> " + rateStr + "x" + (isNormal ? " (unlocked)" : " (locked)")); } catch { }
            if (isNormal)
            {
                // 减回 1.0x 时解除强制锁定，避免后续在 B 站播放器里手动选倍速被 ratechange 弹回 1.0x
                RunJs("(function(){if(window.svUnlockSpeed)window.svUnlockSpeed();else{window.__svSpeed=1;window.__svSpeedLocked=false;var v=" + VideoPickJs + ";if(v){try{v.playbackRate=1;}catch(e){}}}"
                    + "if(window.svToast)window.svToast('倍速 1x'," + GetToastDur() + ",'speed');})()");
            }
            else
            {
                RunJs("(function(){if(window.svSetSpeed)window.svSetSpeed(" + rateStr + ");else{var v=" + VideoPickJs + ";if(v){try{v.playbackRate=" + rateStr + ";}catch(e){}}}"
                    + "if(window.svToast)window.svToast(" + JsonSerializer.Serialize("倍速 " + rateStr + "x")
                    + "," + GetToastDur() + ",'speed');})()");
            }
        }

        internal void PushPlaybackSpeed()
        {
            if (!_playbackRateLocked) return;
            string rateStr = _playbackRate.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            RunJs("(function(){if(window.svSetSpeed)window.svSetSpeed(" + rateStr + ");})()");
        }

        private void PrevNextEpisode(int dir)
        {
            _lastUserActionAt = System.Environment.TickCount64;
            string msg = dir < 0 ? "上一集" : "下一集";
            string icon = dir < 0 ? "prev" : "next"; // P1-6: 键名
            ShowToast(msg, icon);
            RunJs(@"(function(d){
  var sel = d<0 ? '.bpx-player-ctrl-prev, .bpx-player-control-prev' : '.bpx-player-ctrl-next, .bpx-player-control-next';
  var btn = document.querySelector(sel);
  if(btn){ btn.click(); return 'click:'+sel; }
  // 番剧/分集列表兜底：找当前高亮的下一个
  try{
    var cur = document.querySelector('.cur, .on, .active');
    var list = document.querySelectorAll('.ep-item, .video-episode-card__info, .bpx-player-list-wrap li, .episode-item');
    if(cur && list.length){
      for(var i=0;i<list.length;i++){ if(list[i]===cur || list[i].contains(cur) || cur.contains(list[i])){ var t = d<0?list[i-1]:list[i+1]; if(t){ var a=t.querySelector('a'); (a||t).click(); return 'list:'+i; } break; } }
    }
  }catch(e){}
  return 'notfound';
})(" + dir + ")");
        }

        // FIX-20260915: 快进快退合并窗口。首次立即执行并打开 120ms 窗口,窗口内连打累加、
        // 到期合并为一次 JS 执行,避免 WebView2 ExecuteScriptAsync 队列堆积导致页面无响应
        // (表现为"快捷键失灵")。热点路径(钩子回调/连发定时器)只做加法,重活都在 FlushSeek。
        private readonly object _seekLock = new object();
        private int _seekPending = 0;
        private System.Threading.Timer _seekTimer;
        private void Seek(int delta)
        {
            bool first = false;
            lock (_seekLock)
            {
                if (_seekTimer == null)
                {
                    first = true;
                    _seekTimer = new System.Threading.Timer(_ => FlushSeek(), null, 120, System.Threading.Timeout.Infinite);
                }
                else { _seekPending += delta; }
            }
            if (first) DoSeek(delta);
        }
        private void FlushSeek()
        {
            int d;
            lock (_seekLock)
            {
                d = _seekPending; _seekPending = 0;
                try { _seekTimer?.Dispose(); } catch { }
                _seekTimer = null;
            }
            if (d != 0) DoSeek(d);
        }
        // 播放器 <video> 的唯一选取口径（状态轮询 / 快进退 / 播放暂停 / 音量 / 续播 全部共用）。
        // 原来这五处各自拼各自的：热键与续播用的是裸 document.querySelector('video')，
        // 轮询用的是播放器作用域链 —— 新页面上只要 DOM 里多出一个更早的 video（上一个播放器残留、
        // 预览/小窗播放器），两处就会选中不同的元素，表现就是「切换新视频后要过很久侧键才生效」。
        // 优先播放器作用域，其次「正在播且真的有画面」的那个，最后才退回第一个。
        internal const string VideoPickJs =
            "(function(){var s=['.bpx-player-container video','.bpx-player video','#bilibili-player video'];"
          + "for(var i=0;i<s.length;i++){var e=document.querySelector(s[i]);if(e)return e;}"
          + "var a=document.querySelectorAll('video');"
          + "for(var j=0;j<a.length;j++){if(!a[j].paused&&a[j].videoWidth>0)return a[j];}"
          + "for(var k=0;k<a.length;k++){if(a[k].videoWidth>0)return a[k];}"
          + "return a.length?a[0]:null;})()";

        private void DoSeek(int d)
        {
            _lastUserActionAt = System.Environment.TickCount64;
            try { InitLog.Write("seek flush " + (d > 0 ? "+" : "") + d); } catch { }
            string dir = d < 0 ? "快退" : "快进";
            string icon = d < 0 ? "seek_back" : "seek_forward"; // P1-6: 键名
            int ad = System.Math.Abs(d);
            ShowToast(dir + (ad > 5 ? " " + ad + "秒" : ""), icon);
            // PROBE-20261005：这一版把「写没写进去」回读回来。历史上这里是发完就不管的裸写入 ——
            // 日志只留 seek flush，页面里到底有没有真的跳转无从判断（currentTime 在不可 seek 的元素上
            // 赋值会抛 InvalidStateError，异常在页内静默消失）。现在把 video 总数、选中的是第几个、
            // 写前写后的 currentTime、seekable 区间、readyState、异常名一并回传。
            string js = "(function(){var all=document.querySelectorAll('video');var v=" + VideoPickJs + ";"
              + "if(!v){try{window.chrome.webview.postMessage(JSON.stringify({fn:'seek_diag',args:['NOVIDEO n='+all.length+' d=" + d + "']}));}catch(e){} return;}"
              + "var idx=-1;for(var i=0;i<all.length;i++){if(all[i]===v){idx=i;break;}}"
              + "var t0=v.currentTime;var err='';"
              + "try{v.currentTime=t0+" + d + ";}catch(e){err=String((e&&e.name)||e);}"
              + "var t1=v.currentTime;"
              + "var sk='EMPTY';try{if(v.seekable&&v.seekable.length){sk=v.seekable.start(0).toFixed(1)+'-'+v.seekable.end(v.seekable.length-1).toFixed(1)+'/'+v.seekable.length;}}catch(e){sk='ERR';}"
              + "var du=(v.duration&&isFinite(v.duration))?v.duration.toFixed(0):'?';"
              + "var cls=(v.className||'')+(v.parentElement&&v.parentElement.className?'<'+v.parentElement.className:'');"
              + "try{window.chrome.webview.postMessage(JSON.stringify({fn:'seek_diag',args:['n='+all.length+' pick='+idx+' d=" + d
              + " t0='+t0.toFixed(2)+' t1='+t1.toFixed(2)+' moved='+(Math.abs(t1-t0)>0.2)+' seekable='+sk+' dur='+du+' rs='+v.readyState+' paused='+v.paused+' cls='+cls+' err='+err]}));}catch(e){}"
              + "})()";
            RunJs(js);
        }

        private void AdjustVolume(double delta)
        {
            string d = delta.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string volIcon = "volume"; // P1-6: 键名
            string yellowBg = "linear-gradient(135deg,#FFD93D,#F0B800)";
            string iconJs = System.Text.Json.JsonSerializer.Serialize(volIcon);
            string bgJs = System.Text.Json.JsonSerializer.Serialize(yellowBg);
            // 先改音量，再读实际值显示百分比
            RunJs("(function(){var v=" + VideoPickJs + ";if(!v)return;var nv=Math.max(0,Math.min(1,(v.volume||0)+" + d + "));v.volume=nv;v.muted=nv<=0?false:v.muted;var pct=Math.round(nv*100); if(window.svToast)window.svToast('音量 '+pct+'%'," + GetToastDur() + "," + iconJs + "," + bgJs + ");})()");
        }

    }
}
