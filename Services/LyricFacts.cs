using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// 「这首歌正在播的这一版录音」的**硬事实**：真实时长，以及（按需）一份起音包络。
///
/// 为什么单独一层：整条歌词链原来的所有判据都是从**别的歌词**推出来的 —— 文字像不像、
/// 斜率对不对、时长差多少。可 `<see cref="Song.Duration"/>` 自己就不可靠（标签缺失时读作 0，
/// 注释里写着"直到媒体管线填上"），拿它当判据等于用错的尺子量对的布。
///
/// 这一层只做两件事，都是直接量音频：
/// <list type="number">
/// <item><b>时长</b>：读媒体头（不解码），几百微秒，随时可以调。</item>
/// <item><b>起音包络</b>：整段解码 → 人声带能量 → 相邻帧差分。贵（1~2 秒，在线歌还要先下载），
/// 所以只在<b>仲裁</b>时才取，结果按音频指纹缓存。</item>
/// </list>
/// </summary>
public sealed class AudioFacts
{
    /// <summary>包络的时间分辨率（毫秒/帧）。10 ms 足够定位到"这一句是在这里开口的"。</summary>
    public const int HopMs = 10;

    /// <summary>音频足够长、包络算出来了。</summary>
    public bool HasEnvelope;

    public string Fingerprint = "";

    /// <summary>真实时长（毫秒）。0 = 读不出来，此时所有基于时长的判据自动降级。</summary>
    public int DurationMs;

    /// <summary>起音强度，每 <see cref="HopMs"/> 一帧，已归一化到均值≈1。</summary>
    public float[] Onsets = Array.Empty<float>();

    /// <summary>人声带（300–3400 Hz）能量 RMS，每 <see cref="HopMs"/> 一帧，保持原始量级。
    /// <see cref="AudioEvidence.LineContrast"/> 用的就是它。</summary>
    public float[] Energy = Array.Empty<float>();

    public static AudioFacts DurationOnly(int durationMs, string fingerprint) => new()
    {
        DurationMs = durationMs,
        Fingerprint = fingerprint,
    };
}

/// <summary>取音频事实，带磁盘缓存。见 <see cref="AudioFacts"/>。</summary>
public static class LyricFacts
{
    private static readonly ConcurrentDictionary<string, AudioFacts> Memo = new();
    private static readonly ConcurrentDictionary<string, byte> Running = new();

    /// <summary>播放器注入的取流函数（走它自己那套 LX 脚本 / 网易云直链）。仲裁需要音频。</summary>
    public static Func<Song, string?>? StreamResolver;

    private static string CacheDir => Path.Combine(AppPaths.DataDir, "lyricaudio");

    /// <summary>取音频时的音质退避顺序：从最好拿的开始，原设置放最后（用户可能选了无损）。</summary>
    private static IEnumerable<string> QualityLadder(string preferred)
    {
        yield return "standard";
        yield return "higher";
        if (!string.IsNullOrEmpty(preferred)) yield return preferred;
    }

    /// <summary>
    /// 音频指纹：文件路径 + 大小 + 修改时间（本地），或 网易云 id + 音质（在线）。
    /// 换文件、换音质、重新下载都会变 —— 决策缓存靠它失效，而不是靠"过了几天"。
    /// </summary>
    public static string Fingerprint(Song song, string quality)
    {
        if (song.Source != SongSource.Local)
            return "n" + song.NeteaseId.ToString(CultureInfo.InvariantCulture) + "-" + (quality ?? "");
        try
        {
            var info = new FileInfo(song.Path);
            if (!info.Exists) return "missing";
            var raw = info.FullName + "|" + info.Length.ToString(CultureInfo.InvariantCulture) + "|" +
                      info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            using var sha = SHA1.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
            return "l" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }
        catch
        {
            return "l?" + (song.Path ?? "");
        }
    }

    /// <summary>
    /// 真实时长：本地文件读媒体头，在线歌用网易云元数据（那一份和 id 对应，通常准）。
    /// 读不出来返回 0 —— 调用方必须把 0 当成"这条判据不可用"，而不是"时长为 0 秒"。
    /// </summary>
    public static int RealDurationMs(Song song)
    {
        if (song.Source == SongSource.Local && !string.IsNullOrEmpty(song.Path) && File.Exists(song.Path))
        {
            var seconds = AudioDecode.DurationSeconds(song.Path);
            if (seconds > 1) return (int)Math.Round(seconds * 1000);
        }
        return (int)Math.Round(song.Duration.TotalSeconds * 1000);
    }

    /// <summary>只取时长，不碰音频数据。</summary>
    public static AudioFacts Probe(Song song, string quality) =>
        AudioFacts.DurationOnly(RealDurationMs(song), Fingerprint(song, quality));

