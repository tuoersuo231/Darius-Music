using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>语料里的一首歌。</summary>
public sealed class BulkSong
{
    public long Id;
    public string Title = "";
    public string Artist = "";
    public string Album = "";
    public int Seconds;
    public string Query = "";
}

/// <summary>一首歌的体检结果。</summary>
public sealed class BulkRow
{
    public long Id;
    public string Title = "";
    public string Artist = "";
    public string Query = "";
    public int Seconds;
    public int DurationMs;

    public int Lines, WordLines, RealWordLines, EstimatedLines, Words, Translations;
    public long SpanMs, SpanDeltaMs;
    public double AvgWordMs, MedianWordMs;
    public double CjkCharsPerWord;      // 每"字块"平均几个汉字：越大说明逐字粒度越粗

    public string Source = "";          // 最终歌词从哪来（cache/pool/netease-yrc/...）
    public string Winner = "";
    public double Confidence;
    public bool BaseTrusted;
    public bool PoolRan;

    public string Anomalies = "";
    public int Risk;
    public string Verdict = "";

    /// <summary>song / instrumental —— 纯音乐不该算进"逐字覆盖率"的分母。</summary>
    public string Kind = "song";

    public long ElapsedMs;
}

/// <summary>
/// 大批量逐字歌词体检。
///
/// 验收口径（都能算，不靠耳朵）：
/// <list type="number">
/// <item><b>有没有逐字</b>：真逐字行数 / 总行数。</item>
/// <item><b>是不是真逐字</b>：`WordsEstimated` 的行 = 均分出来的假逐字。</item>
/// <item><b>粒度</b>：每个字块平均多少毫秒、平均含几个汉字。整行只切成两三个词块 = 看不见"逐字"，
/// 屏幕上和整行高亮没区别。</item>
/// <item><b>结构</b>：时间是否单调、字块是否零时长、字块偏移是否越界/重叠。</item>
/// <item><b>跟这版录音对不对得上</b>：跨度 vs 真实时长；以及两个独立来源的时间轴是否互相印证
/// （见 <see cref="LyricScorer"/>）。</item>
/// </list>
/// 注意：**没有做音频级验收**。实测两条廉价音频判据（起音互相关、行级能量对比度）在混音上
/// 分辨力都不够，真正的音频验收需要 ASR 强制对齐模型（`data\align\model.onnx`）。
/// </summary>
public static class BulkAudit
{
    private static readonly Regex Excluded = new(
        @"伴奏|纯音乐|卡拉\s*ok|卡啦\s*ok|instrumental|off\s*vocal|karaoke|\blive\b|ライブ|现场|演唱会|" +
        @"concert|\bcover\b|翻唱|remix|re-?mix|dj版|抖音|加速版|慢速版|铃声|试听|\bdemo\b|片段|" +
        @"piano\s*version|music\s*box|八音盒|オルゴール|インスト",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---------- 采集 ----------

    public static List<BulkSong> Harvest(List<string> queries, int target, Action<string> log)
    {
        // 先把每个关键词的结果都拉下来（只搜一次），再**轮转**取歌。
        // 按关键词顺序一路取到底的话，前 1200 首会全是周杰伦林俊杰，语种和曲风完全测不到；
        // 轮转一圈等于每个关键词各出一首，热度高到热度低、中日英韩、影视游戏动画都能覆盖。
        var pages = new Dictionary<string, List<Song>>(StringComparer.Ordinal);
        foreach (var query in queries)
        {
            try
            {
                var page = NeteaseApi.SearchAsync(query, 50).GetAwaiter().GetResult();
                pages[query] = page.Songs.ToList();
            }
            catch (Exception e)
            {
                log($"  search {query}: FAILED {e.GetType().Name}");
                pages[query] = new List<Song>();
            }
            Thread.Sleep(200);
        }

        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BulkSong>(target);
        var cursors = queries.ToDictionary(q => q, _ => 0, StringComparer.Ordinal);
        bool progress = true;
        while (result.Count < target && progress)
        {
            progress = false;
            foreach (var query in queries)
            {
                if (result.Count >= target) break;
                var list = pages[query];
                int cursor = cursors[query];
                while (cursor < list.Count)
                {
                    var song = list[cursor++];
                    if (!Accept(song)) continue;
                    var key = QqLyric.Normalize(song.DisplayTitle);
                    if (key.Length == 0 || !seenTitles.Add(key)) continue;
                    result.Add(new BulkSong
                    {
                        Id = song.NeteaseId,
                        Title = song.DisplayTitle,
                        Artist = song.DisplayArtist,
                        Album = song.Album,
                        Seconds = (int)Math.Round(song.Duration.TotalSeconds),
                        Query = query,
                    });
                    progress = true;
                    break;
                }
                cursors[query] = cursor;
            }
        }
        log($"  harvest: {pages.Count} queries -> {result.Count} songs");
        return result;
    }

    private static bool Accept(Song song)
    {
        if (song.NeteaseId <= 0) return false;
        var title = song.DisplayTitle.Trim();
        if (title.Length == 0) return false;
        if (Excluded.IsMatch(title)) return false;
        if (Excluded.IsMatch(song.DisplayArtist)) return false;
        var seconds = song.Duration.TotalSeconds;
        return seconds is > 60 and < 600;
    }

    // ---------- 体检 ----------

    public static List<BulkRow> Run(List<BulkSong> corpus, int jobs, AppSettings settings, Action<string> log)
    {
        var rows = new BulkRow[corpus.Count];
        int next = -1;
        var threads = new List<Thread>();
        for (int w = 0; w < jobs; w++)
        {
            var thread = new Thread(() =>
            {
                // 每个线程一个控制器：PlayerController 的 Current/Lyrics 是实例状态，
                // 共用一个会在多线程下互相踩。
                var controller = new PlayerController(settings);
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= corpus.Count) break;
                    rows[index] = AuditOne(controller, corpus[index]);
                    int done = index + 1;
                    if (done % 20 == 0) log($"  {done}/{corpus.Count}");
                }
            })
            {
                IsBackground = true,
            };
            threads.Add(thread);
            thread.Start();
        }
        foreach (var thread in threads) thread.Join();
        return rows.Where(r => r != null).ToList();
    }

    private static BulkRow AuditOne(PlayerController controller, BulkSong item)
    {
        var row = new BulkRow
        {
            Id = item.Id, Title = item.Title, Artist = item.Artist, Query = item.Query,
            Seconds = item.Seconds,
        };
        var watch = Stopwatch.StartNew();
        var song = new Song
        {
            Source = SongSource.Netease,
            NeteaseId = item.Id,
            Title = item.Title,
            Artist = item.Artist,
            Album = item.Album,
            Duration = TimeSpan.FromSeconds(item.Seconds),
        };

        LyricDocument? doc = null;
        try { doc = controller.DebugLoadLyrics(song, waitForWordLevel: true); }
        catch (Exception e) { row.Anomalies = "load-failed:" + e.GetType().Name; }

        row.ElapsedMs = watch.ElapsedMilliseconds;
        row.DurationMs = (int)Math.Round(song.Duration.TotalSeconds * 1000);

        if (doc != null) Measure(row, doc);
        ReadDecision(row);

        Score(row);
        return row;
    }

    private static void Measure(BulkRow row, LyricDocument doc)
    {
        row.Lines = doc.Lines.Count;
        row.WordLines = doc.Lines.Count(l => l.Words.Count > 0);
        row.RealWordLines = doc.Lines.Count(l => l.HasWordTiming);
        row.EstimatedLines = doc.Lines.Count(l => l.WordsEstimated);
        row.Words = doc.Lines.Sum(l => l.Words.Count);
        row.Translations = doc.Lines.Count(l => l.Translation.Length > 0);
        row.SpanMs = LyricGate.SpanWithin(doc, row.DurationMs);
        row.SpanDeltaMs = row.DurationMs > 0 ? row.SpanMs - row.DurationMs : 0;

        var durations = doc.Lines.Where(l => l.HasWordTiming).SelectMany(l => l.Words)
            .Select(w => Math.Max(0, w.EndMs - w.StartMs)).Where(d => d > 0).OrderBy(d => d).ToList();
        if (durations.Count > 0)
        {
            row.AvgWordMs = durations.Average();
            row.MedianWordMs = durations[durations.Count / 2];
        }

        int cjkChars = 0, cjkWords = 0;
        foreach (var line in doc.Lines.Where(l => l.HasWordTiming))
        {
            int chars = line.Text.Count(IsCjk);
            if (chars < 2) continue;
            cjkChars += chars;
            cjkWords += line.Words.Count;
        }
        row.CjkCharsPerWord = cjkWords > 0 ? cjkChars / (double)cjkWords : 0;
        row.Kind = LooksInstrumental(doc) ? "instrumental" : "song";
        row.Anomalies = Structure(doc);
    }

    /// <summary>
    /// 纯音乐识别。歌名过滤（伴奏/纯音乐/instrumental）挡不住游戏 BGM 和古典曲目 ——
    /// 实测"塞尔达传说""黑神话悟空"这两组几乎全是器乐，却会被算成"逐字覆盖失败"。
    /// 平台对无词曲目的歌词通常只有一句占位文案，认它最准。
    /// </summary>
    private static bool LooksInstrumental(LyricDocument doc)
    {
        foreach (var line in doc.Lines)
        {
            var text = line.Text;
            if (text.Length > 40) continue;
            if (text.Contains("纯音乐") || text.Contains("请欣赏") || text.Contains("instrumental",
                    StringComparison.OrdinalIgnoreCase) ||
                text.Contains("没有填词") || text.Contains("無詞") || text.Contains("无歌词") ||
                text.Contains("此歌曲为")) return true;
        }
        // 整首歌只有一两句、又没有逐字时间：多半也是器乐或纯音效。
        var nonEmpty = doc.Lines.Count(l => l.Text.Trim().Length > 1);
        return nonEmpty <= 2 && !doc.HasWordTiming;
    }

    private static string Structure(LyricDocument doc)
    {
        var problems = new List<string>();

        int backwards = 0, zeroWords = 0, badOffsets = 0, overlapping = 0;
        long previous = -1;
        foreach (var line in doc.Lines)
        {
            if (line.StartMs + 50 < previous) backwards++;
            previous = line.StartMs;
            foreach (var word in line.Words)
            {
                if (word.EndMs < word.StartMs) zeroWords++;
                if (word.StartOffset < 0 || word.EndOffset > line.Text.Length ||
                    word.EndOffset < word.StartOffset) badOffsets++;
                if (word.StartMs + 60 < line.StartMs) overlapping++;
            }
        }
        if (backwards > 0) problems.Add($"order({backwards})");
        if (zeroWords > 0) problems.Add($"zero-dur({zeroWords})");
        if (badOffsets > 0) problems.Add($"offsets({badOffsets})");
        if (overlapping > 2) problems.Add($"words-before-line({overlapping})");
        return string.Join(",", problems);
    }

    /// <summary>读这次选源的决策记录（只有走过并行池的歌才有）。</summary>
    private static void ReadDecision(BulkRow row)
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDir, "lyrics", "decision",
                row.Id.ToString(CultureInfo.InvariantCulture) + ".json");
            if (!File.Exists(path)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            row.PoolRan = true;
            row.Winner = root.TryGetProperty("Winner", out var winner) ? winner.GetString() ?? "" : "";
            row.Confidence = root.TryGetProperty("Confidence", out var confidence) ? confidence.GetDouble() : 0;
            row.BaseTrusted = root.TryGetProperty("BaseTrusted", out var trusted) && trusted.GetBoolean();
        }
        catch { }
    }

    // ---------- 风险评分 ----------

    private static void Score(BulkRow row)
    {
        int risk = 0;

        if (row.Kind == "instrumental")
        {
            row.Risk = 0;
            row.Verdict = "n/a";
            row.Source = "instrumental";
            return;
        }
        if (row.Lines == 0) { risk = 100; row.Verdict = "bad"; row.Source = "no-lyrics"; return; }
        if (row.WordLines == 0) { risk = 90; row.Verdict = "bad"; row.Source = "line-only"; return; }
        if (row.RealWordLines == 0)
        {
            // 只有均分出来的"假逐字"：屏幕上是一次匀速爬过去的整行高亮。
            risk += 55;
            row.Source = "estimated-only";
        }
        else if (row.EstimatedLines > row.RealWordLines)
        {
            risk += 25;
            row.Source = "mostly-estimated";
        }

        if (row.SpanDeltaMs > 12000) risk += 25;          // 歌词比音频还长
        else if (row.SpanDeltaMs < -35000) risk += 12;    // 歌词早早就结束

        if (row.Anomalies.Length > 0) risk += Math.Min(30, 12 * row.Anomalies.Split(',').Length);

        if (row.MedianWordMs > 900) risk += 15;           // 一个字块顶三秒 = 和整行高亮没差别
        else if (row.MedianWordMs > 700) risk += 8;

        if (row.CjkCharsPerWord > 2.5) risk += 12;        // 平均两个字以上共用一个时间点

        if (row.PoolRan)
        {
            if (row.Confidence < 0.65) risk += 15;
            else if (row.Confidence < 0.75) risk += 7;
            if (!row.BaseTrusted) risk += 10;             // 基准和所有候选都对不上 = 版存疑
            row.Source = row.Winner + (row.BaseTrusted ? "" : "(base?)");
        }
        else if (row.Source.Length == 0)
        {
            row.Source = "netease-yrc";                    // 网易云自己就带逐字，没走池
        }

        row.Risk = Math.Min(100, risk);
        row.Verdict = row.Risk >= 50 ? "bad" : row.Risk >= 25 ? "risky" : "ok";
    }

    private static bool IsCjk(char c) =>
        (c >= '\u3400' && c <= '\u9fff') || (c >= '\u3040' && c <= '\u30ff') || (c >= '\uac00' && c <= '\ud7af');

    // ---------- 报表 ----------

    public static List<string> ToCsv(List<BulkRow> rows)
    {
        var lines = new List<string>
        {
            "id,title,artist,query,sec,lines,wordLines,realWordLines,estLines,words,translations," +
            "spanMs,spanDeltaMs,medianWordMs,charsPerWord,pool,winner,confidence,baseTrusted," +
            "anomalies,risk,verdict,kind,elapsedMs",
        };
        foreach (var r in rows.OrderByDescending(r => r.Risk).ThenBy(r => r.Id))
        {
            lines.Add(string.Join(",", new[]
            {
                r.Id.ToString(CultureInfo.InvariantCulture),
                Csv(r.Title), Csv(r.Artist), Csv(r.Query),
                r.Seconds.ToString(CultureInfo.InvariantCulture),
                r.Lines.ToString(CultureInfo.InvariantCulture),
                r.WordLines.ToString(CultureInfo.InvariantCulture),
                r.RealWordLines.ToString(CultureInfo.InvariantCulture),
                r.EstimatedLines.ToString(CultureInfo.InvariantCulture),
                r.Words.ToString(CultureInfo.InvariantCulture),
                r.Translations.ToString(CultureInfo.InvariantCulture),
                r.SpanMs.ToString(CultureInfo.InvariantCulture),
                r.SpanDeltaMs.ToString(CultureInfo.InvariantCulture),
                r.MedianWordMs.ToString("0", CultureInfo.InvariantCulture),
                r.CjkCharsPerWord.ToString("0.00", CultureInfo.InvariantCulture),
                r.PoolRan ? "1" : "0",
                Csv(r.Winner),
                r.Confidence.ToString("0.00", CultureInfo.InvariantCulture),
                r.BaseTrusted ? "1" : "0",
                Csv(r.Anomalies),
                r.Risk.ToString(CultureInfo.InvariantCulture),
                r.Verdict,
                r.Kind,
                r.ElapsedMs.ToString(CultureInfo.InvariantCulture),
            }));
        }
        return lines;
    }

    private static string Csv(string value)
    {
        if (value.Length == 0) return "";
        return value.Contains(',') || value.Contains('"')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    public static List<string> Summary(List<BulkRow> rows)
    {
        var lines = new List<string>();
        if (rows.Count == 0) return lines;

        var songs = rows.Where(r => r.Kind != "instrumental").ToList();
        int instrumental = rows.Count - songs.Count;
        int total = songs.Count;
        int withWords = songs.Count(r => r.RealWordLines > 0);
        int estimatedOnly = songs.Count(r => r.RealWordLines == 0 && r.WordLines > 0);
        int none = songs.Count(r => r.WordLines == 0);
        int ok = songs.Count(r => r.Verdict == "ok");
        int risky = songs.Count(r => r.Verdict == "risky");
        int bad = songs.Count(r => r.Verdict == "bad");

        lines.Add("");
        lines.Add("================ 汇总 ================");
        lines.Add($"抓到的歌           {rows.Count}（其中识别为纯音乐 {instrumental}，不计入下面分母）");
        if (total == 0) return lines;
        lines.Add($"有歌词的歌         {total}");
        lines.Add($"真逐字(≥1行)       {withWords}  ({Pct(withWords, total)})");
        lines.Add($"只有均分假逐字     {estimatedOnly}  ({Pct(estimatedOnly, total)})");
        lines.Add($"完全没有词级时间   {none}  ({Pct(none, total)})");
        lines.Add($"verdict            ok={ok} risky={risky} bad={bad}");
        lines.Add($"中位逐字粒度       {Median(songs.Where(r => r.MedianWordMs > 0).Select(r => r.MedianWordMs)):0} ms");
        lines.Add($"中位汉字/字块      {Median(songs.Where(r => r.CjkCharsPerWord > 0).Select(r => r.CjkCharsPerWord)):0.00}");
        lines.Add($"走了并行选源的歌   {songs.Count(r => r.PoolRan)}");
        lines.Add($"平均耗时           {songs.Average(r => r.ElapsedMs):0} ms");

        lines.Add("");
        lines.Add("按来源胜出统计：");
        foreach (var group in songs.GroupBy(r => string.IsNullOrEmpty(r.Winner) ? "(netease/缓存)" : r.Winner)
                     .OrderByDescending(g => g.Count()).Take(10))
            lines.Add($"  {group.Key,-18} {group.Count()}");

        lines.Add("");
        lines.Add("覆盖最差的 20 个关键词（只算有歌词的歌）：");
        foreach (var group in songs.GroupBy(r => r.Query)
                     .Where(g => g.Count() >= 3)
                     .Select(g => new { Q = g.Key, N = g.Count(), R = g.Count(r => r.RealWordLines > 0) })
                     .Select(x => new { x.Q, x.N, x.R, Pct = x.R * 100.0 / x.N })
                     .OrderBy(x => x.Pct).Take(20))
            lines.Add($"  {group.Pct,5:0}%  {group.R}/{group.N}  {group.Q}");

        lines.Add("");
        lines.Add("风险最高的 20 首（优先人工抽查）：");
        foreach (var r in songs.OrderByDescending(r => r.Risk).ThenBy(r => r.Id).Take(20))
            lines.Add($"  risk={r.Risk,3} {r.Verdict,-5} {r.Id,12} {r.Title} - {r.Artist} " +
                      $"[real={r.RealWordLines}/{r.Lines} est={r.EstimatedLines} " +
                      $"medWord={r.MedianWordMs:0}ms spanΔ={r.SpanDeltaMs / 1000}s {r.Anomalies}]");
        return lines;
    }

    /// <summary>
    /// 从上一轮的报告里重建语料，只重跑需要重跑的那些（修复后回归用，比全量重跑省一个数量级）。
    /// </summary>
    public static List<BulkSong> ReadCorpus(string csvPath, bool onlyBad)
    {
        var result = new List<BulkSong>();
        try
        {
            var text = File.ReadAllText(csvPath, Encoding.UTF8);
            var rows = System.Text.Json.JsonDocument.Parse("[]");
            var lines = text.Split('\n');
            if (lines.Length < 2) return result;
            var header = SplitCsv(lines[0]);
            int Col(string name) => Array.IndexOf(header, name);
            int idCol = Col("id"), titleCol = Col("title"), artistCol = Col("artist"), secCol = Col("sec");
            int verdictCol = Col("verdict"), kindCol = Col("kind"), queryCol = Col("query");
            if (idCol < 0 || titleCol < 0) return result;

            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                var cells = SplitCsv(lines[i]);
                if (cells.Length <= Math.Max(idCol, titleCol)) continue;
                if (!long.TryParse(cells[idCol], out var id) || id <= 0) continue;
                if (onlyBad && verdictCol >= 0 && cells[verdictCol] is "ok" or "n/a") continue;
                if (kindCol >= 0 && cells[kindCol] == "instrumental") continue;
                result.Add(new BulkSong
                {
                    Id = id,
                    Title = cells[titleCol],
                    Artist = artistCol >= 0 ? cells[artistCol] : "",
                    Album = "",
                    Seconds = secCol >= 0 && int.TryParse(cells[secCol], out var sec) ? sec : 0,
                    Query = queryCol >= 0 ? cells[queryCol] : "",
                });
            }
        }
        catch { }
        return result;
    }

    private static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var builder = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { builder.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else builder.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(builder.ToString()); builder.Clear(); }
            else if (c != '\r') builder.Append(c);
        }
        cells.Add(builder.ToString());
        return cells.ToArray();
    }

    private static string Pct(int part, int total) =>
        total == 0 ? "0%" : (part * 100.0 / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static double Median(IEnumerable<double> values)
    {
        var list = values.OrderBy(v => v).ToList();
        if (list.Count == 0) return 0;
        return list[list.Count / 2];
    }
}
