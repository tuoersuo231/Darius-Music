using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace CurrentLyrics.Services;

/// <summary>
/// 一行 <c>metadata/raw-lyrics-index.jsonl</c>：一首歌的**全部身份**。AMLL 库里同一份逐字歌词
/// 会按平台 id 复制到 <c>ncm-lyrics/</c>、<c>am-lyrics/</c>、<c>qq-lyrics/</c>、<c>spotify-lyrics/</c>
/// 四个目录，但一个 id 都不匹配的时候（典型的：我们只有网易云 id，库里那份是按 Apple id 建的）
/// 光按 id 拼 URL 就永远 404。索引把「网易云 id / QQ mid / Apple id / Spotify id / ISRC / 歌名 /
/// 歌手」全部串起来，于是**任意一个 id、甚至只有歌名，都能找到那份 TTML**。
/// </summary>
public sealed class AmllEntry
{
    public string Music = "";
    public string Artists = "";
    public string RawFile = "";
    public readonly List<long> NcmIds = new();
    public readonly List<string> QqMids = new();
    public readonly List<long> AppleIds = new();
    public readonly List<string> SpotifyIds = new();
    public readonly List<string> Isrcs = new();

    /// <summary>归一化后的「歌名|歌手」，用于按名字对歌。</summary>
    public string Key => QqLyric.Normalize(Music) + "|" + QqLyric.Normalize(Artists);
}

