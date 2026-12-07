using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace SimpleVideo
{
    /// <summary>
    /// 音频输出设备路由。
    ///
    /// 为什么不能像普通软件那样在 Windows 里设：播播熊只是 WebView2 的壳，真正打开音频设备的是
    /// Chromium 的音频服务进程 msedgewebview2.exe。系统的「应用音量与设备偏好」按进程身份绑定，
    /// 给播播熊指定设备落不到那个会话上（表现就是重启后又被顶回「默认」）；就算去改
    /// msedgewebview2.exe 的偏好，也会把整机其它 WebView2 软件一起带走。
    /// 所以这里改成页内逐媒体元素 setSinkId(deviceId)，只改本页面这几个元素的去向。
    ///
    /// 两条硬约束（都是踩出来的，别再改回去）：
    ///  1) deviceId 按 origin 加盐，C# 侧凭 Windows 设备名拼不出来，设备表只能由页面 enumerateDevices 回传；
    ///     而设备名（label）要授权才读得到。
    ///  2) 选「非默认输出设备」需要 speaker-selection 权限。W3C Audio Output Devices API 明确
    ///     「实现必须支持以 getUserMedia() 的授权作为隐式同意」——也就是**麦克风授权一旦收回，
    ///     setSinkId 就会报 SecurityError**。v2026.10.10.7 就是栽在「拿到设备名就收回授权」上。
    ///  3) 授权收回后，连 `enumerateDevices` 都会退化成「每种一个、deviceId 为空」的占位表，
    ///     所以本功能一旦启用就保持这份授权，切回系统默认直接选列表首项「跟随系统默认」即可。
    /// </summary>
    public partial class MainForm
    {
        private class AudioOutDevice
        {
            public string id { get; set; }
            public string label { get; set; }
        }

        private readonly List<AudioOutDevice> _audioDevs = new List<AudioOutDevice>();
        private bool _audioLabelsSeen;    // 已经拿到过带设备名的列表，之后取列表不必再借麦克风
        private bool _micWanted;          // 是否允许该源使用麦克风：读设备名 + 保住 setSinkId 的隐式授权
        private bool _stubRetried;        // 「只拿到占位表」后的那一次重试，一分钟内不做第二回
        // 按 origin 记录已补授权的域，避免从 www.bilibili.com 切到 live.bilibili.com 时漏补授权
        private readonly HashSet<string> _micRestoredOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 授权麦克风并留在 profile 里（文档：SetPermissionState 的效果跨会话保留）。
        /// 只要用户选着某台具体输出设备，这份授权就不能收，收了 setSinkId 立刻 SecurityError。
        /// </summary>
        private void AudioGrantMic(string reason)
        {
            try
            {
                _micWanted = true;
                string origin = AudioOrigin();
                if (origin == null) { Log("audio mic grant skip: 拿不到当前页 origin (" + reason + ")"); return; }
                webView.CoreWebView2.Profile.SetPermissionStateAsync(
                    CoreWebView2PermissionKind.Microphone, origin, CoreWebView2PermissionState.Allow)
                    .ContinueWith(t => AudioLogPermErr("grant " + reason + " " + origin, t));
                Log("audio mic grant (" + reason + ") " + origin);
            }
            catch (Exception ex) { Log("audio grant ERR (" + reason + "): " + ex.Message); }
        }

        /// <summary>
        /// 枚举回来 0 台可用设备 = 此刻该源没有麦克风授权，Chromium 连 deviceId 都不给（只回占位表）。
        /// 这时补一次授权并重试一回，别让用户对着一个空列表（v2026.10.10.8 实测就是这个症状）。
        /// </summary>
        private void AudioRetryIfEmpty(string reason)
        {
            try
            {
                if (_audioDevs.Count > 0) { _stubRetried = false; return; }
                if (_stubRetried) return;
                _stubRetried = true;
                Log("audio 枚举只拿到占位表（无授权时 Chromium 不暴露输出设备），借麦克风重试一次 (" + reason + ")");
                AudioGrantMic("retry after empty");
                RequestAudioEnum(true);
            }
            catch (Exception ex) { Log("audio retry ERR: " + ex.Message); }
        }

        private static void AudioLogPermErr(string what, System.Threading.Tasks.Task t)
        {
            try
            {
                if (t == null || !t.IsFaulted) return;
                Log("audio perm " + what + " ERR: " + (t.Exception != null ? t.Exception.GetBaseException().Message : "?"));
            }
            catch { }
        }

        /// <summary>
        /// 只放行「本软件自己为了读设备名 / 保住输出设备授权」发起的麦克风请求。
        /// 其余权限一律不动、维持 WebView2 默认行为 —— 不做全局拒绝：一旦写成 Denied 会持久化进
        /// profile（文档见 SetPermissionStateAsync 备注），等于替用户永久关掉以后想用时的权限。
        /// </summary>
        internal void OnAudioPermission(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            try
            {
                if (!_micWanted || e.PermissionKind != CoreWebView2PermissionKind.Microphone) return;
                e.State = CoreWebView2PermissionState.Allow;
            }
            catch (Exception ex) { Log("audio PermissionRequested ERR: " + ex.Message); }
        }

        /// <summary>
        /// 桥接 audio_open：用户打开「输出设备」弹窗。没读到过设备名就借一次麦克风并且**留着** ——
        /// 收回会同时废掉枚举（只剩占位表）和 setSinkId（SecurityError），只有显式「收回授权」才撤。
        /// </summary>
        internal void AudioOpenPicker()
        {
            try
            {
                if (!_audioLabelsSeen) AudioGrantMic("open dialog");
                RequestAudioEnum(!_audioLabelsSeen);
            }
            catch (Exception ex) { Log("audio open ERR: " + ex); }
        }

        private void RequestAudioEnum(bool needMic)
        {
            RunJs("(function(){if(window.svAudioEnum){try{window.svAudioEnum(" + (needMic ? "true" : "false") + ");}catch(e){}}})()");
        }

        /// <summary>
        /// 桥接 audio_devs：页面把 audiooutput 设备表送回来（json + 是否走了麦克风 + 现场诊断）。
        /// 列表本身由页面渲染（它自己就是数据源），C# 只留一份用于把序号换回 deviceId 与持久化 ——
        /// 以前由 C# 把 HTML 推回页面填，注入队列一堵就会丢，表现成「弹窗有时是空的」。
        /// </summary>
        internal void AudioDevicesFromJs(string json, string viaMic, string diag)
        {
            List<AudioOutDevice> list = null;
            try { list = JsonSerializer.Deserialize<List<AudioOutDevice>>(json); }
            catch (Exception ex) { Log("audio devs parse ERR: " + ex.Message + " raw=" + AudioTrim(json)); }
            if (list == null)
            {
                Log("audio devs 解析失败，列表维持上一轮 n=" + _audioDevs.Count + " viaMic=" + viaMic);
                AudioRetryIfEmpty("parse fail");
                return;
            }
            _audioDevs.Clear();
            int unlabeled = 0;
            foreach (var d in list)
            {
                if (d == null || string.IsNullOrEmpty(d.id)) continue;
                string lb = d.label ?? "";
                if (lb.Length > 60) lb = lb.Substring(0, 60);   // 设备名带一串括号说明，够长就截
                if (lb.Length == 0) unlabeled++;
                _audioDevs.Add(new AudioOutDevice { id = d.id, label = lb });
            }
            if (_audioDevs.Count > 0 && unlabeled == 0) _audioLabelsSeen = true;
            // unlabeled>0 = 麦克风没借到：列表仍可用（按序号选，选完立刻能听见），下次打开再试一次
            Log("audio devs n=" + _audioDevs.Count + " unlabeled=" + unlabeled + " viaMic=" + viaMic + " " + AudioTrim(diag));
            AudioTryRemapByName();
            AudioRetryIfEmpty("labels done");
        }

        /// <summary>
        /// 按当前 origin 解析本页可用的加盐 deviceId。
        /// Chromium 对不同子域（如 www.bilibili.com / search.bilibili.com / live.bilibili.com）分别加盐，
        /// 若全局只存一份 id 并在跳转时互覆，切回主站开播前 3 秒必然连续 SINKFAIL(NotFoundError)。
        /// </summary>
        internal static string ResolveAudioSinkId(AppConfig cfg, string origin)
        {
            if (cfg == null) return "";
            bool hasTarget = !string.IsNullOrEmpty(cfg.audio_sink_name) || !string.IsNullOrEmpty(cfg.audio_sink_id);
            if (!hasTarget) return "";
            if (!string.IsNullOrEmpty(origin) && cfg.audio_sink_ids != null
                && cfg.audio_sink_ids.TryGetValue(origin, out string mapped) && !string.IsNullOrEmpty(mapped))
                return mapped;
            // 仅在尚未建立任何分域映射（老配置首次升级）时回退顶层 audio_sink_id；
            // 若已有其它域的映射而当前域暂无，先返回空串等待本域枚举后按 audio_sink_name 精准映射，绝不跨源乱塞
            if (cfg.audio_sink_ids == null || cfg.audio_sink_ids.Count == 0)
                return cfg.audio_sink_id ?? "";
            return "";
        }

        /// <summary>
        /// deviceId 是按 origin 加盐的串，不同子域或 profile（data\）换盐后旧 id 会失效。
        /// 设备名跨 origin / 跨 profile 仍可对齐，这里按当前 origin 独立自愈并存入 audio_sink_ids[origin]，
        /// 不再覆盖其它子域已经对上的 id。
        /// </summary>
        private void AudioTryRemapByName()
        {
            try
            {
                if (config == null) return;
                if (config.audio_sink_ids == null) config.audio_sink_ids = new Dictionary<string, string>();
                string origin = AudioOrigin();
                string name = config.audio_sink_name ?? "";
                string curId = ResolveAudioSinkId(config, origin);
                if (curId.Length == 0 && name.Length == 0) return; // 「跟随系统默认」无需自愈

                if (curId.Length > 0)
                {
                    foreach (var d in _audioDevs)
                    {
                        if (d.id != curId) continue;
                        // 本域已命中：若尚未记入分域表，顺手落盘避免后续被其它子域干扰
                        if (!string.IsNullOrEmpty(origin) && (!config.audio_sink_ids.TryGetValue(origin, out string ex) || ex != curId))
                        {
                            config.audio_sink_ids[origin] = curId;
                            ScheduleConfigSave();
                        }
                        return;
                    }
                }
                if (name.Length == 0) return;
                for (int i = 0; i < _audioDevs.Count; i++)
                {
                    if (AudioDeviceLabel(i) != name) continue;
                    string newId = _audioDevs[i].id ?? "";
                    if (newId.Length == 0) return;
                    if (!string.IsNullOrEmpty(origin)) config.audio_sink_ids[origin] = newId;
                    if (string.IsNullOrEmpty(config.audio_sink_id)) config.audio_sink_id = newId;
                    ScheduleConfigSave();
                    Log("audio 映射 deviceId(" + (origin ?? "?") + ") -> " + name);
                    PushAudioSink("remap");
                    return;
                }
                Log("audio 旧 deviceId 不在列表且名字也对不上：" + name + "（需要在「输出设备」里重选）");
            }
            catch (Exception ex) { Log("audio remap ERR: " + ex.Message); }
        }

        /// <summary>
        /// 探针：直接问页面「桥接脚本里那几个函数到底在不在」。
        /// 没有这一句，BridgeJs 里任何一个语法错都只会让功能静默失灵 —— 页面不会报错给 C#，
        /// 日志里也一行都不会多，最难发现的正是这种。判据：四项全 true 才算桥接活着。
        /// </summary>
        internal void CheckAudioBridge(string reason)
        {
            try
            {
                var cwv = webView == null ? null : webView.CoreWebView2;
                if (cwv == null) { Log("audio probe skip: CoreWebView2 为空 (" + reason + ")"); return; }
                cwv.ExecuteScriptAsync("(function(){var a=['__svAudioInit','svAudioSetWant','svAudioEnum','svAudioEnsure'];var o=[];"
                    + "for(var i=0;i<a.length;i++){o.push(a[i]+'='+(typeof window[a[i]]==='undefined'?'NO':String(!!window[a[i]])));}return o.join(' ');})()")
                    .ContinueWith(t =>
                    {
                        string res;
                        if (t.IsFaulted) res = "ERR " + (t.Exception != null ? t.Exception.GetBaseException().Message : "?");
                        else res = t.Result ?? "NULL";
                        Log("audio bridge(" + reason + ") " + AudioTrim(res));
                    });
            }
            catch (Exception ex) { Log("audio probe ERR: " + ex.Message); }
        }

        /// <summary>桥接 audio_diag：页内改道结果回传（成功/失败都打，失败带异常名）。</summary>
        internal void AudioDiag(string msg)
        {
            Log("audiojs " + AudioTrim(msg));
        }

        /// <summary>桥接 audio_pick：0 = 跟随系统默认，1..N 对应 _audioDevs[N-1]。立刻生效并落盘。</summary>
        internal void AudioPick(string rawIdx)
        {
            int idx;
            if (!int.TryParse(rawIdx, out idx) || idx < 0) { Log("audio pick 非法下标=" + rawIdx); return; }
            string id = "", name = "";
            if (idx > 0)
            {
                int i = idx - 1;
                if (i >= _audioDevs.Count) { Log("audio pick 下标越界 i=" + i + " n=" + _audioDevs.Count); return; }
                id = _audioDevs[i].id ?? "";
                name = AudioDeviceLabel(i);
                if (id.Length == 0) name = "";   // 页面偶尔会给空 deviceId，这种等同于「跟随默认」
            }
            if (config.audio_sink_ids == null) config.audio_sink_ids = new Dictionary<string, string>();
            config.audio_sink_ids.Clear(); // 切换了目标设备，清空旧设备在各子域的映射缓存
            config.audio_sink_id = id;
            config.audio_sink_name = name;
            string origin = AudioOrigin();
            if (id.Length > 0 && !string.IsNullOrEmpty(origin)) config.audio_sink_ids[origin] = id;
            ScheduleConfigSave();
            Log("audio sink -> " + (id.Length == 0 ? "DEFAULT（跟随系统）" : (name + " idlen=" + id.Length + " origin=" + (origin ?? "?"))));
            // 选了具体设备就必须让麦克风授权留着：它是 setSinkId 的隐式同意（见类注释第 2、3 条）。
            if (id.Length > 0) AudioGrantMic("sink selected");
            PushAudioSink("pick");
            ShowToast(id.Length == 0 ? "输出：跟随系统默认" : ("输出：" + name), "volume");
        }

        private string AudioDeviceLabel(int i)
        {
            string lb = _audioDevs[i].label ?? "";
            return lb.Length == 0 ? ("输出设备 " + (i + 1)) : lb;
        }

        /// <summary>
        /// 把目标 deviceId（与显示名）推进页面并立刻跑一轮改道。页面自己装了 2 秒兜底轮询，
        /// 所以切 P、换清晰度、播放器元素被重建之后不需要 C# 再插手（见 BridgeJs 的 svAudioEnsure）。
        /// </summary>
        internal void PushAudioSink(string reason)
        {
            try
            {
                if (config == null) return;
                string origin = AudioOrigin();
                string sinkId = ResolveAudioSinkId(config, origin);
                string sinkName = config.audio_sink_name ?? "";
                // 当前子域尚未映射出专属 id 但已指定了目标设备名时，主动触发一次无感枚举以尽快对齐，
                // 不再等 3 秒启动定时器，也避免拿其它子域的 id 去触发 NotFoundError
                if (sinkId.Length == 0 && sinkName.Length > 0 && reason != "remap")
                {
                    RequestAudioEnum(false);
                    return;
                }
                RunJs("(function(){if(window.svAudioSetWant){try{window.svAudioSetWant("
                    + JsonSerializer.Serialize(sinkId) + ","
                    + JsonSerializer.Serialize(sinkName) + ","
                    + JsonSerializer.Serialize(reason ?? "") + ");}catch(e){}}})()");
            }
            catch (Exception ex) { Log("audio push ERR: " + ex); }
        }

        /// <summary>若配置里存着具体设备，按当前 origin 补回麦克风授权（各子域各自补一次，不重复刷日志）。</summary>
        internal void AudioRestoreMicIfNeeded(string reason)
        {
            try
            {
                if (config == null) return;
                if (string.IsNullOrEmpty(config.audio_sink_id) && string.IsNullOrEmpty(config.audio_sink_name)) return;
                string origin = AudioOrigin();
                if (string.IsNullOrEmpty(origin)) return;
                if (!_micRestoredOrigins.Add(origin)) return;
                AudioGrantMic("restore on " + reason);
            }
            catch (Exception ex) { Log("audio restore ERR: " + ex.Message); }
        }

        private string AudioOrigin()
        {
            try
            {
                string src = webView == null || webView.CoreWebView2 == null ? null : webView.CoreWebView2.Source;
                if (string.IsNullOrEmpty(src)) return null;
                var u = new Uri(src);
                if (!u.IsDefaultPort) return u.Scheme + "://" + u.Host + ":" + u.Port;
                return u.Scheme + "://" + u.Host;
            }
            catch { return null; }
        }

        private static string AudioTrim(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= 300 ? s : s.Substring(0, 300) + "...(共" + s.Length + ")";
        }
    }
}
