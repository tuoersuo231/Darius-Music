using System.Globalization;
using System.Text;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>候选池里的一个候选：一份歌词 + 它的原始载荷 + 各项证据。</summary>
public sealed class LyricCandidate
{
    public string Source = "";
    public LyricDocument Doc = new();
    public string Raw = "";

    /// <summary>这份候选从哪来（AMLL 的相对路径、QQ 的 mid 等），写缓存时要用。</summary>
    public string Origin = "";

    /// <summary>硬否决原因（空 = 没被否决）。</summary>
    public string Reject = "";

    public double Text = 0.5;        // 与基准的文字吻合度
    public double Timing = 0.5;      // 与基准的时间轴吻合度（全局线性拟合）
    public double Identity = 0.5;    // 时长吻合度（另一条与文字无关的身份证据）
    public double Audio = 0.5;       // 起音吻合度（只在仲裁时计算）
    public double Prior = 0.5;       // 来源先验（只做平局裁决）
    public double Consensus;         // 与其它独立来源的一致性加成

    public double Total;

    public long SpanMs;
    public long ShiftMs;
    public double Slope = 1;
    public double ResidualMs;
    public int Pairs;
    public AudioEvidence.Result AudioResult = AudioEvidence.Result.None;

    public bool Usable => Reject.Length == 0 && Doc.HasWordTiming;
}

/// <summary>一次选源的全部依据。写进 <c>data\lyrics\decision\&lt;id&gt;.json</c>，可回放。</summary>
public sealed class LyricDecision
{
    public List<LyricCandidate> All = new();
    public LyricCandidate? Winner;
    public double Confidence;
    public string Reason = "";
    public bool BaseTrusted;
    public bool BasePresent;
    public bool AudioUsed;
    public bool NeedsAudio;
    public int DurationMs;
    public string Fingerprint = "";
    public DateTime At = DateTime.Now;

    public string Scoreboard()
    {
        var builder = new StringBuilder();
        foreach (var c in All.OrderByDescending(c => c.Total))
            builder.Append(CultureInfo.InvariantCulture,
                $"{c.Source}:{c.Total:0.00}(t{c.Text:0.00} r{c.Timing:0.00} d{c.Identity:0.00} " +
                $"a{c.Audio:0.00} c{c.Consensus:0.00}){(c.Reject.Length > 0 ? " REJECT=" + c.Reject : "")} ");
        return builder.ToString().TrimEnd();
    }
}

/// <summary>
/// 选源打分器 —— 把原来"第一个命中的就是答案"换成"全部候选一起打分，够了才用"。
///
/// 三条设计原则：
/// <list type="number">
/// <item><b>基准只是候选之一，不是真理。</b><see cref="LyricDecision.BaseTrusted"/> 为假时，
/// 时间轴相关的判据全部降级成中性，改由音频和来源间共识决定 —— 否则网易云挂了个错版本，
/// 会把所有正确的逐字源一起否掉。</item>
/// <item><b>打分而不是阈值。</b>每个候选得到 0~1 的分数，选出最优；<b>分数不够高、或者
/// 与第二名差距太小，就不选</b>，退回行级动画。选错比不选更糟。</item>
/// <item><b>独立来源互证。</b>两个素不相识的源（酷狗 KRC 与腾讯 QRC）如果时间轴高度一致，
/// 那几乎不可能是巧合 —— 这是不用碰音频就能拿到的强证据。</item>
/// </list>
/// </summary>
public static class LyricScorer
{
    /// <summary>低于这个分数就不上屏（宁可均分）。</summary>
    public const double Floor = 0.62;

    /// <summary>与第二名差距小于这个值、且本身不够碾压（<see cref="Sure"/>）时，认为没把握。</summary>
    public const double Margin = 0.08;

    /// <summary>超过这个分数就是"碾压式胜利"，不再要求与第二名拉开距离。</summary>
    public const double Sure = 0.86;

    private const long SpanSlackMs = 12000;

    /// <summary>两个候选的音频显著性差距要达到这个值才认为"判得出谁对"（实测同一份歌词错位
    /// 与对的差值约 0.4~0.8，所以门槛不能低于 0.6）。</summary>
    public const double AudioGap = 0.6;

