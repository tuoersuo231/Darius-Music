using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace CurrentLyrics.Services;

/// <summary>
/// 底部频谱的全部可调参数。存在**独立文件**里：
/// <code>&lt;数据目录&gt;\spectrum.json</code>（正常安装就是 <c>E:\Darius Music\data\spectrum.json</c>）。
///
/// 第一次启动时如果这个文件不存在，程序会写一份默认值出来 —— 用户不需要去几百行的
/// settings.json 里翻。改完**重启**生效。
/// </summary>
public sealed class SpectrumSettings
{
    /// <summary>关掉整条不显示，也不开 WASAPI 回环（省一点 CPU）。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// 只抓本程序自己的声音（进程回环），别的播放器/网页不会让频谱跳。
    /// 关掉 = 抓整块声卡的混音，系统里任何声音都会动。
    /// </summary>
    public bool OwnAudioOnly { get; set; } = true;

    /// <summary>条数。24 在 1166 px 宽下每根 ~48 px 偏粗；48 每根 ~24 px 更接近皮肤。</summary>
    public int Bars { get; set; } = 65;

    /// <summary>整条的高度（DIP）。</summary>
    public double Height { get; set; } = 180;

    /// <summary>条的颜色，#RRGGBB 或 RRGGBB。</summary>
    public string Color { get; set; } = "#FFFFFF";

    /// <summary>最近用过的颜色（#RRGGBB），色盘里点过的会自动记到最前面。</summary>
    public List<string> RecentColors { get; set; } = new()
    {
        "C77DFF", "00E5FF", "7DFF9E", "FFD166", "FF7D9C", "FFFFFF",
    };

    /// <summary>
    /// 用**当前歌曲封面**的主色当频谱颜色。只认歌曲自己的封面（内嵌图 / 侧车 jpg / 在线封面），
    /// 绝不去采样用户自定义的背景图；当前歌没有封面时这个开关不生效（界面上显示为关闭）。
    /// </summary>
    public bool CoverTint { get; set; } = true;

    /// <summary>取色强度 0..1：0 = 完全用上面自选的颜色，1 = 完全用封面色，中间按比例混合。</summary>
    public double CoverTintStrength { get; set; } = 1.0;

    /// <summary>
    /// 颜色深度 0..1：往深里压多少。0 = 偏亮（L≈0.78），1 = 很深（L≈0.42），默认 0.55（稍微偏深）。
    /// 只改明度，不动色相和彩度，所以再深也还是封面那个颜色。
    /// </summary>
    public double CoverTintDepth { get; set; } = 0.8;

    /// <summary>
    /// 取色偏好 0..1：0 = 面积最大的颜色赢（忠于占比），1 = 高彩度的小色块也能赢（更鲜艳）。
    /// 默认 0.35 稍微偏向占比。改动会触发重新取色（不进旧缓存）。
    /// </summary>
    public double CoverTintVivid { get; set; } = 0.5;

    /// <summary>
    /// 颜色暗度 0..100：**只压频谱自己的颜色**（柱子/落点/残影），不碰背景。0 = 原色，
    /// 100 = 全黑。白条在纯黑背景上太扎眼，默认 35% 收一档。
    /// </summary>
    public double Darkness { get; set; } = 15;

    /// <summary>条与条之间的空隙（DIP）。</summary>
    public double Gap { get; set; } = 2.5;

    /// <summary>条的圆角半径（DIP），0 = 直角。</summary>
    public double CornerRadius { get; set; } = 0;

    /// <summary>整条的不透明度，0..1。</summary>
    public double Opacity { get; set; } = 0.9;

    /// <summary>
    /// 面板让出多少透明（0..80，百分比）。只在 <c>Layer=backdrop</c> 时有用：
    /// 频谱藏在面板后面，面板按这个值变半透明，柱子才透得出来。
    /// 注意：面板越透，壁纸的颜色会渗进柱子，颜色会偏；<c>overlay</c> 层不会。
    /// </summary>
    public int PanelSeeThrough { get; set; } = 80;

    /// <summary>频段下限（Hz）。600 是皮肤的值；调到 60 会有明显重低音。</summary>
    public double FreqMin { get; set; } = 370;

