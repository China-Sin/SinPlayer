using System;

using System.Collections.Generic;

using System.Net.Http;

using System.Text.Json;

using System.Text.RegularExpressions;

using System.Threading.Tasks;

using System.Xml;



namespace SimpleVideo

{

    public class DanmakuItem

    {

        // P2-19: 属性改 PascalCase，JsonPropertyName 保持 JSON 键兼容（B站弹幕/页内数据字段仍为小写）

        [System.Text.Json.Serialization.JsonPropertyName("time")]

        public double Time { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("text")]

        public string Text { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("mode")]

        public int Mode { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("color")]

        // FIX-20260915m: 改为可空，用来区分「源数据未指定颜色」与「颜色就是黑色」。

        // B站黑色弹幕的 color 数值就是 0，与 protobuf 缺字段、页内 JSON 缺字段时的默认 0 撞在一起，

        // 再叠加 overlay 里 `Color != 0 ? ... : 白` 的判定，黑色弹幕就被当成「未指定」渲染成了白色。

        public uint? Color { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("weight")]

        public int Weight { get; set; } = -1;

    }



    internal static class DanmakuService

    {

        private static readonly HttpClient http = new HttpClient();

        // 当前视频的 cid（oid）：页内抓取/HTTP 兜底解析 view 后记录，用于匹配播放器响应捕获

        // P2-15(补)：64 位读写跨线程需原子（C# volatile 不支持 long，故用 Interlocked，PIT-109 修正）
        private static long _lastCid;
        public static long LastCid
        {
            get => System.Threading.Interlocked.Read(ref _lastCid);
            set => System.Threading.Interlocked.Exchange(ref _lastCid, value);
        }

        static DanmakuService()

