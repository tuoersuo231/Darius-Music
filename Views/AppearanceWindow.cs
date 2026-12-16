using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>
/// The legacy standalone 界面外观 window (GlassUi off). The actual UI lives in
/// <see cref="AppearanceSettingsView"/> so the same surface can be shown as a page.
/// </summary>
public sealed class AppearanceWindow : Window
{
    private readonly AppearanceSettingsView _view;

    /// <summary>QA switches: suppress the automatic relaunch, same contract as before.</summary>
    internal static bool DebugNoRestart
    {
        get => AppearanceSettingsView.DebugNoRestart;
        set => AppearanceSettingsView.DebugNoRestart = value;
    }

    public AppearanceWindow(AppSettings settings, Action<AppSettings> onApply, Action? onPreview = null,
        Action? onBackdrop = null)
    {
        Title = "界面外观";
        Width = 440;
        Height = 610;
        MinWidth = 360;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("WindowWashBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute));

        _view = new AppearanceSettingsView(settings, onApply, onPreview, onBackdrop);
        Content = _view;
    }

    internal string DebugSetScrim(double value) => _view.DebugSetScrim(value);
    internal void DebugCommitSurface(string hex) => _view.DebugCommitSurface(hex);
    internal void DebugClickTransparent() => _view.DebugClickTransparent();
    internal string DebugChromePlan => _view.DebugChromePlan;
    internal string DebugPresets => _view.DebugPresets;
}
