using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>The legacy standalone 桌面歌词设置 window (GlassUi off); shares its UI with the page host.</summary>
public sealed class SettingsWindow : Window
{
    private readonly DesktopLyricsSettingsView _view;

    public SettingsWindow(AppSettings settings, Action<AppSettings> onApply, PlayerController? player = null)
    {
        Title = "桌面歌词设置";
        Height = 820;
        Width = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)Application.Current.FindResource("WindowWashBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute));

        _view = new DesktopLyricsSettingsView(settings, onApply, player);
        _view.CloseRequested += Close;
        Content = _view;
    }

    internal void DebugOpenTextColorPicker() => _view.DebugOpenTextColorPicker();
    internal void DebugOpenGlowColorPicker() => _view.DebugOpenGlowColorPicker();
    internal void DebugPreviewGlowColor(string hex) => _view.DebugPreviewGlowColor(hex);
    internal void DebugPreviewTextColor(string hex) => _view.DebugPreviewTextColor(hex);
    internal void DebugCommitGlowColor(string hex) => _view.DebugCommitGlowColor(hex);
}