        {

            try { http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36"); http.DefaultRequestHeaders.Add("Referer", "https://www.bilibili.com/"); http.Timeout = TimeSpan.FromSeconds(12); } catch { }

        }



        public static string ExtractBvid(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            var m = Regex.Match(url, @"BV[a-zA-Z0-9]{10}");

            return m.Success ? m.Value : null;

        }

        public static string ExtractAid(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            var m = Regex.Match(url, @"av(\d+)", RegexOptions.IgnoreCase);

            return m.Success ? m.Groups[1].Value : null;

        }



        public static string ExtractPage(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            var m = Regex.Match(url, @"[?&]p=(\d+)");

            return m.Success ? m.Groups[1].Value : null;

        }



        public static string ExtractLiveRoomId(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            // live.bilibili.com/12345 或 live.bilibili.com/h5/12345 等（兼容中间路径，非贪婪取最后一段数字）

            var m = Regex.Match(url, @"live\.bilibili\.com(?:/[^?#]*?)?/(\d{2,})(?:[/?#]|$)");

            if (!m.Success) m = Regex.Match(url, @"live\.bilibili\.com.*?/(\d{2,})(?:[/?#]|$)");

            if (m.Success) return m.Groups[1].Value;

            // 纯数字房间号直接传参的情况

            var m2 = Regex.Match(url, @"[?&]room_?id=(\d+)");

            if (m2.Success) return m2.Groups[1].Value;

            return null;

        }

        public static string ExtractBangumiSeasonId(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            var m = Regex.Match(url, @"bangumi/play/ss(\d+)", RegexOptions.IgnoreCase);

            if (m.Success) return m.Groups[1].Value;

            var m2 = Regex.Match(url, @"[?&]season_id=(\d+)");

            if (m2.Success) return m2.Groups[1].Value;

            return null;

        }

        public static string ExtractBangumiEpId(string url)

        {

            if (string.IsNullOrEmpty(url)) return null;

            var m = Regex.Match(url, @"bangumi/play/ep(\d+)", RegexOptions.IgnoreCase);

            if (m.Success) return m.Groups[1].Value;

            var m2 = Regex.Match(url, @"[?&]ep_id=(\d+)");

            if (m2.Success) return m2.Groups[1].Value;

            return null;

        }

        public static bool IsLiveUrl(string url) => !string.IsNullOrEmpty(ExtractLiveRoomId(url));



        public class LiveDanmakuEntry

        {

            public string id = "";

            public string nickname = "";

            public string text = "";

            public string type = "comment"; // comment / gift / sys

        }



        // 直播弹幕历史（返回昵称+内容+类型，调用方按 id 去重）

        public static async Task<List<LiveDanmakuEntry>> FetchLiveDanmakuAsync(string roomId)

        {

            var res = new List<LiveDanmakuEntry>();

            if (string.IsNullOrEmpty(roomId)) return res;

            try

            {

                string json = null;

                // 主接口：xlive/web-room/v1/dM/gethistory（需 roomid）

                try { json = await http.GetStringAsync("https://api.live.bilibili.com/xlive/web-room/v1/dM/gethistory?roomid=" + Uri.EscapeDataString(roomId)); } catch { json = null; }

                if (!string.IsNullOrEmpty(json))

                {

                    using (JsonDocument doc = JsonDocument.Parse(json))

                    {

                        if (doc.RootElement.TryGetProperty("code", out var code) && code.GetInt32() == 0 && doc.RootElement.TryGetProperty("data", out var data))

                        {

                            void Collect(JsonElement arr)

                            {

                                foreach (var it in arr.EnumerateArray())

                                {

                                    string txt = null, nick = null, id = null;

                                    if (it.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) txt = t.GetString()?.Trim();

                                    if (it.TryGetProperty("nickname", out var nk) && nk.ValueKind == JsonValueKind.String) nick = nk.GetString()?.Trim();

                                    if (it.TryGetProperty("id_str", out var ids) && ids.ValueKind == JsonValueKind.String) id = ids.GetString();

                                    if (string.IsNullOrEmpty(txt)) continue;

                                    string ty = "comment";

                                    try

                                    {

                                        // 仅礼物关键词才标 gift，其余一律 comment（bubble 仅为装饰，不应染成系统蓝）

                                        if (txt.Contains("送出") || txt.Contains("赠送") || txt.Contains("投喂")) ty = "gift";

                                    }

                                    catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L265 "+exDbg.GetType().Name+": "+exDbg.Message); }

                                    res.Add(new LiveDanmakuEntry { id = id ?? (nick + "|" + txt), nickname = nick ?? "", text = txt, type = ty });

                                }

                            }

                            if (data.TryGetProperty("room", out var room) && room.ValueKind == JsonValueKind.Array) Collect(room);

                            if (data.TryGetProperty("admin", out var admin) && admin.ValueKind == JsonValueKind.Array) Collect(admin);

                            if (res.Count > 0) return res;

                        }

                    }

                }

                // 兜底：旧接口 ajax/msg

                try

                {

                    string j2 = await http.GetStringAsync("https://api.live.bilibili.com/ajax/msg?roomid=" + Uri.EscapeDataString(roomId));

                    if (!string.IsNullOrEmpty(j2))

                    {

                        using (JsonDocument d2 = JsonDocument.Parse(j2))

                        {

                            if (d2.RootElement.TryGetProperty("data", out var dd) && dd.TryGetProperty("room", out var rr) && rr.ValueKind == JsonValueKind.Array)

                            {

                                foreach (var it in rr.EnumerateArray())

                                {

                                    string s = null, nick = null, id = null;

                                    if (it.TryGetProperty("text", out var tx)) s = tx.GetString();

                                    if (it.TryGetProperty("nickname", out var nk2)) nick = nk2.GetString();

                                    if (it.TryGetProperty("id_str", out var ids2)) id = ids2.GetString();

                                    else if (it.TryGetProperty("rnd", out var rnd2)) id = rnd2.GetString();

                                    if (string.IsNullOrEmpty(s)) continue;

                                    s = s.Trim();

                                    if (s.Length == 0) continue;

                                    res.Add(new LiveDanmakuEntry { id = id ?? (nick + "|" + s), nickname = nick ?? "", text = s, type = "comment" });

                                }

                            }

                        }

                    }

                }

                catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L337 "+exDbg.GetType().Name+": "+exDbg.Message); }

            }

            catch (Exception ex) { CacheLog("live fetch ERR: " + ex.Message); }

            return res;

        }



        // 分段拉取 seg.so（PIT-105 收敛）：304=片尾信号；最多 20 段、每段 2 次重试、段间 60ms；

        // 返回 (弹幕列表, 是否有段失败)。播放器渲染源，与视频所见完全一致。

        // FIX-20260915n(P1-10): 加 CancellationToken —— 用户连按「下一集」时，旧请求原来只能在结果层
        // 被丢弃，网络与 CPU 照跑（最多 20 段 × 2 次重试 × 12s 超时）。现在切视频即取消。

        private static async Task<(List<DanmakuItem> Items, bool PartFail)> FetchSegmentsAsync(long cid, string tag, System.Threading.CancellationToken ct = default)

        {

            var segAll = new List<DanmakuItem>();

            bool segPartFail = false;

            bool endOfSegs = false;

            for (int seg = 1; seg <= 20 && !endOfSegs; seg++)

            {

                if (ct.IsCancellationRequested) break; // P1-10: 已切视频，停止后续分段

                List<DanmakuItem> segList = null;

                for (int attempt = 1; attempt <= 2; attempt++)

                {

                    try

                    {

                        string segUrl = "https://api.bilibili.com/x/v2/dm/web/seg.so?type=1&oid=" + cid + "&segment_index=" + seg;

                        if (attempt == 2) segUrl += "&r=" + Environment.TickCount; // 换参重试

                        byte[] segBytes = await http.GetByteArrayAsync(segUrl, ct);

                        segList = TryParseSegBytes(segBytes) ?? new List<DanmakuItem>();

                        break;

                    }

                    catch (OperationCanceledException) { endOfSegs = true; break; } // P1-10: 取消即停，不算段失败

                    catch (HttpRequestException hre) when (hre.StatusCode == System.Net.HttpStatusCode.NotModified)

                    {

                        endOfSegs = true; break; // M8：304 片尾按状态码判定，不依赖异常 Message 文案

                    }

                    catch (Exception segEx)

                    {

                        if (segEx.Message != null && segEx.Message.Contains("304")) { endOfSegs = true; break; }

                        if (attempt >= 2) { segPartFail = true; CacheLog(tag + " seg " + seg + " ERR: " + segEx.Message); }

                        else await Task.Delay(300);

                    }

                }

                if (endOfSegs) break;

                if (segList == null) break; // 拉取失败（已置 segPartFail）停止，避免限流；调用方将不缓存残缺结果（H4）

                if (segList.Count == 0) continue; // 合法空段≠片尾：片尾只以 304 为准（H4），继续拉下一段

                segAll.AddRange(segList);

                await Task.Delay(60);

            }

            return (segAll, segPartFail);

        }

        // XML 旧接口（comment.bilibili.com/{cid}.xml）的 <d p="..."> 属性解析。

        // p 格式：时间, 模式, 字号, 颜色, 时间戳, 弹幕池, 发送者ID, 行ID

        // FIX-20260915m: 原实现只取第 1 段（时间），模式与颜色全丢 —— XML 兜底路径下弹幕一律变白。

        // 颜色缺失（段数不足或解析失败）时保持 null，由 overlay 回退白色；解析出 0 则就是黑色，不再回退。

        private static void ParseXmlDanmakuP(string p, out double time, out int mode, out uint? color)

        {

            time = 0; mode = 0; color = null;

            if (string.IsNullOrEmpty(p)) return;

            string[] parts = p.Split(',');

            if (parts.Length == 0) return;

            double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out time);

            if (parts.Length > 1) int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out mode);

