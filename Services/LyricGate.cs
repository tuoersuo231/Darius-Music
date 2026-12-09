using System.Globalization;
using System.IO;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>一份候选逐字歌词的判定结果。<see cref="Reason"/> 是给日志用的短标签。</summary>
public readonly record struct GateReport(bool Ok, string Reason, long SpanMs, long ShiftMs, double Slope,
    int Pairs)
{
    public string Tag => Reason.Length > 0 ? Reason : (Ok ? "ok" : "?");
}

/// <summary>
/// 逐字歌词的**同版本闸门**。所有来源（AMLL / 酷狗 / 腾讯 / LRCLIB / 网易云 yrc）在时间轴被采信之
/// 前都要过这一关。
///
/// 为什么需要它：这一关以前只有「文字像不像」（<see cref="QqLyric.AgreesWith"/>）。可是同一首歌
/// 的不同录音**文字完全一样**——实测《心做し》拿到的是一份「majiko 2017 Live Version」的 KRC，
/// 文字 100% 对得上，时间轴整体往后漂了 9~23 秒，于是屏幕上"有逐字、但和唱的对不上"，
/// 而且没有任何日志能看出问题。文字相似度对这种情况完全失明。
///
/// 现在补上三个与文字无关的**物理**证据：
/// <list type="number">
/// <item><b>跨度</b>：歌词自称唱到第几分几秒。若它比音频本身还长 12 秒以上，这一定不是这一版。</item>
/// <item><b>节奏</b>：拿文字相同的行当锚点做最小二乘，斜率 ≈ 1 才是同一版录音；Live / 重录版
/// 会把整首歌拉长或压短（<see cref="QqLyric.FitTo"/>）。</item>
/// <item><b>偏移</b>：常数偏移超过 8 秒说明对的根本不是同一次起播（另一版的前奏长度不同）。</item>
/// </list>
/// 三条都不靠文字，所以"文字一样但录音不同"这一类错误第一次有了自动拦截。
/// </summary>
public static class LyricGate
{
    /// <summary>歌词允许超出音频末尾多少毫秒（尾奏淡出、最后一句拖长）。</summary>
    public const long SpanSlackMs = 12000;

    /// <summary>常数偏移超过这个数就不认（同一次起播不可能差 8 秒）。</summary>
    public const long ShiftLimitMs = 8000;

    /// <summary>斜率允许范围：0.88~1.14 覆盖"母带重制""单曲版/专辑版差一拍"这类合法差异。</summary>
    public const double TempoLow = 0.88;
    public const double TempoHigh = 1.14;

    /// <summary>全局线性拟合的残差中位数上限：同一版录音 100~200 ms，异版 600 ms 以上。</summary>
    public const double DriftLimitMs = 700;

    /// <summary>
    /// 判定一份候选。**不改动**文档（各来源自己负责对齐），只回答"这份能不能信"。
    /// <paramref name="expectedSeconds"/> 为 0 表示不知道音频时长，此时跳过跨度与偏移判据。
    /// </summary>
    public static GateReport Judge(LyricDocument? doc, LyricDocument? baseDoc, int expectedSeconds)
    {
        if (doc == null || doc.Lines.Count == 0) return new GateReport(false, "none", 0, 0, 1, 0);
        if (!doc.HasWordTiming) return new GateReport(false, "no-words", 0, 0, 1, 0);

        if (!QqLyric.AgreesWith(doc, baseDoc))
            return new GateReport(false, "text", Span(doc), 0, 1, 0);

        long span = Span(doc);
        if (expectedSeconds > 0 && span > expectedSeconds * 1000L + SpanSlackMs)
            return new GateReport(false, "span", span, 0, 1, 0);

        var shift = QqLyric.Estimate(doc, baseDoc);
        var fit = QqLyric.FitTo(doc, baseDoc);

        if (expectedSeconds > 0 && fit.Pairs >= 6 &&
            (fit.Slope < TempoLow || fit.Slope > TempoHigh))
            return new GateReport(false, "tempo", span, shift.Offset, fit.Slope, fit.Pairs);

        // 斜率正常、但残差很大：两条时间轴不是"差一个尺度"，而是"对不齐"（段落顺序不同、
        // 或者基准本身是错的版本）。分段 warp 能把这种差异藏起来，全局拟合藏不住。
        if (fit.Pairs >= 8 && fit.ResidualMs > DriftLimitMs)
            return new GateReport(false, "drift", span, shift.Offset, fit.Slope, fit.Pairs);

        if (expectedSeconds > 0 && shift.Pairs >= 8 && shift.Iqr <= 450 &&
            Math.Abs(shift.Offset) > ShiftLimitMs)
            return new GateReport(false, "shift", span, shift.Offset, fit.Slope, fit.Pairs);

        return new GateReport(true, "ok", span, shift.Offset, fit.Slope, fit.Pairs);
    }

    /// <summary>
    /// 歌词自称唱到的最后一个时间点（毫秒）。
    ///
    /// 单行的时长会被**夹住**：KRC 里最后一行的 duration 字段经常是垃圾（实测《这一生关于你的风景》
    /// 音频 276 秒，KRC 最后一行自称到 401 秒），而它的文字吻合度 0.93、斜率 1.000、残差 0 ms ——
    /// 明明就是同一版录音，却被"跨度"判据当成另一版扔掉（全库 82 个候选栽在这里）。
    /// 一句歌词不可能唱满 30 秒，超出部分一定是脏数据。
    /// </summary>
    public static long Span(LyricDocument doc) => SpanWithin(doc, 0);

    /// <summary>
    /// 同 <see cref="Span"/>，但**忽略音频结束之后 60 秒以外的行**：KRC 偶尔会带一行时间戳
    /// 十几分钟的垃圾行（实测《这一生关于你的风景》算出跨度 5670 秒），那种行既不是歌词，
    /// 也不该影响"这一版录音多长"的判断。
    /// </summary>
    public static long SpanWithin(LyricDocument doc, int durationMs)
    {
        const long maxLineMs = 30000;
        long limit = durationMs > 0 ? durationMs + 60000L : long.MaxValue;
        long span = 0;
        foreach (var line in doc.Lines)
        {
            if (line.StartMs > limit) continue;
            long end = Math.Max(line.EndMs, line.StartMs);
            if (end > line.StartMs + maxLineMs) end = line.StartMs + maxLineMs;
            if (end > span) span = end;
        }
        return span;
    }

    /// <summary>把判定结果写进 <c>lyrics.log</c>：被拒的歌必须能在日志里看到原因和数字，
    /// 否则"这首歌怎么没有逐字"永远只能靠猜。</summary>
    public static void Log(long cloudId, string title, string source, GateReport report, long elapsedMs)
    {
        try
        {
            var line = string.Format(CultureInfo.InvariantCulture,
                "{0:MM-dd HH:mm:ss} gate id={1} '{2}' {3} {4} span={5} shift={6} slope={7:0.000} pairs={8} ({9}ms)",
                DateTime.Now, cloudId, title, source, report.Tag, report.SpanMs, report.ShiftMs,
                report.Slope, report.Pairs, elapsedMs);
            var path = Path.Combine(AppPaths.DataDir, "lyrics.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch { }
    }
}
