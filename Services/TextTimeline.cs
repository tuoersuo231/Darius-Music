using System.Text;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// 把一份歌词压成「一串纯文字 + 每个字符对应的播放时间」，用来做**与断句无关**的比对。
///
/// 为什么需要它：原来判断"两份歌词是不是同一版录音"，是靠"文字完全相同的整行"当锚点。
/// 可各家的断句根本不一样 —— 网易云把「今天我 寒夜里看雪飘过」合成一行，酷狗拆成两行，
/// 整行文本一个都对不上。实测《骑士精神》110 行只配出 **5 个锚点**，《布拉格广场》只有 **3 个**，
/// 于是斜率/残差全是噪声，基准被判成"不可信"，一份文字吻合度 0.99 的正确逐字歌词就此被丢掉。
///
/// 这里改成按**字符**对齐：去掉空白和标点后首尾相接，锚点取 6 字窗口，窗口在两边都出现就算一对，
/// 断句怎么变都无所谓。字符位置再按行内线性插值换回时间，就得到 (候选时间, 基准时间) 样本。
/// </summary>
public sealed class TextTimeline
{
    private const int NGram = 6;

    /// <summary>去掉空白/标点/符号后首尾相接的全文。</summary>
    public string Text { get; private init; } = "";

    private int[] _lineStart = Array.Empty<int>();   // 每行在 Text 里的起始字符下标
    private int[] _lineLength = Array.Empty<int>();
    private long[] _lineStartMs = Array.Empty<long>();
    private long[] _lineEndMs = Array.Empty<long>();

    public static TextTimeline Build(LyricDocument doc)
    {
        var builder = new StringBuilder(doc.Lines.Count * 16);
        var starts = new List<int>(doc.Lines.Count);
        var lengths = new List<int>(doc.Lines.Count);
        var startMs = new List<long>(doc.Lines.Count);
        var endMs = new List<long>(doc.Lines.Count);

        foreach (var line in doc.Lines)
        {
            var stripped = Strip(line.Text);
            if (stripped.Length == 0) continue;
            starts.Add(builder.Length);
            lengths.Add(stripped.Length);
            startMs.Add(line.StartMs);
            endMs.Add(line.EndMs > line.StartMs ? line.EndMs : line.StartMs);
            builder.Append(stripped);
        }

        return new TextTimeline
        {
            Text = builder.ToString(),
            _lineStart = starts.ToArray(),
            _lineLength = lengths.ToArray(),
            _lineStartMs = startMs.ToArray(),
            _lineEndMs = endMs.ToArray(),
        };
    }

