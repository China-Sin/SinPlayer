using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SimpleVideo
{
    /// <summary>
    /// Step4: 弹幕拉取调度 + _dmCap，依赖 UiBridge + ProjectionManager，需要仔细处理 OnPlayerDmResponse 的事件订阅。
    /// 仅依赖 host (MainForm) 接口与 projectionManager，MainForm.Danmaku.cs 仅保留一行委托。
    /// </summary>
    public class DanmakuFetchCoordinator
    {
        private readonly MainForm host;
        private readonly AppConfig config;
        private readonly DanmakuProjectionManager projectionManager;
        private readonly Dictionary<long, List<DanmakuItem>> _dmCap = new Dictionary<long, List<DanmakuItem>>();
        // FIX-20260915n(P1-3): 去重索引。原来用 buf.Exists(x => Math.Abs(x.Time - it.Time) < 0.01 && x.Text == it.Text)
        // 做线性扫描：20 段 × 每段上千条 → 千万级比较，而且每来一段都要把整个 buf 重扫一遍。
        // 改成「时间戳（百分之一秒）+ 文本」的 HashSet 索引，均摊 O(1)。
        private readonly Dictionary<long, HashSet<string>> _dmCapKeys = new Dictionary<long, HashSet<string>>();
        private readonly object _dmCapLock = new object();
        private readonly List<long> _dmCapOrder = new List<long>();
        private const int DmCapKeepMax = 3;
        /// <summary>只保留最近 DmCapKeepMax 个 oid 的缓冲（须在 _dmCapLock 内调用）；当前 oid / LastCid 不淘汰。</summary>
        private void EvictOldCap(long keep)
        {
            long last = DanmakuService.LastCid;
            for (int i = 0; _dmCapOrder.Count > DmCapKeepMax && i < _dmCapOrder.Count; )
            {
                long o = _dmCapOrder[i];
                if (o == keep || o == last) { i++; continue; }
                _dmCapOrder.RemoveAt(i); _dmCap.Remove(o); _dmCapKeys.Remove(o);
            }
        }

        private BlockRuleSet _blockRules;
        private string _blockSrc = null;

        public DanmakuFetchCoordinator(MainForm host, AppConfig config, DanmakuProjectionManager projectionManager)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.config = config ?? throw new ArgumentNullException(nameof(config));
            this.projectionManager = projectionManager;
        }

        public List<DanmakuItem> ApplyDanmakuBlock(List<DanmakuItem> items)
        {
            var words = config.danmaku?.block_words;
            if (words == null || words.Count == 0 || items == null || items.Count == 0) return items;
            string src = string.Join("\n", words);
            if (_blockSrc != src) { _blockRules = BlockRuleSet.Build(words); _blockSrc = src; }
            var kept = new List<DanmakuItem>(items.Count);
            foreach (var it in items)
                if (!_blockRules.IsBlocked(it.Text)) kept.Add(it);
            if (kept.Count != items.Count) MainForm.Log("danmaku block removed " + (items.Count - kept.Count));
            return kept;
        }

        // 捕获播放器自己的 seg.so 响应（WBI 签名接口，数据与画面完全一致）作为投影真源
        public async void OnPlayerDmResponse(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                string uri = e.Request?.Uri ?? "";
                if (!uri.Contains("seg.so")) return;
                long oid = 0;
                var m = System.Text.RegularExpressions.Regex.Match(uri, "[?&]oid=(\\d+)");
                if (m.Success) long.TryParse(m.Groups[1].Value, out oid);
                if (oid == 0) return;
                var resp = e.Response;
                if (resp == null || resp.StatusCode != 200) return;
                byte[] bytes;
                using (var content = await resp.GetContentAsync())
                using (var ms = new MemoryStream())
                { if (content != null) content.CopyTo(ms); bytes = ms.ToArray(); }
                var part = DanmakuService.ParseSegBytes(bytes);
                if (part == null || part.Count == 0) return;
                List<DanmakuItem> merged;
                lock (_dmCapLock)
                {
                    if (!_dmCap.TryGetValue(oid, out var buf)) { buf = new List<DanmakuItem>(); _dmCap[oid] = buf; _dmCapOrder.Add(oid); EvictOldCap(oid); }
                    if (!_dmCapKeys.TryGetValue(oid, out var keys)) { keys = new HashSet<string>(StringComparer.Ordinal); _dmCapKeys[oid] = keys; }
                    foreach (var it in part)
                    {
                        // 时间量化到 0.01s（与原 Math.Abs(x.Time - it.Time) < 0.01 的容差口径一致），再拼文本做键
                        string k = ((long)Math.Round(it.Time * 100)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + it.Text;
                        if (keys.Add(k)) buf.Add(it);
                    }
                    buf.Sort((a, b) => a.Time.CompareTo(b.Time));
                    merged = new List<DanmakuItem>(buf);
                }
                MainForm.Log("dmcap oid=" + oid + " +" + part.Count + " -> " + merged.Count);
                if (oid != DanmakuService.LastCid) return;
                merged = ApplyDanmakuBlock(merged);
                if (projectionManager != null)
                {
                    if (host.IsDisposed) return;
                    if (host.InvokeRequired) host.BeginInvoke((Action)(() => projectionManager.LoadVodDanmaku(merged)));
                    else projectionManager.LoadVodDanmaku(merged);
                }
            }
            catch (System.Runtime.InteropServices.COMException cex)
            {
                // 页面跳转中断旧请求的响应体读取常抛 0xFFFF8300 / E_ABORT，属正常取消，降级到 Debug 避免刷 ERR
                Dbg.Debug(DbgCat.Danmaku, "dmcap canceled: 0x" + cex.ErrorCode.ToString("X8"));
            }
            catch (Exception ex) { MainForm.Log("dmcap ERR: " + ex.Message); }
        }

        public bool HasCapForLastCid()
        {
            long cid = DanmakuService.LastCid;
            if (cid == 0) return false;
            lock (_dmCapLock)
            {
                return _dmCap.TryGetValue(cid, out var buf) && buf.Count > 0;
            }
        }

        public void FlushDmCapture()
        {
            long cid = DanmakuService.LastCid;
            if (cid == 0) return;
            List<DanmakuItem> merged = null;
            lock (_dmCapLock)
            {
                if (_dmCap.TryGetValue(cid, out var buf) && buf.Count > 0)
                    merged = new List<DanmakuItem>(buf);
            }
            if (merged == null || merged.Count == 0) return;
            MainForm.Log("dmcap flush " + merged.Count);
            merged = ApplyDanmakuBlock(merged);
            if (projectionManager != null)
            {
                if (host.IsDisposed) return;
                    if (host.InvokeRequired) host.BeginInvoke((Action)(() => projectionManager.LoadVodDanmaku(merged)));
                else projectionManager.LoadVodDanmaku(merged);
            }
        }

        public void ClearCap()
        {
            lock (_dmCapLock) { _dmCap.Clear(); _dmCapKeys.Clear(); _dmCapOrder.Clear(); }
        }
    }
}
