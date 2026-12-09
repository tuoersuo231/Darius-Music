using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// 一首歌的单独频谱配置。存的是一份**完整快照**（不是相对全局的增量），
/// 所以改全局不会动到已经单独配好的歌；存档时顺手记下歌名歌手，文件被删了列表里也还能显示。
/// </summary>
public sealed class PerSongSpectrum
{
    /// <summary>
    /// 这首歌要不要用自己这套。true = 用 <see cref="Settings"/>；false = 跟着全局（配置留着不删，
    /// 再打开就恢复它自己那份）。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>存档时的歌名（文件可能已经不在磁盘上，界面上还要显示它）。</summary>
    public string Name { get; set; } = "";

    /// <summary>存档时的歌手。</summary>
    public string Artist { get; set; } = "";

    /// <summary>最后一次改动时间（本地时间，ISO 8601）。只用于排查，不参与任何判断。</summary>
    public string UpdatedAt { get; set; } = "";

    /// <summary>这套参数的完整快照。里面自带的 <c>Enabled</c> 不作数（用外层的那个）。</summary>
    public SpectrumSettings? Settings { get; set; } = new();
}

/// <summary>
/// 逐曲频谱配置，存在独立的 <c>data\spectrum-per-song.json</c>。
/// 键是 <see cref="Song.Key"/>（<c>local:&lt;完整路径&gt;</c>），和歌词偏移用的是同一套身份。
/// </summary>
public static class PerSongSpectrumStore
{
    /// <summary>每个歌单的「失效歌曲」副标题下最多列这么多条（再多也没人看，而且都是同一种操作）。</summary>
    public const int MissingPerPlaylist = 10;

    private const string LocalPrefix = "local:";

    /// <summary>JSON 根。带 version 是为了以后改结构时能认出来。</summary>
    private sealed class Root
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, PerSongSpectrum> Songs { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // 中文歌名别写成 \uXXXX：这份文件用户可能自己打开看。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, PerSongSpectrum> Entries =
        new(StringComparer.OrdinalIgnoreCase);

    public static string FilePath => Path.Combine(AppPaths.DataDir, "spectrum-per-song.json");

    /// <summary>存了多少首歌的单独配置（不管开着还是关着）。</summary>
    public static int Count => Entries.Count;

    /// <summary>其中开着「启用」的有多少首。</summary>
    public static int EnabledCount
    {
        get
        {
            int count = 0;
            foreach (var entry in Entries.Values) if (entry.Enabled) count++;
            return count;
        }
    }

    public static string KeyFor(string path) => LocalPrefix + path;

    /// <summary>键 → 路径；不是本地歌的键返回空串。</summary>
    public static string PathForKey(string? key) =>
        key != null && key.StartsWith(LocalPrefix, StringComparison.OrdinalIgnoreCase)
            ? key[LocalPrefix.Length..]
            : "";

    /// <summary>这条配置对应的文件还在不在。在线歌（netease:）没有本地文件，不算"失效"。</summary>
    public static bool IsMissing(string? key)
    {
        if (key == null) return true;
        if (key.StartsWith("netease:", StringComparison.OrdinalIgnoreCase)) return false;
        var path = PathForKey(key);
        if (path.Length == 0) return true;
        try { return !File.Exists(path); } catch { return true; }
    }

    public static void Load()
    {
        Entries.Clear();
        try
        {
            if (!File.Exists(FilePath)) return;
            var root = JsonSerializer.Deserialize<Root>(File.ReadAllText(FilePath), Json);
            if (root?.Songs == null) return;
            foreach (var pair in root.Songs)
            {
                var entry = Sanitize(pair.Value);
                if (entry != null) Entries[pair.Key] = entry;
            }
        }
        catch { }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var root = new Root { Version = 1, Songs = new Dictionary<string, PerSongSpectrum>(Entries) };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(root, Json), new UTF8Encoding(false));
        }
        catch { }
    }

    public static PerSongSpectrum? Get(string? key) =>
        key != null && Entries.TryGetValue(key, out var entry) ? entry : null;

    /// <summary>这首歌的单独配置。键就是 <see cref="Song.Key"/> ——
    /// 本地是 <c>local:路径</c>，在线是 <c>netease:ID</c>，两边都认。
    /// （以前这里把在线歌一律判成 null，于是界面上给它打开开关、写进文件，下次读又是关的，
    /// 表现就是"点了没反应"。）</summary>
    public static PerSongSpectrum? Get(Song? song) => song != null ? Get(song.Key) : null;

    public static bool Has(Song? song) => Get(song) != null;

    /// <summary>
    /// 取这首歌的配置条目，没有就建一份。
    /// 初值 = **此刻正在生效的那份**（也就是全局）的深拷贝 —— 视觉零跳变，之后全局再变也不影响它。
    /// 建出来默认是关着的，调用方要把 <see cref="PerSongSpectrum.Enabled"/> 打开才是"用上了"。
    /// </summary>
    public static PerSongSpectrum Ensure(Song song)
    {
        if (Get(song) is { } found) return found;

        SpectrumSettings snapshot;
        try { snapshot = SpectrumOptions.Resolve(song).Clone(); }
        catch { snapshot = new SpectrumSettings(); }
        snapshot.Enabled = false;   // 快照里的这个字段不作数，开关在外层
        snapshot.RecentColors = new List<string>();   // 调色板是公共的，不往每首歌里存一份

        var entry = new PerSongSpectrum
        {
            Enabled = false,
            Name = song.DisplayTitle,
            Artist = song.Artist ?? "",
            Settings = snapshot,
        };
        Entries[song.Key] = entry;
        return entry;
    }

    public static void Remove(Song? song)
    {
        if (song == null) return;
        Entries.Remove(song.Key);
    }

    /// <summary>这首歌单独配的这套参数（只读用；没配过返回 null）。</summary>
    public static SpectrumSettings? Snapshot(Song? song)
    {
        var entry = Get(song);
        return entry?.Settings;
    }

    /// <summary>写档：夹一遍脏值、记时间。</summary>
    public static void Touch(PerSongSpectrum entry)
    {
        try { entry.UpdatedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"); } catch { }
    }

    /// <summary>把一首歌的配置恢复成"没配过"之外的最安全状态：脏值夹掉，快照里的开关字段清掉。</summary>
    private static PerSongSpectrum? Sanitize(PerSongSpectrum? entry)
    {
        if (entry == null) return null;
        entry.Settings = entry.Settings?.Sanitized() ?? new SpectrumSettings();
        entry.Settings.Enabled = false;
        entry.Settings.OwnAudioOnly = true;
        // 调色板只存在全局那份里（这里清空，运行时会从全局借过来）。
        entry.Settings.RecentColors = new List<string>();
        entry.Name ??= "";
        entry.Artist ??= "";
        return entry;
    }
}
