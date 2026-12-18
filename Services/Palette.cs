using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CurrentLyrics.Services;

/// <summary>
/// Rebuilds the whole colour ramp from two user choices (accent + surface) and swaps it into the
/// application resources. Every themed brush is referenced with DynamicResource, so the window
/// recolours live without a restart.
/// </summary>
public static class Palette
{
    public const string DefaultAccent = "4C8DFF";
    /// <summary>Default 背景色: transparent (00 alpha) with the pale blue-grey seed E0ECF3.</summary>
    public const string DefaultSurface = "00E0ECF3";

    /// <summary>Presets offered in the settings window.</summary>
    public static readonly (string Hex, string Name)[] Accents =
    {
        ("4C8DFF", "蓝"), ("7C5CFF", "紫"), ("12B886", "绿"),
        ("FF7A59", "橙"), ("FF5C8A", "粉"), ("22B8CF", "青"),
        ("E8B84B", "金"), ("8A94A6", "灰"),
    };

    public static readonly (string Hex, string Name)[] Surfaces =
    {
        ("FFFFFF", "白"), ("E8EEF8", "雾蓝"), ("F4EFE6", "米白"),
        ("E7F2EE", "淡青"), ("F6EDF2", "藕粉"), ("EEF0F4", "浅灰"),
    };

    /// <summary>Sentinel stored in <c>ThemeImage</c> for "use the playing track's cover".</summary>
    public const string CoverToken = "@cover";

    /// <summary>
    /// Six hex digits = an opaque colour. Eight = AARRGGBB. Alpha 00 means 背景色 = 透明 (the picture
    /// shows through the side bar and the cards, and the window may become layered); any other alpha
    /// means the background colour is enabled. How much of it is painted is controlled separately by
    /// <c>SurfaceOpacity</c>, so this byte no longer doubles as the panel opacity.
    /// </summary>
    public static string Normalize(string hex, string fallback)
    {
        var text = (hex ?? "").Trim().TrimStart('#');
        if (text.Length != 6 && text.Length != 8) return fallback;
        foreach (var c in text)
            if (!Uri.IsHexDigit(c)) return fallback;
        return text.ToUpperInvariant();
    }

