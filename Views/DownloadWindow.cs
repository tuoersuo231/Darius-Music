using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>
/// The legacy standalone 下载与存储 window (GlassUi off). The actual UI lives in
/// <see cref="DownloadSettingsView"/> so the exact same surface can be hosted in the
/// main window's right-hand content area when GlassUi is on.
/// </summary>
public sealed class DownloadWindow : Window
{
    public DownloadWindow(AppSettings settings, Action<AppSettings> onApply)
    {
        Title = "下载与存储";
        Width = 480;
        Height = 700;
        MinWidth = 380;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("WindowWashBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute));

        var view = new DownloadSettingsView(settings, onApply);
        view.CloseRequested += Close;
        Content = view;
    }
}