    /// <summary>
    /// 打分并选择。<paramref name="audio"/> 为空表示还没算音频证据：此时若结论不够硬，
    /// 返回的 <see cref="LyricDecision.NeedsAudio"/> 为真，调用方可以再取一次音频重算。
    /// </summary>
    public static LyricDecision Choose(List<LyricCandidate> pool, LyricDocument? baseDoc, int durationMs,
        AudioFacts? audio)
    {
        var decision = new LyricDecision
        {
            DurationMs = durationMs,
            BasePresent = baseDoc is { Lines.Count: > 0 },
            AudioUsed = audio is { HasEnvelope: true },
            Fingerprint = audio?.Fingerprint ?? "",
        };
        decision.All.AddRange(pool);
        if (pool.Count == 0)
        {
            decision.Reason = "no-candidates";
            return decision;
        }

        // 1) 硬否决：没有词级时间；歌词比整首音频还长。
        foreach (var candidate in pool)
        {
            candidate.SpanMs = LyricGate.SpanWithin(candidate.Doc, durationMs);
            if (!candidate.Doc.HasWordTiming)
            {
                candidate.Reject = "no-words";
                continue;
            }
            if (durationMs > 0 && candidate.SpanMs > durationMs + SpanSlackMs)
                candidate.Reject = "span";
        }

        // 2) 与基准的文字/时间关系。
        foreach (var candidate in pool)
        {
            if (baseDoc is not { Lines.Count: >= 8 }) continue;
            var fit = QqLyric.FitTo(candidate.Doc, baseDoc);
            candidate.Slope = fit.Slope;
            candidate.ShiftMs = fit.Offset;
            candidate.Pairs = fit.Pairs;
            candidate.ResidualMs = fit.ResidualMs;
            candidate.Text = TextScore(candidate.Doc, baseDoc);
        }
        if (baseDoc == null)
            foreach (var candidate in pool) candidate.Text = 0.5;

        // 3) 基准可信吗？—— 这一步决定了要不要相信"时间轴判据"。
        decision.BaseTrusted = baseDoc is { Lines.Count: >= 8 } &&
                               (baseDoc.HasWordTiming || AgreesWithAnyCandidate(pool, baseDoc));

        foreach (var candidate in pool)
        {
            candidate.Identity = DurationScore(candidate.SpanMs, durationMs);
            candidate.Prior = Prior(candidate.Source, baseDoc);
            candidate.Timing = decision.BaseTrusted ? TimingScore(candidate) : 0.5;
        }

        // 4) 独立来源互证。
        ApplyConsensus(pool);

        // 5) 音频证据（可选）。
        //
        // 实测结论（5 首真歌，见 --audio-lyric-test）：把同一份歌词整体平移 30 秒后，行首与起音
        // 的吻合度只下降一点点（z 从 2.1~2.9 掉到 1.5~2.4，还有一例反转）。这条判据**不足以单独
        // 否决**一个候选 —— 流行歌里的鼓和贝斯本来就密，行首总能碰上某个能量跃变。
        //
        // 所以它只在**候选之间比较**时才用：两个候选对同一段音频，谁的对齐尖峰明显更高就加分，
        // 差距不够大就全体记中性。宁可不判，也不要拿一条弱判据去否掉一份正确的歌词。
        if (audio is { HasEnvelope: true })
        {
            var scored = new List<(LyricCandidate Candidate, double Z)>();
            foreach (var candidate in pool)
            {
                if (candidate.Reject.Length > 0) continue;
                var result = AudioEvidence.Score(candidate.Doc, audio.Onsets);
                candidate.AudioResult = result;
                scored.Add((candidate, result.Z));
            }

            var ordered = scored.OrderByDescending(s => s.Z).ToList();
            double top = ordered.Count > 0 ? ordered[0].Z : 0;
            double second = ordered.Count > 1 ? ordered[1].Z : 0;
            bool decisive = ordered.Count > 1 && top - second >= AudioGap;

            foreach (var (candidate, z) in ordered)
            {
                double normalized = Math.Clamp((z - 1.5) / 3.5, 0, 1);
                if (!decisive)
                {
                    candidate.Audio = 0.5;                  // 判不出来 → 中性，不影响结论
                    continue;
                }
                candidate.Audio = candidate == ordered[0].Candidate
                    ? Math.Max(0.5, normalized)
                    : Math.Min(0.5, normalized * 0.5);
            }
        }

        // 6) 加权总分。
        foreach (var candidate in pool)
            candidate.Total = candidate.Reject.Length > 0
                ? 0
                : 0.35 * candidate.Text
                  + 0.25 * candidate.Timing
                  + 0.20 * candidate.Identity
                  + 0.15 * candidate.Audio
                  + 0.05 * candidate.Prior
                  + candidate.Consensus;

        var ranked = pool.Where(c => c.Reject.Length == 0).OrderByDescending(c => c.Total).ToList();
        if (ranked.Count == 0)
        {
            decision.Reason = "all-rejected";
            return decision;
        }

        var best = ranked[0];
        var runnerUp = ranked.Count > 1 ? ranked[1] : null;
        double gap = runnerUp == null ? 1 : best.Total - runnerUp.Total;

        bool confident = best.Total >= Floor && (best.Total >= Sure || gap >= Margin);
        decision.Confidence = best.Total;

        if (!confident)
        {
            // 还有没用的证据 → 让调用方去取音频再判一次。
            decision.NeedsAudio = audio is not { HasEnvelope: true };
            decision.Reason = confident ? "" : (decision.NeedsAudio ? "needs-audio" : "low-confidence");
            return decision;
        }

        decision.Winner = best;
        decision.Reason = runnerUp == null ? "single" : $"win-by-{gap:0.00}";
        return decision;
    }