    /// <summary>频段上限（Hz）。皮肤写 10000，但流行歌到 8k 就没能量了。</summary>
    public double FreqMax { get; set; } = 16000;

    /// <summary>每往右一条的增益倍数（补偿高频天然衰减）。1.14 大约每档 +1.2 dB。</summary>
    public double BoostPerBar { get; set; } = 1.6;

    /// <summary>归一化下限（dB）。低于它算 0。越小条越容易起来。</summary>
    public double FloorDb { get; set; } = -30;

    /// <summary>归一化跨度（dB）。调大 → 条变矮、层次更细；调小 → 条更满、更激烈。</summary>
    public double SpanDb { get; set; } = 30;

    /// <summary>
    /// 自动增益：让"当前最响的那条"自动顶到 <c>FloorDb + SpanDb*0.92</c>。
    /// 系统音量小、歌本身录得轻的时候，柱子不会缩成一条线。参考电平快上慢落，所以副歌不会爆。
    /// </summary>
    public bool AutoGain { get; set; } = true;

    /// <summary>实心条的衰减时间（ms）。小 = 跟手，大 = 粘。</summary>
    public double FastMs { get; set; } = 300;

    /// <summary>残影的衰减时间（ms）。应该明显大于 FastMs。</summary>
    public double SlowMs { get; set; } = 900;

    /// <summary>画不画残影（慢衰减那一截的淡色）。</summary>
    public bool Ghost { get; set; } = true;

    /// <summary>残影的不透明度（0..255）。</summary>
    public int GhostAlpha { get; set; } = 100;

    /// <summary>
    /// 落点（峰值小点）：柱子顶上那根按**慢衰减**下落的小横条。
    /// 和残影不是一回事 —— 残影是变矮的一整根柱子，落点是脱开柱顶的一个小点，
    /// 所以快回落时它会在柱子上面悬一下再掉下来。原版皮肤也是两路独立数据。
    /// </summary>
    public bool Peak { get; set; } = true;

    /// <summary>落点粗细（DIP）。原版是 2 px 的小横条。</summary>
    public double PeakThickness { get; set; } = 3;

    /// <summary>
    /// 量化级数。0/1 = 平滑（连续值，现在的手感）；20 = 原版「段落」，每档 5%。
    /// 只量化实心柱 —— 残影和落点保持连续，原版同样是两路（mcalc 量化、Lcalc 原始）。
    /// </summary>
    public int Steps { get; set; } = 0;

    /// <summary>镜像布局：中间低频、两边高频。false = 从左到右由低到高。</summary>
    public bool Mirror { get; set; } = true;

    /// <summary>
    /// 画在哪一层。**1.3.16 起自动判断**，这个字段只剩"上次用的是哪层"的记录价值：
    /// 面板本身够透（背景色带 alpha，或有背景图时面板自动变透）就夹在壁纸和面板之间，
    /// 面板不透明就浮在界面之上 —— 否则夹在中间等于看不见（用户：关掉这个开关频谱就消失了）。
    /// </summary>
    public string Layer { get; set; } = "overlay";

    /// <summary>实际生效的层级，由 <see cref="SpectrumOptions.Backdrop"/> 决定（自动判断）。</summary>
    [JsonIgnore]
    public bool IsBackdrop => SpectrumOptions.Backdrop;

    // ---------- 文件 ----------

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // 让中文注释性的字段名保持原样，不要变成 \uXXXX。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string FilePath => Path.Combine(AppPaths.DataDir, "spectrum.json");

