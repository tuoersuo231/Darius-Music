using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CurrentLyrics.Services;

/// <summary>Apple Music 那边的一首候选：<c>trackId</c> 就是 <c>am-lyrics/&lt;id&gt;.ttml</c> 的文件名。</summary>
public readonly record struct AppleTrack(long TrackId, int DurationMs, string Isrc, string Name, string Artist)
{
    public bool IsValid => TrackId > 0;
}

/// <summary>
/// 用 iTunes 公开搜索接口把「歌名 + 歌手」换成 Apple Music 的 <c>trackId</c>，好去 AMLL 的
/// <c>am-lyrics/</c> 目录取逐字 TTML。**不需要任何 token / 开发者账号**（Apple 的正式 TTML 接口要
/// developer token，这条路绕开了它）。
///
/// 顺带拿到两个免费的身份证据：
/// <list type="bullet">
/// <item><c>trackTimeMillis</c>：和本地音频时长对一下，差 3 秒以上就不是同一版录音 —— 这次的
/// 《心做し》就是被"文字完全一样、录音是 Live 版"坑的。</item>
/// <item><c>isrc</c>：ISRC 相同 = 同一母带，是最硬的判据。</item>
/// </list>
///
/// 结果按网易云 id 缓存到 <c>data\lyrics\&lt;id&gt;.apple</c>，重复播放不联网。
/// </summary>
public static class ItunesSearch
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttp();
    private static readonly Regex SplitArtists = new(@"[&/,、;；]|\bfeat\.|\bft\.", RegexOptions.Compiled);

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

    /// <summary>磁盘上已经解析过的 Apple 身份（不联网）。</summary>
    public static AppleTrack? TryCached(long ncmId)
    {
        if (ncmId <= 0) return null;
        try
        {
            var path = Path.Combine(CacheDir, ncmId + ".apple");
            if (!File.Exists(path)) return null;
            var parts = File.ReadAllText(path).Split('\t');
            if (parts.Length < 2) return null;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ||
                id <= 0) return null;
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration);
            return new AppleTrack(id, duration,
                parts.Length > 2 ? parts[2] : "",
                parts.Length > 3 ? parts[3] : "",
                parts.Length > 4 ? parts[4] : "");
        }
        catch
        {
            return null;
        }
    }

    public static async Task<AppleTrack?> EnsureAsync(long ncmId, string title, string artist,
        int expectedSeconds, TimeSpan? budget = null)
    {
        var cached = TryCached(ncmId);
        if (cached != null) return cached;
        if (title.Trim().Length == 0) return null;

        var work = Task.Run(() => Fetch(ncmId, title, artist, expectedSeconds));
        var finished = await Task.WhenAny(work, Task.Delay(budget ?? TimeSpan.FromSeconds(8)))
            .ConfigureAwait(false);
        if (finished != work) return null;
        return await work.ConfigureAwait(false);
    }

    /// <summary>同步版本。命中就写缓存文件；确认「库里没有」也写一个 0 号记录，别每次都问。</summary>
    public static AppleTrack? Fetch(long ncmId, string title, string artist, int expectedSeconds)
    {
        var candidates = new List<AppleTrack>();
        foreach (var url in SearchUrls(title, artist))
        {
            try
            {
                var text = Http.GetStringAsync(url).GetAwaiter().GetResult();
                ReadResults(text, candidates);
            }
            catch { }
            if (candidates.Count >= 12) break;
        }

        var best = Best(candidates, title, artist, expectedSeconds);
        if (ncmId > 0)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(Path.Combine(CacheDir, ncmId + ".apple"),
                    string.Join("\t", new[]
                    {
                        (best?.TrackId ?? 0).ToString(CultureInfo.InvariantCulture),
                        (best?.DurationMs ?? 0).ToString(CultureInfo.InvariantCulture),
                        Clean(best?.Isrc),
                        Clean(best?.Name),
                        Clean(best?.Artist),
                    }));
            }
            catch { }
        }
        return best;
    }

    private static string Clean(string? value) =>
        (value ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static IEnumerable<string> SearchUrls(string title, string artist)
    {
        var clean = QqLyric.Normalize(title);
        var first = SplitArtists.Split(artist ?? "")
            .Select(part => part.Trim())
            .FirstOrDefault(part => part.Length > 0) ?? "";
        // 日本曲库和欧美曲库是分开的两个 storefront：一首 J-pop 只在 jp 搜得到，一首欧美歌
        // 只在默认（us）搜得到，所以两个都问，结果合并后统一排序。
        var terms = new List<string>();
        if (first.Length > 0) terms.Add(title.Trim() + " " + first);
        terms.Add(title.Trim());
        if (clean.Length > 0 && clean != QqLyric.Normalize(title.Trim())) terms.Add(clean);

        var urls = new List<string>();
        foreach (var term in terms.Distinct())
        {
            var query = Uri.EscapeDataString(term);
            urls.Add("https://itunes.apple.com/search?term=" + query + "&entity=song&limit=15");
            urls.Add("https://itunes.apple.com/search?term=" + query + "&entity=song&limit=15&country=jp");
        }
        return urls.Take(4);
    }

    private static void ReadResults(string json, List<AppleTrack> into)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array) return;
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = Number(item, "trackId");
                if (id <= 0) continue;
                if (into.Any(track => track.TrackId == id)) continue;
                into.Add(new AppleTrack(id, (int)Number(item, "trackTimeMillis"),
                    Text(item, "isrc"), Text(item, "trackName"), Text(item, "artistName")));
            }
        }
        catch { }
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
               long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    /// <summary>
    /// 挑最像同一首的那个：歌名必须对上（归一化后相等，或互相包含），歌手对上加分，
    /// 时长差 3 秒内再加分（差 8 秒以上直接不要 —— 那是另一版录音）。
    /// </summary>
    private static AppleTrack? Best(List<AppleTrack> candidates, string title, string artist, int expectedSeconds)
    {
        var music = QqLyric.Normalize(title);
        if (music.Length == 0) return null;
        var singer = QqLyric.Normalize(SplitArtists.Split(artist ?? "").FirstOrDefault() ?? "");

        AppleTrack? best = null;
        int bestScore = 0;
        foreach (var candidate in candidates)
        {
            var name = QqLyric.Normalize(candidate.Name);
            if (name.Length == 0) continue;
            int score;
            if (name == music) score = 6;
            else if (name.Contains(music, StringComparison.Ordinal) ||
                     music.Contains(name, StringComparison.Ordinal)) score = 3;
            else continue;

            var theirs = QqLyric.Normalize(candidate.Artist);
            if (singer.Length > 0 && theirs.Length > 0 && theirs.Contains(singer, StringComparison.Ordinal))
                score += 2;

            if (expectedSeconds > 0 && candidate.DurationMs > 0)
            {
                var delta = Math.Abs(candidate.DurationMs - expectedSeconds * 1000);
                if (delta <= 3000) score += 3;
                else if (delta <= 8000) score += 1;
                else score -= 6;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return bestScore > 0 ? best : null;
    }
}