            if (parts.Length > 3)

            {

                uint c;

                if (uint.TryParse(parts[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out c)) color = c;

            }

        }

        // P1-12: XML 兜底响应 -> 弹幕列表（原来在 FetchDanmakuByAidAsync / FetchDanmakuAsync 两处逐字重复约 85 行）

        private static List<DanmakuItem> ParseXmlDanmaku(string xml)

        {

            var list = new List<DanmakuItem>();

            try

            {

                var xmlDoc = new XmlDocument();

                xmlDoc.LoadXml(xml);

                var nodes = xmlDoc.SelectNodes("//d");

                if (nodes == null) return list;

                foreach (XmlNode n in nodes)

                {

                    try

                    {

                        string p = n.Attributes?["p"]?.Value;

                        string t = n.InnerText;

                        if (string.IsNullOrEmpty(t)) continue;

                        t = t.Trim();

                        if (t.Length == 0) continue;

                        // p 完整格式：时间, 模式, 字号, 颜色, 时间戳, 弹幕池, 发送者ID, 行ID

                        double tm; int md; uint? cl;

                        ParseXmlDanmakuP(p, out tm, out md, out cl);

                        list.Add(new DanmakuItem { Time = tm, Text = t, Mode = md, Color = cl });

                    }

                    catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L518 "+exDbg.GetType().Name+": "+exDbg.Message); }

                }

            }

            catch (Exception ex) { CacheLog("ParseXmlDanmaku ERR: " + ex.Message); }

            return list;

        }

        // P1-12: 排序 + 轻度去重（只去「时间戳完全相同且文本完全相同」的重复推送，不做全局文本去重），原来在四处各写一遍

        private static List<DanmakuItem> SortAndDedup(List<DanmakuItem> list)

        {

            if (list == null) return new List<DanmakuItem>();

            list.Sort((a, b) => a.Time.CompareTo(b.Time));

            var seen = new HashSet<string>();

            var dedup = new List<DanmakuItem>(list.Count);

            foreach (var it in list)

            {

                string key = it.Time.ToString("F2") + "|" + it.Text.Trim();

                if (seen.Add(key)) dedup.Add(it);

            }

            return dedup;

        }

