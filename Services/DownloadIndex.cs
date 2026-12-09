using System.IO;
using System.Text.Json;

namespace CurrentLyrics.Services;

/// <summary>
/// 「程序自己下载下来的在线曲目 → 本地文件」索引。
///
/// <para>在线歌单里的歌只带平台 id，播放时要解析一个流地址 —— 断网就解析不出来，哪怕音频
/// 早就下到硬盘上了。这里维护 id → 本地路径 的映射：播放前先查，命中就直接播本地文件
/// （断网也能放），没命中才联网解析。</para>
///
/// <para>**只索引本程序下载的文件**：下载器写的文件名是 <c>标题 - 歌手 [id].扩展名</c>，
/// 而且只落在「下载与存储」里配置的下载目录。所以这里只扫那个目录、只认带 <c>[id]</c>
/// 后缀的音频，绝不按歌名去猜用户的其它本地文件 —— 猜错就是播错歌。</para>
/// </summary>
public static class DownloadIndex
{
    private static readonly object Gate = new();
    private static Dictionary<long, string> _map = new();
    private static bool _loaded;
    private static string _lastFolder = "";

    private static readonly string[] AudioExtensions = { ".mp3", ".flac", ".m4a", ".ogg", ".wav", ".aac" };

    private static string IndexPath => Path.Combine(AppPaths.DataDir, "downloads.json");

    /// <summary>某个在线 id 对应的本地文件；没有、或文件已经不在了就返回 null。</summary>
    public static string? PathFor(long neteaseId)
    {
        if (neteaseId <= 0) return null;
        lock (Gate)
        {
            EnsureLoaded();
            if (!_map.TryGetValue(neteaseId, out var path)) return null;
            if (IsUsable(path)) return path;
            // 文件被删/被截断：从索引里摘掉，下次照常走联网。
            _map.Remove(neteaseId);
            SaveNoLock();
            return null;
        }
    }

    /// <summary>下载成功后登记（只接受真实存在、大小合理的音频文件）。</summary>
    public static void Register(long neteaseId, string? path)
    {
        if (neteaseId <= 0 || string.IsNullOrWhiteSpace(path)) return;
        if (!IsUsable(path)) return;
        lock (Gate)
        {
            EnsureLoaded();
            if (_map.TryGetValue(neteaseId, out var existing) &&
                string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)) return;
            _map[neteaseId] = path;
            SaveNoLock();
        }
    }

    public static void Forget(long neteaseId)
    {
        if (neteaseId <= 0) return;
        lock (Gate)
        {
            EnsureLoaded();
            if (_map.Remove(neteaseId)) SaveNoLock();
        }
    }

    /// <summary>
    /// 扫一遍下载目录，把带 <c>[id]</c> 后缀的音频补进索引。
    /// 用于「索引文件丢了」或「这个功能上线之前就下好的歌」；下载目录换了也会自动重建。
    /// </summary>
    public static int Rebuild(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        var found = new Dictionary<long, string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (!IsAudio(file)) continue;
                long id = IdFromName(Path.GetFileNameWithoutExtension(file));
                if (id <= 0) continue;
                if (!found.TryGetValue(id, out var existing) ||
                    string.CompareOrdinal(file, existing) < 0)
                    found[id] = file;
            }
        }
        catch
        {
            return 0;
        }

        lock (Gate)
        {
            EnsureLoaded();
            _lastFolder = folder;
            // 只覆盖这个目录下的条目：别的目录（老下载目录）不动。
            var merged = new Dictionary<long, string>(_map);
            foreach (var kv in found)
            {
                if (merged.TryGetValue(kv.Key, out var existing) && IsUsable(existing) &&
                    !IsUnder(existing, folder)) continue;
                merged[kv.Key] = kv.Value;
            }
            // 顺手把指向已经不存在的文件的条目清掉
            foreach (var kv in merged.ToList())
                if (!IsUsable(kv.Value)) merged.Remove(kv.Key);
            bool changed = merged.Count != _map.Count ||
                           merged.Any(kv => !_map.TryGetValue(kv.Key, out var p) || p != kv.Value);
            _map = merged;
            if (changed) SaveNoLock();
            return found.Count;
        }
    }

    /// <summary>文件名末尾的 <c>[1234567]</c> —— 下载器的命名约定，手机客户端也认这个。</summary>
    private static long IdFromName(string name)
    {
        int close = name.LastIndexOf(']');
        if (close < 0 || close != name.Length - 1) return 0;
        int open = name.LastIndexOf('[', close);
        if (open < 0) return 0;
        var digits = name.Substring(open + 1, close - open - 1);
        if (digits.Length is < 3 or > 20 || !digits.All(char.IsDigit)) return 0;
        return long.TryParse(digits, out var id) ? id : 0;
    }

    private static bool IsAudio(string path)
    {
        var ext = Path.GetExtension(path);
        return AudioExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>存在、是音频、而且不像半截文件（&gt; 8 KB）。</summary>
    private static bool IsUsable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 8192 && IsAudio(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnder(string path, string folder)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(IndexPath)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath));
            if (map == null) return;
            _map = new Dictionary<long, string>();
            foreach (var kv in map)
                if (long.TryParse(kv.Key, out var id) && IsUsable(kv.Value))
                    _map[id] = kv.Value;
        }
        catch
        {
            _map = new Dictionary<long, string>();
        }
    }

    private static void SaveNoLock()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var map = _map.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value);
            File.WriteAllText(IndexPath, JsonSerializer.Serialize(map,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>QA / 诊断用：当前索引条数。</summary>
    public static int Count
    {
        get { lock (Gate) { EnsureLoaded(); return _map.Count; } }
    }

    public static string DebugDump()
    {
        lock (Gate)
        {
            EnsureLoaded();
            return $"folder={_lastFolder} count={_map.Count} " +
                   string.Join("; ", _map.Take(8).Select(kv => $"{kv.Key}→{Path.GetFileName(kv.Value)}"));
        }
    }
}
