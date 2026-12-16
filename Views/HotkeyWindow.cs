using System.Windows;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>The legacy standalone 快捷键 window (GlassUi off); the UI is shared with the page host.</summary>
public sealed class HotkeyWindow : Window
{
    private readonly HotkeySettingsView _view;

    public HotkeyWindow(AppSettings settings, Func<IReadOnlyList<HotkeyAction>> onApply)
    {
        Title = "快捷键";
        Width = 460;
        Height = 600;
        MinWidth = 380;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("WindowWashBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute));

        _view = new HotkeySettingsView(settings, onApply);
        _view.CloseRequested += Close;
        Content = _view;
    }

    internal void DebugBeginCapture(HotkeyAction action) => _view.DebugBeginCapture(action);
    internal bool DebugIsRecording => _view.DebugIsRecording;
    internal string DebugStatus => _view.DebugStatus;
    internal string DebugLabel(HotkeyAction action) => _view.DebugLabel(action);
}