        public static async Task<List<DanmakuItem>> FetchDanmakuByAidAsync(string aid, string urlForPage = null, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            var list = new List<DanmakuItem>();

            if (string.IsNullOrEmpty(aid)) { if (info != null) info.Failed = true; return list; }

            int pageHint = 1;

            if (!string.IsNullOrEmpty(urlForPage))

            {

                var pm0 = Regex.Match(urlForPage, @"[?&]p=(\d+)");

                if (pm0.Success) int.TryParse(pm0.Groups[1].Value, out pageHint);

            }

            string cacheKey = "av" + aid + "_p" + pageHint;

            var cached = CacheGet(cacheKey);

            if (cached != null)

            {

                CacheLog("danmaku cache hit " + cacheKey + " (" + cached.Count + ")");

                return new List<DanmakuItem>(cached);

            }

            try

            {

                string viewUrl = "https://api.bilibili.com/x/web-interface/view?aid=" + Uri.EscapeDataString(aid);

                string viewJson = await http.GetStringAsync(viewUrl, ct);

                using (JsonDocument doc = JsonDocument.Parse(viewJson))

                {

                    if (!doc.RootElement.TryGetProperty("data", out var data)) { if (info != null) info.Failed = true; return list; }

                    long cid = 0;

                    if (data.TryGetProperty("cid", out var cidEl)) cid = cidEl.GetInt64();

                    int page = 1;

                    if (!string.IsNullOrEmpty(urlForPage))

                    {

                        var pm = Regex.Match(urlForPage, @"[?&]p=(\d+)");

                        if (pm.Success) int.TryParse(pm.Groups[1].Value, out page);

                    }

                    if (page > 1 && data.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)

                    {

                        foreach (var pg in pages.EnumerateArray())

                        {

                            if (pg.TryGetProperty("page", out var pgNum) && pgNum.GetInt32() == page && pg.TryGetProperty("cid", out var pgCid))

                            { cid = pgCid.GetInt64(); break; }

                        }

                    }

                    if (cid == 0) { if (info != null) info.Failed = true; return list; }

                    LastCid = cid;

                    var (segAll, segPartFail) = await FetchSegmentsAsync(cid, "danmaku", ct);

                    if (segAll.Count > 0)

                    {

                        CacheLog("danmaku source seg: " + segAll.Count + (segPartFail ? " (部分段失败)" : ""));

                        list = segAll;

                    }

                    else

                    {

                        string xml = null;

                        string[] dmUrls = new[] { "https://comment.bilibili.com/" + cid + ".xml", "https://api.bilibili.com/x/v1/dm/list.so?oid=" + cid };

                        foreach (var dmUrl in dmUrls)

                        {

                            try

                            {

                                byte[] bytes = await http.GetByteArrayAsync(dmUrl, ct);

                                xml = TryDecodeDanmakuBytes(bytes);

                                if (!string.IsNullOrEmpty(xml) && xml.Contains("<d ")) break;

                            }

                            catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L678 "+exDbg.GetType().Name+": "+exDbg.Message); }

                            await Task.Delay(200);

                        }

                        if (!string.IsNullOrEmpty(xml) && xml.Contains("<d "))

                        {

                            // P1-12: 原来这里与另一处 XML 兜底块逐字重复约 85 行，已抽成 ParseXmlDanmaku

                            // （这类重复正是 P0-5「颜色丢失只修一处」的温床）

                            list = ParseXmlDanmaku(xml);

                            CacheLog("danmaku source xml fallback: " + list.Count);

                        }

                    }

                    // P1-12: 排序 + 去重在四处重复，已抽成 SortAndDedup

                    list = SortAndDedup(list);

                    if (segPartFail) { if (info != null) info.Partial = true; CacheLog("danmaku segPartFail, skip cache " + cacheKey); } // H4：残缺结果不入缓存
                    else CachePut(cacheKey, list, cid);
                    if (segPartFail && list.Count == 0 && info != null) { info.Partial = false; info.Failed = true; }

                }

            }

            catch (OperationCanceledException) // P1-10
            {
                if (info != null)
                {
                    if (ct.IsCancellationRequested) info.Canceled = true;
                    else info.Failed = true; // HttpClient 超时也是 OperationCanceledException，不能当主动取消
                }
                CacheLog(ct.IsCancellationRequested ? "danmaku fetch aid cancelled" : "danmaku fetch aid timeout");
                return new List<DanmakuItem>();
            }

            catch (Exception ex)

            {

                // P2-17: 统一走 CacheLog 简洁记录，不再把完整堆栈刷进 init.log

                if (info != null) info.Failed = true;
                CacheLog("danmaku fetch aid ERR: " + ex.Message);

            }

            return list;

        }

        public static async Task<List<DanmakuItem>> FetchDanmakuAsync(string bvid, string urlForPage = null, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            var list = new List<DanmakuItem>();

            if (string.IsNullOrEmpty(bvid)) { if (info != null) info.Failed = true; return list; }

            // 缓存键：BV+分P（与 URL 无关参数解耦）；10 分钟内同视频不重复拉取

            int pageHint = 1;

            if (!string.IsNullOrEmpty(urlForPage))

            {

                var pm0 = Regex.Match(urlForPage, @"[?&]p=(\d+)");

                if (pm0.Success) int.TryParse(pm0.Groups[1].Value, out pageHint);

            }

            string cacheKey = bvid + "_p" + pageHint;

            var cached = CacheGet(cacheKey);

            if (cached != null)

            {

                CacheLog("danmaku cache hit " + cacheKey + " (" + cached.Count + ")");

                return new List<DanmakuItem>(cached);

            }

            try

            {

                // 1. BV -> cid via view API，支持分 P（?p=2）

                string viewUrl = "https://api.bilibili.com/x/web-interface/view?bvid=" + Uri.EscapeDataString(bvid);

                string viewJson = await http.GetStringAsync(viewUrl, ct);

                using (JsonDocument doc = JsonDocument.Parse(viewJson))

                {

                    if (!doc.RootElement.TryGetProperty("data", out var data)) { if (info != null) info.Failed = true; return list; }

                    long cid = 0;

                    if (data.TryGetProperty("cid", out var cidEl)) cid = cidEl.GetInt64();

                    // 分 P 处理

                    int page = 1;

                    if (!string.IsNullOrEmpty(urlForPage))

                    {

                        var pm = Regex.Match(urlForPage, @"[?&]p=(\d+)");

                        if (pm.Success) int.TryParse(pm.Groups[1].Value, out page);

                    }

                    if (page > 1 && data.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)

                    {

                        foreach (var pg in pages.EnumerateArray())

                        {

                            if (pg.TryGetProperty("page", out var pgNum) && pgNum.GetInt32() == page && pg.TryGetProperty("cid", out var pgCid))

                            { cid = pgCid.GetInt64(); break; }

                        }

                    }

                    if (cid == 0) { if (info != null) info.Failed = true; return list; }

                    LastCid = cid;

                    // 2. 分段弹幕 seg.so：播放器渲染源，与视频所见完全一致（已删除/被屏蔽的弹幕不在此源中）

                    //    注：匿名请求下「超出视频长度的分段」会返回 304，属正常片尾信号（PIT-105 收敛到 FetchSegmentsAsync）

                    var (segAll, segPartFail) = await FetchSegmentsAsync(cid, "danmaku", ct);

                    if (segAll.Count > 0)

                    {

                        CacheLog("danmaku source seg: " + segAll.Count + (segPartFail ? " (部分段失败)" : ""));

                        list = segAll;

                    }

                    else

                    {

                        // 3. 兜底：seg 全失败时用 XML 旧接口全量（可能含已删除/被屏蔽的残留弹幕）

                        string xml = null;

                        string[] dmUrls = new[] { "https://comment.bilibili.com/" + cid + ".xml", "https://api.bilibili.com/x/v1/dm/list.so?oid=" + cid };

                        foreach (var dmUrl in dmUrls)

                        {

                            try

                            {

                                byte[] bytes = await http.GetByteArrayAsync(dmUrl, ct);

                                xml = TryDecodeDanmakuBytes(bytes);

                                if (!string.IsNullOrEmpty(xml) && xml.Contains("<d ")) break;

                            }

                            catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L870 "+exDbg.GetType().Name+": "+exDbg.Message); }

                            await Task.Delay(200);

                        }

                        if (!string.IsNullOrEmpty(xml) && xml.Contains("<d "))

                        {

                            // P1-12: 原来这里与另一处 XML 兜底块逐字重复约 85 行，已抽成 ParseXmlDanmaku

                            // （这类重复正是 P0-5「颜色丢失只修一处」的温床）

                            list = ParseXmlDanmaku(xml);

                            CacheLog("danmaku source xml fallback: " + list.Count);

                        }

                    }

                    // P1-12: 抽成 SortAndDedup（保留「仅去时间戳+文本全同」的语义，不做全局文本去重）

                    list = SortAndDedup(list);

                    if (segPartFail) { if (info != null) info.Partial = true; CacheLog("danmaku segPartFail, skip cache " + cacheKey); } // H4：残缺结果不入缓存
                    else CachePut(cacheKey, list, cid);
                    if (segPartFail && list.Count == 0 && info != null) { info.Partial = false; info.Failed = true; }

                }

            }

            catch (OperationCanceledException) // P1-10
            {
                if (info != null)
                {
                    if (ct.IsCancellationRequested) info.Canceled = true;
                    else info.Failed = true; // HttpClient 超时也是 OperationCanceledException，不能当主动取消
                }
                CacheLog(ct.IsCancellationRequested ? "danmaku fetch cancelled" : "danmaku fetch timeout");
                return new List<DanmakuItem>();
            }

            catch (Exception ex)

            {

                // P2-17: 统一走 CacheLog 简洁记录

                if (info != null) info.Failed = true;
                CacheLog("danmaku fetch ERR: " + ex.Message);

            }

            return list;

        }

