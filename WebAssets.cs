using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace SimpleVideo
{
    /// <summary>
    /// 页面侧静态资源（CSS / HTML 模板）加载器。
    ///
    /// 资源文件放在工程 web\ 目录下，以嵌入资源编进 exe（见 SimpleVideo.csproj）。
    /// 搬到文件里的原因：这些内容原来写在 C# 逐字字符串里 —— 双引号要转义成 ""，
    /// 插值串里花括号还要转义成 {{}}，一处写错整段 JS/CSS 静默坏掉（PIT-066 / PIT-131 各炸过一次，
    /// 后者在同文件牵连出 70 个 CS 错误）；而且改一句文案要重新编译整个工程。
    ///
    /// 模板占位符用 @@NAME@@（不是 {0}）：CSS/HTML/JS 里满是花括号，用 string.Format 就得继续 {{}} 转义，
    /// 换成正好避开这个坑。
    /// </summary>
    internal static class WebAssets
    {
        private static readonly object _lock = new object();
        private static Dictionary<string, string> _names;   // 文件名 -> 清单资源名
        private static readonly Dictionary<string, string> _cache = new Dictionary<string, string>(StringComparer.Ordinal);

        private static Dictionary<string, string> Names
        {
            get
            {
                if (_names != null) return _names;
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rn in typeof(WebAssets).Assembly.GetManifestResourceNames())
                {
                    int dot = rn.IndexOf('.');
                    // SimpleVideo.web.theme.css -> theme.css ; SimpleVideo.web.toolbar-fav.html -> toolbar-fav.html
                    string key = dot < 0 ? rn : rn.Substring(dot + 1);
                    int web = key.IndexOf("web.");
                    if (web >= 0) key = key.Substring(web + 4);
                    map[key] = rn;
                }
                lock (_lock) { _names = map; }
                return map;
            }
        }

        /// <summary>取资源全文（缓存）。找不到就抛 —— 宁可启动自检里炸出明确一行，也不要静默注入半套样式。</summary>
        internal static string Get(string name)
        {
            string cached;
            if (_cache.TryGetValue(name, out cached)) return cached;

            string resName;
            if (!Names.TryGetValue(name, out resName))
                throw new InvalidOperationException("WebAssets: 找不到嵌入资源 " + name
                    + "（现有：" + string.Join(", ", Names.Keys) + "）");

            using (var sm = typeof(WebAssets).Assembly.GetManifestResourceStream(resName))
            {
                if (sm == null) throw new InvalidOperationException("WebAssets: 资源流为空 " + resName);
                using (var sr = new StreamReader(sm, Encoding.UTF8, true))
                {
                    string text = sr.ReadToEnd();
                    if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);   // 防御 BOM 混进页面
                    text = text.Replace("\r\n", "\n");                                  // 行尾归一，避免 git/编辑器改写造成产物抖动
                    _cache[name] = text;
                    return text;
                }
            }
        }

        /// <summary>资源里声明的全部占位符名（去重、保留首次出现顺序；供单测比对调用方是否补齐）。</summary>
        internal static List<string> DeclaredTokens(string name)
        {
            return TokenNames(Get(name));
        }

        internal static List<string> TokenNames(string template)
        {
            var res = new List<string>();
            int i = 0;
            while ((i = template.IndexOf("@@", i, StringComparison.Ordinal)) >= 0)
            {
                int j = i + 2;
                while (j < template.Length && (char.IsUpper(template[j]) || char.IsDigit(template[j]) || template[j] == '_')) j++;
                if (j + 1 < template.Length && template[j] == '@' && template[j + 1] == '@' && j > i + 2)
                {
                    string key = template.Substring(i + 2, j - i - 2);
                    if (!res.Contains(key)) res.Add(key);      // 同一个名字在模板里出现两次（如 @@OP@@）只算一个
                    i = j + 2;
                }
                else i = j;
            }
            return res;
        }

        /// <summary>构造占位符表。值走 InvariantCulture 转字符串，与原 C# 字符串拼接结果一致。</summary>
        internal static Dictionary<string, string> Tokens(params (string Name, object Value)[] items)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var it in items)
                d[it.Name] = it.Value == null ? "" : Convert.ToString(it.Value, CultureInfo.InvariantCulture);
            return d;
        }

        /// <summary>
        /// 渲染模板。缺 token 或多 token 都抛：
        /// 少一个会让 @@NAME@@ 原样出现在页面上，多一个说明代码和资源已经对不上了，都不该被静默吞掉。
        /// </summary>
        internal static string Render(string name, Dictionary<string, string> values)
        {
            string tpl = Get(name);
            if (tpl.IndexOf("@@", StringComparison.Ordinal) < 0) return tpl;

            var declared = TokenNames(tpl);
            if (values == null) values = new Dictionary<string, string>(StringComparer.Ordinal);

            var missing = new List<string>();
            foreach (var t in declared) if (!values.ContainsKey(t)) missing.Add(t);
            if (missing.Count > 0)
                throw new InvalidOperationException("WebAssets.Render(" + name + ") 缺少占位符：" + string.Join(", ", missing));

            var extra = new List<string>();
            foreach (var k in values.Keys) if (!declared.Contains(k)) extra.Add(k);
            if (extra.Count > 0)
                throw new InvalidOperationException("WebAssets.Render(" + name + ") 传了模板里没有的占位符：" + string.Join(", ", extra));

            var sb = new StringBuilder(tpl.Length + 64);
            int i = 0;
            while (true)
            {
                int at = tpl.IndexOf("@@", i, StringComparison.Ordinal);
                if (at < 0) { sb.Append(tpl, i, tpl.Length - i); break; }
                int j = at + 2;
                while (j < tpl.Length && (char.IsUpper(tpl[j]) || char.IsDigit(tpl[j]) || tpl[j] == '_')) j++;
                bool closed = j + 1 < tpl.Length && tpl[j] == '@' && tpl[j + 1] == '@' && j > at + 2;
                if (!closed)
                {
                    sb.Append(tpl, i, (at + 2) - i);
                    i = at + 2;
                    continue;
                }
                string key = tpl.Substring(at + 2, j - at - 2);
                sb.Append(tpl, i, at - i);
                sb.Append(values[key]);
                i = j + 2;
            }
            return sb.ToString();
        }
    }
}