    /// <summary>读配置；文件不存在就写一份默认值出来，让用户知道有哪些能调。</summary>
    public static SpectrumSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<SpectrumSettings>(File.ReadAllText(FilePath), Json);
                if (loaded != null)
                {
                    var clean = loaded.Sanitized();
                    // 补写一遍：老文件里没有这一版新增的字段（比如 Layer），用户打开文件看不见就没法调。
                    try { clean.Write(); } catch { }
                    return clean;
                }
            }
        }
        catch { }
        var fresh = new SpectrumSettings();
        try { fresh.Write(); } catch { }
        return fresh;
    }

    public void Write()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json), new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>深拷贝一份（逐曲设置要"此刻正在生效的那份"当起点，不能共享同一个对象）。</summary>
    public SpectrumSettings Clone()
    {
        try
        {
            var copy = JsonSerializer.Deserialize<SpectrumSettings>(JsonSerializer.Serialize(this, Json), Json);
            if (copy != null) return copy;
        }
        catch { }
        return new SpectrumSettings();
    }

    /// <summary>手改过的文件可能填 0、负数、NaN —— 夹一下，别让界面算出空数组或 0 高度。</summary>
    internal SpectrumSettings Sanitized()
    {
        // 1.3.34 起「只响应本程序的声音」是锁定项：用户不能再关掉它（界面上的开关已删除），
        // 老配置里写着 false 的直接纠正成 true。
        OwnAudioOnly = true;
        Bars = Math.Clamp(Bars <= 0 ? 24 : Bars, 4, 128);
        Height = double.IsNaN(Height) || Height < 8 ? 72 : Math.Min(2000, Height);
        Gap = double.IsNaN(Gap) || Gap < 0 ? 0 : Math.Min(40, Gap);
        CornerRadius = double.IsNaN(CornerRadius) || CornerRadius < 0 ? 0 : Math.Min(20, CornerRadius);
        Opacity = double.IsNaN(Opacity) || Opacity <= 0 ? 1 : Math.Min(1, Opacity);
        Darkness = double.IsNaN(Darkness) ? 15 : Math.Clamp(Darkness, 0, 100);
        FreqMin = double.IsNaN(FreqMin) || FreqMin < 20 ? 600 : Math.Min(18000, FreqMin);
        FreqMax = double.IsNaN(FreqMax) || FreqMax <= FreqMin ? FreqMin + 200 : Math.Min(20000, FreqMax);
        BoostPerBar = double.IsNaN(BoostPerBar) || BoostPerBar < 1 ? 1 : Math.Min(1.6, BoostPerBar);
        FloorDb = double.IsNaN(FloorDb) ? -46 : Math.Clamp(FloorDb, -120, 0);
        SpanDb = double.IsNaN(SpanDb) || SpanDb < 1 ? 26 : Math.Min(120, SpanDb);
        FastMs = double.IsNaN(FastMs) || FastMs < 20 ? 150 : Math.Min(2000, FastMs);
        SlowMs = double.IsNaN(SlowMs) || SlowMs < FastMs ? Math.Max(FastMs, 800) : Math.Min(4000, SlowMs);
        GhostAlpha = Math.Clamp(GhostAlpha <= 0 ? 70 : GhostAlpha, 0, 255);
        PeakThickness = double.IsNaN(PeakThickness) || PeakThickness < 1 ? 3 : Math.Min(16, PeakThickness);
        Steps = Math.Clamp(Steps, 0, 60);
        // Layer 1.3.16 起只是"上次落在哪一层"的记录，层级由面板透明度自动判断，这里不再改写它。
        PanelSeeThrough = Math.Clamp(PanelSeeThrough, 0, 80);

        // 颜色和"最近用过"都规整成 6 位大写十六进制，去重、限长。
        var recents = new List<string>();
        foreach (var raw in RecentColors ?? new List<string>())
        {
            var hex = NormalizeHex(raw);
            if (hex.Length != 6 || recents.Contains(hex)) continue;
            recents.Add(hex);
            if (recents.Count >= 8) break;
        }
        var current = NormalizeHex(Color);
        if (current.Length == 6)
        {
            recents.RemoveAll(h => string.Equals(h, current, StringComparison.OrdinalIgnoreCase));
            recents.Insert(0, current);
            Color = "#" + current;
        }
        if (recents.Count > 8) recents.RemoveRange(8, recents.Count - 8);
        RecentColors = recents.Count > 0 ? recents : new List<string> { "C77DFF" };
        return this;
    }

    /// <summary>把 "#aabbcc" / "AABBCC" 规整成 6 位大写十六进制；不合法返回空串。</summary>
    public static string NormalizeHex(string? hex)
    {
        var text = (hex ?? "").Trim().TrimStart('#');
        if (text.Length != 6) return "";
        foreach (var ch in text)
            if (!Uri.IsHexDigit(ch)) return "";
        return text.ToUpperInvariant();
    }

    /// <summary>
    /// 真正画柱子用的颜色：开关打开时是「封面色 × 强度 + 自选色」的混合结果（切歌会平滑过渡），
    /// 否则就是自选色本身。灰度封面走「自选色的色相 + 封面的明度」。
    /// </summary>
    public Color ResolveColor()
    {
        var fixedColor = ResolveFixedColor();
        var resolved = CoverTint
            ? CoverTintState.Resolve(fixedColor, CoverTintStrength, CoverTintDepth)
            : fixedColor;
        return Darkened(resolved);
    }

    /// <summary>把颜色按「颜色暗度」压暗（只影响频谱自己的颜色，背景不受影响）。</summary>
    public System.Windows.Media.Color Darkened(System.Windows.Media.Color color)
    {
        double keep = 1 - Math.Clamp(Darkness, 0, 100) / 100.0;
        if (keep >= 0.999) return color;
        return System.Windows.Media.Color.FromArgb(color.A,
            (byte)Math.Round(color.R * keep),
            (byte)Math.Round(color.G * keep),
            (byte)Math.Round(color.B * keep));
    }

    /// <summary>把 #RRGGBB / RRGGBB 解析成颜色；解析不了就用默认紫粉。</summary>
    public Color ResolveFixedColor()
    {
        var text = (Color ?? "").Trim().TrimStart('#');
        if (text.Length == 6 &&
            byte.TryParse(text.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(text.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(text.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return System.Windows.Media.Color.FromRgb(r, g, b);
        return System.Windows.Media.Color.FromRgb(0xC7, 0x7D, 0xFF);
    }
}

/// <summary>当前生效的那一份。AppSettings.Load() 之后填进来，控件和服务都读这里。</summary>
public static class SpectrumOptions
{
    /// <summary>
    /// 全局那一份（<c>data\spectrum.json</c>）。「频谱设置」窗口改的就是它。
    /// 逐曲设置打开时，<see cref="Current"/> 会指向这一份的**副本**，这里保持原样。
    /// </summary>
    public static SpectrumSettings Global { get; private set; } = new();

    /// <summary>
    /// 此刻真正生效的那份：当前歌有单独配置并且开着 → 那份；否则就是 <see cref="Global"/>。
    /// 所有画柱子的地方都读这一个名字，所以逐曲功能不需要改调用方。
    /// </summary>
    public static SpectrumSettings Current { get; private set; } = Global;

    /// <summary>
    /// 频谱不夹在封面和背景色之间，而是放在背景色之上、UI 之下：不会被背景色盖住，
    /// 也不会挡住按钮和文字。颜色不再为了补偿背景色而做"反解"；旧的 Layer / PanelSeeThrough
    /// 字段保留仅为兼容旧设置文件。
    /// </summary>
    public const bool Backdrop = false;

    /// <summary>启动时读两份配置：全局 + 逐曲。</summary>
    public static void Load()
    {
        Global = SpectrumSettings.Load();
        Current = Global;
        PerSongSpectrumStore.Load();
    }

    /// <summary>
    /// 按一首歌算出该用哪份参数。单曲那份是**完整快照**，但有三项永远跟着全局走：
    /// 面板透出会重排整个窗口配色，「只响应本程序的声音」已经锁死，层级是自动判断的；
    /// 最近用过的颜色是公共调色板，也共用。
    /// </summary>
    public static SpectrumSettings Resolve(Models.Song? song)
    {
        var global = Global ??= new SpectrumSettings();
        var entry = PerSongSpectrumStore.Get(song);
        if (entry == null || !entry.Enabled || entry.Settings == null) return global;

        var copy = entry.Settings.Clone();
        copy.Enabled = true;                     // 单曲开着 = 这首歌要显示频谱（不看全局那个开关）
        copy.OwnAudioOnly = true;                // 锁定全局
        copy.PanelSeeThrough = global.PanelSeeThrough;
        copy.Layer = global.Layer;
        copy.RecentColors = global.RecentColors;  // 调色板不分歌
        return copy;
    }

    /// <summary>切歌时调：重新算 <see cref="Current"/>。返回 true 表示生效参数变了（需要重画）。</summary>
    public static bool ApplyFor(Models.Song? song)
    {
        var next = Resolve(song);
        if (ReferenceEquals(next, Current)) return false;
        Current = next;
        return true;
    }
}