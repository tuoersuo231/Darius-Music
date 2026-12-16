using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>The legacy standalone 频谱设置 window (GlassUi off); shares its UI with the page host.</summary>
public sealed class SpectrumWindow : Window
{
    private readonly SpectrumSettingsView _view;

    public SpectrumWindow(Action onChanged, PlayerController? player = null)
    {
        Title = "频谱设置";
        Width = 470;
        Height = 760;
        MinWidth = 420;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("WindowWashBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute));

        _view = new SpectrumSettingsView(onChanged, player);
        Content = _view;
    }

    internal string DebugScrollEnd() => _view.DebugScrollEnd();
    internal string DebugScrollMid() => _view.DebugScrollMid();
    internal string DebugSetDarkness(double value) => _view.DebugSetDarkness(value);
    internal string DebugSetHeight(double value) => _view.DebugSetHeight(value);
    internal string DebugSetSeeThrough(int value) => _view.DebugSetSeeThrough(value);
    internal string DebugPickColor(string hex) => _view.DebugPickColor(hex);
    internal string DebugOpenPicker() => _view.DebugOpenPicker();
    internal string DebugShowColorCard() => _view.DebugShowColorCard();
    internal string DebugState() => _view.DebugState();
    internal string DebugLayer() => _view.DebugLayer();
    internal string DebugOpenSongList() => _view.DebugOpenSongList();
    internal string DebugOpenFirstPlaylist() => _view.DebugOpenFirstPlaylist();
    internal string DebugPageState() => _view.DebugPageState();
    internal string DebugOpenSongPage(int index) => _view.DebugOpenSongPage(index);
    internal string DebugToggleSong(int index, bool on) => _view.DebugToggleSong(index, on);
}
