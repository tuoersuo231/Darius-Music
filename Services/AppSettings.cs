using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CurrentLyrics.Services;

/// <summary>What sits behind the lyric column.</summary>
public enum BackdropMode { Transparent, Cover, Image, Color }

/// <summary>What happens when a track ends.</summary>
public enum PlayMode { Sequential, RepeatOne }

/// <summary>Mirror of CurrentMusic's DesktopLyricsSettings (see
/// feature/lyrics/desktop/DesktopLyricsSettings.kt) plus the few desktop-only extras.</summary>
public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public bool Translation { get; set; } = false;
    public double FontSize { get; set; } = 35;      // current-line size, 28..120
    public double Opacity { get; set; } = 0.92;     // .35..1
    public long OffsetMs { get; set; } = 0;          // global lyric offset
    public Dictionary<string, long> SongOffsets { get; set; } = new();  // per-song override
    public double Height { get; set; } = 0.05;      // legacy island slot
    public double LineWidth { get; set; } = 550;    // wrap width of the lyric column
    public double LineGap { get; set; } = 15;       // extra gap between cues
    public double Anchor { get; set; } = 0.5;       // vertical reading anchor, 0..1
    public bool Backdrop { get; set; } = false;     // legacy soft scrim
    public BackdropMode BackdropMode { get; set; } = BackdropMode.Cover;
    public string BackdropColor { get; set; } = "0E1118";
    public string BackdropImage { get; set; } = "";
    public double BackdropBlur { get; set; } = 24;  // frosted glass strength, 0..60
    public double BackdropOpacity { get; set; } = 0.78;
    /// <summary>0 = fit the lyrics; otherwise the requested size in DIPs (never below the text).</summary>
    public double BackdropWidth { get; set; }
    public double BackdropHeight { get; set; }
    /// <summary>Horizontal fade band ceiling, as a percentage of the backdrop width: 1/7.</summary>
    public const double MaxFadeHPercent = 100.0 / 7.0;

    /// <summary>Vertical fade band ceiling, as a percentage of the backdrop height: 1/5.</summary>
    public const double MaxFadeVPercent = 20.0;

    public bool BackdropFadeEnabled { get; set; }
    public double BackdropFadeStrength { get; set; } = 65;   // 0..100
    public double BackdropFadeH { get; set; } = 8;          // % of width, max 1/7
    public double BackdropFadeV { get; set; } = 8;          // % of height, max 1/5
    public bool Perspective { get; set; } = false;  // 3D tilted lyric plane
    /// <summary>透视方向反转：默认近端在右（由右往左收），开启后近端在左（由左向右收）。</summary>
    public bool LyricMirror { get; set; }
    public double TiltAngle { get; set; } = -45;    // rotation around Y in degrees
    public double VanishingOffset { get; set; } = 2.0; // 交点距离，单位=列宽
    public int VisibleLines { get; set; } = 9;      // total cues on screen (odd)
    /// <summary>streaming quality requested from the proxy: standard | exhigh | lossless | jymaster</summary>
    public bool CustomPosition { get; set; }             // user dragged the overlay
    public double WindowX { get; set; }                  // dragged position (DIPs)
    public double WindowY { get; set; }
    public double CurrentScale { get; set; } = 1.70; // current line vs neighbours
    public bool GlowEnabled { get; set; } = true;
    public double GlowStrength { get; set; } = 0.8; // 0..2
    public double GlowSpread { get; set; } = 1;     // .5..2
    public string TextColor { get; set; } = "FFFFFF";
    public string GlowColor { get; set; } = "C1C2C4";

    // Desktop-only extras
    public bool Locked { get; set; } = false;       // true = mouse click-through
    public bool Topmost { get; set; } = true;
    /// <summary>Keep the overlay above *other topmost windows* too (games, players, Task Manager), by
    /// re-asserting HWND_TOPMOST whenever another window is activated. Transparent backdrop only — an
    /// opaque lyric panel parked over every application is not something anyone wants.</summary>
    public bool OverlayAboveApps { get; set; } = false;

    // ---- 快捷键（「一个修饰键 + 一个按键」，F1~F12 可单开；见 Services/Hotkeys.cs） ----
    /// <summary>One source of truth for the five defaults; the settings page and the QA modes read
    /// these instead of repeating the strings.</summary>
    public const string DefaultKeyAboveApps = "Ctrl+Q";
    public const string DefaultKeyLyrics = "F8";
    /// <summary>Ctrl+P since 1.2.60. It used to be a bare 「P」, which was window-local — pressing it
    /// while another application had focus did nothing, i.e. play/pause felt broken.</summary>
    public const string DefaultKeyPlayPause = "Ctrl+P";
    public const string DefaultKeyNext = "F6";
    public const string DefaultKeyPrevious = "F7";

    public string KeyAboveApps { get; set; } = DefaultKeyAboveApps;
    public string KeyLyrics { get; set; } = DefaultKeyLyrics;
    public string KeyPlayPause { get; set; } = DefaultKeyPlayPause;
    public string KeyNext { get; set; } = DefaultKeyNext;
    public string KeyPrevious { get; set; } = DefaultKeyPrevious;
    /// <summary>背景色「实色 ↔ 全透明」切换。默认空 = 不绑定，由用户自己在快捷键页设置。</summary>
    public string KeyTransparentBg { get; set; } = "";
    /// <summary>清除界面（只留背景 / 频谱 / 字幕）。默认空 = 不绑定；功能本身默认关闭，不记跨启动状态。</summary>
    public string KeyCleanUi { get; set; } = "";

    // ---- 界面外观（整个窗口共用） ----
    public string ThemeAccent { get; set; } = Palette.DefaultAccent;   // 主色
    public string ThemeSurface { get; set; } = "00E0ECF3"; // 背景色（默认透明；00 表示透明，RGB 决定底色和文字）
    public double SurfaceOpacity { get; set; } = 100; // 背景色不透明度 0..100（背景色启用时生效）
    public double SurfaceBlur { get; set; } = 0;      // 背景色磨砂（透出封面时追加的模糊）0..60 px
    public double ThemeOpacity { get; set; } = 100;   // 封面不透明度 0..100
    public double ThemeBlur { get; set; } = 15;       // 封面磨砂 0..60 px
    public double ThemeScrim { get; set; } = 35;      // 背景暗度 0..100（铺一层黑，越大越暗）
    public string ThemeImage { get; set; } = Palette.CoverToken; // 默认跟当前歌曲封面，空 = 不用图

    /// <summary>
    /// 用户自己调过的背景色（最近的在前）。界面外观的「常用背景色」里，每多一个就把最后一个默认色挤掉，
    /// 所以这一排的总数始终等于默认色的数量。存 6 位或 8 位（8 位带 alpha，透明也是这么存的）。
    /// </summary>
    public List<string> RecentSurfaceColors { get; set; } = new();
    public string UpdateFeed { get; set; } = "";      // 更新清单来源：文件夹或 http 地址

    // ---- 正在播放窗口（与桌面歌词完全独立的一套参数，互不影响） ----
    public double PlayerFontSize { get; set; } = 30;      // 歌词字号
    public int PlayerVisibleLines { get; set; } = 7;      // 可见行数
    public double PlayerCurrentScale { get; set; } = 1.35; // 当前行放大
    public double PlayerLineGap { get; set; } = 12;       // 行间距
    public double PlayerLineWidth { get; set; }           // 0 = 跟随窗口宽度
    public bool PlayerTranslation { get; set; } = false;  // 显示翻译
    public bool PlayerGlow { get; set; } = true;          // 辉光
    /// <summary>3D 倾斜歌词（播放器页自己的一套，和桌面歌词的 Perspective 无关）</summary>
    public bool PlayerPerspective { get; set; }
    /// <summary>
    /// 播放页左右对调：歌词列挪到左边、封面/歌名/控制那条挪到右边，透视同时反向。
    /// 和 <see cref="LyricMirror"/> 分开是因为它俩管的事不同 —— 一个只翻透视方向，一个连版式一起对调。
    /// </summary>
    public bool PlayerMirrorLayout { get; set; }
    public double PlayerTiltAngle { get; set; } = -45;     // 绕 Y 轴角度
    public double PlayerVanishingOffset { get; set; } = 1.3; // 交点距离，单位=列宽
    public double PlayerGlowStrength { get; set; } = 0.7; // 辉光强度 0..2
    public double PlayerGlowSpread { get; set; } = 1;      // 辉光范围 0.5..2（半径系数由它推）
    public string PlayerGlowColor { get; set; } = "C1C2C4"; // 辉光颜色
    public string PlayerTextColor { get; set; } = "FFFFFF"; // 歌词文字颜色
    public double PlayerBackdropBlur { get; set; } = 20;  // 背景模糊
    public double PlayerBackdropOpacity { get; set; } = 0.50; // 背景暗度（越大越暗）
    /// <summary>播放页：歌词画在频谱之上（关掉则频谱盖在歌词上）。</summary>
    public bool PlayerLyricsAboveSpectrum { get; set; } = true;
    /// <summary>播放界面底部那条频谱。默认关（用户：播放页用频谱太丑）。</summary>
    public bool PlayerSpectrum { get; set; } = false;
    public double Scale { get; set; } = 1.0;        // global size multiplier
    public string FontFamily { get; set; } = "LXGW WenKai";
    public double Volume { get; set; } = 0.85;

    /// <summary>Last Volume-Mixer level for this app (0..1), restored on the next launch.</summary>
    public float MixerVolume { get; set; } = -1f;
    public string MusicFolder { get; set; } = "";
    public PlayMode PlayMode { get; set; } = PlayMode.Sequential;
    /// <summary>Audio files picked by hand (one by one) rather than by folder scan.</summary>
    public List<string> LibraryFiles { get; set; } = new();

    /// <summary>Files the user removed from a folder-scanned library. They stay on disk, but the
    /// scan skips them so a removal sticks until it is undone (see 恢复被隐藏的曲目).</summary>
    public List<string> HiddenFiles { get; set; } = new();
    public string AdbPath { get; set; } = "";
    public string WsaSerial { get; set; } = "127.0.0.1:58526";
    public bool AutoImportWsa { get; set; } = true;
    public bool ShowOnStartup { get; set; } = true;

    /// <summary>关闭主窗口时缩到任务栏、继续放歌，而不是退出。界面外观里有开关；默认开。</summary>
    public bool MinimizeOnClose { get; set; } = true;

    /// <summary>应用内玻璃界面：按钮、菜单和右侧配置页使用玻璃材质；关闭后回到旧版界面。</summary>
    public bool GlassUi { get; set; }

    /// <summary>以管理员权限运行。游戏基本都以管理员权限启动，未提权的进程在它前台时收不到全局热键、
    /// 低级键盘钩子也不会被调用（UIPI）——这就是「普通应用能按、游戏里按不动」的原因。打开后下次
    /// 启动由启动器提权重开（弹一次 UAC）。快捷键页有开关，默认关。</summary>
    public bool RunElevated { get; set; }

    // ---- 上次退出时正在听的歌（只记本地文件；在线曲目不记）----
    /// <summary>本地歌曲的完整路径；空 = 没有可恢复的会话。</summary>
    public string ResumeSongPath { get; set; } = "";
    /// <summary>上次听到的位置（毫秒），下次启动把进度条放回这里。</summary>
    public double ResumePositionMs { get; set; }
    /// <summary>当时在哪个歌单里听的（空 = 本地音乐）；启动时先切回那个歌单再定位歌曲。</summary>
    public string ResumePlaylist { get; set; } = "";

    /// <summary>NetEase cookie pasted from a browser (MUSIC_U=...). Empty means anonymous, which
    /// still searches and plays free tracks, but drops lossless and VIP-only ones.</summary>
    public string NeteaseCookie { get; set; } = "";

    /// <summary>Preferred quality tier for online tracks: standard / higher / exhigh / lossless.</summary>
    public string NeteaseQuality { get; set; } = "exhigh";

    /// <summary>Where 下载到本地 puts online tracks. Empty means the default
    /// (我的音乐\Darius Music). Deliberately separate from <see cref="MusicFolder"/>: dumping
    /// downloads into the scanned library folder mixes them in with the user's own files.</summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>Show a finished download in 本地音乐 straight away; off leaves it on disk only.</summary>
    public bool AddDownloadedToLibrary { get; set; } = true;

    [JsonIgnore]
    public string ResolvedDownloadFolder
    {
        get
        {
            var chosen = (DownloadFolder ?? "").Trim().Trim('"');
            return chosen.Length > 0 ? chosen : DefaultDownloadFolder;
        }
    }

    [JsonIgnore]
    public static string DefaultDownloadFolder
    {
        get
        {
            try
            {
                var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                if (!string.IsNullOrWhiteSpace(music)) return Path.Combine(music, "Darius Music");
            }
            catch { }
            return Path.Combine(AppPaths.DataDir, "downloads");
        }
    }

    [JsonIgnore]
    public double DisplayFontSize => Math.Clamp(FontSize, 20, 140);

    [JsonIgnore]
    public double DisplayOpacity => Math.Clamp(Opacity, 0.35, 1);

    [JsonIgnore]
    public double GlowRadiusScale => 0.4 + (Math.Clamp(GlowSpread, 0.5, 2) - 0.5) * 0.5;

    /// <summary>Same curve as <see cref="GlowRadiusScale"/>, driven by the player page's own spread.</summary>
    [JsonIgnore]
    public double PlayerGlowRadiusScale => 0.4 + (Math.Clamp(PlayerGlowSpread, 0.5, 2) - 0.5) * 0.5;

    /// <summary>
    /// Copies every public setting across. The settings window used to whitelist fields by hand,
    /// which silently dropped anything added later (the whole backdrop group reset on each slider
    /// move). Reflection keeps this correct for future fields too.
    /// </summary>
    public void CopyFrom(AppSettings other)
    {
        foreach (var property in typeof(AppSettings).GetProperties(
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite) continue;
            property.SetValue(this, property.GetValue(other));
        }
    }

    public AppSettings Normalized() => new()
    {
        Enabled = Enabled,
        Translation = Translation,
        FontSize = Math.Clamp(FontSize, 20, 140),
        LineWidth = Math.Clamp(LineWidth, 240, 1600),
        LineGap = Math.Clamp(LineGap, 0, 60),
        Anchor = Math.Clamp(Anchor, 0, 1),
        // 桌面歌词的背景整组删掉了（1.3.28）：色块/图片/磨砂/边缘渐变/背景宽高全都只服务那块底板，
        // 而底板每次重烘焙是 20–45 ms —— 拖字号、拖模糊时卡顿，屏幕边缘跟着闪，用户实测「透明就没事」。
        // 字段留着只为读旧 config.json 不报错，一律压成透明；这里写死，不再接受别处改回来。
        Backdrop = false,
        BackdropMode = BackdropMode.Transparent,
        BackdropColor = Sanitize(BackdropColor, "0E1118"),
        BackdropImage = "",
        BackdropBlur = 0,
        BackdropOpacity = 1,
        BackdropWidth = 0,
        BackdropHeight = 0,
        BackdropFadeEnabled = false,
        BackdropFadeStrength = Math.Clamp(BackdropFadeStrength, 0, 100),
        BackdropFadeH = Math.Clamp(BackdropFadeH, 0, MaxFadeHPercent),
        BackdropFadeV = Math.Clamp(BackdropFadeV, 0, MaxFadeVPercent),
        Perspective = Perspective,
        LyricMirror = LyricMirror,
        TiltAngle = Math.Clamp(TiltAngle, -88, 0),
        VanishingOffset = Math.Clamp(VanishingOffset, 0.25, 6.0),
        VisibleLines = Math.Clamp(VisibleLines, 3, 15),
        CustomPosition = CustomPosition,
        WindowX = double.IsFinite(WindowX) ? WindowX : 0,
        WindowY = double.IsFinite(WindowY) ? WindowY : 0,
        CurrentScale = Math.Clamp(CurrentScale, 1, 2.6),
        Opacity = Math.Clamp(Opacity, 0.35, 1),
        OffsetMs = Math.Clamp(OffsetMs, -60_000, 60_000),
        SongOffsets = (SongOffsets ?? new()).ToDictionary(kv => kv.Key, kv => Math.Clamp(kv.Value, -60_000, 60_000)),
        Height = Math.Clamp(Height, 0, 1),
        GlowEnabled = GlowEnabled,
        GlowStrength = Math.Clamp(GlowStrength, 0, 2),
        GlowSpread = Math.Clamp(GlowSpread, 0.5, 2),
        TextColor = Sanitize(TextColor, "FFFFFF"),
        GlowColor = Sanitize(GlowColor, "E0E0E0"),
        Locked = Locked,
        Topmost = Topmost,
        // 背景永远是透明了，所以「显示在其他应用上层」不再有前提条件。
        OverlayAboveApps = OverlayAboveApps,
        // 快捷键本身以前根本没有参与 Normalized()，而 Normalized() 在每次 Load 和 Save 都会被调用 —
        // 于是用户改过的键当场写进文件成了默认值，重启后又变回默认值，看起来就是「改不了」。
        // 同时这里顺带规范化：旧版残留的裸字母（"P"）不再合法，会换成新的默认值 "Ctrl+P"。
        // allowEmpty: true —— 每个动作都能被「清除」，清空后就不再注册，不再回落到默认键。
        KeyAboveApps = HotkeyText.NormalizeOrDefault(KeyAboveApps, DefaultKeyAboveApps, allowEmpty: true),
        KeyLyrics = HotkeyText.NormalizeOrDefault(KeyLyrics, DefaultKeyLyrics, allowEmpty: true),
        KeyPlayPause = HotkeyText.NormalizeOrDefault(KeyPlayPause, DefaultKeyPlayPause, allowEmpty: true),
        KeyNext = HotkeyText.NormalizeOrDefault(KeyNext, DefaultKeyNext, allowEmpty: true),
        KeyPrevious = HotkeyText.NormalizeOrDefault(KeyPrevious, DefaultKeyPrevious, allowEmpty: true),
        // Empty is legal here: this one has no default chord on purpose.
        KeyTransparentBg = HotkeyText.NormalizeOrDefault(KeyTransparentBg, ""),
        KeyCleanUi = HotkeyText.NormalizeOrDefault(KeyCleanUi ?? "", ""),
        ThemeAccent = Palette.Normalize(ThemeAccent, Palette.DefaultAccent),
        ThemeSurface = Palette.Normalize(ThemeSurface, Palette.DefaultSurface),
        SurfaceOpacity = Math.Clamp(SurfaceOpacity, 0, 100),
        SurfaceBlur = Math.Clamp(SurfaceBlur, 0, 60),
        ThemeOpacity = Math.Clamp(ThemeOpacity, 0, 100),
        ThemeBlur = Math.Clamp(ThemeBlur, 0, 60),
        ThemeScrim = Math.Clamp(ThemeScrim, 0, 100),
        ThemeImage = ThemeImage ?? "",
        RecentSurfaceColors = (RecentSurfaceColors ?? new List<string>())
            .Select(h => (h ?? "").Trim().TrimStart('#').ToUpperInvariant())
            .Where(h => (h.Length == 6 || h.Length == 8) && h.All(Uri.IsHexDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToList(),
        UpdateFeed = UpdateFeed ?? "",
        PlayerFontSize = Math.Clamp(PlayerFontSize, 18, 96),
        PlayerVisibleLines = Math.Clamp(PlayerVisibleLines, 3, 20),
        PlayerCurrentScale = Math.Clamp(PlayerCurrentScale, 1.0, 2.4),
        PlayerLineGap = Math.Clamp(PlayerLineGap, 0, 60),
        PlayerLineWidth = Math.Clamp(PlayerLineWidth, 0, 1600),
        PlayerTranslation = PlayerTranslation,
        PlayerGlow = PlayerGlow,
        PlayerPerspective = PlayerPerspective,
        PlayerMirrorLayout = PlayerMirrorLayout,
        PlayerTiltAngle = Math.Clamp(PlayerTiltAngle, -88, 0),
        PlayerVanishingOffset = Math.Clamp(PlayerVanishingOffset, 0.25, 6.0),
        PlayerGlowStrength = Math.Clamp(PlayerGlowStrength, 0, 2),
        PlayerGlowSpread = Math.Clamp(PlayerGlowSpread, 0.5, 2),
        PlayerGlowColor = Sanitize(PlayerGlowColor, "E0E0E0"),
        PlayerTextColor = Sanitize(PlayerTextColor, "FFFFFF"),
        PlayerBackdropBlur = Math.Clamp(PlayerBackdropBlur, 0, 80),
        PlayerBackdropOpacity = Math.Clamp(PlayerBackdropOpacity, 0, 1),
        // 这两个以前漏在 Normalized() 外面：每次 Load/Save 都会被默认值冲掉，
        // 于是「字幕在频谱之上」关了会自己弹回、播放页频谱开关也存不住。
        PlayerLyricsAboveSpectrum = PlayerLyricsAboveSpectrum,
        PlayerSpectrum = PlayerSpectrum,
        Scale = Math.Clamp(Scale, 1.0, 4.0),
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? "Microsoft YaHei UI" : FontFamily,
        Volume = Math.Clamp(Volume, 0, 1),
        MixerVolume = float.IsFinite(MixerVolume) ? Math.Clamp(MixerVolume, 0f, 1f) : -1f,
        MusicFolder = MusicFolder ?? "",
        PlayMode = PlayMode,
        LibraryFiles = (LibraryFiles ?? new List<string>())
            .Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        HiddenFiles = (HiddenFiles ?? new List<string>())
            .Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        AdbPath = AdbPath ?? "",
        WsaSerial = string.IsNullOrWhiteSpace(WsaSerial) ? "127.0.0.1:58526" : WsaSerial,
        AutoImportWsa = AutoImportWsa,
        ShowOnStartup = ShowOnStartup,
        // 新字段必须写进 Normalized()：它每次 Load/Save 都跑，漏一个就等于「改了立刻被写回默认值」。
        MinimizeOnClose = MinimizeOnClose,
        // The in-app glass UI experiment is retired. Keep the property for old settings files,
        // but never re-enable it on load.
        GlassUi = false,
        RunElevated = RunElevated,
        ResumeSongPath = ResumeSongPath ?? "",
        ResumePositionMs = double.IsFinite(ResumePositionMs) ? Math.Clamp(ResumePositionMs, 0, 24 * 3600 * 1000.0) : 0,
        ResumePlaylist = ResumePlaylist ?? "",
        // These four were added later and were missing here, so every launch silently reset the
        // NetEase cookie/quality back to defaults (Normalized() rebuilds a fresh instance).
        NeteaseCookie = NeteaseCookie ?? "",
        NeteaseQuality = NeteaseApi.QualityChoices.Any(q => q.Value == NeteaseQuality) ? NeteaseQuality : "exhigh",
        DownloadFolder = (DownloadFolder ?? "").Trim(),
        AddDownloadedToLibrary = AddDownloadedToLibrary,
    };

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    private static string Sanitize(string value, string fallback)
    {
        var v = (value ?? "").Trim().TrimStart('#');
        if (v.Length != 6 || !v.All(Uri.IsHexDigit)) return fallback;
        return v.ToUpperInvariant();
    }
}

public static class SettingsStore
{
    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            string? raw = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
            // 新字段缺失说明是 1.4.18 或更早的配置。借此机会把旧默认透明白换成新的
            // 默认底色 E0ECF3，并把过去写进背景色 alpha 的那部分不透明度迁到新字段。
            bool legacySurface = raw != null && !raw.Contains("\"SurfaceOpacity\"", StringComparison.Ordinal);
            settings = raw != null
                ? JsonSerializer.Deserialize<AppSettings>(raw, Options)?.Normalized() ?? new AppSettings().Normalized()
                : new AppSettings().Normalized();
            if (legacySurface)
            {
                if (settings.ThemeSurface == "00FFFFFF")
                {
                    settings.ThemeSurface = "00E0ECF3";
                }
                else if (settings.ThemeSurface.Length == 8)
                {
                    byte alpha = Palette.SurfaceAlpha(settings.ThemeSurface);
                    if (alpha > 0 && alpha < 255)
                    {
                        settings.SurfaceOpacity = Math.Round(alpha * 100.0 / 255.0, 2);
                        settings.ThemeSurface = settings.ThemeSurface.Substring(2);
                    }
                }
            }
        }
        catch
        {
            settings = new AppSettings().Normalized();
        }
        // 频谱参数放在独立的 data\spectrum.json 里（不是本文件的节点）：那份是给人手改的，
        // 混在几百行设置里没人找得到。第一次运行会自动写一份默认值。
        // 1.3.34 起还要读 data\spectrum-per-song.json（逐曲设置）并挂到 SpectrumOptions.Load 里。
        SpectrumOptions.Load();
        return settings;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings.Normalized(), Options));
        }
        catch { }
    }
}