    /// <summary>
    /// 取起音包络。先看内存 / 磁盘缓存；没有就解码（本地文件）或下载后解码（在线歌）。
    /// <paramref name="allowDownload"/> 为 false 时，在线歌一律返回 null —— 仲裁很贵，
    /// 只有真正需要判定的歌才允许付这个代价。
    /// </summary>
    public static AudioFacts? Load(Song song, string quality, bool allowDownload,
        TimeSpan? budget = null, Action<string>? log = null)
    {
        var fingerprint = Fingerprint(song, quality);
        if (Memo.TryGetValue(fingerprint, out var memo) && memo.HasEnvelope) return memo;

        var cached = TryReadCache(fingerprint);
        if (cached != null)
        {
            Memo[fingerprint] = cached;
            return cached;
        }

        if (!Running.TryAdd(fingerprint, 0)) return null;
        string? tempAudio = null;
        try
        {
            var path = song.Source == SongSource.Local ? song.Path : null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                if (!allowDownload)
                {
                    log?.Invoke($"audio-skip id={song.NeteaseId} download-not-allowed");
                    return null;
                }
                // 仲裁只要"能听清人声在哪开口"，高音质没有任何意义。匿名状态下 exhigh 常常取不到
                // 直链，所以按 标准 → 较高 → 原设置 的顺序退，能拿到哪档就用哪档。
                foreach (var candidate in QualityLadder(quality))
                {
                    path = NeteaseDownload.DownloadAudioToTempAsync(song, candidate).GetAwaiter().GetResult();
                    tempAudio = path;
                    if (!string.IsNullOrEmpty(path)) break;
                }
                if (string.IsNullOrEmpty(path))
                {
                    // 匿名直链经常取不到（大部分歌要登录），但播放器本身是能出声的 —— 它走的是
                    // LX 音源脚本。这里让播放器把同样的取流函数注入进来，仲裁才拿得到音频。
                    var url = StreamResolver?.Invoke(song);
                    if (!string.IsNullOrEmpty(url))
                    {
                        path = DownloadToTemp(url, song.NeteaseId);
                        tempAudio = path;
                    }
                }
                if (string.IsNullOrEmpty(path))
                {
                    log?.Invoke($"audio-skip id={song.NeteaseId} download-failed");
                    return null;
                }
            }
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var pcm = AudioDecode.LoadMono16k(path);
            if (pcm.Length == 0) return null;
            var (energy, onsets) = AudioEvidence.Envelopes(pcm, AudioDecode.TargetRate);
            var durationMs = (int)Math.Round(pcm.Length * 1000.0 / AudioDecode.TargetRate);
            var facts = new AudioFacts
            {
                HasEnvelope = onsets.Length > 0,
                DurationMs = durationMs > 0 ? durationMs : RealDurationMs(song),
                Onsets = onsets,
                Energy = energy,
                Fingerprint = fingerprint,
            };
            log?.Invoke($"audio id={song.NeteaseId} decoded {pcm.Length / (double)AudioDecode.TargetRate:F0}s " +
                        $"frames={onsets.Length} ({watch.ElapsedMilliseconds}ms)");
            Store(fingerprint, facts);
            Memo[fingerprint] = facts;
            return facts;
        }
        catch (Exception e)
        {
            log?.Invoke($"audio-FAILED id={song.NeteaseId} {e.GetType().Name}: {e.Message}");
            return null;
        }
        finally
        {
            Running.TryRemove(fingerprint, out _);
            if (tempAudio != null)
            {
                try { File.Delete(tempAudio); } catch { }
            }
        }
    }

    // ---------- disk cache ----------

    /// <summary>把一个流地址落成临时文件。扩展名按内容类型猜，Media Foundation 靠它选解码器。</summary>
    private static string? DownloadToTemp(string url, long id)
    {
        try
        {
            var dir = Path.Combine(AppPaths.DataDir, "align", "tmp");
            Directory.CreateDirectory(dir);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            using var response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                .GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode) return null;
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            var extension = type.Contains("flac") ? ".flac"
                : type.Contains("mp4") || type.Contains("m4a") ? ".m4a"
                : type.Contains("ogg") ? ".ogg"
                : ".mp3";
            var path = Path.Combine(dir, "facts-" + id + "-" +
                                             Guid.NewGuid().ToString("N")[..8] + extension);
            using (var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
            using (var file = File.Create(path))
                stream.CopyTo(file);
            return new FileInfo(path).Length > 4096 ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private static string MetaPath(string fingerprint) => Path.Combine(CacheDir, fingerprint + ".json");
    private static string DataPath(string fingerprint) => Path.Combine(CacheDir, fingerprint + ".onset");
    private static string EnergyPath(string fingerprint) => Path.Combine(CacheDir, fingerprint + ".energy");

    private static AudioFacts? TryReadCache(string fingerprint)
    {
        try
        {
            var meta = MetaPath(fingerprint);
            var data = DataPath(fingerprint);
            if (!File.Exists(meta) || !File.Exists(data)) return null;
            var info = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(meta, Encoding.UTF8));
            if (info == null || info.DurationMs <= 0) return null;
            var onsets = ReadFloats(data);
            if (onsets.Length == 0) return null;
            return new AudioFacts
            {
                HasEnvelope = true,
                DurationMs = info.DurationMs,
                Onsets = onsets,
                Energy = ReadFloats(EnergyPath(fingerprint)),
                Fingerprint = fingerprint,
            };
        }
        catch
        {
            return null;
        }
    }

    private static float[] ReadFloats(string path)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<float>();
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length % 4 != 0) return Array.Empty<float>();
            var values = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }
        catch
        {
            return Array.Empty<float>();
        }
    }

    private static void Store(string fingerprint, AudioFacts facts)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            WriteFloats(DataPath(fingerprint), facts.Onsets);
            WriteFloats(EnergyPath(fingerprint), facts.Energy);
            File.WriteAllText(MetaPath(fingerprint),
                JsonSerializer.Serialize(new CacheMeta
                {
                    DurationMs = facts.DurationMs,
                    HopMs = AudioFacts.HopMs,
                }), Encoding.UTF8);
        }
        catch { }
    }

    private static void WriteFloats(string path, float[] values)
    {
        if (values.Length == 0) return;
        var bytes = new byte[values.Length * 4];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(path, bytes);
    }

    private sealed class CacheMeta
    {
        public int DurationMs { get; set; }
        public int HopMs { get; set; }
    }
}
