using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace CurrentLyrics.Services;

/// <summary>
/// 选源决策的落地记录 + 每曲手动指定出口。
///
/// 以前"这首歌为什么没有逐字"只能靠猜：日志里只有 <c>-> none (1234ms)</c>，既没有候选表，
/// 也没有分数和否决原因。现在每首歌的候选、各项分数、硬否决理由、最终选择和音频指纹都写进
/// <c>data\lyrics\decision\&lt;id&gt;.json</c>，可以事后回放，也可以拿来调权重。
///
/// 另外提供一个人工出口：<c>data\lyrics\override\&lt;id&gt;.txt</c> 里写 <c>kugou</c> /
/// <c>amll</c> / <c>off</c>，就能逐曲强制。算法判不了的极少数情况（官方同时给了两版逐字、
/// 或者用户就是想用某一家的）全靠它。
/// </summary>
public static class LyricDecisionStore
{
    private static string Dir => Path.Combine(AppPaths.DataDir, "lyrics", "decision");
    private static string OverrideDir => Path.Combine(AppPaths.DataDir, "lyrics", "override");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>读人工指定。返回空串表示没指定。</summary>
    public static string ReadOverride(long cloudId)
    {
        if (cloudId <= 0) return "";
        try
        {
            var path = Path.Combine(OverrideDir, cloudId.ToString(CultureInfo.InvariantCulture) + ".txt");
            if (!File.Exists(path)) return "";
            var text = File.ReadAllText(path).Trim().ToLowerInvariant();
            foreach (var line in text.Split('\n'))
            {
                var token = line.Trim();
                if (token.Length == 0 || token.StartsWith('#')) continue;
                return token;
            }
        }
        catch { }
        return "";
    }

    public static void Save(long cloudId, string title, LyricDecision decision)
    {
        if (cloudId <= 0) return;
        try
        {
            Directory.CreateDirectory(Dir);
            var payload = new Stored
            {
                Id = cloudId,
                Title = title,
                At = decision.At,
                Winner = decision.Winner?.Source ?? "",
                Confidence = decision.Confidence,
                Reason = decision.Reason,
                BaseTrusted = decision.BaseTrusted,
                BasePresent = decision.BasePresent,
                AudioUsed = decision.AudioUsed,
                DurationMs = decision.DurationMs,
                Fingerprint = decision.Fingerprint,
                Candidates = decision.All.Select(c => new StoredCandidate
                {
                    Source = c.Source,
                    Total = Math.Round(c.Total, 4),
                    Text = Math.Round(c.Text, 4),
                    Timing = Math.Round(c.Timing, 4),
                    Identity = Math.Round(c.Identity, 4),
                    Audio = Math.Round(c.Audio, 4),
                    Consensus = Math.Round(c.Consensus, 4),
                    Prior = Math.Round(c.Prior, 4),
                    Reject = c.Reject,
                    SpanMs = c.SpanMs,
                    ShiftMs = c.ShiftMs,
                    Slope = Math.Round(c.Slope, 4),
                    ResidualMs = Math.Round(c.ResidualMs, 1),
                    Pairs = c.Pairs,
                    AudioHit = Math.Round(c.AudioResult.Hit, 3),
                    Lines = c.Doc.Lines.Count,
                    WordLines = c.Doc.Lines.Count(l => l.HasWordTiming),
                }).ToList(),
            };
            File.WriteAllText(Path.Combine(Dir, cloudId.ToString(CultureInfo.InvariantCulture) + ".json"),
                JsonSerializer.Serialize(payload, Options));
        }
        catch { }
    }

    private sealed class Stored
    {
        public long Id { get; set; }
        public string Title { get; set; } = "";
        public DateTime At { get; set; }
        public string Winner { get; set; } = "";
        public double Confidence { get; set; }
        public string Reason { get; set; } = "";
        public bool BaseTrusted { get; set; }
        public bool BasePresent { get; set; }
        public bool AudioUsed { get; set; }
        public int DurationMs { get; set; }
        public string Fingerprint { get; set; } = "";
        public List<StoredCandidate> Candidates { get; set; } = new();
    }

    private sealed class StoredCandidate
    {
        public string Source { get; set; } = "";
        public double Total { get; set; }
        public double Text { get; set; }
        public double Timing { get; set; }
        public double Identity { get; set; }
        public double Audio { get; set; }
        public double Consensus { get; set; }
        public double Prior { get; set; }
        public string Reject { get; set; } = "";
        public long SpanMs { get; set; }
        public long ShiftMs { get; set; }
        public double Slope { get; set; }
        public double ResidualMs { get; set; }
        public int Pairs { get; set; }
        public double AudioHit { get; set; }
        public int Lines { get; set; }
        public int WordLines { get; set; }
    }
}
