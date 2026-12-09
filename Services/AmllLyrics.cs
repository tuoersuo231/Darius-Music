using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// AMLL 逐字歌词（Apple Music 的 TTML 社区库）。
///
/// 早先只会拼一个地址：<c>ncm-lyrics/&lt;网易云 id&gt;.ttml</c>。可这个库把同一份逐字歌词按平台
/// **建了四套目录**（<c>ncm-lyrics/</c>、<c>am-lyrics/</c>、<c>qq-lyrics/</c>、<c>spotify-lyrics/</c>），
/// 还有一套按贡献者哈希命名的 <c>raw-lyrics/</c>。一首歌只登记了 Apple id 的时候，按网易云 id
/// 拼 URL 永远 404 —— 明明库里有，却取不到。
///
/// 现在改成"先查索引，再逐个文件试"：
/// <list type="number">
/// <item>按网易云 id 直取（原来那条路，最快）。</item>
/// <item><see cref="AmllIndex"/> 里任何一台机器的 id 对上了 → 展开成它自己的 am/qq/spotify/raw 路径。</item>
/// <item>只有歌名歌手也行：索引里精确同名 + 歌手包含即接受。</item>
/// <item>用 <see cref="ItunesSearch"/> 把歌名换成 Apple <c>trackId</c>，去 <c>am-lyrics/</c> 取。</item>
/// <item>用 <see cref="QqLyric.Search"/> 拿到 QQ 的 <c>mid</c>，去 <c>qq-lyrics/</c> 取。</item>
/// </list>
/// 每一份候选都要过 <see cref="LyricGate"/>：文字像、跨度不超过音频、节奏斜率接近 1 才算数。
/// 所以"取到一份"和"取到对的那一份"是两件事，这里只返回后者。
/// </summary>
public static class AmllLyrics
{
    private const string Root = "https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        return client;
    }

    private static string CacheDir => Path.Combine(AppPaths.DataDir, "lyrics");

    // ---------- pool hooks（并行候选池用） ----------

    /// <summary>
    /// 抓最多 <paramref name="max"/> 份 TTML 作为候选，**不做闸门、不落缓存**：判定统一交给
    /// <see cref="LyricScorer"/>。为什么要多份：按名字匹配时同一首歌可能对上多个条目，
    /// 取第一份就替天行道的话，一旦第一份是别的版本，整条 AMLL 路径就被冤枉掉了。
    /// </summary>
    internal static List<(LyricDocument Doc, string Path, string Raw)> FetchPool(long ncmId, string title,
        string artist, int expectedSeconds, int max = 2)
    {
        // 索引（1.7 MB）没就绪时，「按 id 直取」这一级仍然可用，但按名字/跨平台 id 的匹配会全部落空。
        // 这里是后台线程，等它几秒是值得的：否则冷启动那几首歌会白白漏掉整个索引。
        if (!AmllIndex.Ready) AmllIndex.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

        var result = new List<(LyricDocument, string, string)>(max);
        int attempts = 0;
        foreach (var path in Candidates(ncmId, title, artist, expectedSeconds))
        {
            if (result.Count >= max || attempts >= 4) break;
            attempts++;
            var fetched = FetchTtml(path);
            if (fetched == null) continue;
            result.Add((fetched.Value.Doc, path, fetched.Value.Raw));
        }
        return result;
    }

    /// <summary>候选池用：赢了之后把它落成这首歌的缓存（仍然以网易云 id 命名）。</summary>
    internal static void Commit(long ncmId, string relativePath, string raw) => Store(ncmId, relativePath, raw);

    // ---------- entry points ----------

    /// <summary>只要 id 的老入口（QA/审计用）：没有歌名就只能在 <c>ncm-lyrics/</c> 这一层找。</summary>
    public static Task<LyricDocument?> EnsureAsync(long ncmId, LyricDocument? baseDoc, TimeSpan? budget = null) =>
        EnsureAsync(ncmId, "", "", 0, baseDoc, budget);

    public static async Task<LyricDocument?> EnsureAsync(long ncmId, string title, string artist,
        int expectedSeconds, LyricDocument? baseDoc, TimeSpan? budget = null)
    {
        var cached = TryCached(ncmId, title, artist, expectedSeconds, baseDoc);
        if (cached != null) return cached;
        if (ncmId <= 0 || NegativeCache.Has(ncmId)) return null;

        var totalBudget = budget ?? TimeSpan.FromSeconds(12);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        // 索引（1.7 MB）在实际网络下要十几秒，**绝不拿它挡路**：拿不到就先走"按网易云 id 直取"，
        // 索引在后台下载完落盘，下次播放自然用上按名字查的那条路。
        AmllIndex.Warm();

        var work = Task.Run(() =>
        {
            foreach (var path in Candidates(ncmId, title, artist, expectedSeconds))
            {
                if (watch.Elapsed > totalBudget) break;
                var fetched = FetchTtml(path);
                if (fetched == null) continue;
                var (doc, text) = fetched.Value;
                var report = LyricGate.Judge(doc, baseDoc, expectedSeconds);
                LyricGate.Log(ncmId, title, "amll:" + path, report, watch.ElapsedMilliseconds);
                if (!report.Ok) continue;
                CarryTranslations(doc, baseDoc);
                Store(ncmId, path, text);
                return doc;
            }
            return null;
        });

        var finished = await Task.WhenAny(work, Task.Delay(totalBudget)).ConfigureAwait(false);
        if (finished != work) return null;
        var result = await work.ConfigureAwait(false);
        if (result == null)
        {
            // 只有"索引已经就绪、确实一项都没匹配上"才算确定没有。索引没加载完就记负缓存，
            // 等于把一次冷启动变成这首歌十分钟的失败。
            if (AmllIndex.Ready) NegativeCache.Add(ncmId);
        }
        return result;
    }

    /// <summary>硬盘上已经存过的 TTML。同样要过闸门：一份"文字对、录音错"的缓存必须能被判掉，
    /// 而不是像以前那样只比对文字就一路放行到屏幕上。</summary>
    public static LyricDocument? TryCached(long ncmId, LyricDocument? baseDoc) =>
        TryCached(ncmId, "", "", 0, baseDoc);

    public static LyricDocument? TryCached(long ncmId, string title, string artist, int expectedSeconds,
        LyricDocument? baseDoc)
    {
        if (ncmId <= 0) return null;
        var file = Path.Combine(CacheDir, ncmId + ".ttml");
        try
        {
            if (!File.Exists(file)) return null;
            var doc = Parse(File.ReadAllText(file));
            if (doc == null) return null;
            var report = LyricGate.Judge(doc, baseDoc, expectedSeconds);
            if (!report.Ok)
            {
                // 缓存里这份不可信（换了音频、换了对齐基准、或者当初就存错了）：撤掉，让联网那条路重来。
                LyricGate.Log(ncmId, title, "amll:cache", report, 0);
                try { File.Delete(file); } catch { }
                return null;
            }
            CarryTranslations(doc, baseDoc);
            return doc;
        }
        catch
        {
            return null;
        }
    }

    // ---------- candidate paths ----------

    /// <summary>按"最可能对"的顺序列出所有要试的 TTML 路径（相对仓库根）。惰性迭代：
    /// 后面几步（iTunes 搜索、腾讯搜索）只有在前面的 index/直取全落空时才会真的发请求。</summary>
    private static IEnumerable<string> Candidates(long ncmId, string title, string artist, int expectedSeconds)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string? First(string path) => path.Length == 0 || !seen.Add(path) ? null : path;

        // 1) 老路径：按网易云 id 直取。库里有这首就直接命中，一个多余请求都不用。
        if (First("ncm-lyrics/" + ncmId.ToString(CultureInfo.InvariantCulture) + ".ttml") is { } direct)
            yield return direct;

        // 2) 索引：id 或名字对上的条目，展开成它自己的四个目录（am / qq / spotify / raw）。
        //    条目里已经带着各平台 id，所以这一步命中之后就不再需要 iTunes 或腾讯搜索了。
        bool indexed = false;
        foreach (var path in AmllIndex.TtmlPaths(ncmId, title, artist))
        {
            if (First(path) is not { } expanded) continue;
            indexed = true;
            yield return expanded;
        }

        // 3) iTunes 换 Apple trackId（无 token）。**只有索引没加载成功时才值得试**：
        //    <c>am-lyrics/&lt;appleId&gt;.ttml</c> 里的每一份歌词本身都在索引里，既然索引（已经就绪）
        //    查不到这首歌，库里的那份文件就必然 404 —— 那几次搜索纯属白等两秒。
        var indexReady = AmllIndex.Ready;
        if (!indexed && !indexReady && title.Trim().Length > 0)
        {
            var apple = ItunesSearch.TryCached(ncmId) ?? ItunesSearch.Fetch(ncmId, title, artist, expectedSeconds);
            if (apple is { IsValid: true } track &&
                First("am-lyrics/" + track.TrackId.ToString(CultureInfo.InvariantCulture) + ".ttml") is { } am)
                yield return am;
        }
    }

    /// <summary>腾讯搜索 → 前几个候选的 mid。索引没收录这首歌时才会用到。</summary>
    internal static IEnumerable<string> SearchQqMid(string title, string artist)
    {
        var mids = new List<string>(3);
        try
        {
            var hits = QqLyric.Rank(QqLyric.Search((title + " " + artist).Trim(), 10), title, artist);
            foreach (var hit in hits.Take(2))
                if (hit.Mid.Length > 0) mids.Add(hit.Mid);
        }
        catch { }
        return mids;
    }

    // ---------- transport ----------

    /// <summary>下载并解析一份 TTML；原始文本一起返回，以便按**歌曲自己的**网易云 id 落缓存。</summary>
    private static (LyricDocument Doc, string Raw)? FetchTtml(string relativePath)
    {
        try
        {
            var text = Http.GetStringAsync(Root + relativePath).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(text)) return null;
            var doc = Parse(text);
            return doc == null ? null : (doc, text);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把赢家的 TTML 存成 <c>&lt;网易云 id&gt;.ttml</c>（不管它是从哪个目录取到的），
    /// 并用 <c>.amllsrc</c> 记下真实来源，排查"这份到底哪来的"时不用重新联网。</summary>
    private static void Store(long ncmId, string relativePath, string text)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(Path.Combine(CacheDir, ncmId + ".ttml"), text);
            File.WriteAllText(Path.Combine(CacheDir, ncmId + ".amllsrc"), relativePath);
        }
        catch { }
    }

    /// <summary>Fill missing translations from the NetEase document (AMLL usually has its own).</summary>
    private static void CarryTranslations(LyricDocument target, LyricDocument? baseDoc) =>
        QqLyric.CarryTranslations(target, baseDoc);

    // ---------- TTML ----------

    /// <summary>
    /// Reads Apple-style lyric TTML: one <c>&lt;p&gt;</c> per line, one <c>&lt;span begin end&gt;</c> per
    /// word, plus optional <c>ttm:role="x-translation"</c> / <c>"x-roman"</c> spans inside the same
    /// paragraph. Whitespace between spans is formatting, not lyric text — the spans carry their own.
    /// </summary>
    public static LyricDocument? Parse(string ttml)
    {
        if (string.IsNullOrWhiteSpace(ttml)) return null;
        XDocument xml;
        try { xml = XDocument.Parse(ttml); }
        catch { return null; }

        var lines = new List<LyricLine>();
        foreach (var paragraph in xml.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            long start = Attribute(paragraph, "begin", -1);
            if (start < 0) continue;
            long end = Attribute(paragraph, "end", -1);

            var words = new List<LyricWord>();
            var text = new StringBuilder();
            var translation = "";
            var roman = "";
            foreach (var span in paragraph.Elements().Where(e => e.Name.LocalName == "span"))
            {
                var content = span.Value;
                var role = Role(span);
                if (role == "x-translation" || role == "translation")
                {
                    translation = content.Trim();
                    continue;
                }
                if (role == "x-roman" || role == "roman")
                {
                    roman = content.Trim();
                    continue;
                }

                long wordStart = Attribute(span, "begin", -1);
                long wordEnd = Attribute(span, "end", -1);
                if (wordStart < 0 || content.Length == 0)
                {
                    text.Append(content);
                    continue;
                }
                words.Add(new LyricWord
                {
                    Text = content,
                    StartMs = wordStart,
                    EndMs = wordEnd > wordStart ? wordEnd : wordStart,
                    StartOffset = text.Length,
                    EndOffset = text.Length + content.Length,
                });
                text.Append(content);
            }

            if (words.Count == 0)
            {
                // A paragraph without timed spans still carries the line text.
                var plain = text.Length > 0 ? text.ToString() : paragraph.Value;
                if (plain.Trim().Length == 0) continue;
                lines.Add(new LyricLine { StartMs = start, EndMs = end > start ? end : start, Text = plain.Trim() });
                continue;
            }

            if (end <= start) end = words[^1].EndMs;
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].EndMs <= words[i].StartMs)
                    words[i].EndMs = i + 1 < words.Count ? words[i + 1].StartMs : words[i].StartMs + 120;
            }
            lines.Add(new LyricLine
            {
                StartMs = start,
                EndMs = Math.Max(end, words[^1].EndMs),
                Text = text.ToString(),
                Translation = translation,
                Romanization = roman,
                Words = words,
            });
        }

        if (lines.Count == 0) return null;
        lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return new LyricDocument { Lines = lines };
    }

    private static string Role(XElement span) =>
        (span.Attributes().FirstOrDefault(a => a.Name.LocalName == "role")?.Value ?? "").Trim();

    private static long Attribute(XElement element, string name, long fallback)
    {
        var attribute = element.Attributes().FirstOrDefault(a => a.Name.LocalName == name);
        return attribute == null ? fallback : ParseTime(attribute.Value, fallback);
    }

    /// <summary>Accepts <c>1.372</c>, <c>0:22.402</c> and <c>0:01:02.402</c>.</summary>
    internal static long ParseTime(string value, long fallback = -1)
    {
        var text = value.Trim();
        if (text.Length == 0) return fallback;
        var parts = text.Split(':');
        double seconds;
        try
        {
            switch (parts.Length)
            {
                case 1:
                    seconds = double.Parse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture);
                    break;
                case 2:
                    seconds = double.Parse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture) * 60 +
                              double.Parse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture);
                    break;
                default:
                    seconds = double.Parse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture) * 3600 +
                              double.Parse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture) * 60 +
                              double.Parse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture);
                    break;
            }
        }
        catch
        {
            return fallback;
        }
        return (long)Math.Round(seconds * 1000);
    }
}
