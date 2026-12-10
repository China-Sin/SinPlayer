using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleVideo
{
    public class LiveChatRaw
    {
        public string type { get; set; }
        public string cls { get; set; }
        public string txt { get; set; }
        public string html { get; set; }
        public string data { get; set; }
        public long ts { get; set; }
    }

    public static class LiveDanmakuMonitor
    {
        // P2-13: 热路径正则统一预编译静态字段，避免每次调用 new Regex 的编译/分配开销
        private static readonly Regex ReInPeiWei = new Regex(@"人在投喂.*", RegexOptions.Compiled);
        private static readonly Regex ReColonOnly = new Regex(@"^[：:\s]+$", RegexOptions.Compiled);
        private static readonly Regex ReDataUname = new Regex("data-uname\\s*=\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex ReDataDanmaku = new Regex("data-danmaku\\s*=\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex ReCmPrefix = new Regex(@"^\d+cm\s*\d*\s*", RegexOptions.Compiled);
        private static readonly Regex ReNumPrefix = new Regex(@"^\d+\s+", RegexOptions.Compiled);
        private static readonly Regex ReNumSeqPrefix = new Regex(@"^\s*\d+(\s+\d+)*\s*", RegexOptions.Compiled);
        private static readonly Regex ReDigitsOnly = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex ReEnter = new Regex(@"(.+?)\s*进入直播间", RegexOptions.Compiled);
        private static readonly Regex ReVisit = new Regex(@"(.+?)\s*光临直播间", RegexOptions.Compiled);
        private static readonly Regex ReFollow = new Regex(@"(.+?)\s*关注了", RegexOptions.Compiled);
        private static readonly Regex ReLike = new Regex(@"(.+?)\s*为主播点赞了", RegexOptions.Compiled);
        private static readonly Regex ReShare = new Regex(@"(.+?)\s*分享了直播间", RegexOptions.Compiled);
        private static readonly Regex ReBattery = new Regex(@"^\s*(\d+)\s*电池", RegexOptions.Compiled);
        private static readonly Regex ReBatteryPrefix = new Regex(@"^\s*\d+\s*电池\s*", RegexOptions.Compiled);
        private static readonly Regex ReGiftPrefix = new Regex(@"^\s*(\S+\s+\d+\s*)+", RegexOptions.Compiled);

        public static bool IsLiveNoise(string txt, string cls, string html)
        {
            try
            {
                string t = (txt ?? "").Trim();
                if (t.Length == 0) return true;
                if (ReInPeiWei.IsMatch(t) || t.Contains("粉丝团...")) return true;
                if (t == "正在玩命加载…") return true;
                if (t.Contains("勋章主播") && t.Contains("粉丝团人数")) return true;
                if (t.StartsWith("粉丝团人数")) return true;
                string tn = t.Replace(" ","").Replace("\t","").Replace("\n","").Trim();
                if (tn == "点赞" || tn == "分享" || t == "的个人空间" || t.Contains("屏蔽发送者")) return true;
                if (t == "分享" || t == "点赞" || (t.Length<=4 && (t.Contains("点赞")||t.Contains("分享")))) return true;
                if (tn == "点赞" || tn == "分享") return true;
                if (t.StartsWith("id=") || t.StartsWith("class=") || t.StartsWith("style=") || t.StartsWith("<div") || t.StartsWith("<canvas") || t.StartsWith("<span") ) return true;
                if (t.Contains("<") && t.Contains(">")) return true;
                if (t.Contains("data-v-") || t.Contains("number-") || t.Contains("bg-no-repeat")) return true;
                if (t.Contains("all-guide-cards") || t.Contains("arrow-down") || t.Contains("guard-popup") || t.Contains("welcome-item-video") || t.Contains("fansmedal-popover")) return true;
                if (t.Contains("系统提示：哔哩哔哩直播内容及互动评论须严格遵守")) return true;
                if (t.Length == 1 && ReColonOnly.IsMatch(t)) return true;
            } catch {}
            return false;
        }

        public static string ClassifyLiveEntry(string txt, string cls, string html, string dataJson)
        {
            try
            {
                string t = txt ?? ""; string c = cls ?? ""; string h = html ?? "";
                // SC（醒目留言 / Super Chat）优先识别，独立高亮展示
                bool isScCls = c.IndexOf("super-chat", StringComparison.OrdinalIgnoreCase) >= 0
                    || c.IndexOf("superchat", StringComparison.OrdinalIgnoreCase) >= 0
                    || h.IndexOf("super-chat", StringComparison.OrdinalIgnoreCase) >= 0
                    || h.IndexOf("superchat", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isScTxt = t.Contains("醒目留言") || (t.Contains("SC") && (t.Contains("￥") || t.Contains("元") || t.Contains("电池")));
                if (isScCls || isScTxt) return "sc";
                bool hasGiftVerb = t.Contains("送出") || t.Contains("赠送") || t.Contains("投喂") || t.Contains("电池") || t.Contains("礼物");
                if (hasGiftVerb) return "gift";
                if (t.Contains("进入直播间")) return "sys";
                if (t.Contains("光临直播间")) return "sys";
                if (t.Contains("关注了") || (t.Contains("关注") && t.Length < 30)) return "sys";
                if (t.Contains("分享了直播间")) return "sys";
                if (t.Contains("为主播点赞")) return "sys";
                if (c.IndexOf("brush-prompt", StringComparison.OrdinalIgnoreCase)>=0 && (t.Contains("进入")||t.Contains("光临")||t.Contains("关注")||t.Contains("点赞")||t.Contains("分享"))) return "sys";
            } catch {}
            return "comment";
        }

        public static string ExtractLiveScContent(LiveChatRaw info, string fallbackTxt)
        {
            string res = ExtractLiveUserContent(info, fallbackTxt);
            if (string.IsNullOrWhiteSpace(res)) res = (fallbackTxt ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (res.Length > 200) res = res.Substring(0, 200);
            return res;
        }

        public static string ExtractLiveUserContent(LiveChatRaw info, string fallbackTxt)
        {
            try
            {
                string txt = fallbackTxt ?? "";
                string dataU = null, dataD = null;
                try
                {
                    if (!string.IsNullOrEmpty(info.data))
                    {
                        using (var doc = JsonDocument.Parse(info.data))
                        {
                            if (doc.RootElement.TryGetProperty("uname", out var u) && u.ValueKind==JsonValueKind.String) dataU = u.GetString();
                            if (doc.RootElement.TryGetProperty("danmaku", out var d) && d.ValueKind==JsonValueKind.String) dataD = d.GetString();
                            if (string.IsNullOrEmpty(dataU) && doc.RootElement.TryGetProperty("data-uname", out var u2) && u2.ValueKind==JsonValueKind.String) dataU = u2.GetString();
                            if (string.IsNullOrEmpty(dataD) && doc.RootElement.TryGetProperty("data-danmaku", out var d2) && d2.ValueKind==JsonValueKind.String) dataD = d2.GetString();
                        }
                    }
                } catch {}
                if (!string.IsNullOrWhiteSpace(dataU) && !string.IsNullOrWhiteSpace(dataD))
                {
                    string u = dataU.Trim(); string c = dataD.Trim();
                    u = CleanUserId(u);
                    c = c.Replace("\n"," ").Trim();
                    if (c.Length>200) c=c.Substring(0,200);
                    if (u.Length==0||c.Length==0) return null;
                    return u + "：" + c;
                }
                if (string.IsNullOrWhiteSpace(dataU) && !string.IsNullOrEmpty(info.html))
                {
                    var mU = ReDataUname.Match(info.html);
                    if (mU.Success) dataU = mU.Groups[1].Value;
                    var mD = ReDataDanmaku.Match(info.html);
                    if (mD.Success) dataD = System.Net.WebUtility.HtmlDecode(mD.Groups[1].Value);
                    if (!string.IsNullOrWhiteSpace(dataU) && !string.IsNullOrWhiteSpace(dataD))
                    {
                        return CleanUserId(dataU.Trim()) + "：" + dataD.Trim();
                    }
                }
                txt = txt.Replace("\r"," ").Replace("\n"," ").Trim();
                int colon = txt.IndexOf('：'); if (colon<0) colon = txt.IndexOf(':');
                if (colon>0 && colon<60)
                {
                    string uPart = txt.Substring(0, colon).Trim();
                    string cPart = txt.Substring(colon+1).Trim();
                    uPart = CleanUserId(uPart);
                    cPart = cPart.Replace("\n"," ").Trim();
                    if (cPart.Length==0) return null;
                    cPart = ReCmPrefix.Replace(cPart, "");
                    cPart = ReNumPrefix.Replace(cPart, "");
                    if (uPart.Length==0) return cPart;
                    return uPart + "：" + cPart;
                }
                txt = ReNumSeqPrefix.Replace(txt, "");
                if (txt.Length>0 && txt.Length<=200) return CleanUserId(txt.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? txt);
                return txt.Length>200? txt.Substring(0,200): txt;
            } catch { return fallbackTxt; }
        }

        public static string CleanUserId(string u)
        {
            if (string.IsNullOrWhiteSpace(u)) return "";
            u = u.Trim();
            u = u.Trim(':', '：', ' ', '\t');
            var parts = u.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length>1)
            {
                for (int i=parts.Length-1;i>=0;i--) if (!ReDigitsOnly.IsMatch(parts[i])) return parts[i];
                return parts[parts.Length-1];
            }
            return u;
        }

        public static string ExtractLiveSysContent(string txt, string cls)
        {
            try
            {
                txt = (txt??"").Replace("\n"," ").Trim();
                var mEnter = ReEnter.Match(txt);
                if (mEnter.Success)
                {
                    string raw = mEnter.Groups[1].Value.Trim();
                    string u = CleanUserId(raw.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw);
                    return u + " 进入直播间";
                }
                var mVisit = ReVisit.Match(txt);
                if (mVisit.Success)
                {
                    string raw = mVisit.Groups[1].Value.Trim();
                    string u = CleanUserId(raw.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw);
                    return u + " 光临直播间";
                }
                var mFollow = ReFollow.Match(txt);
                if (mFollow.Success)
                {
                    string u = CleanUserId(mFollow.Groups[1].Value.Trim());
                    return u + " 关注了主播";
                }
                var mLike = ReLike.Match(txt);
                if (mLike.Success)
                {
                    string raw = mLike.Groups[1].Value.Trim();
                    string u = CleanUserId(raw.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw);
                    u = CleanUserId(u);
                    var parts = raw.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length>1) u = CleanUserId(parts[parts.Length-1]);
                    return u + " 为主播点赞了";
                }
                var mShare = ReShare.Match(txt);
                if (mShare.Success)
                {
                    string raw = mShare.Groups[1].Value.Trim();
                    string u = CleanUserId(raw.Split(new[]{' ','\t'}, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw);
                    return u + " 分享了直播间";
                }
                if (txt.Contains("关注")) return txt.Length>120? txt.Substring(0,120): txt;
                return txt.Length>120? txt.Substring(0,120): txt;
            } catch { return txt; }
        }

        public static string CleanGiftDisplay(string txt, LiveChatRaw info)
        {
            try
            {
                string orig = (txt ?? "").Replace("\r"," ").Replace("\n"," ").Trim();
                string batteryCount = null;
                var mBat = ReBattery.Match(orig);
                if (mBat.Success) batteryCount = mBat.Groups[1].Value;
                string t = orig;
                t = ReBatteryPrefix.Replace(t, "");
                t = ReGiftPrefix.Replace(t, "");
                t = ReNumPrefix.Replace(t, "");
                t = t.Trim();
                if (batteryCount != null || orig.Contains("电池"))
                {
                    string dataU2 = null;
                    try
                    {
                        if (!string.IsNullOrEmpty(info.data))
                        {
                            using (var doc = JsonDocument.Parse(info.data))
                            {
                                if (doc.RootElement.TryGetProperty("uname", out var u) && u.ValueKind==JsonValueKind.String) dataU2 = u.GetString();
                            }
                        }
                    } catch {}
                    string uPart = null; string cPart = t;
                    if (!string.IsNullOrWhiteSpace(dataU2)) { uPart = CleanUserId(dataU2.Trim()); if (t.StartsWith(uPart)) cPart = t.Substring(uPart.Length).Trim(); else cPart = t; }
                    else
                    {
                        int sp = t.IndexOf(' ');
                        int sp2 = t.IndexOf('　');
                        int idx = -1;
                        if (sp>=0 && sp2>=0) idx = Math.Min(sp, sp2);
                        else if (sp>=0) idx = sp;
                        else idx = sp2;
                        if (idx>0 && idx<30) { uPart = CleanUserId(t.Substring(0, idx).Trim()); cPart = t.Substring(idx+1).Trim(); } else { uPart = CleanUserId(t); cPart = ""; }
                    }
                    if (!string.IsNullOrWhiteSpace(cPart))
                    {
                        string bat = batteryCount != null ? batteryCount + "电池" : "电池";
                        return uPart + " 投喂 " + bat + " 并说:" + cPart;
                    }
                    else
                    {
                        string bat = batteryCount != null ? batteryCount + "电池" : "电池";
                        return uPart + " 投喂 " + bat;
                    }
                }
                string dataU = null;
                try
                {
                    if (!string.IsNullOrEmpty(info.data))
                    {
                        using (var doc = JsonDocument.Parse(info.data))
                        {
                            if (doc.RootElement.TryGetProperty("uname", out var u) && u.ValueKind==JsonValueKind.String) dataU = u.GetString();
                            if (string.IsNullOrEmpty(dataU) && doc.RootElement.TryGetProperty("data-uname", out var u2) && u2.ValueKind==JsonValueKind.String) dataU = u2.GetString();
                        }
                    }
                } catch {}
                if (!string.IsNullOrWhiteSpace(dataU))
                {
                    string u = CleanUserId(dataU.Trim());
                    if (!string.IsNullOrEmpty(u) && t.IndexOf(u) < 0 && t.Length < 120) { t = u + " 投喂 " + t; }
                }
                return t;
            } catch { return txt; }
        }
    }
}