        public static async Task<List<DanmakuItem>> FetchBangumiDanmakuAsync(string seasonId, string epId, string urlForPage = null, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            // 番剧：ep 优先，否则取 season 首集；走 pgc/view/web/season 取 cid，再复用 seg.so

            try

            {

                string api = null;

                if (!string.IsNullOrEmpty(epId)) api = "https://api.bilibili.com/pgc/view/web/season?ep_id=" + Uri.EscapeDataString(epId);

                else if (!string.IsNullOrEmpty(seasonId)) api = "https://api.bilibili.com/pgc/view/web/season?season_id=" + Uri.EscapeDataString(seasonId);

                else { if (info != null) info.Failed = true; return new List<DanmakuItem>(); }

                string cacheKey = !string.IsNullOrEmpty(epId) ? ("ep"+epId) : ("ss"+seasonId);

                var cachedBg = CacheGet(cacheKey);

                if (cachedBg != null) return new List<DanmakuItem>(cachedBg);

                string json = await http.GetStringAsync(api, ct);

                long cid = 0;

                using (JsonDocument doc = JsonDocument.Parse(json))

                {

                    if (doc.RootElement.TryGetProperty("result", out var res))

                    {

                        if (!string.IsNullOrEmpty(epId) && res.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)

                        {

                            foreach (var ep in eps.EnumerateArray())

                            {

                                if (ep.TryGetProperty("id", out var idEl) && idEl.GetInt32().ToString() == epId && ep.TryGetProperty("cid", out var c)) { cid = c.GetInt64(); break; }

                                if (ep.TryGetProperty("ep_id", out var eid) && eid.GetInt64().ToString() == epId && ep.TryGetProperty("cid", out var c2)) { cid = c2.GetInt64(); break; }

                            }

                        }

                        if (cid == 0 && res.TryGetProperty("episodes", out var eps2) && eps2.ValueKind == JsonValueKind.Array)

                        {

                            foreach (var ep in eps2.EnumerateArray()) { if (ep.TryGetProperty("cid", out var c)) { cid = c.GetInt64(); break; } }

                        }

                        // 兼容旧结构：main_section

                        if (cid == 0 && res.TryGetProperty("main_section", out var ms) && ms.TryGetProperty("episodes", out var mse))

                        {

                            foreach (var ep in mse.EnumerateArray()) { if (ep.TryGetProperty("cid", out var c)) { cid = c.GetInt64(); break; } }

                        }

                    }

                }

                if (cid == 0) { if (info != null) info.Failed = true; CacheLog("bangumi cid not found ss="+seasonId+" ep="+epId); return new List<DanmakuItem>(); }

                LastCid = cid;

                // 复用 seg.so 拉取（PIT-105 收敛到 FetchSegmentsAsync）

                var (segAll, segPartFail) = await FetchSegmentsAsync(cid, "bangumi", ct);

                segAll = SortAndDedup(segAll);

                CacheLog("bangumi seg: " + segAll.Count + (segPartFail?" (part fail)":""));

                if (segPartFail) { if (info != null) info.Partial = true; CacheLog("bangumi segPartFail, skip cache " + cacheKey); } // H4：残缺结果不入缓存
                else CachePut(cacheKey, segAll, cid);
                if (segPartFail && segAll.Count == 0 && info != null) { info.Partial = false; info.Failed = true; }

                return segAll;

            }

            catch (OperationCanceledException) // P1-10
            {
                if (info != null)
                {
                    if (ct.IsCancellationRequested) info.Canceled = true;
                    else info.Failed = true;
                }
                CacheLog(ct.IsCancellationRequested ? "bangumi fetch cancelled" : "bangumi fetch timeout");
                return new List<DanmakuItem>();
            }

            catch (Exception ex) { if (info != null) info.Failed = true; CacheLog("bangumi fetch ERR: " + ex.Message); return new List<DanmakuItem>(); }

        }