/// <summary>
/// AMLL TTML 库的检索索引。<c>metadata/raw-lyrics-index.jsonl</c> 只有 1.7 MB / 3500 行，
/// 比拉整个仓库便宜得多，所以整份读进内存，按 id 或名字查都是微秒级。
///
/// 磁盘缓存放在 <c>data\amll\index.jsonl</c>，超过 7 天才重新下载：这个库更新很慢，
/// 每次启动都拉一遍纯属浪费。
/// </summary>
public static class AmllIndex
{
    /// <summary>
    /// 两个镜像，按到达速度排。jsDelivr 实测比 raw.githubusercontent 快三倍左右（同一份 1.7 MB：
    /// 15 s vs 45 s），所以优先它，raw 只当兜底。
    /// </summary>
    private static readonly string[] Urls =
    {
        "https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/metadata/raw-lyrics-index.jsonl",
        "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/main/metadata/raw-lyrics-index.jsonl",
    };
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttp();
    private static readonly object Gate = new();
    private static AmllEntry[] _entries = Array.Empty<AmllEntry>();
    private static Task? _warm;
    private static bool _failed;

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        return client;
    }

    private static string Dir => Path.Combine(AppPaths.DataDir, "amll");
    private static string FilePath => Path.Combine(Dir, "index.jsonl");

    /// <summary>索引已经在内存里（不触发下载）。</summary>
    public static bool Ready
    {
        get { lock (Gate) return _entries.Length > 0; }
    }

    /// <summary>播放开始时不阻塞地预取索引：第一次遇到「按 id 404」时才不用等下载。</summary>
    public static void Warm()
    {
        Get();
    }

    /// <summary>
    /// 拿到索引。命中磁盘缓存就同步返回；没有缓存时**后台**下载，本次返回空表（下一次调用就能用上）。
    /// 这样一首没歌词的歌不会因为下载索引而卡好几秒。
    /// </summary>
    public static IReadOnlyList<AmllEntry> Get()
    {
        lock (Gate)
        {
            if (_entries.Length > 0) return _entries;
        }

        var cached = TryReadCache();
        if (cached != null)
        {
            lock (Gate) _entries = cached;
            _ = RefreshIfStaleAsync();
            return cached;
        }

        StartDownload();
        return Array.Empty<AmllEntry>();
    }

    private static AmllEntry[]? TryReadCache()    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return null;
            var entries = ParseAll(File.ReadAllLines(path));
            return entries.Count > 0 ? entries.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 等索引就绪，最多等 <paramref name="budget"/>。已经就绪立即返回。第一次播放时索引可能还在下载，
    /// 等一小会儿能让"刚装好 app 的第一首歌"也用上按名字查的那条路。
    /// </summary>
    public static async Task WaitAsync(TimeSpan budget)
    {
        if (Ready) return;
        Task? warm;
        lock (Gate) warm = _warm;
        if (warm == null)
        {
            StartDownload();
            lock (Gate) warm = _warm;
        }
        if (warm != null) await Task.WhenAny(warm, Task.Delay(budget)).ConfigureAwait(false);
    }

    private static void StartDownload()
    {
        lock (Gate)
        {
            if (_warm is { IsCompleted: false }) return;
            if (_failed) return;
            _warm = Task.Run(Download);
        }
    }

    private static async Task Download()
    {
        foreach (var url in Urls)
        {
            try
            {
                var text = await Http.GetStringAsync(url).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var entries = ParseAll(text.Split('\n'));
                if (entries.Count == 0) continue;
                try
                {
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(FilePath, text);
                }
                catch { }
                lock (Gate) _entries = entries.ToArray();
                return;
            }
            catch { }
        }
        lock (Gate) _failed = true;
    }

    /// <summary>缓存超过一周就静默重下；失败不管，继续用旧的。</summary>
    private static Task RefreshIfStaleAsync()
    {
        try
        {
            var path = FilePath;
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(7))
                return Task.CompletedTask;
        }
        catch { }
        return Task.Run(Download);
    }

    private static List<AmllEntry> ParseAll(IEnumerable<string> lines)
    {
        var result = new List<AmllEntry>(4096);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var entry = Parse(line);
            if (entry != null) result.Add(entry);
        }
        return result;
    }

    /// <summary>
    /// 一行长这样：<c>{"metadata":[["album",["Idol"]],["artists",["YOASOBI"]],["musicName",["Idol"]],
    /// ["ncmMusicId",["2048982668"]]],"rawLyricFile":"1689089845000-39523898-31c2fa0c.ttml"}</c>。
    /// metadata 是「键 → 字符串数组」的成对数组，直接当字典读。
    /// </summary>
    private static AmllEntry? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("metadata", out var metadata) ||
                metadata.ValueKind != JsonValueKind.Array) return null;

            var entry = new AmllEntry
            {
                RawFile = root.TryGetProperty("rawLyricFile", out var file) &&
                          file.ValueKind == JsonValueKind.String
                    ? file.GetString() ?? ""
                    : "",
            };

            foreach (var pair in metadata.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2) continue;
                var key = pair[0].ValueKind == JsonValueKind.String ? pair[0].GetString() : null;
                if (string.IsNullOrEmpty(key)) continue;
                var values = pair[1];
                if (values.ValueKind != JsonValueKind.Array) continue;

                switch (key)
                {
                    case "musicName":
                        entry.Music = First(values);
                        break;
                    case "artists":
                        entry.Artists = string.Join(" / ", All(values));
                        break;
                    case "ncmMusicId":
                        foreach (var value in All(values))
                            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                                    out var id) && id > 0) entry.NcmIds.Add(id);
                        break;
                    case "appleMusicId":
                        foreach (var value in All(values))
                            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                                    out var id) && id > 0) entry.AppleIds.Add(id);
                        break;
                    case "qqMusicId":
                        foreach (var value in All(values))
                            if (value.Trim().Length > 0) entry.QqMids.Add(value.Trim());
                        break;
                    case "spotifyId":
                        foreach (var value in All(values))
                            if (value.Trim().Length > 0) entry.SpotifyIds.Add(value.Trim());
                        break;
                    case "isrc":
                        foreach (var value in All(values))
                            if (value.Trim().Length > 0) entry.Isrcs.Add(value.Trim());
                        break;
                }
            }

            if (entry.Music.Length == 0 && entry.RawFile.Length == 0) return null;
            return entry;
        }
        catch
        {
            return null;
        }
    }

    private static string First(JsonElement array) => All(array).FirstOrDefault() ?? "";

    private static List<string> All(JsonElement array)
    {
        var list = new List<string>();
        if (array.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in array.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString() ?? "");
        return list;
    }

    // ---------- lookup ----------

    /// <summary>
    /// 这首歌在库里的所有文件，按"最可能是同一版"排序。每个条目展开成它自己的
    /// <c>am-lyrics/</c> / <c>qq-lyrics/</c> / <c>spotify-lyrics/</c> / <c>raw-lyrics/</c> 路径。
    ///
    /// 匹配分四档（越靠前越可信）：
    /// <list type="number">
    /// <item>网易云 id 完全相同 —— 100。</item>
    /// <item>归一化歌名相同 + 歌手对得上 —— 80。</item>
    /// <item>归一化歌名相同、歌手对不上 —— 60（可能是同一首的不同署名，交给打分器裁决）。</item>
    /// <item>歌名互相包含（"娑婆堕骂" vs "娑婆堕骂 -Shabadaba-"）—— 40/25。</item>
    /// </list>
    /// 以前只认"歌名完全相同 + 歌手互相包含"，于是"娑婆堕骂 -Shabadaba-"、"(Prod. Vaundy)"
    /// 这类带尾巴的标题整批漏掉，明明库里有也取不到。放宽是安全的：候选取回来还要过打分器，
    /// 错的会被文字/时长/节奏三条判据挡掉。
    /// </summary>
    public static IEnumerable<string> TtmlPaths(long ncmId, string title, string artist)
    {
        var entries = Get();
        if (entries.Count == 0) return Array.Empty<string>();

        var music = QqLyric.Normalize(title);
        var singer = QqLyric.Normalize(artist);
        var ranked = new List<(int Rank, int Order, AmllEntry Entry)>(4);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            int rank = 0;
            if (ncmId > 0 && entry.NcmIds.Contains(ncmId))
            {
                rank = 100;
            }
            else
            {
                if (music.Length < 2) continue;
                var name = QqLyric.Normalize(entry.Music);
                if (name.Length == 0) continue;
                bool exact = name == music;
                bool contains = !exact && music.Length >= 3 && name.Length >= 3 &&
                                (name.Contains(music, StringComparison.Ordinal) ||
                                 music.Contains(name, StringComparison.Ordinal));
                if (!exact && !contains) continue;
                bool artistOk = ArtistMatches(entry.Artists, singer);
                rank = exact && artistOk ? 80
                    : exact ? 60
                    : artistOk ? 40
                    : 25;
            }
            ranked.Add((rank, i, entry));
        }

        var paths = new List<string>(12);
        foreach (var item in ranked.OrderByDescending(r => r.Rank).ThenBy(r => r.Order).Take(6))
        {
            var entry = item.Entry;
            foreach (var id in entry.AppleIds)
                Add(paths, "am-lyrics/" + id.ToString(CultureInfo.InvariantCulture) + ".ttml");
            foreach (var mid in entry.QqMids)
                Add(paths, "qq-lyrics/" + mid + ".ttml");
            foreach (var id in entry.SpotifyIds)
                Add(paths, "spotify-lyrics/" + id + ".ttml");
            if (entry.RawFile.Length > 0) Add(paths, "raw-lyrics/" + entry.RawFile);
        }
        return paths;
    }

    private static bool ArtistMatches(string theirs, string singer)
    {
        if (singer.Length == 0) return false;
        var normalized = QqLyric.Normalize(theirs);
        if (normalized.Length == 0) return false;
        if (normalized.Contains(singer, StringComparison.Ordinal)) return true;
        if (singer.Contains(normalized, StringComparison.Ordinal)) return true;
        // "A / B / C" 这种多歌手串：任一段对上就算。
        foreach (var part in theirs.Split('/', '&', ',', '、', ';'))
        {
            var piece = QqLyric.Normalize(part);
            if (piece.Length >= 2 &&
                (piece.Contains(singer, StringComparison.Ordinal) ||
                 singer.Contains(piece, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    /// <summary>这首歌在库里登记过的 ISRC：拿到就等于确认了「同一母带」，比时长可靠。</summary>
    public static IReadOnlyList<string> Isrcs(long ncmId)
    {
        if (ncmId <= 0) return Array.Empty<string>();
        foreach (var entry in Get())
            if (entry.NcmIds.Contains(ncmId) && entry.Isrcs.Count > 0) return entry.Isrcs;
        return Array.Empty<string>();
    }

    /// <summary>库里有几首歌（QA 用：索引到底加载成功没有）。</summary>
    public static int Count => Get().Count;

    private static void Add(List<string> paths, string path)
    {
        if (!paths.Contains(path)) paths.Add(path);
    }
}