    /// <summary>第 <paramref name="charIndex"/> 个字符对应的播放时间（行内按字符比例线性插值）。</summary>
    public long TimeAt(int charIndex)
    {
        if (_lineStart.Length == 0) return 0;
        int lo = 0, hi = _lineStart.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_lineStart[mid] <= charIndex) lo = mid; else hi = mid - 1;
        }
        int offset = charIndex - _lineStart[lo];
        int length = Math.Max(1, _lineLength[lo]);
        long start = _lineStartMs[lo];
        long end = _lineEndMs[lo];
        return start + (long)((end - start) * Math.Clamp(offset / (double)length, 0, 1));
    }

    /// <summary>
    /// 候选文字的 n-gram 有多大比例也出现在 <paramref name="baseDoc"/> 里（0..1）。
    /// 与断句完全无关，比"整行重合"稳得多。
    /// </summary>
    public static double Coverage(LyricDocument candidate, LyricDocument? baseDoc)
    {
        if (baseDoc == null) return 0.5;
        var mine = Build(candidate);
        var theirs = Build(baseDoc);
        if (mine.Text.Length < NGram || theirs.Text.Length < NGram) return 0.5;

        var index = new HashSet<int>();
        for (int i = 0; i + NGram <= theirs.Text.Length; i += 1)
            index.Add(Hash(theirs.Text, i));

        int total = 0, hit = 0;
        for (int i = 0; i + NGram <= mine.Text.Length; i += 1)
        {
            total++;
            if (index.Contains(Hash(mine.Text, i))) hit++;
        }
        return total == 0 ? 0.5 : hit / (double)total;
    }

    /// <summary>
    /// 用字符级锚点拟合 (候选时间 → 基准时间)。返回斜率、截距、锚点数、残差中位数。
    ///
    /// 关键细节：**必须单调匹配**。副歌在歌词里重复三次，如果每个 6-gram 都取"首次出现位置"，
    /// 后两遍副歌就会全部映射到第一遍的时间上 —— 实测《Lemon》因此拟合出斜率 0.577、残差 24 秒，
    /// 然后四个正确的逐字源被一起判成"不可信"。这里给每个 6-gram 存若干出现位置，按顺序取
    /// "最近一次匹配之后"的那个，锚点序列自然单调递增。
    /// </summary>
    public static (double Slope, long Offset, int Pairs, double Residual, double Coverage) Fit(
        LyricDocument candidate, LyricDocument? baseDoc)
    {
        if (baseDoc == null) return (1, 0, 0, 0, 0);
        var mine = Build(candidate);
        var theirs = Build(baseDoc);
        if (mine.Text.Length < NGram * 2 || theirs.Text.Length < NGram) return (1, 0, 0, 0, 0);

        var index = new Dictionary<int, List<int>>(theirs.Text.Length);
        for (int i = 0; i + NGram <= theirs.Text.Length; i++)
        {
            var hash = Hash(theirs.Text, i);
            if (!index.TryGetValue(hash, out var list))
            {
                if (index.Count > 60000) continue;      // 内存上限，超长文本退化成稀疏索引
                index[hash] = list = new List<int>(2);
            }
            if (list.Count < 12) list.Add(i);
        }

        var pairs = new List<(double X, double Y)>(256);
        int step = Math.Max(1, mine.Text.Length / 400);
        int lastBase = -1, matchedChars = 0;
        for (int i = 0; i + NGram <= mine.Text.Length; i += step)
        {
            if (!index.TryGetValue(Hash(mine.Text, i), out var list)) continue;
            int chosen = -1;
            foreach (var j in list)
            {
                if (j <= lastBase) continue;            // 只能往前走，重复段才不会全落到第一遍
                if (string.CompareOrdinal(mine.Text, i, theirs.Text, j, NGram) != 0) continue;
                chosen = j;
                break;
            }
            if (chosen < 0) continue;
            pairs.Add((mine.TimeAt(i), theirs.TimeAt(chosen)));
            lastBase = chosen + NGram / 2;
            matchedChars += step;
        }
        double coverage = mine.Text.Length == 0 ? 0 : matchedChars / (double)mine.Text.Length;
        if (pairs.Count < 6) return (1, 0, pairs.Count, 0, coverage);

        double meanX = pairs.Average(p => p.X);
        double meanY = pairs.Average(p => p.Y);
        double sxy = 0, sxx = 0;
        foreach (var (x, y) in pairs)
        {
            sxy += (x - meanX) * (y - meanY);
            sxx += (x - meanX) * (x - meanX);
        }
        if (sxx <= 1) return (1, 0, pairs.Count, 0, coverage);
        double slope = sxy / sxx;
        if (double.IsNaN(slope) || double.IsInfinity(slope) || slope <= 0)
            return (1, 0, pairs.Count, 0, coverage);

        double offset = meanY - slope * meanX;
        var residuals = pairs.Select(p => Math.Abs(p.Y - (slope * p.X + offset))).OrderBy(r => r).ToList();
        return (slope, (long)Math.Round(offset), pairs.Count, residuals[residuals.Count / 2], coverage);
    }

    private static int Hash(string text, int start)
    {
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < NGram; i++) hash = hash * 31 + text[start + i];
            return hash;
        }
    }

    private static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch)) continue;
            builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }
}