        // ============ 页内抓取：借 WebView2 页面上下文（自带登录 Cookie/完整浏览器头）拉 seg.so ============

        // 与播放器请求完全同源；实测匿名 HttpClient 拉取会缺失部分弹幕（播放器有、匿名 seg.so 没有）

        // 注意：ExecuteScriptAsync 不等 Promise，故页内异步抓取结果落 window.__svDmFetch，C# 轮询取回

        // PIT-105 收敛：BV/aid 两版差异仅在 view API 取 cid，统一走 FetchDanmakuViaJsCoreAsync

        private static async Task<List<DanmakuItem>> FetchDanmakuViaJsCoreAsync(string cacheKey, int page, string viewFetchJs, string logTag, Func<string, Task<string>> execJs, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            var cached = CacheGet(cacheKey);

            if (cached != null) return new List<DanmakuItem>(cached);

            string id = Guid.NewGuid().ToString("N").Substring(0, 8);

            string kick =

                "(function(){" +

                "window.__svDmFetch={id:'" + id + "',done:false};" +

                "(async function(){" +

                "try{" +

                "var page=" + page + ";" +

                viewFetchJs +

                "if(!v||!v.data){ window.__svDmFetch={id:'" + id + "',done:true,err:'view fail'}; return; }" +

                "var cid=v.data.cid;" +

                "if(page>1&&v.data.pages){for(var i=0;i<v.data.pages.length;i++){if(v.data.pages[i].page===page){cid=v.data.pages[i].cid;break;}}}" +

                "var segs=[];" +

                "for(var s=1;s<=20;s++){" +

                "var r=await fetch('https://api.bilibili.com/x/v2/dm/web/seg.so?type=1&oid='+cid+'&segment_index='+s);" +

                "if(r.status===304) break;" +

                "if(!r.ok){ if(segs.length===0){ window.__svDmFetch={id:'" + id + "',done:true,err:'seg '+s+' http '+r.status}; return; } window.__svDmFetch={id:'" + id + "',done:true,data:JSON.stringify({cid:cid,segs:segs}),partial:true,err:'seg '+s+' http '+r.status}; return; }" +

                "var buf=await r.arrayBuffer();" +

                "var bytes=new Uint8Array(buf);" +

                "if(bytes.length<4) break;" +

                "var bin='';var CH=32768;" +

                "for(var j=0;j<bytes.length;j+=CH){ bin+=String.fromCharCode.apply(null, bytes.subarray(j, Math.min(j+CH, bytes.length))); }" +

                "segs.push(btoa(bin));" +

                "await new Promise(function(res){ setTimeout(res,60); });" +

                "}" +

                "if(segs.length===0){ window.__svDmFetch={id:'" + id + "',done:true,err:'empty'}; return; }" +

                "window.__svDmFetch={id:'" + id + "',done:true,data:JSON.stringify({cid:cid,segs:segs})};" +

                "}catch(e){ window.__svDmFetch={id:'" + id + "',done:true,err:String(e)}; }" +

                "})();" +

                "})()";

            await execJs(kick);

            string json = null;

            for (int i = 0; i < 150; i++) // 轮询最多约 30 秒

            {

                if (ct.IsCancellationRequested) { if (info != null) info.Canceled = true; CacheLog("danmaku " + logTag + " cancelled"); return null; } // P1-10

                await Task.Delay(200);

                string res = await execJs("(function(){var d=window.__svDmFetch;return (d&&d.id==='" + id + "')?JSON.stringify(d):'null';})()");

                string s = JsonSerializer.Deserialize<string>(res);

                if (s == null || s == "null") continue; // 页面已导航等，继续等或超时走兜底

                using (JsonDocument st = JsonDocument.Parse(s))

                {

                    if (!st.RootElement.TryGetProperty("done", out var doneEl) || !doneEl.GetBoolean()) continue;

                    bool partial = st.RootElement.TryGetProperty("partial", out var partialEl) && partialEl.ValueKind == JsonValueKind.True;
                    if (st.RootElement.TryGetProperty("err", out var errEl))

                    {

                        CacheLog("danmaku " + logTag + " ERR: " + errEl.GetString());

                        if (!partial || !st.RootElement.TryGetProperty("data", out _))
                        {
                            if (info != null) info.Failed = true;
                            return null;
                        }
                    }

                    json = st.RootElement.GetProperty("data").GetString();
                    if (partial && info != null) info.Partial = true;

                    break;

                }

            }

            if (json == null) { if (info != null) info.Failed = true; CacheLog("danmaku " + logTag + " timeout"); return null; }

            using (JsonDocument doc = JsonDocument.Parse(json))

            {

                long parsedCid = 0;
                if (doc.RootElement.TryGetProperty("cid", out var cidEl)) { parsedCid = cidEl.GetInt64(); LastCid = parsedCid; }

                var items = new List<DanmakuItem>();

                foreach (var segEl in doc.RootElement.GetProperty("segs").EnumerateArray())

                {

                    byte[] bytes;

                    try { bytes = Convert.FromBase64String(segEl.GetString()); } catch { continue; }

                    var part = ParseSegBytes(bytes);

                    if (part != null) items.AddRange(part);

                }

                items = SortAndDedup(items);

                CacheLog("danmaku source " + logTag + " seg: " + items.Count + ((info != null && info.Partial) ? " (partial)" : ""));

                if (info == null || !info.Partial) CachePut(cacheKey, items, parsedCid);

                return items;

            }

        }