    public static Color Parse(string hex) => hex.Length == 8
        ? Color.FromArgb(
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16),
            Convert.ToByte(hex.Substring(6, 2), 16))
        : Color.FromRgb(
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16),
            Convert.ToByte(hex.Substring(4, 2), 16));

    /// <summary>Alpha of a surface colour, 255 when it is a plain six-digit colour.</summary>
    public static byte SurfaceAlpha(string hex) => hex.Length == 8
        ? Convert.ToByte(hex[..2], 16)
        : (byte)0xFF;

    /// <summary>True unless the background colour is in the "透明" (00RRGGBB) state.</summary>
    public static bool SurfaceEnabled(string hex) =>
        SurfaceAlpha(Normalize(hex, DefaultSurface)) != 0;

    /// <summary>
    /// Effective alpha of the background-colour layer: 0 in 透明 mode, otherwise
    /// <c>SurfaceOpacity</c> (0..100%). Used both by the palette and by the window-chrome decision
    /// (any alpha below 255 needs a layered window so the desktop can show through when there is no cover).
    /// </summary>
    public static byte PlateAlpha(string hex, double surfaceOpacity) =>
        SurfaceEnabled(hex)
            ? (byte)Math.Round(255 * Math.Clamp(surfaceOpacity, 0, 100) / 100.0)
            : (byte)0;

    public static string Hex(Color color) => $"{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>Perceptual (0..1) luminance of one colour — the same scale <see cref="BackdropLuminance"/>
    /// reports, so a picked colour and a photo can be compared directly.</summary>
    public static double RelativeLuminance(Color color) => RelLum(color);

    /// <summary>
    /// Mean perceptual luminance of a picture, measured on a ≤32 px downsample. This is what the eye
    /// actually sees behind the panels when a 背景图 / 当前歌曲封面 is used — the ink choice has to come
    /// from here, not from the colour picker (see <see cref="Apply"/>).
    /// </summary>
    public static double BackdropLuminance(BitmapSource? image)
    {
        if (image == null || image.PixelWidth < 1 || image.PixelHeight < 1) return 0.5;
        try
        {
            int w = Math.Min(32, image.PixelWidth);
            int h = Math.Min(32, image.PixelHeight);
            BitmapSource small = image;
            if (image.PixelWidth > w || image.PixelHeight > h)
            {
                var scaled = new TransformedBitmap(image,
                    new ScaleTransform((double)w / image.PixelWidth, (double)h / image.PixelHeight));
                scaled.Freeze();
                small = scaled;
            }
            if (small.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                small = converted;
            }
            int width = small.PixelWidth, height = small.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            small.CopyPixels(pixels, stride, 0);
            double sum = 0, weight = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                double a = pixels[i + 3] / 255.0;
                if (a < 0.02) continue;       // fully transparent pixels are not part of the picture
                sum += a * RelLum(Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]));
                weight += a;
            }
            return weight > 0 ? Math.Clamp(sum / weight, 0, 1) : 0.5;
        }
        catch { return 0.5; }
    }

    /// <summary>
    /// One light paper palette. The user's 背景色 only supplies hue and saturation — lightness is
    /// pinned high, so the interface stays readable no matter what is picked, and the colour is
    /// carried by the side bar and the top band instead of bleeding into every panel.
    /// </summary>
    public static byte Apply(string accentHex, string surfaceHex, bool glassy = false, byte maxPlate = 0xFF,
                             bool glassUi = false, double surfaceOpacity = 100)
    {
        ApplyCount++;
        var resources = Application.Current?.Resources;
        if (resources == null) return 0;

        string normalizedSurface = Normalize(surfaceHex, DefaultSurface);
        var seed = Parse(normalizedSurface);
        RgbToHsl(seed, out var hue, out var sat, out var seedLum);
        // A pick from the corner of the square is "black", not "black green": only colours with no
        // measurable channel at all are forced neutral, so a dark red keeps its red.
        int maxChannel = Math.Max(seed.R, Math.Max(seed.G, seed.B));
        if (sat < 0.015f || maxChannel < 12) { sat = 0f; hue = 0.60f; }
        float s = Math.Min(sat, 0.62f);

        // The interaction colour follows the same pick: a saturated, contrasting version of the hue.
        // Neutral picks (white / grey / black) have no hue to follow, so they keep the brand blue.
        bool lightFace = RelLum(seed) >= 0.22;
        var accent = Color.FromRgb(0x2F, 0x6B, 0xFF);
        if (s >= 0.06f)
            accent = HslToRgb(hue, Math.Clamp(s * 1.45f, 0.45f, 0.92f), lightFace ? 0.455f : 0.620f);
        RgbToHsl(accent, out var accentHue, out var accentSat, out var accentLum);
        var accentHi = HslToRgb(accentHue, accentSat, Math.Min(0.92f, accentLum + 0.12f));
        var accentLo = HslToRgb(accentHue, accentSat, Math.Max(0.10f, accentLum - 0.14f));

        // One continuous ramp, no modes: the panel is exactly the colour that was picked and every
        // other layer is a fixed step away from it. Dragging the picker therefore walks the whole
        // window from white to black smoothly instead of flipping between two layouts.
        Color Step(float delta) => HslToRgb(hue, s, (float)Math.Clamp(seedLum + delta, 0f, 1f));

        float sign = lightFace ? -1f : 1f;      // deeper shading goes away from the face colour

        // RGB only: the alpha belongs to the panels (plate), never to the ink blended out of it.
        var card = Color.FromRgb(seed.R, seed.G, seed.B);
        // Flat surface: the side bar, header band, list and player bar are all the picked colour
        // itself. Depth comes from hairlines and the small steps below, never from a second base
        // colour — otherwise those blocks read as a different tint from the rest.
        var window = card;
        var panel = Step(-sign * 0.022f);
        var raised = Step(-sign * 0.034f);
        var inset = Step(sign * 0.048f);
        var hairline = Step(sign * 0.090f);
        var hairlineSoft = Step(sign * 0.052f);
        var hover = Step(sign * 0.042f);
        var cardEdge = card;
        var washCore = card;

        // Selection is a stronger step of the same colour rather than a foreign accent tint, so the
        // ink colour that was chosen for this panel stays readable on top of it.
        var selected = Step(sign * 0.085f);
        var accentSoft = Step(-sign * 0.035f);

        // "00RRGGBB" = 透明 background colour: paint no tint at all. Once a colour is enabled, its
        // opacity comes from its own slider (default 100), independent of 封面不透明度 / 封面磨砂.
        // A photo no longer silently drops the colour to 0xDA; the user can dial that in themselves.
        byte plate = PlateAlpha(normalizedSurface, surfaceOpacity);
        // 频谱位于背景色和 UI 之间，不再需要面板为它让透明；这个上限留作兼容旧调用。
        if (maxPlate < plate) plate = maxPlate;
        _ = glassy;

        // Ink is mixed out of the face colour, so the second and third text levels keep their
        // contrast whether the panel is white, mid grey or black. This is the *application* ink: every
        // ordinary window (设置 / 频谱 / 菜单) paints a panel of its own and reads on that. The window
        // that has a photo behind it overrides these three keys locally — see ApplyPictureInk.
        var ink = lightFace ? Color.FromRgb(0x12, 0x14, 0x18) : Color.FromRgb(0xF2, 0xF3, 0xF6);
        var text = Blend(ink, card, 0.02);
        var dim = Blend(ink, card, 0.30);
        var faint = Blend(ink, card, 0.48);

        Set(resources, "WindowBrush", Solid(window));
        Set(resources, "SidebarBrush", Solid(WithAlpha(window, plate)));
        Set(resources, "CardBrush", Solid(WithAlpha(card, plate)));
        Set(resources, "SurfaceBrush", Solid(WithAlpha(card, plate)));
        Set(resources, "SurfaceRaisedBrush", Solid(WithAlpha(panel, plate)));
        // 菜单、下拉列表、提示都是**独立的分层窗口**：整块像素 alpha=0 时 Windows 会把点击透传到
        // 下面的窗口（用户：全透明背景下右键菜单必须精准点到文字笔画才生效）。给它们留 1/255 的
        // 底 —— 肉眼看不出来，但那一块不再是"完全透明"，点击就落在菜单上。
        Set(resources, "PopupBrush", Solid(WithAlpha(panel, Math.Max(plate, (byte)1))));
        Set(resources, "MenuTintBrush", Solid(WithAlpha(panel, Math.Max(plate, (byte)1))));
        Set(resources, "InsetBrush", Solid(WithAlpha(inset, plate)));
        // The switch is deliberately kept as-is in the glass UI, so it gets the same track colour it
        // had in the normal palette instead of following the glass inset brush.
        Set(resources, "SwitchTrackBrush", Solid(WithAlpha(inset, plate)));
        // No hairlines anywhere (user request, 1.2.66): the app is meant to read as floating text and
        // artwork, with or without a background colour. Structure comes from spacing, not from rules.
        Set(resources, "HairlineBrush", Solid(Colors.Transparent));
        Set(resources, "HairlineSoftBrush", Solid(Colors.Transparent));
        // Selection follows the panels too: at plate=0 there is no fill at all, and the row keeps its
        // SemiBold weight (nav buttons get the accent foreground in code) so "which one is selected" is
        // still readable.
        Set(resources, "NavActiveBrush", Solid(WithAlpha(selected, plate)));
        Set(resources, "RowHoverBrush", Solid(WithAlpha(hover, plate)));
        Set(resources, "RowSelectedBrush", Solid(WithAlpha(selected, plate)));
        Set(resources, "AccentBrush", Solid(accent));
        Set(resources, "AccentHiBrush", Solid(accentHi));
        Set(resources, "AccentSoftBrush", Solid(WithAlpha(accentSoft, plate)));
        Set(resources, "AccentColor", accent);
        Set(resources, "TextBrush", Solid(text));
        Set(resources, "TextDimBrush", Solid(dim));
        Set(resources, "TextFaintBrush", Solid(faint));
        LastPlate = plate;

        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop(accentHi, 0),
                new GradientStop(accent, 0.55),
                new GradientStop(accentLo, 1),
            },
        };
        gradient.Freeze();
        Set(resources, "AccentGradientBrush", gradient);

        var cardGradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(WithAlpha(card, plate), 0),
                new GradientStop(WithAlpha(cardEdge, plate), 1),
            },
        };
        cardGradient.Freeze();
        Set(resources, "CardGradientBrush", cardGradient);

        var wash = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.12, 0.02),
            Center = new Point(0.12, 0.02),
            RadiusX = 1.1,
            RadiusY = 0.9,
            GradientStops =
            {
                new GradientStop(washCore, 0),
                new GradientStop(window, 0.62),
            },
        };
        wash.Freeze();
        Set(resources, "WindowWashBrush", wash);

        var scrim = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(WithAlpha(window, 0x1F), 0),
                new GradientStop(WithAlpha(window, 0x8C), 0.55),
                new GradientStop(WithAlpha(window, 0xFF), 1),
            },
        };
        scrim.Freeze();
        Set(resources, "HeaderScrimBrush", scrim);

        // The hairline above the player bar: the accent at 40%, fading out at both ends.
        var accentLine = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(WithAlpha(accent, 0x00), 0),
                new GradientStop(WithAlpha(accent, 0x6E), 0.3),
                new GradientStop(WithAlpha(accent, 0x00), 0.78),
            },
        };
        accentLine.Freeze();
        Set(resources, "AccentLineBrush", accentLine);

        // Normal UI: the glass-only resource keys resolve to the exact legacy appearance.
        Set(resources, "GlassDialogCardBrush", Solid(Color.FromArgb(0xF2, 0x16, 0x1C, 0x27)));
        Set(resources, "TransparentButtonBrush", Solid(Colors.Transparent));
        Set(resources, "TransparentButtonBorderBrush", Solid(Colors.Transparent));
        Set(resources, "ConfigPageScrimBrush", Solid(Colors.Transparent));
        Set(resources, "ButtonSheenBrush", Solid(Colors.Transparent));
        Set(resources, "ButtonSheenHoverBrush", Solid(Colors.Transparent));
        Set(resources, "ButtonRimBrush", Solid(Colors.Transparent));
        Set(resources, "IconButtonFaceBrush", Solid(Colors.Transparent));
        Set(resources, "IconButtonBorderBrush", Solid(Colors.Transparent));
        Set(resources, "PlayButtonFaceBrush", Solid(Color.FromRgb(0xF4, 0xF6, 0xFA)));
        Set(resources, "PlayButtonHoverBrush", Solid(Colors.White));
        Set(resources, "PlayButtonPressedBrush", Solid(Color.FromRgb(0xDD, 0xE3, 0xEC)));
        Set(resources, "PlayButtonHoverForegroundBrush", Solid(Color.FromRgb(0x0A, 0x0C, 0x10)));
        // Buttons keep their legacy idle/hover colours even in glass mode; glass is a hover-only
        // surface (see GlassRefractionLayer), not a permanent fill or outline.
        Set(resources, "ButtonFaceBrush", Solid(WithAlpha(panel, plate)));
        Set(resources, "ButtonHoverBrush", Solid(WithAlpha(inset, plate)));
        Set(resources, "ButtonPressedBrush", Solid(WithAlpha(hover, plate)));
        Set(resources, "ButtonBorderBrush", Solid(Colors.Transparent));
        Set(resources, "IconButtonFaceHoverBrush", Solid(WithAlpha(hover, plate)));

        if (glassUi) ApplyInAppGlass(resources, accent, accentHi, accentLo);
        return plate;
    }

    /// <summary>
    /// The in-app glass palette: the main window stays a normal, opaque WPF window; the window's own
    /// (blurred) cover stays visible through translucent panels, and buttons carry a soft highlight
    /// plus a thin rim so they read as glass rather than as flat tinted rectangles.
    /// </summary>
    private static void ApplyInAppGlass(ResourceDictionary resources, Color accent, Color accentHi, Color accentLo)
    {
        // Structural sections and cards are completely clear. The cover is the only background;
        // no grey/blue tint is composited per region (user: 不要在任何一个区块里套色彩层).
        Set(resources, "WindowBrush", Solid(Color.FromRgb(0x05, 0x07, 0x0C)));
        var wash = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.12, 0.02),
            Center = new Point(0.12, 0.02),
            RadiusX = 1.1,
            RadiusY = 0.9,
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x0D, 0x16, 0x2A), 0),
                new GradientStop(Color.FromRgb(0x05, 0x07, 0x0C), 0.62),
            },
        };
        wash.Freeze();
        Set(resources, "WindowWashBrush", wash);
        Set(resources, "SidebarBrush", Solid(Colors.Transparent));
        Set(resources, "CardBrush", Solid(Colors.Transparent));
        Set(resources, "SurfaceBrush", Solid(Colors.Transparent));
        Set(resources, "CardGradientBrush", Solid(Colors.Transparent));
        Set(resources, "ConfigPageScrimBrush", Solid(Colors.Transparent));
        Set(resources, "GlassDialogCardBrush", Solid(Colors.Transparent));
        // Context menu plate stays hit-testable; the live blurred backdrop supplies the visual.
        Set(resources, "MenuTintBrush", Solid(Color.FromArgb(1, 0, 0, 0)));
        // Same "no hairlines" choice the normal palette has honoured since 1.2.66.
        Set(resources, "HairlineBrush", Solid(Colors.Transparent));
        Set(resources, "HairlineSoftBrush", Solid(Colors.Transparent));
        Set(resources, "AccentSoftBrush", Solid(Colors.Transparent));
        Set(resources, "TextBrush", Solid(Color.FromRgb(0xF7, 0xFA, 0xFF)));
        Set(resources, "TextDimBrush", Solid(Color.FromRgb(0xD4, 0xDF, 0xF1)));
        Set(resources, "TextFaintBrush", Solid(Color.FromRgb(0xAD, 0xBC, 0xD4)));
        // The play orb becomes clear glass on hover; its glyph must switch from dark to white.
        Set(resources, "PlayButtonHoverForegroundBrush", Solid(Colors.White));

        // Control surfaces that are not section plates (inputs, combo boxes, slider grooves) keep
        // their normal interaction fills; only the big regions lose their colour layers.
        _ = accentHi;
        _ = accentLo;
    }
    /// <summary>QA: how many times the whole colour ramp was rebuilt. Dragging 背景暗度 /
    /// 封面不透明度 must not move this (that rebuild is what made the screen flicker).</summary>
    public static int ApplyCount { get; private set; }

    /// <summary>The plate alpha the last <see cref="Apply"/> used (255 = opaque panels).</summary>
    public static byte LastPlate { get; private set; } = 0xFF;

    /// <summary>QA: 0.22 is the crossover where white and dark ink have roughly equal contrast
    /// (≈ L* 58, sRGB 0.50); a picture below it is "dark" and gets white text.</summary>
    public const double InkCrossover = 0.22;

    /// <summary>
    /// Pure ink decision for text that sits on a <b>picture</b> instead of on a panel. The panels paint
    /// at <paramref name="plate"/> alpha over the photo, so what is really behind the glyphs is
    /// <c>plate·surface + (1-plate)·photo</c>. With 背景色=透明 (plate 0) a light 背景色 used to keep
    /// dark ink over a dark cover, and the text read as nothing (user: 背景色较深时字体要变白).
    /// </summary>
    public static (double EffLum, bool DarkInk, Color Text, Color Dim, Color Faint) PictureInk(
        string surfaceHex, byte plate, double pictureLum)
    {
        double effLum = CompositeLuminance(surfaceHex, plate, pictureLum);
        return InkForLuminance(effLum, Parse(Normalize(surfaceHex, DefaultSurface)));
    }

    /// <summary>面板(plate)压在图上之后的合成亮度：0..1。</summary>
    public static double CompositeLuminance(string surfaceHex, byte plate, double pictureLum)
    {
        var seed = Parse(Normalize(surfaceHex, DefaultSurface));
        double surfLum = RelLum(seed);
        return plate / 255.0 * surfLum + (1 - plate / 255.0) * Math.Clamp(pictureLum, 0, 1);
    }

    /// <summary>给定"文字后面有多亮"，产出三级文字色。压得越暗→越白。</summary>
    public static (double EffLum, bool DarkInk, Color Text, Color Dim, Color Faint) InkForLuminance(
        double effLum, Color seed)
    {
        bool darkInk = effLum >= InkCrossover;
        // The dim levels have to fall *away* from the ink, so the blend target is the panel colour when
        // the ink is dark and near-black when the ink is white (over a dark picture the panel is dark).
        var ink = darkInk ? Color.FromRgb(0x12, 0x14, 0x18) : Color.FromRgb(0xF2, 0xF3, 0xF6);
        var mix = darkInk ? Color.FromRgb(seed.R, seed.G, seed.B) : Color.FromRgb(0x0A, 0x0C, 0x11);
        return (effLum, darkInk, Blend(ink, mix, 0.02), Blend(ink, mix, 0.30), Blend(ink, mix, 0.48));
    }

    /// <summary>
    /// Window-local override of the three text levels, for the one window whose text stands on the
    /// backdrop picture. The application palette keeps the ink that matches the picked 背景色 — every
    /// other window paints its own panel and must stay readable (a global flip turned the settings
    /// window white-on-white). When the picture agrees with the surface, the override is removed so the
    /// window follows the app palette again.
    /// </summary>
    public static void ApplyPictureInk(Window window, string surfaceHex, byte plate, double pictureLum)
    {
        var seed = Parse(Normalize(surfaceHex, DefaultSurface));
        bool havePicture = !double.IsNaN(pictureLum);
        if (!havePicture && plate > 0)
        {
            // 没有图片、面板又不是透明的：文字压在面板上，跟着应用配色走。
            ClearInk(window);
            return;
        }
        // 透明背景又没有封面时面板一个像素都不画，字是直接浮在桌面上的；桌面深浅不可知，给白字
        // （用户：启动透明模式但暂时没有封面背景时字体要白色）。
        double effLum = havePicture ? CompositeLuminance(surfaceHex, plate, pictureLum) : 0.0;
        var (luminance, darkInk, text, dim, faint) = InkForLuminance(effLum, seed);
        LastEffectiveLuminance = luminance;
        LastInkIsDark = darkInk;
        if ((RelLum(seed) >= InkCrossover) == darkInk)
        {
            ClearInk(window);
            return;
        }
        window.Resources["TextBrush"] = Solid(text);
        window.Resources["TextDimBrush"] = Solid(dim);
        window.Resources["TextFaintBrush"] = Solid(faint);
    }

    /// <summary>Drops the window-local ink so the window follows the application palette again.</summary>
    public static void ClearInk(Window window)
    {
        window.Resources.Remove("TextBrush");
        window.Resources.Remove("TextDimBrush");
        window.Resources.Remove("TextFaintBrush");
    }

    /// <summary>QA: the effective luminance behind the last picture layer.</summary>
    public static double LastEffectiveLuminance { get; private set; } = double.NaN;

    public static bool LastInkIsDark { get; private set; } = true;

    /// <summary>QA: the three text levels actually handed to the resource dictionary.</summary>
    public static string DescribeInk()
    {
        var resources = Application.Current?.Resources;
        if (resources == null) return "";
        string BrushHex(string key) => resources[key] is SolidColorBrush b ? "#" + Hex(b.Color) : "?";
        return $"effLum={LastEffectiveLuminance:0.000} darkInk={LastInkIsDark} " +
               $"text={BrushHex("TextBrush")} dim={BrushHex("TextDimBrush")} faint={BrushHex("TextFaintBrush")}";
    }

    private static void Set(ResourceDictionary resources, string key, object value)
    {
        resources[key] = value;
    }

    /// <summary>QA: the resolved colours, so a screenshot can be checked against the actual ramp.</summary>
    public static string Describe()
    {
        var resources = Application.Current?.Resources;
        if (resources == null) return "";
        var keys = new[] { "WindowBrush", "SidebarBrush", "CardBrush", "SurfaceRaisedBrush", "PopupBrush", "InsetBrush", "RowHoverBrush", "RowSelectedBrush", "NavActiveBrush", "TextBrush", "AccentSoftBrush", "HairlineBrush" };
        var parts = new List<string>();
        foreach (var key in keys)
            parts.Add(key + "=" + (resources[key] is SolidColorBrush brush ? brush.Color.ToString() : "?"));
        return string.Join(" ", parts);
    }

    private static Color DeriveAccent(Color surface)
    {
        RgbToHsl(surface, out var h, out var s, out _);
        return HslToRgb(h, Math.Max(0.62f, Math.Min(0.86f, s + 0.5f)), 0.62f);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Moves a colour up the ladder by <paramref name="percent"/> of full lightness.</summary>
    private static Color Shift(Color color, float percent)
    {
        float h = 0, s = 0, l = 0;
        RgbToHsl(color, out h, out s, out l);
        double target = Math.Clamp(l + percent / 100.0 * (1 - l) * 0.55 + percent / 100.0 * 0.35, 0, 1);
        var lowered = Math.Abs(target - l) < 0.0001 ? l : target;
        return HslToRgb(h, s, (float)lowered);
    }

    private static Color Lighten(Color color, double amount)
    {
        float h, s, l;
        RgbToHsl(color, out h, out s, out l);
        return HslToRgb(h, s, (float)Math.Clamp(l + amount, 0, 1));
    }

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    private static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    /// <summary>Perceptual luminance in 0..1, used to decide ink colour by real contrast.</summary>
    private static double RelLum(Color c)
    {
        static double Ch(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static void RgbToHsl(Color color, out float h, out float s, out float l)
    {
        float r = color.R / 255f, g = color.G / 255f, b = color.B / 255f;
        float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2f;
        if (Math.Abs(max - min) < 0.0001f)
        {
            h = 0; s = 0;
            return;
        }
        float d = max - min;
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        if (Math.Abs(max - r) < 0.0001f) h = (g - b) / d + (g < b ? 6f : 0f);
        else if (Math.Abs(max - g) < 0.0001f) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h /= 6f;
    }

    private static Color HslToRgb(float h, float s, float l)
    {
        if (s <= 0.0001f)
        {
            byte v = (byte)Math.Round(Math.Clamp(l, 0, 1) * 255);
            return Color.FromRgb(v, v, v);
        }
        float q = l < 0.5f ? l * (1 + s) : l + s - l * s;
        float p = 2 * l - q;
        return Color.FromRgb(
            (byte)Math.Round(Component(p, q, h + 1f / 3f) * 255),
            (byte)Math.Round(Component(p, q, h) * 255),
            (byte)Math.Round(Component(p, q, h - 1f / 3f) * 255));
    }

    private static float Component(float p, float q, float t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1f / 6f) return p + (q - p) * 6 * t;
        if (t < 1f / 2f) return q;
        if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6;
        return p;
    }
}
