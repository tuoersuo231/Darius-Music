using System;
using System.IO;

namespace CurrentLyrics.Services;

/// <summary>
/// Decides when the main window really has to be a WPF layered (AllowsTransparency) window.
///
/// A layered window is required whenever the desktop must show through the client area. It is also
/// the slowest WPF presentation path (the window is composed in software), so configurations that
/// already have an opaque cover painted over the whole window must stay on the ordinary
/// hardware-accelerated window. A configured cover means the desktop is never visible through the
/// background-colour layer; lowering 背景不透明度 only blends that colour over the cover.
/// </summary>
internal static class WindowChromePolicy
{
    /// <summary>A cover (or a custom background picture) is configured and visible enough to fill the
    /// window. With a cover present, lowering the background-colour opacity cannot reveal the desktop.</summary>
    public static bool HasVisibleCover(AppSettings settings)
    {
        if (settings.ThemeOpacity <= 0.01) return false;
        string raw = (settings.ThemeImage ?? "").Trim();
        if (raw.Length == 0) return settings.GlassUi;
        if (raw.Equals(Palette.CoverToken, StringComparison.OrdinalIgnoreCase)) return true;
        return File.Exists(raw);
    }

    /// <summary>
    /// True only when the window must use AllowsTransparency so the desktop is visible:
    ///   透明 background mode (alpha=00), or
    ///   colour mode with opacity below 100% and no cover filling the window.
    /// A 100%-opaque background colour never needs a layered window.
    /// </summary>
    public static bool NeedsLayeredWindow(AppSettings settings)
    {
        if (settings.GlassUi) return false;
        if (Palette.PlateAlpha(settings.ThemeSurface, settings.SurfaceOpacity) >= 0xFF) return false;
        if (!Palette.SurfaceEnabled(settings.ThemeSurface)) return true;
        return !HasVisibleCover(settings);
    }
}