        public static async Task<List<DanmakuItem>> FetchDanmakuViaJsByAidAsync(string aid, int page, Func<string, Task<string>> execJs, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            string cacheKey = "av" + aid + "_p" + page;

            string viewFetchJs = "var aid=" + JsonSerializer.Serialize(aid) + ";" +

                "var v=await (await fetch('https://api.bilibili.com/x/web-interface/view?aid='+aid)).json();";

            return await FetchDanmakuViaJsCoreAsync(cacheKey, page, viewFetchJs, "inpage aid", execJs, ct, info);

        }

        public static async Task<List<DanmakuItem>> FetchDanmakuViaJsAsync(string bvid, int page, Func<string, Task<string>> execJs, System.Threading.CancellationToken ct = default, DanmakuFetchInfo info = null)

        {

            string cacheKey = bvid + "_p" + page;

            string viewFetchJs = "var bvid=" + JsonSerializer.Serialize(bvid) + ";" +

                "var v=await (await fetch('https://api.bilibili.com/x/web-interface/view?bvid='+bvid)).json();";

            return await FetchDanmakuViaJsCoreAsync(cacheKey, page, viewFetchJs, "inpage", execJs, ct, info);

        }



        public static List<DanmakuItem> ParseSegBytes(byte[] bytes) => TryParseSegBytes(bytes);



        // ============ 弹幕缓存：同视频 10 分钟内直接复用，避免反复拉取/断网丢失 ============

        private class DanmakuCacheEntry { public DateTime At; public long Cid; public List<DanmakuItem> Items; }

        private const int DanmakuCacheTtlSec = 600;

        private const int DanmakuCacheMax = 30;

        private static readonly object _cacheLock = new object();

        private static readonly Dictionary<string, DanmakuCacheEntry> _cache = new Dictionary<string, DanmakuCacheEntry>();



        private static void CacheLog(string m)

        {

            // P2-16: 统一走带锁 InitLog

            InitLog.Write(m);

        }



        internal static List<DanmakuItem> CacheGet(string key)

        {

            lock (_cacheLock)

            {

                if (!_cache.TryGetValue(key, out var e)) return null;

                if ((DateTime.Now - e.At).TotalSeconds > DanmakuCacheTtlSec) { _cache.Remove(key); return null; }

                if (e.Cid > 0) LastCid = e.Cid;

                return e.Items;

            }

        }



        internal static void CachePut(string key, List<DanmakuItem> items, long cid = 0)

        {

            if (items == null || items.Count == 0) return; // 空结果不缓存，下次仍尝试重拉

            lock (_cacheLock)

            {

                // 淘汰过期与最旧条目

                var expired = new List<string>();

                foreach (var kv in _cache)

                    if ((DateTime.Now - kv.Value.At).TotalSeconds > DanmakuCacheTtlSec) expired.Add(kv.Key);

                foreach (var k in expired) _cache.Remove(k);

                while (_cache.Count >= DanmakuCacheMax)

                {

                    string oldest = null; DateTime ot = DateTime.MaxValue;

                    foreach (var kv in _cache) if (kv.Value.At < ot) { ot = kv.Value.At; oldest = kv.Key; }

                    if (oldest == null) break;

                    _cache.Remove(oldest);

                }

                _cache[key] = new DanmakuCacheEntry { At = DateTime.Now, Cid = cid, Items = new List<DanmakuItem>(items) };

            }

        }



        private static List<DanmakuItem> TryParseSegBytes(byte[] bytes)

