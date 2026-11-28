using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// 「频谱跟着当前歌曲的封面变色」的全部状态。
///
/// 规则（2026-11-29 和用户确认）：
/// <list type="bullet">
/// <item>只用**当前歌曲自己的封面**（内嵌图 / 下载的侧车 jpg / 在线封面），
///       绝不采样用户自定义的背景图；没有封面时整个功能视为不可用，开关保持关闭。</item>
/// <item>灰度封面 → 用封面的明度 + 用户自选色的色相。</item>
/// <item>切歌时颜色在 ~600 ms 内在 OKLab 里插值过渡，不会硬闪。</item>
/// <item>取色结果按「路径+大小+修改时间」（本地）/「netease:id」（在线）缓存到
///       <c>data\spectrum-colors.json</c>，同一首歌第二次播放零成本。</item>
/// </list>
/// </summary>
public static class CoverTintState
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Cache = new();
    private static bool _cacheLoaded;

    private static Song? _song;
    private static string? _key;                 // 当前跟随的封面键
    private static Color? _target;               // 非灰度时的目标色
    private static bool _targetGray;
    private static double _targetLightness;

    private static Lab _shown;                   // 正在显示的颜色（OKLab，用于平滑）
    private static bool _hasShown;
    private static double _lastSeconds;

    /// <summary>当前歌曲有没有可用封面（灰度封面也算可用）。</summary>
    public static bool Available { get; private set; }

    /// <summary>调试用：现在跟的是哪首歌的哪个键。</summary>
    public static string DebugState =>
        $"available={Available} key={(_key ?? "(none)")} target={(_target is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "(none)")} " +
        $"gray={_targetGray} L={_targetLightness:0.00} song={_song?.DisplayTitle ?? "(none)"}";

    /// <summary>切歌时调用（PlayerController.Current 的 setter）。</summary>
    public static void Follow(Song? song)
    {
        if (ReferenceEquals(_song, song))
        {
            Refresh();
            return;
        }
        if (_song != null) _song.PropertyChanged -= OnSongPropertyChanged;
        _song = song;
        if (song != null) song.PropertyChanged += OnSongPropertyChanged;
        _key = null;
        Refresh();
    }

    /// <summary>「取色偏好」等参数变了：丢掉当前键，重新取一次色（缓存里没有新键就会重算）。</summary>
    public static void Invalidate()
    {
        _key = null;
        Refresh();
    }

    private static void OnSongPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 封面常常是异步补上的（TagReader / 在线封面），补上之后要重算一次。
        if (e.PropertyName == nameof(Song.Cover)) Refresh();
    }

    /// <summary>重新判断当前歌有没有封面；有就取色（带缓存）。</summary>
    private static void Refresh()
    {
        var song = _song;
        if (song?.Cover == null)
        {
            Available = false;
            _target = null;
            _key = null;
            return;
        }

        string key;
        try { key = KeyFor(song); }
        catch { Available = false; _target = null; _key = null; return; }

        // 取色偏好变了就得重新取色，所以它进缓存键。
        double vivid = Math.Clamp(SpectrumOptions.Current.CoverTintVivid, 0, 1);
        key += "|" + vivid.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

        if (string.Equals(_key, key, StringComparison.Ordinal) && _target != null) return;
        _key = key;

        if (TryCached(key, out var cached))
        {
            ApplyCacheValue(cached);
            return;
        }

        var cover = song.Cover;
        Task.Run(() =>
        {
            var info = CoverColorExtractor.Extract(cover, vivid);
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                // 取色期间又切歌了：丢弃这次结果。
                if (!string.Equals(_key, key, StringComparison.Ordinal)) return;
                Apply(info);
                if (info != null) Remember(key, info.Value);
            }));
        });
    }

    private static void Apply(CoverColorExtractor.Result? info)
    {
        if (info is not { } value)
        {
            Available = false;
            _target = null;
            return;
        }
        Available = true;
        _targetGray = value.IsGray;
        _targetLightness = value.Lightness;
        _target = value.IsGray ? null : value.Color;
    }

    /// <summary>
    /// 给 <see cref="SpectrumSettings.ResolveColor"/> 用：返回「封面色按 <paramref name="strength"/>
    /// 和自选色混合后」的颜色。没有封面 / 关闭时原样返回自选色。
    /// </summary>
    public static Color Resolve(Color fixedColor, double strength, double depth)
    {
        if (!Available) return fixedColor;

        var goal = GoalLab(fixedColor, depth, _target, _targetLightness);
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        double dt = _hasShown ? Math.Clamp(now - _lastSeconds, 0, 0.30) : 0;
        _lastSeconds = now;
        if (!_hasShown)
        {
            _shown = goal;
            _hasShown = true;
        }
        else if (dt > 0)
        {
            double k = 1.0 - Math.Exp(-dt / 0.13);   // 约 600 ms 到 99%
            _shown = _shown.Lerp(goal, k);
        }

        var tint = _shown.ToColor();
        double s = Math.Clamp(strength, 0, 1);
        if (s >= 0.999) return tint;
        if (s <= 0.001) return fixedColor;
        return Lab.FromColor(fixedColor).Lerp(_shown, s).ToColor();
    }

    /// <summary>
    /// 纯计算版：给定封面色（或灰度封面的明度）、自选色、强度和深度，直接算最终颜色。
    /// 取色链路和 QA 探针共用这一份，避免"测的和跑的不是同一段代码"。
    /// </summary>
    public static Color Compose(Color fixedColor, double strength, double depth, Color? cover, double grayLightness)
    {
        var goal = GoalLab(fixedColor, depth, cover, grayLightness);
        double s = Math.Clamp(strength, 0, 1);
        if (s >= 0.999) return goal.ToColor();
        if (s <= 0.001) return fixedColor;
        return Lab.FromColor(fixedColor).Lerp(goal, s).ToColor();
    }

    /// <summary>
    /// 目标色：色相取自封面色（灰度封面取自选色的色相），明度由「颜色深度」决定 —— 深度是用户
    /// 直接能看见的那个旋钮，不应该被封面本身的明暗牵着走。
    /// </summary>
    private static Lab GoalLab(Color fixedColor, double depth, Color? cover, double grayLightness)
    {
        double targetL = 0.78 - 0.36 * Math.Clamp(depth, 0, 1);   // 0 → 0.78，1 → 0.42

        var fixedLab = Lab.FromColor(fixedColor);
        if (cover is { } color)
        {
            var coverLab = Lab.FromColor(color);
            double chroma = Math.Sqrt(coverLab.A * coverLab.A + coverLab.B * coverLab.B);
            double hue = Math.Atan2(coverLab.B, coverLab.A);
            double c = Math.Clamp(chroma, 0.055, 0.16) * (1.0 + 0.25 * Math.Clamp(depth, 0, 1));
            return new Lab(targetL, Math.Cos(hue) * c, Math.Sin(hue) * c);
        }

        // 灰度封面：只借它的"明暗感"，色相和彩度都来自自选色（彩度压一点，别太冲）。
        double fixedChroma = Math.Sqrt(fixedLab.A * fixedLab.A + fixedLab.B * fixedLab.B);
        double fixedHue = Math.Atan2(fixedLab.B, fixedLab.A);
        double grayChroma = Math.Clamp(fixedChroma * 0.55, 0.03, 0.10);
        double grayL = targetL + (grayLightness - 0.62) * 0.35;   // 封面偏亮/偏暗仍有轻微影响
        return new Lab(Math.Clamp(grayL, 0.35, 0.85),
            Math.Cos(fixedHue) * grayChroma, Math.Sin(fixedHue) * grayChroma);
    }

    // ---- 缓存 ----

    private static string CachePath => Path.Combine(AppPaths.DataDir, "spectrum-colors.json");

    private static string KeyFor(Song song)
    {
        string raw;
        if (song.Source == SongSource.Local)
        {
            var info = new FileInfo(song.Path);
            raw = "l|" + song.Path + "|" + (info.Exists ? info.Length : 0) + "|" +
                  (info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
        }
        else
        {
            raw = "n|" + song.NeteaseId;
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static bool TryCached(string key, out string value)
    {
        lock (Gate)
        {
            LoadCache();
            return Cache.TryGetValue(key, out value!);
        }
    }

    private static void Remember(string key, CoverColorExtractor.Result info)
    {
        var value = info.IsGray ? "g:" + info.Lightness.ToString("0.###") : Hex(info.Color);
        lock (Gate)
        {
            LoadCache();
            Cache[key] = value;
            if (Cache.Count > 1000)
            {
                foreach (var stale in Cache.Keys.Take(Cache.Count - 1000).ToList()) Cache.Remove(stale);
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                File.WriteAllText(CachePath,
                    JsonSerializer.Serialize(Cache, new JsonSerializerOptions { WriteIndented = false }));
            }
            catch { }
        }
    }

    private static void LoadCache()
    {
        if (_cacheLoaded) return;
        _cacheLoaded = true;
        try
        {
            if (!File.Exists(CachePath)) return;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(CachePath));
            if (parsed == null) return;
            foreach (var pair in parsed) Cache[pair.Key] = pair.Value;
        }
        catch { }
    }

    private static void ApplyCacheValue(string value)
    {
        if (value.StartsWith("g:", StringComparison.Ordinal))
        {
            if (!double.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double l))
            {
                Apply(null);
                return;
            }
            Apply(new CoverColorExtractor.Result(Colors.Transparent, IsGray: true, l));
            return;
        }
        var text = value.TrimStart('#');
        if (text.Length != 6 ||
            !byte.TryParse(text.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(text.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(text.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            Apply(null);
            return;
        }
        Apply(new CoverColorExtractor.Result(Color.FromRgb(r, g, b), IsGray: false, 0));
    }

    private static string Hex(Color color) => $"{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>OKLab 三元组：平滑插值和明度替换都在这里做。</summary>
    private readonly record struct Lab(double L, double A, double B)
    {
        public Lab Lerp(Lab other, double t) =>
            new(L + (other.L - L) * t, A + (other.A - A) * t, B + (other.B - B) * t);

        public Color ToColor()
        {
            CoverColorExtractor.ToSrgb(L, A, B, out double r, out double g, out double b);
            return Color.FromRgb(
                (byte)Math.Round(Math.Clamp(r, 0, 1) * 255),
                (byte)Math.Round(Math.Clamp(g, 0, 1) * 255),
                (byte)Math.Round(Math.Clamp(b, 0, 1) * 255));
        }

        public static Lab FromColor(Color color)
        {
            CoverColorExtractor.ToLab(
                Srgb(color.R), Srgb(color.G), Srgb(color.B), out double l, out double a, out double bb);
            return new Lab(l, a, bb);
        }

        private static double Srgb(byte v)
        {
            double c = v / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }
}