    // ---------- 特征 ----------

    private static double TextScore(LyricDocument doc, LyricDocument baseDoc)
    {
        // 三个口径取最大：整行重合（断句相同才高）、二字组覆盖（容忍断句差异）、
        // 六字窗口覆盖（最稳，与断句完全无关）。
        double overlap = QqLyric.LineOverlap(doc, baseDoc);
        double bigram = QqLyric.BigramCoverage(doc, baseDoc);
        double grams = TextTimeline.Coverage(doc, baseDoc);
        double best = Math.Max(Math.Max(overlap < 0 ? 0 : overlap, bigram), grams);
        return Math.Clamp(best, 0, 1);
    }

    /// <summary>
    /// 歌词跨度与真实时长的吻合度。
    ///
    /// 以前用"差 12 秒就归零"的绝对差：绝大多数歌的歌词在最后一句唱完就结束，音频后面还有
    /// 十几秒尾奏/淡出，于是**每一首正常歌都被判成"时长对不上"**（实测《Lemon》Identity=0，
    /// 直接把四个正确源一起压到及格线以下）。现在改成按"缺了整首歌的多大比例"来罚。
    /// </summary>
    private static double DurationScore(long spanMs, int durationMs)
    {
        if (durationMs <= 0 || spanMs <= 0) return 0.5;
        if (spanMs > durationMs + SpanSlackMs) return 0;          // 歌词比音频还长：另一版
        double missing = durationMs - spanMs;
        if (missing <= 8000) return 1.0;                          // 正常尾奏
        return Math.Clamp(1 - missing / (durationMs * 0.5), 0, 1);
    }

    /// <summary>与基准的时间轴吻合度：残差为主，斜率偏离为辅。</summary>
    private static double TimingScore(LyricCandidate candidate)
    {
        if (candidate.Pairs < 8) return 0.5;
        double residual = candidate.ResidualMs;
        double score = residual <= 200 ? 1.0
            : residual <= 350 ? 0.85
            : residual <= 500 ? 0.6
            : residual <= 700 ? 0.35
            : 0.1;
        double slopeError = Math.Abs(candidate.Slope - 1);
        score -= Math.Clamp(slopeError * 4, 0, 0.5);
        if (Math.Abs(candidate.ShiftMs) > 8000) score -= 0.3;
        return Math.Clamp(score, 0, 1);
    }

    private static double Prior(string source, LyricDocument? baseDoc) =>
        source switch
        {
            "amll" => 0.90,
            "kugou" => 0.70,
            "qq" => 0.60,
            "lrclib" => 0.50,
            _ => 0.50,
        };