        {

            if (bytes == null || bytes.Length < 4) return null;

            // 解压（seg.so 同样可能为 Deflate）

            byte[] pb = bytes;

            if (!(pb.Length > 2 && pb[0] == 0x08)) // 不是 protobuf 头，尝试解压

            {

                // 尝试 Deflate

                try

                {

                    using (var ms = new System.IO.MemoryStream(bytes))

                    using (var df = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress))

                    using (var outMs = new System.IO.MemoryStream())

                    { df.CopyTo(outMs); var d = outMs.ToArray(); if (d.Length > 4 && d[0]==0x0A) pb = d; }

                }

                catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L1350 "+exDbg.GetType().Name+": "+exDbg.Message); }

                if (pb == bytes)

                { try { using (var ms = new System.IO.MemoryStream(bytes)) using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Decompress)) using (var outMs = new System.IO.MemoryStream()) { gz.CopyTo(outMs); var d = outMs.ToArray(); if (d.Length>4 && d[0]==0x0A) pb=d; } } catch { } }

            }

            var list = new List<DanmakuItem>();

            try

            {

                int pos = 0;

                while (pos < pb.Length)

                {

                    // 外层 field 1: 0x0A

                    if (pb[pos] != 0x0A) { pos++; continue; }

                    pos++;

                    if (pos >= pb.Length) break;

                    int len = 0, shift=0;

                    while (pos < pb.Length) { byte b = pb[pos++]; len |= (b & 0x7F) << shift; if ((b & 0x80)==0) break; shift+=7; }

                    if (len <=0 || pos+len > pb.Length) break;

                    int end = pos+len;

                    double progress = -1; string content = null;

                    int mode = 0; uint color = 0; int weight = -1;

                    // FIX-20260915m: 记录 protobuf 里第 5 字段(color)是否真的出现过。

                    // 之前不区分「字段缺失」与「颜色=0(黑)」，两者都得到 color=0，黑色弹幕因此被当成未指定渲染成白色。

                    bool hasColor = false;

                    while (pos < end)

                    {

                        byte tag = pb[pos++];

                        int field = tag >> 3; int wt = tag & 7;

                        if (field==2 && wt==0) // progress varint

                        {

                            long v=0; int s=0;

                            while (pos < end) { byte b=pb[pos++]; v |= (long)(b & 0x7F) << s; if((b&0x80)==0) break; s+=7; }

                            progress = v / 1000.0;

                        }

                        else if (field==7 && wt==2) // content

                        {

                            int l=0, sh=0; while(pos<end){ byte b=pb[pos++]; l|=(b&0x7F)<<sh; if((b&0x80)==0) break; sh+=7; }

                            if (l>0 && pos+l <= end) { content = System.Text.Encoding.UTF8.GetString(pb, pos, l); pos+=l; }

                        }

                        else if (field==3 && wt==0) // mode

                        {

                            long v=0; int s=0; while(pos<end){ byte b=pb[pos++]; v|=(long)(b&0x7F)<<s; if((b&0x80)==0) break; s+=7; }

                            mode = (int)v;

                        }

                        else if (field==5 && wt==0) // color

                        {

                            long v=0; int s=0; while(pos<end){ byte b=pb[pos++]; v|=(long)(b&0x7F)<<s; if((b&0x80)==0) break; s+=7; }

                            color = (uint)v;

                            hasColor = true;

                        }

                        else if (field==9 && wt==0) // weight 云屏蔽权重

                        {

                            long v=0; int s=0; while(pos<end){ byte b=pb[pos++]; v|=(long)(b&0x7F)<<s; if((b&0x80)==0) break; s+=7; }

                            weight = (int)v;

                        }

                        else

                        {

                            if (wt==0) { while(pos<end && (pb[pos]&0x80)!=0) pos++; if(pos<end) pos++; }

                            else if (wt==2) { int l=0,sh=0; while(pos<end){ byte b=pb[pos++]; l|=(b&0x7F)<<sh; if((b&0x80)==0) break; sh+=7; } pos+=l; }

                            else if (wt==5) pos+=4; else if (wt==1) pos+=8; else pos++;

                        }

                    }

                    if (!string.IsNullOrEmpty(content) && progress >=0)

                        list.Add(new DanmakuItem{ Time=progress, Text=content.Trim(), Mode=mode, Color=hasColor ? color : (uint?)null, Weight=weight });

                    pos = end;

                }

            }

            catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L1482 "+exDbg.GetType().Name+": "+exDbg.Message); }

            return list;

        }



        private static string TryDecodeDanmakuBytes(byte[] bytes)

        {

            if (bytes == null || bytes.Length == 0) return null;

            // plain xml ?

            if (bytes.Length > 5 && bytes[0] == 0x3C && bytes[1] == 0x3F) // <?xml

            {

                try { return System.Text.Encoding.UTF8.GetString(bytes); } catch { }

            }

            // try Deflate (B站常用)

            try

            {

                using (var ms = new System.IO.MemoryStream(bytes))

                using (var df = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress))

                using (var outMs = new System.IO.MemoryStream())

                {

                    df.CopyTo(outMs);

                    var txt = System.Text.Encoding.UTF8.GetString(outMs.ToArray());

                    if (!string.IsNullOrEmpty(txt) && txt.Contains("<d ")) return txt;

                }

            }

            catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L1530 "+exDbg.GetType().Name+": "+exDbg.Message); }

            // try GZip

            try

            {

                using (var ms = new System.IO.MemoryStream(bytes))

                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Decompress))

                using (var outMs = new System.IO.MemoryStream())

                {

                    gz.CopyTo(outMs);

                    var txt = System.Text.Encoding.UTF8.GetString(outMs.ToArray());

                    if (!string.IsNullOrEmpty(txt) && txt.Contains("<d ")) return txt;

                }

            }

            catch (Exception exDbg) { Dbg.Debug(DbgCat.Danmaku, "DanmakuService L1556 "+exDbg.GetType().Name+": "+exDbg.Message); }

            // fallback raw utf8

            try { return System.Text.Encoding.UTF8.GetString(bytes); } catch { return null; }

        }

    }



}