    /// <summary>有没有候选和基准对得上（文字 + 时间都通）。对得上就说明基准这一版没错。</summary>
    private static bool AgreesWithAnyCandidate(List<LyricCandidate> pool, LyricDocument baseDoc)
    {
        foreach (var candidate in pool)
        {
            if (!candidate.Doc.HasWordTiming) continue;
            if (candidate.Pairs < 8) continue;
            if (candidate.ResidualMs <= 350 && Math.Abs(candidate.Slope - 1) <= 0.05) return true;
        }
        return false;
    }

    /// <summary>
    /// 两个独立来源互相印证：残差小、斜率≈1、锚点足够多。给双方都加分（有上限），
    /// 因为"两个素不相识的源同时图谋编造同一个时间轴"的概率可以忽略。
    /// </summary>
    private static void ApplyConsensus(List<LyricCandidate> pool)
    {
        var usable = pool.Where(c => c.Doc.HasWordTiming).ToList();
        for (int i = 0; i < usable.Count; i++)
        {
            for (int j = i + 1; j < usable.Count; j++)
            {
                var fit = QqLyric.FitTo(usable[i].Doc, usable[j].Doc);
                if (fit.Pairs < 8) continue;
                if (fit.ResidualMs > 300 || Math.Abs(fit.Slope - 1) > 0.04) continue;
                usable[i].Consensus = Math.Min(0.15, usable[i].Consensus + 0.10);
                usable[j].Consensus = Math.Min(0.15, usable[j].Consensus + 0.10);
            }
        }
    }

    // ---------- 基准修正 ----------

    /// <summary>
    /// 网易云基准是错的版本时，用它自己上不了屏 —— 但逐字源是对的。
    /// 这时把基准的**行时间**按逐字源重排一遍（文字相同的行直接取逐字源的时间，其余按邻居插值），
    /// 于是译文/罗马音也跟着落回正确位置。返回被重排的行数。
    /// </summary>
    public static int RepairBase(LyricDocument baseDoc, LyricDocument winner)
    {
        if (baseDoc.Lines.Count == 0 || winner.Lines.Count == 0) return 0;

        var byText = new Dictionary<string, LyricLine>(StringComparer.Ordinal);
        foreach (var line in winner.Lines)
        {
            var key = Key(line.Text);
            if (key.Length >= 4) byText.TryAdd(key, line);
        }

        int matched = 0;
        var anchors = new List<int>();
        for (int i = 0; i < baseDoc.Lines.Count; i++)
        {
            var key = Key(baseDoc.Lines[i].Text);
            if (key.Length < 4 || !byText.TryGetValue(key, out var twin)) continue;
            baseDoc.Lines[i].StartMs = twin.StartMs;
            baseDoc.Lines[i].EndMs = twin.EndMs > twin.StartMs ? twin.EndMs : twin.StartMs;
            anchors.Add(i);
            matched++;
        }
        if (matched < 4) return matched;

        // 没对上的行：夹在最近两个锚点之间按比例插值，两端按斜率外推。
        for (int i = 0; i < baseDoc.Lines.Count; i++)
        {
            if (anchors.Contains(i)) continue;
            int previous = anchors.LastOrDefault(a => a < i, -1);
            int next = anchors.FirstOrDefault(a => a > i, -1);
            if (previous >= 0 && next >= 0)
            {
                long from = baseDoc.Lines[previous].StartMs;
                long to = baseDoc.Lines[next].StartMs;
                double ratio = (i - previous) / (double)(next - previous);
                baseDoc.Lines[i].StartMs = (long)(from + (to - from) * ratio);
            }
            else if (previous >= 0)
            {
                baseDoc.Lines[i].StartMs = baseDoc.Lines[previous].StartMs + 1000L * (i - previous);
            }
            else if (next >= 0)
            {
                baseDoc.Lines[i].StartMs = Math.Max(0, baseDoc.Lines[next].StartMs - 1000L * (next - i));
            }
        }
        foreach (var line in baseDoc.Lines)
            if (line.EndMs <= line.StartMs) line.EndMs = line.StartMs;
        baseDoc.Lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return matched;
    }

    private static string Key(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch) && !char.IsSymbol(ch))
                builder.Append(ch);
        return builder.ToString();
    }
}
